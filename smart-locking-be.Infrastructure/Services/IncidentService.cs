using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using smart_locking_be.Application.DTOs.Incidents;
using smart_locking_be.Application.DTOs.Notifications;
using smart_locking_be.Application.Interfaces.Services;
using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure.Options;
using smart_locking_be.Infrastructure.Persistence;

namespace smart_locking_be.Infrastructure.Services;

public sealed class IncidentService(
    ApplicationDbContext dbContext,
    TimeProvider timeProvider,
    ITokenHashService tokenHashService,
    IOperationsRealtimeNotifier? realtimeNotifier = null,
    IOptions<IncidentSlaOptions>? slaOptions = null,
    IPushNotificationService? pushNotificationService = null) : IIncidentService
{
    private const string SystemActorName = "Hệ thống";

    private static readonly HashSet<string> SupportedTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Locker",
        "Compartment",
        "Parcel",
        "Retrieval",
        "Return",
        "Payment",
        "Other"
    };

    public async Task<IncidentDetailResponse> CreateResidentIncidentAsync(
        Guid residentUserId,
        CreateIncidentRequest request,
        CancellationToken cancellationToken = default)
    {
        string type = RequireValue(request.Type, nameof(request.Type), 100);
        if (!SupportedTypes.Contains(type))
        {
            throw BadRequestException.For("incidentType", "Incident type is invalid.");
        }

        int relatedRecordCount = new[]
        {
            request.ParcelId,
            request.ReturnRequestId,
            request.PaymentTransactionId
        }.Count(id => id.HasValue);
        if (relatedRecordCount > 1)
        {
            throw new BadRequestException(IncidentErrorCodes.InvalidLink, "Only one parcel, return request, or payment may be linked.");
        }

        ResidentProfile resident = await dbContext.ResidentProfiles
            .Include(profile => profile.User)
            .SingleOrDefaultAsync(
                profile => profile.UserId == residentUserId &&
                           profile.User.Role == UserRole.Resident &&
                           profile.User.Status == UserStatus.Active,
                cancellationToken)
            ?? throw new NotFoundException(UserErrorCodes.NotFound, "Resident profile not found.");

        Guid? lockerId = request.LockerId;
        Guid? compartmentId = request.LockerCompartmentId;
        Guid? parcelId = request.ParcelId;

        void SetContext(Guid relatedLockerId, Guid? relatedCompartmentId, string relatedRecord)
        {
            if (lockerId.HasValue && lockerId != relatedLockerId)
            {
                throw new BadRequestException(IncidentErrorCodes.InvalidLink, $"{relatedRecord} does not belong to the selected locker.");
            }
            if (compartmentId.HasValue && relatedCompartmentId.HasValue && compartmentId != relatedCompartmentId)
            {
                throw new BadRequestException(IncidentErrorCodes.InvalidLink, $"{relatedRecord} does not belong to the selected compartment.");
            }

            lockerId = relatedLockerId;
            compartmentId ??= relatedCompartmentId;
        }

        if (request.ParcelId.HasValue)
        {
            Parcel parcel = await dbContext.Parcels
                .Include(item => item.DeliveryRequest)
                .SingleOrDefaultAsync(
                    item => item.Id == request.ParcelId &&
                            item.DeliveryRequest.ResidentProfileId == resident.Id,
                    cancellationToken)
                ?? throw new NotFoundException(ParcelErrorCodes.NotFound, "Parcel not found.");
            SetContext(parcel.DeliveryRequest.LockerId, parcel.DeliveryRequest.AllocatedCompartmentId, "Parcel");
        }

        if (request.ReturnRequestId.HasValue)
        {
            ReturnRequest returnRequest = await dbContext.ReturnRequests.SingleOrDefaultAsync(
                item => item.Id == request.ReturnRequestId && item.ResidentProfileId == resident.Id,
                cancellationToken) ?? throw new NotFoundException(ReturnErrorCodes.NotFound, "Return request not found.");
            SetContext(returnRequest.LockerId, returnRequest.AllocatedCompartmentId, "Return request");
        }

        if (request.PaymentTransactionId.HasValue)
        {
            PaymentTransaction payment = await dbContext.PaymentTransactions
                .Include(item => item.OverdueCharge)
                    .ThenInclude(charge => charge.Parcel)
                        .ThenInclude(parcel => parcel.DeliveryRequest)
                .SingleOrDefaultAsync(
                    item => item.Id == request.PaymentTransactionId &&
                            item.OverdueCharge.Parcel.DeliveryRequest.ResidentProfileId == resident.Id,
                    cancellationToken)
                ?? throw new NotFoundException(PaymentErrorCodes.NotFound, "Payment transaction not found.");
            if (parcelId.HasValue && parcelId != payment.OverdueCharge.ParcelId)
            {
                throw new BadRequestException(IncidentErrorCodes.InvalidLink, "Payment transaction does not belong to the selected parcel.");
            }
            parcelId = payment.OverdueCharge.ParcelId;
            SetContext(
                payment.OverdueCharge.Parcel.DeliveryRequest.LockerId,
                payment.OverdueCharge.Parcel.DeliveryRequest.AllocatedCompartmentId,
                "Payment transaction");
        }

        if (!lockerId.HasValue)
        {
            throw new BadRequestException(IncidentErrorCodes.InvalidLink, "A related locker, parcel, return request, or payment is required.");
        }
        if (resident.RegisteredLockerId != lockerId)
        {
            throw new ForbiddenException(IncidentErrorCodes.AccessDenied, "The incident locker is not registered to this resident.");
        }

        Locker locker = await dbContext.Lockers.SingleOrDefaultAsync(item => item.Id == lockerId, cancellationToken)
            ?? throw new NotFoundException(LockerErrorCodes.NotFound, "Locker not found.");

        if (compartmentId.HasValue && !await dbContext.LockerCompartments.AnyAsync(
            compartment => compartment.Id == compartmentId && compartment.LockerId == lockerId,
            cancellationToken))
        {
            throw new NotFoundException(LockerErrorCodes.InvalidCompartment, "Locker compartment not found.");
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        Guid? assignedOperatorUserId = await dbContext.EffectiveOperatorAssignments(now)
            .Where(assignment =>
                assignment.LockerId == lockerId &&
                assignment.RevokedAt == null)
            .OrderBy(assignment => assignment.OperatorUserId)
            .Select(assignment => (Guid?)assignment.OperatorUserId)
            .FirstOrDefaultAsync(cancellationToken);

        string canonicalType = SupportedTypes.Single(candidate => candidate.Equals(type, StringComparison.OrdinalIgnoreCase));
        var definition = IncidentPlaybookCatalog.Resolve(canonicalType, request.Category, locker.ConnectionStatus);
        Guid incidentId = Guid.NewGuid();

        var incident = new Incident
        {
            Id = incidentId,
            ReferenceCode = MakeReferenceCode(incidentId),
            Category = definition.Category,
            ReporterUserId = residentUserId,
            ParcelId = parcelId,
            ReturnRequestId = request.ReturnRequestId,
            PaymentTransactionId = request.PaymentTransactionId,
            LockerId = lockerId,
            LockerCompartmentId = compartmentId,
            AssignedOperatorUserId = assignedOperatorUserId,
            Type = canonicalType,
            Source = IncidentSource.Resident,
            Status = IncidentStatus.Open,
            HandlingMode = definition.HandlingMode,
            WorkflowStage = definition.DefaultRequiresSiteVisit
                ? IncidentWorkflowStage.QueuedForSiteVisit
                : IncidentWorkflowStage.Submitted,
            RequiresSiteVisit = definition.DefaultRequiresSiteVisit,
            Title = RequireValue(request.Title, nameof(request.Title), 200),
            Description = RequireValue(request.Description, nameof(request.Description), 4000),
            EvidenceUrl = ValidateOptionalUrl(request.EvidenceUrl),
            CreatedAt = now,
            UpdatedAt = now
        };

        incident.Actions.Add(new IncidentAction
        {
            Id = Guid.NewGuid(),
            IncidentId = incident.Id,
            ActionByUserId = residentUserId,
            ActionType = "Created",
            ToStatus = IncidentStatus.Open,
            Notes = "Cư dân đã gửi báo cáo sự cố.",
            CreatedAt = now,
            IsPublic = true
        });
        dbContext.Incidents.Add(incident);

        List<Guid> pushIds = [];
        IReadOnlyCollection<Guid> recipients = incident.AssignedOperatorUserId.HasValue
            ? [incident.AssignedOperatorUserId.Value]
            : await dbContext.Users
                .Where(user => user.Role == UserRole.Administrator && user.Status == UserStatus.Active)
                .Select(user => user.Id)
                .ToListAsync(cancellationToken);
        foreach (Guid recipient in recipients)
        {
            dbContext.Notifications.Add(CreateNotification(
                recipient,
                incident,
                incident.AssignedOperatorUserId.HasValue ? "IncidentAssigned" : "IncidentUnassigned",
                "Sự cố mới cần xử lý",
                $"[{locker.Code}] {incident.Title}",
                now));
        }

        if (incident.RequiresSiteVisit)
        {
            await ExecuteWithLockerDispatchLockAsync(locker.Id, async ct =>
            {
                await AttachOrCreateDispatchCoreAsync(dbContext, incident, locker, now, pushIds, notifyReporter: true, ct);
                await dbContext.SaveChangesAsync(ct);
            }, cancellationToken);
        }
        else
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        await SendPushBatchAsync(pushIds, cancellationToken);
        await PublishAsync(incident, cancellationToken);
        return await LoadResidentDetailAsync(incident.Id, cancellationToken);
    }

    public async Task<IReadOnlyCollection<IncidentListItemResponse>> GetResidentIncidentsAsync(
        Guid residentUserId,
        CancellationToken cancellationToken = default)
    {
        List<Incident> incidents = await BaseIncidentQuery()
            .Include(item => item.Actions)
            .Where(incident => incident.ReporterUserId == residentUserId)
            .OrderByDescending(incident => incident.UpdatedAt)
            .ToListAsync(cancellationToken);

        return MapResidentListItems(incidents);
    }

    public async Task<IReadOnlyCollection<IncidentListItemResponse>> GetOperationalIncidentsAsync(
        Guid userId,
        string role,
        IncidentStatus? status,
        Guid? lockerId = null,
        string? type = null,
        Guid? assignedOperatorUserId = null,
        bool? requiresSiteVisit = null,
        bool includeResolved = true,
        CancellationToken cancellationToken = default,
        bool awaitingAcknowledgement = false)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        SlaPolicyContext slaContext = await LoadSlaContextAsync(now, cancellationToken);

        IQueryable<Incident> query = ScopeOperational(userId, role).AsNoTracking();
        if (awaitingAcknowledgement)
        {
            IQueryable<IncidentAction> claimable = ClaimableSlaEscalations(userId, role);
            query = query.Where(incident => incident.Status == IncidentStatus.Open ||
                claimable.Any(action => action.IncidentId == incident.Id));
        }
        if (status.HasValue)
        {
            query = query.Where(incident => incident.Status == status);
        }
        if (!includeResolved)
        {
            query = query.Where(incident => incident.Status != IncidentStatus.Resolved);
        }
        if (lockerId.HasValue)
        {
            query = query.Where(incident => incident.LockerId == lockerId.Value);
        }
        if (!string.IsNullOrWhiteSpace(type))
        {
            string normalizedType = type.Trim().ToLowerInvariant();
            query = query.Where(incident => incident.Type.ToLower() == normalizedType);
        }
        if (assignedOperatorUserId.HasValue)
        {
            query = query.Where(incident => incident.AssignedOperatorUserId == assignedOperatorUserId.Value);
        }
        if (requiresSiteVisit.HasValue)
        {
            query = query.Where(incident => incident.RequiresSiteVisit == requiresSiteVisit.Value);
        }

        List<Incident> incidents = await IncludeIncidentListRelations(query)
            .OrderByDescending(incident => incident.UpdatedAt)
            .ToListAsync(cancellationToken);

        return await MapListItemsAsync(incidents, slaContext, now, cancellationToken);
    }

    public async Task<IncidentSummaryResponse> GetOperationalSummaryAsync(
        Guid userId,
        string role,
        CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        SlaPolicyContext slaContext = await LoadSlaContextAsync(now, cancellationToken);
        IQueryable<IncidentAction> claimable = ClaimableSlaEscalations(userId, role);

        var rows = await ScopeOperational(userId, role)
            .AsNoTracking()
            .Select(incident => new
            {
                incident.Type,
                incident.Status,
                incident.WorkflowStage,
                incident.AcknowledgedAt,
                incident.AssignedOperatorUserId,
                incident.CreatedAt,
                CanClaimSlaEscalation = claimable.Any(action => action.IncidentId == incident.Id)
            })
            .ToListAsync(cancellationToken);

        int open = 0, investigating = 0, queued = 0, enRoute = 0, onSite = 0, escalated = 0, resolved = 0, overdue = 0;
        foreach (var row in rows)
        {
            switch (row.Status)
            {
                case IncidentStatus.Open: open++; break;
                case IncidentStatus.Investigating: investigating++; break;
                case IncidentStatus.Escalated: escalated++; break;
                case IncidentStatus.Resolved: resolved++; break;
            }

            if (row.Status != IncidentStatus.Resolved)
            {
                switch (row.WorkflowStage)
                {
                    case IncidentWorkflowStage.QueuedForSiteVisit: queued++; break;
                    case IncidentWorkflowStage.OperatorEnRoute: enRoute++; break;
                    case IncidentWorkflowStage.OperatorOnSite: onSite++; break;
                }

                var (_, isOverdue) = ComputeSlaDue(
                    row.Type, row.Status, row.CreatedAt, row.AcknowledgedAt, row.AssignedOperatorUserId, slaContext, now);
                if (isOverdue) overdue++;
            }
        }

        int awaitingAcknowledgement = open + rows.Count(row => row.CanClaimSlaEscalation);
        return new IncidentSummaryResponse(rows.Count, open, investigating, queued, enRoute, onSite,
            escalated, resolved, overdue, awaitingAcknowledgement);
    }

    public async Task<IncidentDetailResponse> GetIncidentAsync(
        Guid userId,
        string role,
        Guid incidentId,
        CancellationToken cancellationToken = default)
    {
        if (role == nameof(UserRole.Resident))
        {
            bool owns = await dbContext.Incidents.AnyAsync(
                incident => incident.Id == incidentId && incident.ReporterUserId == userId,
                cancellationToken);
            if (!owns)
            {
                throw new NotFoundException(IncidentErrorCodes.NotFound, "Incident not found.");
            }
            return await LoadResidentDetailAsync(incidentId, cancellationToken);
        }

        bool canAccess = role is nameof(UserRole.LockerOperator) or nameof(UserRole.Administrator) &&
            await ScopeOperational(userId, role).AnyAsync(incident => incident.Id == incidentId, cancellationToken);
        if (!canAccess)
        {
            throw new NotFoundException(IncidentErrorCodes.NotFound, "Incident not found.");
        }
        return await LoadDetailAsync(incidentId, userId, role, cancellationToken);
    }

    public async Task<IncidentDetailResponse> AddActionAsync(
        Guid userId,
        string role,
        Guid incidentId,
        AddIncidentActionRequest request,
        CancellationToken cancellationToken = default)
    {
        string noteText = RequireValue(request.Notes, nameof(request.Notes), 4000);
        Guid? lockerId = await FindIncidentLockerIdNoTrackingAsync(userId, role, incidentId, cancellationToken);
        DateTimeOffset now = timeProvider.GetUtcNow();
        Incident? incident = null;

        await ExecuteWithLockerLockOptionalAsync(lockerId, async ct =>
        {
            incident = await FindOperationalIncidentAsync(userId, role, incidentId, ct);
            if (incident.Status == IncidentStatus.Resolved)
            {
                throw new ConflictException(IncidentErrorCodes.InvalidState, "Resolved incidents cannot receive new actions.");
            }
            if (incident.Status == IncidentStatus.Escalated && role != nameof(UserRole.Administrator))
            {
                throw new ForbiddenException(IncidentErrorCodes.AccessDenied, "Escalated incidents can only be updated by an administrator.");
            }

            dbContext.IncidentActions.Add(new IncidentAction
            {
                Id = Guid.NewGuid(),
                IncidentId = incident.Id,
                ActionByUserId = userId,
                ActionType = "NoteAdded",
                Notes = noteText,
                CreatedAt = now,
                IsPublic = false
            });
            incident.UpdatedAt = now;
            await dbContext.SaveChangesAsync(ct);
        }, cancellationToken);

        if (incident is not null)
        {
            await PublishAsync(incident, cancellationToken);
        }
        return await LoadDetailAsync(incidentId, userId, role, cancellationToken);
    }

    public async Task<IncidentDetailResponse> UpdateStatusAsync(
        Guid userId,
        string role,
        Guid incidentId,
        UpdateIncidentStatusRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(request.Status))
        {
            throw BadRequestException.For("status", "Incident status is invalid.");
        }

        string? notes = NormalizeOptional(request.Notes, nameof(request.Notes), 4000);
        string? resolution = NormalizeOptional(request.ResolutionSummary, nameof(request.ResolutionSummary), 4000);
        if (request.Status == IncidentStatus.Resolved && resolution is null)
        {
            throw BadRequestException.For("resolutionSummary", "Resolution summary is required when resolving an incident.");
        }
        if (request.Status == IncidentStatus.Escalated && notes is null)
        {
            throw BadRequestException.For("escalationNotes", "Escalation notes are required.");
        }

        Guid? lockerId = await FindIncidentLockerIdNoTrackingAsync(userId, role, incidentId, cancellationToken);
        List<Guid> pushIds = [];
        List<Incident> resolvedSiblings = [];
        Incident? incident = null;
        bool transitioned = false;

        await ExecuteWithLockerLockOptionalAsync(lockerId, async ct =>
        {
            incident = await FindOperationalIncidentAsync(userId, role, incidentId, ct);
            if (incident.Status == request.Status && !request.ExpectedSlaEscalationId.HasValue)
            {
                return;
            }
            bool claimsSlaEscalation = request.Status == IncidentStatus.Investigating &&
                request.ExpectedSlaEscalationId is Guid escalationId &&
                await ClaimableSlaEscalations(userId, role).AnyAsync(
                    action => action.IncidentId == incident.Id && action.Id == escalationId, ct);
            if (request.ExpectedSlaEscalationId.HasValue && !claimsSlaEscalation)
            {
                throw new ConflictException(IncidentErrorCodes.InvalidState, "The SLA escalation is no longer available for this operator.");
            }
            if (incident.Status == IncidentStatus.Escalated && role != nameof(UserRole.Administrator) && !claimsSlaEscalation)
            {
                throw new ForbiddenException(IncidentErrorCodes.AccessDenied, "Escalated incidents can only be updated by an administrator.");
            }
            if (!claimsSlaEscalation && !IsValidTransition(incident.Status, request.Status, role))
            {
                throw new ConflictException(IncidentErrorCodes.InvalidState, $"Cannot change incident from {incident.Status} to {request.Status}.");
            }

            DateTimeOffset now = timeProvider.GetUtcNow();
            if (request.Status == IncidentStatus.Escalated)
            {
                now = IncidentSlaEscalations.After(now, incident.EscalatedAt);
            }
            IncidentStatus previousStatus = incident.Status;
            incident.Status = request.Status;
            incident.UpdatedAt = now;
            incident.AcknowledgedAt ??= now;
            incident.EscalatedAt = request.Status == IncidentStatus.Escalated ? now : incident.EscalatedAt;
            incident.ResolvedAt = request.Status == IncidentStatus.Resolved ? now : null;
            incident.ResolutionSummary = request.Status == IncidentStatus.Resolved ? resolution : incident.ResolutionSummary;
            if (claimsSlaEscalation)
            {
                incident.AssignedOperatorUserId = userId;
            }
            transitioned = true;

            dbContext.IncidentActions.Add(new IncidentAction
            {
                Id = Guid.NewGuid(),
                IncidentId = incident.Id,
                ActionByUserId = userId,
                ActionType = "StatusChanged",
                FromStatus = previousStatus,
                ToStatus = request.Status,
                Notes = request.Status == IncidentStatus.Resolved ? resolution : notes,
                CreatedAt = now,
                IsPublic = request.Status != IncidentStatus.Escalated
            });

            if (request.Status == IncidentStatus.Investigating)
            {
                bool hasOpenMaintenance = await dbContext.MaintenanceRequests.AnyAsync(
                    m => m.IncidentId == incident.Id && (m.Status == MaintenanceStatus.Open || m.Status == MaintenanceStatus.InProgress),
                    ct);
                if (hasOpenMaintenance)
                {
                    incident.WorkflowStage = IncidentWorkflowStage.WaitingMaintenance;
                }
                else if (incident.RequiresSiteVisit && incident.LockerId.HasValue)
                {
                    Locker locker = await dbContext.Lockers.SingleAsync(l => l.Id == incident.LockerId.Value, ct);
                    await AttachOrCreateDispatchCoreAsync(dbContext, incident, locker, now, pushIds, notifyReporter: true, ct);
                }
                else if (incident.LockerDispatchId.HasValue)
                {
                    LockerDispatch? linkedDispatch = await dbContext.LockerDispatches.SingleOrDefaultAsync(d => d.Id == incident.LockerDispatchId.Value, ct);
                    incident.WorkflowStage = linkedDispatch?.Status switch
                    {
                        LockerDispatchStatus.OnSite => IncidentWorkflowStage.OperatorOnSite,
                        LockerDispatchStatus.EnRoute => IncidentWorkflowStage.OperatorEnRoute,
                        LockerDispatchStatus.Queued when incident.RequiresSiteVisit => IncidentWorkflowStage.QueuedForSiteVisit,
                        _ => IncidentWorkflowStage.Acknowledged
                    };
                }
                else
                {
                    incident.WorkflowStage = IncidentWorkflowStage.Acknowledged;
                }
            }
            else if (request.Status == IncidentStatus.Escalated)
            {
                incident.WorkflowStage = IncidentWorkflowStage.EscalatedToAdmin;
            }
            else if (request.Status == IncidentStatus.Resolved)
            {
                incident.WorkflowStage = IncidentWorkflowStage.Resolved;
            }
            if (request.Status == IncidentStatus.Resolved && !string.IsNullOrWhiteSpace(notes))
            {
                dbContext.IncidentActions.Add(new IncidentAction
                {
                    Id = Guid.NewGuid(),
                    IncidentId = incident.Id,
                    ActionByUserId = userId,
                    ActionType = "NoteAdded",
                    Notes = notes,
                    CreatedAt = now,
                    IsPublic = false
                });
            }

            if (incident.ReporterUserId.HasValue)
            {
                string statusMessage = request.Status switch
                {
                    IncidentStatus.Investigating => $"Sự cố '{incident.Title}' đã được tiếp nhận và đang xử lý.",
                    IncidentStatus.Resolved => $"Sự cố '{incident.Title}' đã được giải quyết: {resolution}",
                    IncidentStatus.Escalated => $"Sự cố '{incident.Title}' đã được chuyển cấp lên Quản trị viên để hỗ trợ thêm.",
                    _ => $"Sự cố '{incident.Title}' đã được cập nhật."
                };
                AddResidentInAppAndPush(
                    incident.ReporterUserId.Value,
                    incident,
                    "IncidentStatusChanged",
                    "Cập nhật trạng thái sự cố",
                    statusMessage,
                    now,
                    pushIds);
            }

            if (request.Status == IncidentStatus.Escalated)
            {
                List<Guid> administratorIds = await dbContext.Users
                    .Where(user => user.Role == UserRole.Administrator && user.Status == UserStatus.Active && user.Id != userId)
                    .Select(user => user.Id)
                    .ToListAsync(ct);
                foreach (Guid administratorId in administratorIds)
                {
                    dbContext.Notifications.Add(CreateNotification(
                        administratorId,
                        incident,
                        "IncidentEscalated",
                        "Sự cố đã được chuyển cấp",
                        incident.Title,
                        now));
                }
            }

            if (request.Status == IncidentStatus.Resolved && incident.Type == "DoorOpenTooLong" && incident.LockerCompartmentId.HasValue)
            {
                resolvedSiblings = await dbContext.Incidents
                    .Where(item => item.Id != incident.Id &&
                                   item.LockerCompartmentId == incident.LockerCompartmentId &&
                                   item.Type == "DoorOpenTooLong" &&
                                   item.Source == IncidentSource.System &&
                                   item.Status != IncidentStatus.Resolved &&
                                   item.Status != IncidentStatus.Escalated &&
                                   item.WorkflowStage != IncidentWorkflowStage.WaitingMaintenance)
                    .ToListAsync(ct);

                string siblingResolution = resolution ?? $"Đã xử lý đồng thời theo sự cố '{incident.Title}'.";
                foreach (Incident sibling in resolvedSiblings)
                {
                    IncidentStatus siblingPrev = sibling.Status;
                    sibling.Status = IncidentStatus.Resolved;
                    sibling.WorkflowStage = IncidentWorkflowStage.Resolved;
                    sibling.AcknowledgedAt ??= now;
                    sibling.UpdatedAt = now;
                    sibling.ResolvedAt = now;
                    sibling.ResolutionSummary = siblingResolution;

                    dbContext.IncidentActions.Add(new IncidentAction
                    {
                        Id = Guid.NewGuid(),
                        IncidentId = sibling.Id,
                        ActionByUserId = userId,
                        ActionType = "StatusChanged",
                        FromStatus = siblingPrev,
                        ToStatus = IncidentStatus.Resolved,
                        Notes = siblingResolution,
                        CreatedAt = now,
                        IsPublic = true
                    });
                }
            }

            await dbContext.SaveChangesAsync(ct);

            if (incident.LockerDispatchId.HasValue && request.Status is IncidentStatus.Resolved or IncidentStatus.Escalated)
            {
                await CompleteDispatchIfFinishedAsync(dbContext, incident.LockerDispatchId.Value, now, ct);
                await dbContext.SaveChangesAsync(ct);
            }
        }, cancellationToken);

        if (transitioned && incident is not null)
        {
            await SendPushBatchAsync(pushIds, cancellationToken);
            await PublishAsync(incident, cancellationToken);
            foreach (Incident sibling in resolvedSiblings)
            {
                await PublishAsync(sibling, cancellationToken);
            }
        }
        return await LoadDetailAsync(incidentId, userId, role, cancellationToken);
    }

    public async Task<IncidentDetailResponse> AssignOperatorAsync(
        Guid adminUserId,
        Guid incidentId,
        AssignIncidentOperatorRequest request,
        CancellationToken cancellationToken = default)
    {
        Guid? lockerId = await FindIncidentLockerIdNoTrackingAsync(adminUserId, nameof(UserRole.Administrator), incidentId, cancellationToken);
        string? notes = NormalizeOptional(request.Notes, nameof(request.Notes), 1000);
        Incident? incident = null;
        bool updated = false;

        await ExecuteWithLockerLockOptionalAsync(lockerId, async ct =>
        {
            DateTimeOffset now = timeProvider.GetUtcNow();
            incident = await FindOperationalIncidentAsync(adminUserId, nameof(UserRole.Administrator), incidentId, ct);
            if (incident.Status == IncidentStatus.Resolved)
            {
                throw new ConflictException(IncidentErrorCodes.InvalidState, "Cannot assign an operator to a resolved incident.");
            }

            User targetOperator = await dbContext.Users
                .Include(user => user.ResidentProfile)
                .SingleOrDefaultAsync(user =>
                    user.Id == request.OperatorUserId &&
                    user.Status == UserStatus.Active &&
                    (user.Role == UserRole.LockerOperator || user.Role == UserRole.Administrator),
                    ct)
                ?? throw new NotFoundException(UserErrorCodes.NotFound, "Operator user not found.");

            if (targetOperator.Role == UserRole.LockerOperator && incident.LockerId.HasValue)
            {
                bool hasScope = await dbContext.EffectiveOperatorAssignments(now).AnyAsync(
                    a => a.OperatorUserId == targetOperator.Id && a.LockerId == incident.LockerId.Value && a.RevokedAt == null,
                    ct);
                if (!hasScope)
                {
                    throw new ForbiddenException(LockerErrorCodes.AccessDenied, "Selected operator does not have active permission for this locker.");
                }
            }

            if (incident.Status == IncidentStatus.Escalated)
            {
                now = IncidentSlaEscalations.After(now, incident.EscalatedAt);
            }
            string operatorName = GetUserName(targetOperator);
            incident.AssignedOperatorUserId = targetOperator.Id;
            incident.UpdatedAt = now;

            dbContext.IncidentActions.Add(new IncidentAction
            {
                Id = Guid.NewGuid(),
                IncidentId = incident.Id,
                ActionByUserId = adminUserId,
                ActionType = "OperatorAssigned",
                Notes = string.IsNullOrWhiteSpace(notes)
                    ? $"Quản trị viên đã phân công nhân viên {operatorName} phụ trách sự cố."
                    : $"Quản trị viên đã phân công nhân viên {operatorName} phụ trách sự cố. Ghi chú: {notes}",
                CreatedAt = now,
                IsPublic = false
            });

            dbContext.Notifications.Add(CreateNotification(
                targetOperator.Id,
                incident,
                "IncidentAssigned",
                "Bạn được giao xử lý sự cố",
                incident.Title,
                now));

            await dbContext.SaveChangesAsync(ct);
            updated = true;
        }, cancellationToken);

        if (updated && incident is not null)
        {
            await PublishAsync(incident, cancellationToken);
        }
        return await LoadDetailAsync(incidentId, adminUserId, nameof(UserRole.Administrator), cancellationToken);
    }

    public async Task<IncidentDetailResponse> RequestSiteVisitAsync(
        Guid userId,
        string role,
        Guid incidentId,
        RequestSiteVisitRequest request,
        CancellationToken cancellationToken = default)
    {
        Guid? lockerId = await FindIncidentLockerIdNoTrackingAsync(userId, role, incidentId, cancellationToken);
        if (!lockerId.HasValue)
        {
            throw new BadRequestException(IncidentErrorCodes.InvalidLink, "Incident is not linked to a locker.");
        }

        string? notes = NormalizeOptional(request.Notes, nameof(request.Notes), 1000);
        DateTimeOffset now = timeProvider.GetUtcNow();
        List<Guid> pushIds = [];
        Incident? incident = null;
        bool updated = false;

        await ExecuteWithLockerDispatchLockAsync(lockerId.Value, async ct =>
        {
            incident = await FindOperationalIncidentAsync(userId, role, incidentId, ct);
            if (incident.Status == IncidentStatus.Resolved)
            {
                throw new ConflictException(IncidentErrorCodes.InvalidState, "Resolved incidents cannot request a site visit.");
            }
            if (incident.Status == IncidentStatus.Escalated && role != nameof(UserRole.Administrator))
            {
                throw new ForbiddenException(IncidentErrorCodes.AccessDenied, "Escalated incidents can only be updated by an administrator.");
            }

            if (incident.LockerDispatchId.HasValue)
            {
                LockerDispatch? currentDispatch = await dbContext.LockerDispatches.AsNoTracking()
                    .SingleOrDefaultAsync(d => d.Id == incident.LockerDispatchId.Value, ct);
                if (currentDispatch is not null &&
                    currentDispatch.Status is LockerDispatchStatus.Queued or LockerDispatchStatus.EnRoute or LockerDispatchStatus.OnSite)
                {
                    return;
                }
            }

            if (notes is null && !incident.RequiresSiteVisit)
            {
                bool hasFailedUnlock = await dbContext.EmergencyUnlocks.AsNoTracking()
                    .AnyAsync(u => u.IncidentId == incident.Id && u.Result == EmergencyUnlockResult.Failed, ct);
                if (!hasFailedUnlock)
                {
                    throw BadRequestException.For("notes", "Site visit reason is required when requesting on-site support.");
                }
            }

            Locker locker = await dbContext.Lockers.SingleAsync(item => item.Id == lockerId.Value, ct);
            incident.RequiresSiteVisit = true;
            incident.AcknowledgedAt ??= now;
            if (incident.Status == IncidentStatus.Open)
            {
                incident.Status = IncidentStatus.Investigating;
            }
            incident.AssignedOperatorUserId ??= userId;
            incident.UpdatedAt = now;

            dbContext.IncidentActions.Add(new IncidentAction
            {
                Id = Guid.NewGuid(),
                IncidentId = incident.Id,
                ActionByUserId = userId,
                ActionType = "SiteVisitRequested",
                Notes = string.IsNullOrWhiteSpace(notes)
                    ? $"Đã chuyển sự cố vào hàng đợi nhân viên đến kiểm tra trực tiếp tại tủ {locker.Code}."
                    : $"Đã xếp lịch nhân viên đến kiểm tra tại tủ {locker.Code}: {notes}",
                CreatedAt = now,
                IsPublic = true
            });

            await AttachOrCreateDispatchCoreAsync(dbContext, incident, locker, now, pushIds, notifyReporter: true, ct);
            await dbContext.SaveChangesAsync(ct);
            updated = true;
        }, cancellationToken);

        if (updated && incident is not null)
        {
            await SendPushBatchAsync(pushIds, cancellationToken);
            await PublishAsync(incident, cancellationToken);
        }
        return await LoadDetailAsync(incidentId, userId, role, cancellationToken);
    }

    public async Task<IncidentDetailResponse> StartSiteVisitAsync(
        Guid userId,
        string role,
        Guid incidentId,
        DepartLockerDispatchRequest request,
        CancellationToken cancellationToken = default)
    {
        if (role != nameof(UserRole.LockerOperator))
        {
            throw new ForbiddenException(IncidentErrorCodes.AccessDenied, "Only an assigned LockerOperator can start a site visit.");
        }

        int? minutes = request.EstimatedMinutes;
        if (minutes.HasValue && minutes.Value is < 1 or > 240)
        {
            throw BadRequestException.For("estimatedMinutes", "Estimated minutes must be between 1 and 240.");
        }

        Guid? lockerId = await FindIncidentLockerIdNoTrackingAsync(userId, role, incidentId, cancellationToken);
        if (!lockerId.HasValue)
        {
            throw new BadRequestException(IncidentErrorCodes.InvalidLink, "Incident is not linked to a locker.");
        }

        string? notes = NormalizeOptional(request.Notes, nameof(request.Notes), 1000);
        string? idempotencyKey = NormalizeOptional(request.IdempotencyKey, nameof(request.IdempotencyKey), 128);
        List<Guid> pushIds = [];
        LockerDispatch? dispatch = null;
        List<Incident> affected = [];
        bool changed = false;

        await ExecuteWithLockerDispatchLockAsync(lockerId.Value, async ct =>
        {
            Incident incident = await FindOperationalIncidentAsync(userId, role, incidentId, ct);
            if (incident.Status == IncidentStatus.Resolved)
            {
                throw new ConflictException(IncidentErrorCodes.InvalidState, "Resolved incidents cannot start a site visit.");
            }
            if (incident.Status == IncidentStatus.Escalated)
            {
                throw new ForbiddenException(IncidentErrorCodes.AccessDenied, "Escalated incidents can only be updated by an administrator.");
            }
            bool hasOpenMaintenance = await dbContext.MaintenanceRequests.AnyAsync(
                m => m.IncidentId == incident.Id &&
                     (m.Status == MaintenanceStatus.Open || m.Status == MaintenanceStatus.InProgress),
                ct);
            if (incident.WorkflowStage == IncidentWorkflowStage.WaitingMaintenance || hasOpenMaintenance)
            {
                throw new ConflictException(IncidentErrorCodes.InvalidState, "Incident is waiting for maintenance and cannot start a site visit.");
            }
            if (incident.Status != IncidentStatus.Investigating)
            {
                throw new ConflictException(IncidentErrorCodes.InvalidState, "Incident must be acknowledged before starting a site visit.");
            }

            Locker locker = await dbContext.Lockers.SingleAsync(item => item.Id == lockerId.Value, ct);
            LockerDispatch? existing = await dbContext.LockerDispatches
                .Include(d => d.Locker)
                .Include(d => d.OperatorUser)
                    .ThenInclude(u => u!.ResidentProfile)
                .Include(d => d.Incidents)
                .Where(d => d.LockerId == locker.Id &&
                            (d.Status == LockerDispatchStatus.Queued ||
                             d.Status == LockerDispatchStatus.EnRoute ||
                             d.Status == LockerDispatchStatus.OnSite))
                .OrderByDescending(d => d.Status)
                .ThenBy(d => d.CreatedAt)
                .FirstOrDefaultAsync(ct);

            if (existing is not null && dbContext.Database.IsRelational())
            {
                await dbContext.Entry(existing).ReloadAsync(ct);
            }

            if (existing is not null && idempotencyKey is not null)
            {
                string keyMarker = $"IdempotencyKey={idempotencyKey}";
                bool alreadyProcessed = await dbContext.AuditLogs.AnyAsync(
                    a => a.EntityType == nameof(LockerDispatch) &&
                         a.EntityId == existing.Id &&
                         a.Action == "LockerDispatch.Departure" &&
                         a.Details == keyMarker,
                    ct);
                if (alreadyProcessed && incident.LockerDispatchId == existing.Id)
                {
                    dispatch = existing;
                    return;
                }
            }

            if (existing is null)
            {
                DateTimeOffset now = timeProvider.GetUtcNow();
                existing = new LockerDispatch
                {
                    Id = Guid.NewGuid(),
                    LockerId = locker.Id,
                    Locker = locker,
                    OperatorUserId = userId,
                    AssignedAt = now,
                    Status = LockerDispatchStatus.Queued,
                    Version = 1,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                dbContext.LockerDispatches.Add(existing);
                incident.RequiresSiteVisit = true;
                incident.LockerDispatchId = existing.Id;
                incident.LockerDispatch = existing;
                dispatch = existing;
                affected = await DepartQueuedDispatchCoreAsync(existing, userId, minutes, notes, idempotencyKey, now, pushIds, ct, incident);
                changed = true;
                await dbContext.SaveChangesAsync(ct);
                return;
            }

            if (existing.Status == LockerDispatchStatus.Queued)
            {
                if (existing.OperatorUserId.HasValue && existing.OperatorUserId.Value != userId)
                {
                    string assignee = existing.OperatorUser is null ? "nhân viên vận hành khác" : GetUserName(existing.OperatorUser);
                    throw new ConflictException(
                        IncidentErrorCodes.InvalidState,
                        $"Chuyến xử lý tại tủ {locker.Code} đã được giao cho {assignee}.");
                }

                DateTimeOffset now = timeProvider.GetUtcNow();
                incident.RequiresSiteVisit = true;
                incident.LockerDispatchId = existing.Id;
                incident.LockerDispatch = existing;
                dispatch = existing;
                affected = await DepartQueuedDispatchCoreAsync(existing, userId, minutes, notes, idempotencyKey, now, pushIds, ct, incident);
                changed = true;
                await dbContext.SaveChangesAsync(ct);
                return;
            }

            // Existing dispatch is already EnRoute or OnSite: attach eligible ticket without stealing ownership or changing ETA.
            dispatch = existing;
            if (incident.LockerDispatchId != existing.Id)
            {
                DateTimeOffset now = timeProvider.GetUtcNow();
                incident.RequiresSiteVisit = true;
                incident.UpdatedAt = now;
                await AttachOrCreateDispatchCoreAsync(dbContext, incident, locker, now, pushIds, notifyReporter: true, ct);
                if (idempotencyKey is not null)
                {
                    dbContext.AuditLogs.Add(new AuditLog
                    {
                        Id = Guid.NewGuid(),
                        ActorUserId = userId,
                        Action = "LockerDispatch.Departure",
                        EntityType = nameof(LockerDispatch),
                        EntityId = existing.Id,
                        Result = AuditLogResult.Succeeded,
                        Details = $"IdempotencyKey={idempotencyKey}",
                        OccurredAt = now
                    });
                }
                affected = [incident];
                changed = true;
                await dbContext.SaveChangesAsync(ct);
                return;
            }

            if (existing.OperatorUserId == userId)
            {
                return;
            }

            string activeAssignee = existing.OperatorUser is null ? "nhân viên vận hành khác" : GetUserName(existing.OperatorUser);
            throw new ConflictException(
                IncidentErrorCodes.InvalidState,
                existing.Status == LockerDispatchStatus.OnSite
                    ? $"Nhân viên {activeAssignee} đã có mặt tại tủ {locker.Code}."
                    : $"Chuyến xử lý tại tủ {locker.Code} đang được {activeAssignee} di chuyển tới.");
        }, cancellationToken);

        if (changed && dispatch is not null)
        {
            await SendPushBatchAsync(pushIds, cancellationToken);
            await PublishDispatchAndIncidentsAsync(dispatch, affected, cancellationToken);
        }
        return await LoadDetailAsync(incidentId, userId, role, cancellationToken);
    }

    public async Task<GuestIncidentResponse> CreateGuestIncidentAsync(
        CreateGuestIncidentRequest request,
        string? guestSessionToken,
        CancellationToken cancellationToken = default)
    {
        string type = RequireValue(request.Type, nameof(request.Type), 100);
        if (!SupportedTypes.Contains(type))
            throw BadRequestException.For("incidentType", "Incident type is invalid.");
        if (request.DeliveryRequestId.HasValue && request.ReturnRequestId.HasValue)
            throw new BadRequestException(IncidentErrorCodes.InvalidLink, "Only one delivery request or return request may be linked.");

        if (string.IsNullOrWhiteSpace(request.LockerCode))
            throw BadRequestException.For(nameof(request.LockerCode), "Locker code is required.");
        Locker locker = await dbContext.Lockers.SingleOrDefaultAsync(
            item => item.Code == request.LockerCode.Trim(), cancellationToken)
            ?? throw new NotFoundException(LockerErrorCodes.NotFound, "Locker not found.");

        Guid? deliveryId = request.DeliveryRequestId;
        Guid? returnId = request.ReturnRequestId;
        if (!string.IsNullOrWhiteSpace(guestSessionToken))
        {
            string hash = tokenHashService.HashToken(guestSessionToken.Trim());
            DateTimeOffset current = timeProvider.GetUtcNow();
            DeliveryRequest? session = await dbContext.DeliveryRequests.AsNoTracking().SingleOrDefaultAsync(item =>
                item.GuestSessionTokenHash == hash && item.LockerId == locker.Id && item.SessionExpiresAt > current &&
                item.Status != DeliveryRequestStatus.Deposited && item.Status != DeliveryRequestStatus.Rejected &&
                item.Status != DeliveryRequestStatus.Expired && item.Status != DeliveryRequestStatus.Cancelled &&
                item.Status != DeliveryRequestStatus.Failed, cancellationToken);
            if (session is not null)
            {
                if (returnId.HasValue || (deliveryId.HasValue && deliveryId != session.Id))
                    throw new BadRequestException(IncidentErrorCodes.InvalidLink, "Incident does not match the guest session.");
                deliveryId = session.Id;
            }
            else
            {
                ReturnRequest? pickup = await dbContext.ReturnRequests.AsNoTracking().SingleOrDefaultAsync(item =>
                    item.ShipperSessionTokenHash == hash && item.LockerId == locker.Id &&
                    item.Status == ReturnRequestStatus.Deposited, cancellationToken);
                SystemPolicy? policy = await dbContext.SystemPolicies.AsNoTracking()
                    .Where(item => item.IsActive && item.EffectiveFrom <= current &&
                        (!item.EffectiveTo.HasValue || item.EffectiveTo > current))
                    .OrderByDescending(item => item.EffectiveFrom).FirstOrDefaultAsync(cancellationToken);
                if (pickup is null || policy is null || pickup.UpdatedAt.AddMinutes(policy.GuestSessionTimeoutMinutes) <= current)
                    throw new UnauthorizedException(AuthErrorCodes.InvalidGuestSession, "Guest session is invalid or expired.");
                if (deliveryId.HasValue || (returnId.HasValue && returnId != pickup.Id))
                    throw new BadRequestException(IncidentErrorCodes.InvalidLink, "Incident does not match the guest session.");
                returnId = pickup.Id;
            }
        }
        else if (deliveryId.HasValue || returnId.HasValue)
            throw new UnauthorizedException(AuthErrorCodes.MissingGuestSession, "X-Guest-Session-Token is required for a related request.");

        Guid? compartmentId = request.LockerCompartmentId;
        if (deliveryId.HasValue)
        {
            DeliveryRequest delivery = await dbContext.DeliveryRequests.SingleOrDefaultAsync(
                item => item.Id == deliveryId && item.LockerId == locker.Id,
                cancellationToken) ?? throw new NotFoundException(DeliveryErrorCodes.NotFound, "Delivery request not found.");
            if (compartmentId.HasValue && delivery.AllocatedCompartmentId.HasValue && compartmentId != delivery.AllocatedCompartmentId)
                throw new BadRequestException(IncidentErrorCodes.InvalidLink, "Compartment does not match the guest session.");
            compartmentId ??= delivery.AllocatedCompartmentId;
        }
        if (returnId.HasValue)
        {
            ReturnRequest returnRequest = await dbContext.ReturnRequests.SingleOrDefaultAsync(
                item => item.Id == returnId && item.LockerId == locker.Id,
                cancellationToken) ?? throw new NotFoundException(ReturnErrorCodes.NotFound, "Return request not found.");
            if (compartmentId.HasValue && returnRequest.AllocatedCompartmentId.HasValue && compartmentId != returnRequest.AllocatedCompartmentId)
                throw new BadRequestException(IncidentErrorCodes.InvalidLink, "Compartment does not match the guest session.");
            compartmentId ??= returnRequest.AllocatedCompartmentId;
        }
        if (compartmentId.HasValue && !await dbContext.LockerCompartments.AnyAsync(
            item => item.Id == compartmentId && item.LockerId == locker.Id, cancellationToken))
            throw new NotFoundException(LockerErrorCodes.InvalidCompartment, "Locker compartment not found.");

        DateTimeOffset now = timeProvider.GetUtcNow();
        Guid? assignedOperatorUserId = await dbContext.EffectiveOperatorAssignments(now)
            .Where(item => item.LockerId == locker.Id && item.RevokedAt == null)
            .OrderBy(item => item.OperatorUserId)
            .Select(item => (Guid?)item.OperatorUserId)
            .FirstOrDefaultAsync(cancellationToken);

        string canonicalType = SupportedTypes.Single(candidate => candidate.Equals(type, StringComparison.OrdinalIgnoreCase));
        var definition = IncidentPlaybookCatalog.Resolve(canonicalType, request.Category, locker.ConnectionStatus);
        Guid incidentId = Guid.NewGuid();
        string referenceCode = MakeReferenceCode(incidentId);
        string lookupToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

        Incident incident = new()
        {
            Id = incidentId,
            ReferenceCode = referenceCode,
            GuestLookupTokenHash = tokenHashService.HashToken(lookupToken),
            Category = definition.Category,
            DeliveryRequestId = deliveryId,
            ReturnRequestId = returnId,
            LockerId = locker.Id,
            LockerCompartmentId = compartmentId,
            AssignedOperatorUserId = assignedOperatorUserId,
            Type = canonicalType,
            Source = IncidentSource.Guest,
            Status = IncidentStatus.Open,
            HandlingMode = definition.HandlingMode,
            WorkflowStage = definition.DefaultRequiresSiteVisit
                ? IncidentWorkflowStage.QueuedForSiteVisit
                : IncidentWorkflowStage.Submitted,
            RequiresSiteVisit = definition.DefaultRequiresSiteVisit,
            Title = RequireValue(request.Title, nameof(request.Title), 200),
            Description = RequireValue(request.Description, nameof(request.Description), 4000),
            EvidenceUrl = ValidateOptionalUrl(request.EvidenceUrl),
            ReporterName = NormalizeOptional(request.ContactName, nameof(request.ContactName), 150),
            ReporterPhone = NormalizeOptional(request.ContactPhone, nameof(request.ContactPhone), 20),
            CreatedAt = now,
            UpdatedAt = now
        };
        incident.Actions.Add(new IncidentAction
        {
            Id = Guid.NewGuid(),
            IncidentId = incident.Id,
            ActionByUserId = null,
            ActionType = "Created",
            ToStatus = IncidentStatus.Open,
            Notes = "Khách / shipper đã gửi báo cáo sự cố tại tủ.",
            CreatedAt = now,
            IsPublic = true
        });
        dbContext.Incidents.Add(incident);

        List<Guid> pushIds = [];
        IReadOnlyCollection<Guid> recipients = incident.AssignedOperatorUserId.HasValue
            ? [incident.AssignedOperatorUserId.Value]
            : await dbContext.Users.Where(user => user.Role == UserRole.Administrator && user.Status == UserStatus.Active)
                .Select(user => user.Id).ToListAsync(cancellationToken);
        foreach (Guid recipient in recipients)
            dbContext.Notifications.Add(CreateNotification(recipient, incident, "GuestIncidentCreated", "Sự cố từ khách cần chú ý", $"[{locker.Code}] {incident.Title}", now));

        dbContext.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            Action = "Incident.GuestCreated",
            EntityType = nameof(Incident),
            EntityId = incident.Id,
            Result = AuditLogResult.Succeeded,
            Details = $"LockerId={locker.Id}",
            OccurredAt = now
        });

        if (incident.RequiresSiteVisit)
        {
            await ExecuteWithLockerDispatchLockAsync(locker.Id, async ct =>
            {
                await AttachOrCreateDispatchCoreAsync(dbContext, incident, locker, now, pushIds, notifyReporter: false, ct);
                await dbContext.SaveChangesAsync(ct);
            }, cancellationToken);
        }
        else
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        await SendPushBatchAsync(pushIds, cancellationToken);
        await PublishAsync(incident, cancellationToken);
        return new GuestIncidentResponse(incident.Id, referenceCode, incident.Status, now, lookupToken);
    }

    public async Task<GuestIncidentStatusResponse> GetGuestIncidentByReferenceAsync(
        string referenceCode,
        string? lockerCode = null,
        string? lookupToken = null,
        string? guestSessionToken = null,
        CancellationToken cancellationToken = default)
    {
        string normalizedRef = RequireValue(referenceCode, nameof(referenceCode), 20).ToUpperInvariant();
        IQueryable<Incident> query = dbContext.Incidents
            .AsNoTracking()
            .Include(item => item.Locker)
            .Include(item => item.LockerCompartment)
            .Include(item => item.DeliveryRequest)
            .Include(item => item.ReturnRequest)
            .Include(item => item.LockerDispatch)
            .Include(item => item.Actions)
            .Where(item => item.ReferenceCode.ToUpper() == normalizedRef &&
                           item.Source == IncidentSource.Guest);

        if (!string.IsNullOrWhiteSpace(lockerCode))
        {
            string normalizedLocker = lockerCode.Trim().ToUpperInvariant();
            query = query.Where(item => item.Locker != null && item.Locker.Code.ToUpper() == normalizedLocker);
        }

        List<Incident> candidates = await query.ToListAsync(cancellationToken);
        Incident? incident = null;
        string? lookupHash = string.IsNullOrWhiteSpace(lookupToken)
            ? null
            : tokenHashService.HashToken(lookupToken.Trim());
        string? sessionHash = string.IsNullOrWhiteSpace(guestSessionToken)
            ? null
            : tokenHashService.HashToken(guestSessionToken.Trim());

        foreach (Incident candidate in candidates)
        {
            if (!string.IsNullOrEmpty(candidate.GuestLookupTokenHash))
            {
                if (lookupHash is not null && string.Equals(candidate.GuestLookupTokenHash, lookupHash, StringComparison.Ordinal))
                {
                    incident = candidate;
                    break;
                }
                if (lookupHash is null && sessionHash is not null && MatchesGuestSession(candidate, sessionHash))
                {
                    incident = candidate;
                    break;
                }
            }
            else if (lookupHash is null && sessionHash is not null && MatchesGuestSession(candidate, sessionHash))
            {
                incident = candidate;
                break;
            }
        }

        if (incident is null)
        {
            throw new NotFoundException(IncidentErrorCodes.NotFound, "Incident not found.");
        }

        LockerDispatchSummaryDto? dispatchDto = MapReporterDispatchSummary(incident.LockerDispatch, incident);
        List<GuestIncidentActionDto> timeline = MapPublicActions(incident.Actions, incident)
            .OrderByDescending(a => a.CreatedAt)
            .Select(a => new GuestIncidentActionDto(a.ActionType, a.Notes, a.CreatedAt))
            .ToList();

        return new GuestIncidentStatusResponse(
            incident.Id,
            string.IsNullOrEmpty(incident.ReferenceCode) ? MakeReferenceCode(incident.Id) : incident.ReferenceCode,
            incident.Type,
            incident.Category,
            incident.Status,
            incident.WorkflowStage,
            incident.Title,
            incident.Locker?.Code ?? string.Empty,
            incident.Locker?.Address ?? string.Empty,
            incident.LockerCompartment?.Code,
            incident.Status == IncidentStatus.Resolved ? incident.ResolutionSummary : null,
            incident.CreatedAt,
            incident.UpdatedAt,
            incident.ResolvedAt,
            dispatchDto,
            timeline);
    }

    public async Task<IReadOnlyCollection<LockerDispatchQueueItemResponse>> GetDispatchQueueAsync(
        Guid userId,
        string role,
        bool includeCompleted = false,
        Guid? lockerId = null,
        bool assignedToMe = false,
        CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        SlaPolicyContext slaContext = await LoadSlaContextAsync(now, cancellationToken);

        IQueryable<Locker> permittedLockers = ScopePermittedLockers(userId, role, now);
        IQueryable<LockerDispatch> query = dbContext.LockerDispatches
            .AsNoTracking()
            .Include(d => d.Locker)
            .Include(d => d.OperatorUser)
                .ThenInclude(u => u!.ResidentProfile)
            .Include(d => d.Incidents)
                .ThenInclude(i => i.LockerCompartment)
            .Where(d => permittedLockers.Any(l => l.Id == d.LockerId));

        if (!includeCompleted)
        {
            query = query.Where(d =>
                d.Status == LockerDispatchStatus.Queued ||
                d.Status == LockerDispatchStatus.EnRoute ||
                d.Status == LockerDispatchStatus.OnSite);
        }
        if (lockerId.HasValue)
        {
            query = query.Where(d => d.LockerId == lockerId.Value);
        }
        if (assignedToMe)
        {
            query = query.Where(d => d.OperatorUserId == userId);
        }

        List<LockerDispatch> dispatches = await query.ToListAsync(cancellationToken);

        List<LockerDispatchQueueItemResponse> mapped = dispatches
            .Select(d => MapDispatchQueueItem(d, slaContext, now))
            .OrderBy(item => DispatchStatusRank(item.Status))
            .ThenBy(item => PriorityRank(item.HighestPriority))
            .ThenBy(item => item.EarliestDueAt ?? DateTimeOffset.MaxValue)
            .ThenByDescending(item => item.OpenIncidentCount)
            .ThenBy(item => item.CreatedAt)
            .ToList();

        return mapped;
    }

    public async Task<IReadOnlyCollection<DispatchOperatorCandidateDto>> GetDispatchCandidatesAsync(
        Guid adminUserId,
        Guid lockerId,
        CancellationToken cancellationToken = default)
    {
        if (!await dbContext.Lockers.AsNoTracking().AnyAsync(l => l.Id == lockerId, cancellationToken))
        {
            throw new NotFoundException(LockerErrorCodes.NotFound, "Locker not found.");
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        IQueryable<Guid> operatorIds = dbContext.EffectiveOperatorAssignments(now)
            .Where(a => a.LockerId == lockerId && a.RevokedAt == null)
            .Select(a => a.OperatorUserId);

        List<User> operators = await dbContext.Users
            .Where(u => operatorIds.Contains(u.Id) && u.Status == UserStatus.Active && u.Role == UserRole.LockerOperator)
            .Include(u => u.ResidentProfile)
            .ToListAsync(cancellationToken);

        return operators
            .Select(u => new DispatchOperatorCandidateDto(u.Id, GetUserName(u), u.PhoneNumber, u.Email))
            .OrderBy(c => c.FullName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<LockerDispatchQueueItemResponse> AssignDispatchAsync(
        Guid adminUserId,
        Guid dispatchId,
        AssignLockerDispatchRequest request,
        CancellationToken cancellationToken = default)
    {
        Guid lockerId = await dbContext.LockerDispatches.AsNoTracking()
            .Where(d => d.Id == dispatchId)
            .Select(d => (Guid?)d.LockerId)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException(IncidentErrorCodes.NotFound, "Locker dispatch not found.");

        string? notes = NormalizeOptional(request.Notes, nameof(request.Notes), 1000);
        LockerDispatch? dispatch = null;
        List<Incident> notifyIncidents = [];

        await ExecuteWithLockerLockOptionalAsync(lockerId, async ct =>
        {
            DateTimeOffset now = timeProvider.GetUtcNow();
            dispatch = await dbContext.LockerDispatches
                .Include(d => d.Locker)
                .Include(d => d.Incidents)
                .SingleOrDefaultAsync(d => d.Id == dispatchId, ct)
                ?? throw new NotFoundException(IncidentErrorCodes.NotFound, "Locker dispatch not found.");
            if (dbContext.Database.IsRelational())
            {
                await dbContext.Entry(dispatch).ReloadAsync(ct);
            }

            if (dispatch.Status != LockerDispatchStatus.Queued)
            {
                throw new ConflictException(
                    IncidentErrorCodes.InvalidState,
                    $"Cannot assign or reassign a dispatch in {dispatch.Status} status. Only Queued dispatches can be assigned before departure.");
            }
            if (request.ExpectedVersion.HasValue && dispatch.Version != request.ExpectedVersion.Value)
            {
                throw new ConflictException(IncidentErrorCodes.InvalidState, "Dispatch was updated by another administrator. Please reload.");
            }
            if (request.ExpectedOperatorUserId.HasValue && dispatch.OperatorUserId != request.ExpectedOperatorUserId.Value)
            {
                throw new ConflictException(IncidentErrorCodes.InvalidState, "Dispatch assignee changed. Please reload.");
            }

            User targetOperator = await dbContext.Users
                .Include(u => u.ResidentProfile)
                .SingleOrDefaultAsync(u =>
                    u.Id == request.OperatorUserId &&
                    u.Status == UserStatus.Active &&
                    u.Role == UserRole.LockerOperator, ct)
                ?? throw BadRequestException.For("operatorUserId", "Assignee must be an active LockerOperator.");

            bool hasScope = await dbContext.EffectiveOperatorAssignments(now).AnyAsync(
                a => a.OperatorUserId == targetOperator.Id && a.LockerId == dispatch.LockerId && a.RevokedAt == null, ct);
            if (!hasScope)
            {
                throw new ForbiddenException(LockerErrorCodes.AccessDenied, "Selected operator does not have active permission for this locker.");
            }

            if (dispatch.OperatorUserId == targetOperator.Id)
            {
                return;
            }

            Guid? previousOperatorId = dispatch.OperatorUserId;
            dispatch.OperatorUserId = targetOperator.Id;
            dispatch.AssignedByUserId = adminUserId;
            dispatch.AssignedAt = now;
            dispatch.Version++;
            dispatch.Notes = notes ?? dispatch.Notes;
            dispatch.UpdatedAt = now;

            string operatorName = GetUserName(targetOperator);
            dbContext.AuditLogs.Add(new AuditLog
            {
                Id = Guid.NewGuid(),
                ActorUserId = adminUserId,
                Action = previousOperatorId.HasValue ? "LockerDispatch.Reassigned" : "LockerDispatch.Assigned",
                EntityType = nameof(LockerDispatch),
                EntityId = dispatch.Id,
                Result = AuditLogResult.Succeeded,
                Details = $"LockerId={dispatch.LockerId}; From={previousOperatorId}; To={targetOperator.Id}",
                OccurredAt = now
            });

            notifyIncidents = dispatch.Incidents
                .Where(i => i.Status != IncidentStatus.Resolved && i.Status != IncidentStatus.Escalated)
                .ToList();
            foreach (Incident inc in notifyIncidents)
            {
                dbContext.IncidentActions.Add(new IncidentAction
                {
                    Id = Guid.NewGuid(),
                    IncidentId = inc.Id,
                    ActionByUserId = adminUserId,
                    ActionType = "DispatchAssigned",
                    Notes = $"Đã giao chuyến hỗ trợ tại tủ {dispatch.Locker.Code} cho nhân viên {operatorName}.",
                    CreatedAt = now,
                    IsPublic = true
                });
            }

            dbContext.Notifications.Add(new Notification
            {
                Id = Guid.NewGuid(),
                UserId = targetOperator.Id,
                IncidentId = notifyIncidents.FirstOrDefault()?.Id,
                Type = "DispatchAssigned",
                Channel = NotificationChannel.InApp,
                Title = "Bạn được giao chuyến đến tủ",
                Message = $"Tủ {dispatch.Locker.Code}: có {notifyIncidents.Count} sự cố cần kiểm tra.",
                DeliveryStatus = NotificationDeliveryStatus.Sent,
                SentAt = now,
                CreatedAt = now
            });

            await dbContext.SaveChangesAsync(ct);
        }, cancellationToken);

        if (dispatch is not null && notifyIncidents.Count > 0)
        {
            await PublishDispatchAndIncidentsAsync(dispatch, notifyIncidents, cancellationToken);
        }
        return await LoadDispatchQueueItemAsync(dispatchId, cancellationToken);
    }

    public async Task<LockerDispatchQueueItemResponse> CancelDispatchAsync(
        Guid adminUserId,
        Guid dispatchId,
        CancelLockerDispatchRequest request,
        CancellationToken cancellationToken = default)
    {
        string reason = RequireValue(request.Reason, nameof(request.Reason), 1000);
        Guid lockerId = await dbContext.LockerDispatches.AsNoTracking()
            .Where(d => d.Id == dispatchId)
            .Select(d => (Guid?)d.LockerId)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException(IncidentErrorCodes.NotFound, "Locker dispatch not found.");

        DateTimeOffset now = timeProvider.GetUtcNow();
        LockerDispatch? dispatch = null;
        await ExecuteWithLockerLockOptionalAsync(lockerId, async ct =>
        {
            dispatch = await dbContext.LockerDispatches
                .Include(d => d.Locker)
                .Include(d => d.Incidents)
                .SingleOrDefaultAsync(d => d.Id == dispatchId, ct)
                ?? throw new NotFoundException(IncidentErrorCodes.NotFound, "Locker dispatch not found.");

            if (dispatch.Status == LockerDispatchStatus.Cancelled)
            {
                return;
            }
            if (dispatch.Status != LockerDispatchStatus.Queued)
            {
                throw new ConflictException(IncidentErrorCodes.InvalidState, $"Cannot cancel a dispatch in {dispatch.Status} status.");
            }

            foreach (Incident inc in dispatch.Incidents)
            {
                if (!await HasDispatchOutcomeAsync(dbContext, inc, ct))
                {
                    throw new ConflictException(
                        IncidentErrorCodes.InvalidState,
                        "Cannot cancel dispatch while linked incidents still await resolution.");
                }
            }

            dispatch.Status = LockerDispatchStatus.Cancelled;
            dispatch.Notes = reason;
            dispatch.Version++;
            dispatch.UpdatedAt = now;

            dbContext.AuditLogs.Add(new AuditLog
            {
                Id = Guid.NewGuid(),
                ActorUserId = adminUserId,
                Action = "LockerDispatch.Cancelled",
                EntityType = nameof(LockerDispatch),
                EntityId = dispatch.Id,
                Result = AuditLogResult.Succeeded,
                Details = reason,
                OccurredAt = now
            });

            await dbContext.SaveChangesAsync(ct);
        }, cancellationToken);

        if (dispatch is not null)
        {
            await PublishDispatchAndIncidentsAsync(dispatch, [], cancellationToken);
        }
        return await LoadDispatchQueueItemAsync(dispatchId, cancellationToken);
    }

    public async Task<LockerDispatchQueueItemResponse> DepartDispatchAsync(
        Guid userId,
        string role,
        Guid dispatchId,
        DepartLockerDispatchRequest request,
        CancellationToken cancellationToken = default)
    {
        if (role != nameof(UserRole.LockerOperator))
        {
            throw new ForbiddenException(IncidentErrorCodes.AccessDenied, "Only the assigned LockerOperator can start this dispatch.");
        }

        int? minutes = request.EstimatedMinutes;
        if (minutes.HasValue && minutes.Value is < 1 or > 240)
        {
            throw BadRequestException.For("estimatedMinutes", "Estimated minutes must be between 1 and 240.");
        }

        Guid lockerId = await FindDispatchLockerIdNoTrackingAsync(userId, role, dispatchId, cancellationToken);
        string? notes = NormalizeOptional(request.Notes, nameof(request.Notes), 1000);
        string? idempotencyKey = NormalizeOptional(request.IdempotencyKey, nameof(request.IdempotencyKey), 128);

        LockerDispatch? dispatch = null;
        List<Incident> affected = [];
        List<Guid> pushIds = [];

        await ExecuteWithLockerLockOptionalAsync(lockerId, async ct =>
        {
            dispatch = await FindOperationalDispatchAsync(userId, role, dispatchId, ct);
            if (idempotencyKey is not null)
            {
                string keyMarker = $"IdempotencyKey={idempotencyKey}";
                bool alreadyProcessed = await dbContext.AuditLogs.AnyAsync(
                    a => a.EntityType == nameof(LockerDispatch) &&
                         a.EntityId == dispatch.Id &&
                         a.Action == "LockerDispatch.Departure" &&
                         a.Details == keyMarker,
                    ct);
                if (alreadyProcessed)
                {
                    return;
                }
            }

            if (dispatch.Status == LockerDispatchStatus.EnRoute)
            {
                if (dispatch.OperatorUserId == userId)
                {
                    return;
                }
                string activeAssignee = dispatch.OperatorUser is null ? "nhân viên vận hành khác" : GetUserName(dispatch.OperatorUser);
                throw new ConflictException(IncidentErrorCodes.InvalidState, $"Chuyến xử lý tại tủ {dispatch.Locker.Code} đang được {activeAssignee} di chuyển tới.");
            }
            if (dispatch.Status != LockerDispatchStatus.Queued)
            {
                throw new ConflictException(IncidentErrorCodes.InvalidState, $"Cannot mark dispatch as EnRoute from {dispatch.Status}.");
            }
            if (dispatch.OperatorUserId.HasValue && dispatch.OperatorUserId != userId)
            {
                throw new ForbiddenException(IncidentErrorCodes.AccessDenied, "Only the operator assigned to this dispatch can mark departure.");
            }

            DateTimeOffset now = timeProvider.GetUtcNow();
            affected = await DepartQueuedDispatchCoreAsync(dispatch, userId, minutes, notes, idempotencyKey, now, pushIds, ct);
            await dbContext.SaveChangesAsync(ct);
        }, cancellationToken);

        await SendPushBatchAsync(pushIds, cancellationToken);
        if (dispatch is not null && affected.Count > 0)
        {
            await PublishDispatchAndIncidentsAsync(dispatch, affected, cancellationToken);
        }
        return await LoadDispatchQueueItemAsync(dispatchId, cancellationToken);
    }

    private async Task<List<Incident>> DepartQueuedDispatchCoreAsync(
        LockerDispatch dispatch,
        Guid userId,
        int? minutes,
        string? notes,
        string? idempotencyKey,
        DateTimeOffset now,
        List<Guid> pushIds,
        CancellationToken ct,
        Incident? primaryIncident = null)
    {
        List<Incident> fromDb = await dbContext.Incidents
            .Where(item => item.LockerId == dispatch.LockerId &&
                           (item.LockerDispatchId == dispatch.Id || item.LockerDispatchId == null) &&
                           item.RequiresSiteVisit &&
                           item.Status == IncidentStatus.Investigating &&
                           item.WorkflowStage != IncidentWorkflowStage.WaitingMaintenance)
            .ToListAsync(ct);

        Dictionary<Guid, Incident> byId = fromDb.ToDictionary(i => i.Id);
        foreach (Incident tracked in dispatch.Incidents)
        {
            if (tracked.RequiresSiteVisit &&
                tracked.Status == IncidentStatus.Investigating &&
                tracked.WorkflowStage != IncidentWorkflowStage.WaitingMaintenance)
            {
                byId.TryAdd(tracked.Id, tracked);
            }
        }
        if (primaryIncident is not null &&
            primaryIncident.RequiresSiteVisit &&
            primaryIncident.Status == IncidentStatus.Investigating &&
            primaryIncident.WorkflowStage != IncidentWorkflowStage.WaitingMaintenance)
        {
            byId.TryAdd(primaryIncident.Id, primaryIncident);
        }

        if (byId.Count > 0)
        {
            List<Guid> candidateIds = byId.Keys.ToList();
            List<Guid> waitingMaintIds = await dbContext.MaintenanceRequests
                .Where(m => m.IncidentId.HasValue &&
                            candidateIds.Contains(m.IncidentId.Value) &&
                            (m.Status == MaintenanceStatus.Open || m.Status == MaintenanceStatus.InProgress))
                .Select(m => m.IncidentId!.Value)
                .Distinct()
                .ToListAsync(ct);
            foreach (Guid waitingId in waitingMaintIds)
            {
                byId.Remove(waitingId);
            }
        }

        List<Incident> affected = byId.Values.ToList();
        if (affected.Count == 0)
        {
            throw new ConflictException(
                IncidentErrorCodes.InvalidState,
                "Không có sự cố nào đã được tiếp nhận và đủ điều kiện xuất phát trong chuyến này.");
        }

        if (!dispatch.OperatorUserId.HasValue)
        {
            dispatch.OperatorUserId = userId;
            dispatch.AssignedAt ??= now;
        }
        dispatch.Status = LockerDispatchStatus.EnRoute;
        dispatch.DepartedAt ??= now;
        dispatch.EstimatedMinutes = minutes;
        dispatch.EstimatedArrivalAt = minutes.HasValue ? now.AddMinutes(minutes.Value) : null;
        dispatch.Notes = notes ?? dispatch.Notes;
        dispatch.Version++;
        dispatch.UpdatedAt = now;

        string publicMessage = dispatch.EstimatedArrivalAt.HasValue && minutes.HasValue
            ? $"Nhân viên vận hành đang di chuyển đến tủ {dispatch.Locker.Code} (dự kiến {minutes.Value} phút, khoảng {dispatch.EstimatedArrivalAt.Value.ToOffset(TimeSpan.FromHours(7)):HH:mm})."
            : $"Nhân viên vận hành đang di chuyển đến tủ {dispatch.Locker.Code} (chưa có giờ dự kiến).";

        foreach (Incident incident in affected)
        {
            incident.LockerDispatchId = dispatch.Id;
            incident.LockerDispatch = dispatch;
            incident.WorkflowStage = IncidentWorkflowStage.OperatorEnRoute;
            incident.UpdatedAt = now;

            dbContext.IncidentActions.Add(new IncidentAction
            {
                Id = Guid.NewGuid(),
                IncidentId = incident.Id,
                ActionByUserId = userId,
                ActionType = "OperatorEnRoute",
                FromStatus = null,
                ToStatus = null,
                Notes = publicMessage,
                CreatedAt = now,
                IsPublic = true
            });

            if (incident.ReporterUserId.HasValue)
            {
                AddResidentInAppAndPush(
                    incident.ReporterUserId.Value,
                    incident,
                    "IncidentOperatorEnRoute",
                    "Nhân viên đang đến tủ hỗ trợ",
                    publicMessage,
                    now,
                    pushIds);
            }
        }

        if (idempotencyKey is not null)
        {
            dbContext.AuditLogs.Add(new AuditLog
            {
                Id = Guid.NewGuid(),
                ActorUserId = userId,
                Action = "LockerDispatch.Departure",
                EntityType = nameof(LockerDispatch),
                EntityId = dispatch.Id,
                Result = AuditLogResult.Succeeded,
                Details = $"IdempotencyKey={idempotencyKey}",
                OccurredAt = now
            });
        }

        return affected;
    }

    public async Task<LockerDispatchQueueItemResponse> UpdateDispatchEtaAsync(
        Guid userId,
        string role,
        Guid dispatchId,
        UpdateLockerDispatchEtaRequest request,
        CancellationToken cancellationToken = default)
    {
        if (role != nameof(UserRole.LockerOperator))
        {
            throw new ForbiddenException(IncidentErrorCodes.AccessDenied, "Only the assigned LockerOperator can update dispatch ETA.");
        }

        int? minutes = request.EstimatedMinutes;
        if (minutes.HasValue && minutes.Value is < 1 or > 240)
        {
            throw BadRequestException.For("estimatedMinutes", "Estimated minutes must be between 1 and 240.");
        }

        Guid lockerId = await FindDispatchLockerIdNoTrackingAsync(userId, role, dispatchId, cancellationToken);
        string? notes = NormalizeOptional(request.Notes, nameof(request.Notes), 1000);
        string? idempotencyKey = NormalizeOptional(request.IdempotencyKey, nameof(request.IdempotencyKey), 128);

        LockerDispatch? dispatch = null;
        List<Incident> affected = [];
        List<Guid> pushIds = [];
        bool changed = false;

        await ExecuteWithLockerLockOptionalAsync(lockerId, async ct =>
        {
            dispatch = await FindOperationalDispatchAsync(userId, role, dispatchId, ct);
            if (dispatch.OperatorUserId != userId)
            {
                throw new ForbiddenException(IncidentErrorCodes.AccessDenied, "Only the operator assigned to this dispatch can update ETA.");
            }
            if (dispatch.Status != LockerDispatchStatus.EnRoute)
            {
                throw new ConflictException(IncidentErrorCodes.InvalidState, $"Cannot update ETA for dispatch in {dispatch.Status} status. Dispatch must be EnRoute.");
            }

            string? keyMarker = idempotencyKey is null ? null : $"IdempotencyKey={idempotencyKey}";
            if (keyMarker is not null)
            {
                bool alreadyProcessed = await dbContext.AuditLogs.AnyAsync(
                    a => a.EntityType == nameof(LockerDispatch) &&
                         a.EntityId == dispatch.Id &&
                         a.Action == "LockerDispatch.EtaUpdate" &&
                         a.Details == keyMarker,
                    ct);
                if (alreadyProcessed)
                {
                    return;
                }
            }

            DateTimeOffset now = timeProvider.GetUtcNow();
            DateTimeOffset? nextArrival = minutes.HasValue ? now.AddMinutes(minutes.Value) : null;
            bool etaChanged = keyMarker is not null
                ? minutes.HasValue || dispatch.EstimatedMinutes.HasValue || dispatch.EstimatedArrivalAt.HasValue
                : minutes.HasValue
                    ? dispatch.EstimatedMinutes != minutes.Value || dispatch.EstimatedArrivalAt != nextArrival
                    : dispatch.EstimatedMinutes.HasValue || dispatch.EstimatedArrivalAt.HasValue;
            bool notesChanged = notes is not null && !string.Equals(notes, dispatch.Notes, StringComparison.Ordinal);

            if (!etaChanged && !notesChanged && keyMarker is null)
            {
                return;
            }

            if (notes is not null)
            {
                dispatch.Notes = notes;
            }

            if (etaChanged)
            {
                dispatch.EstimatedMinutes = minutes;
                dispatch.EstimatedArrivalAt = nextArrival;

                affected = await SyncLockerOpenSiteIncidentsAsync(dispatch, ct);
                string publicMessage = dispatch.EstimatedArrivalAt.HasValue && minutes.HasValue
                    ? $"Cập nhật thời gian dự kiến nhân viên đến tủ {dispatch.Locker.Code}: khoảng {dispatch.EstimatedArrivalAt.Value.ToOffset(TimeSpan.FromHours(7)):HH:mm} ({minutes.Value} phút)."
                    : $"Cập nhật lịch trình di chuyển đến tủ {dispatch.Locker.Code}: nhân viên vận hành vẫn đang đến (chưa có giờ dự kiến).";

                foreach (Incident incident in affected)
                {
                    incident.UpdatedAt = now;

                    dbContext.IncidentActions.Add(new IncidentAction
                    {
                        Id = Guid.NewGuid(),
                        IncidentId = incident.Id,
                        ActionByUserId = userId,
                        ActionType = "DispatchEtaUpdated",
                        Notes = publicMessage,
                        CreatedAt = now,
                        IsPublic = true
                    });

                    if (incident.ReporterUserId.HasValue)
                    {
                        AddResidentInAppAndPush(
                            incident.ReporterUserId.Value,
                            incident,
                            "IncidentDispatchEtaUpdated",
                            "Cập nhật thời gian đến tủ",
                            publicMessage,
                            now,
                            pushIds);
                    }
                }
            }

            if (keyMarker is not null)
            {
                dbContext.AuditLogs.Add(new AuditLog
                {
                    Id = Guid.NewGuid(),
                    ActorUserId = userId,
                    Action = "LockerDispatch.EtaUpdate",
                    EntityType = nameof(LockerDispatch),
                    EntityId = dispatch.Id,
                    Result = AuditLogResult.Succeeded,
                    Details = keyMarker,
                    OccurredAt = now
                });
            }

            if (etaChanged || notesChanged)
            {
                dispatch.Version++;
                dispatch.UpdatedAt = now;
                changed = true;
            }

            await dbContext.SaveChangesAsync(ct);
        }, cancellationToken);

        await SendPushBatchAsync(pushIds, cancellationToken);
        if (changed && dispatch is not null)
        {
            await PublishDispatchAndIncidentsAsync(dispatch, affected, cancellationToken);
        }
        return await LoadDispatchQueueItemAsync(dispatchId, cancellationToken);
    }

    public async Task<LockerDispatchQueueItemResponse> ArriveDispatchAsync(
        Guid userId,
        string role,
        Guid dispatchId,
        ArriveLockerDispatchRequest request,
        CancellationToken cancellationToken = default)
    {
        if (role != nameof(UserRole.LockerOperator))
        {
            throw new ForbiddenException(IncidentErrorCodes.AccessDenied, "Only the assigned LockerOperator can mark arrival.");
        }

        Guid lockerId = await FindDispatchLockerIdNoTrackingAsync(userId, role, dispatchId, cancellationToken);
        string? notes = NormalizeOptional(request.Notes, nameof(request.Notes), 1000);

        LockerDispatch? dispatch = null;
        List<Incident> affected = [];
        List<Guid> pushIds = [];

        await ExecuteWithLockerLockOptionalAsync(lockerId, async ct =>
        {
            dispatch = await FindOperationalDispatchAsync(userId, role, dispatchId, ct);
            if (dispatch.OperatorUserId != userId)
            {
                throw new ForbiddenException(IncidentErrorCodes.AccessDenied, "Only the operator assigned to this dispatch can mark arrival.");
            }
            if (dispatch.Status == LockerDispatchStatus.OnSite)
            {
                return;
            }
            if (dispatch.Status != LockerDispatchStatus.EnRoute)
            {
                throw new ConflictException(IncidentErrorCodes.InvalidState, $"Cannot mark dispatch as OnSite from {dispatch.Status}. Operator must depart first.");
            }

            DateTimeOffset now = timeProvider.GetUtcNow();
            dispatch.Status = LockerDispatchStatus.OnSite;
            dispatch.ArrivedAt ??= now;
            dispatch.Notes = notes ?? dispatch.Notes;
            dispatch.Version++;
            dispatch.UpdatedAt = now;

            affected = await SyncLockerOpenSiteIncidentsAsync(dispatch, ct);
            string publicMessage = $"Nhân viên vận hành đã có mặt tại tủ {dispatch.Locker.Code} và đang kiểm tra xử lý.";

            foreach (Incident incident in affected)
            {
                incident.WorkflowStage = IncidentWorkflowStage.OperatorOnSite;
                incident.UpdatedAt = now;

                dbContext.IncidentActions.Add(new IncidentAction
                {
                    Id = Guid.NewGuid(),
                    IncidentId = incident.Id,
                    ActionByUserId = userId,
                    ActionType = "OperatorOnSite",
                    FromStatus = null,
                    ToStatus = null,
                    Notes = publicMessage,
                    CreatedAt = now,
                    IsPublic = true
                });

                if (incident.ReporterUserId.HasValue)
                {
                    AddResidentInAppAndPush(
                        incident.ReporterUserId.Value,
                        incident,
                        "IncidentOperatorOnSite",
                        "Nhân viên đã có mặt tại tủ",
                        publicMessage,
                        now,
                        pushIds);
                }
            }

            await dbContext.SaveChangesAsync(ct);
        }, cancellationToken);

        await SendPushBatchAsync(pushIds, cancellationToken);
        if (dispatch is not null && affected.Count > 0)
        {
            await PublishDispatchAndIncidentsAsync(dispatch, affected, cancellationToken);
        }
        return await LoadDispatchQueueItemAsync(dispatchId, cancellationToken);
    }

    public async Task<LockerDispatchQueueItemResponse> CompleteDispatchAsync(
        Guid userId,
        string role,
        Guid dispatchId,
        CompleteLockerDispatchRequest request,
        CancellationToken cancellationToken = default)
    {
        Guid lockerId = await FindDispatchLockerIdNoTrackingAsync(userId, role, dispatchId, cancellationToken);
        string? summary = NormalizeOptional(request.ResolutionSummary, nameof(request.ResolutionSummary), 4000);
        LockerDispatch? dispatch = null;
        bool transitioned = false;

        await ExecuteWithLockerLockOptionalAsync(lockerId, async ct =>
        {
            dispatch = await FindOperationalDispatchAsync(userId, role, dispatchId, ct);
            if (role != nameof(UserRole.Administrator) && dispatch.OperatorUserId != userId)
            {
                throw new ForbiddenException(IncidentErrorCodes.AccessDenied, "Only the assigned operator or an administrator can complete this dispatch.");
            }
            if (dispatch.Status is LockerDispatchStatus.Completed or LockerDispatchStatus.Cancelled)
            {
                return;
            }

            DateTimeOffset now = timeProvider.GetUtcNow();
            foreach (Incident incident in dispatch.Incidents)
            {
                if (incident.Status == IncidentStatus.Open)
                {
                    continue;
                }
                if (!await HasDispatchOutcomeAsync(dbContext, incident, ct))
                {
                    throw new ConflictException(
                        IncidentErrorCodes.InvalidState,
                        "Vẫn còn sự cố chưa có kết quả hoặc hướng xử lý tiếp theo trong chuyến đi này. Hãy xử lý từng sự cố trước khi kết thúc chuyến.");
                }
            }

            // Detach any untouched Open siblings so completing this dispatch does not block, while leaving them actionable later.
            DetachOpenSiblingsFromFinishedDispatch(dispatch.Incidents, now);

            if (dispatch.Status == LockerDispatchStatus.Queued)
            {
                dispatch.Status = LockerDispatchStatus.Cancelled;
            }
            else
            {
                dispatch.Status = LockerDispatchStatus.Completed;
                dispatch.CompletedAt = now;
            }
            dispatch.Notes = summary ?? dispatch.Notes;
            dispatch.Version++;
            dispatch.UpdatedAt = now;
            transitioned = true;

            await dbContext.SaveChangesAsync(ct);
        }, cancellationToken);

        if (transitioned && dispatch is not null)
        {
            await PublishDispatchAndIncidentsAsync(dispatch, [], cancellationToken);
        }
        return await LoadDispatchQueueItemAsync(dispatchId, cancellationToken);
    }

    private async Task ExecuteWithLockerLockOptionalAsync(
        Guid? lockerId,
        Func<CancellationToken, Task> action,
        CancellationToken cancellationToken)
    {
        if (dbContext.Database.IsRelational() && dbContext.Database.CurrentTransaction is null)
        {
            await using IDbContextTransaction tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
            if (lockerId.HasValue)
            {
                await LockerAvailability.LockScopeAsync(dbContext, lockerId.Value, cancellationToken);
            }
            await action(cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }
        else
        {
            if (lockerId.HasValue && dbContext.Database.IsRelational())
            {
                await LockerAvailability.LockScopeAsync(dbContext, lockerId.Value, cancellationToken);
            }
            await action(cancellationToken);
        }
    }

    private async Task ExecuteWithLockerDispatchLockAsync(
        Guid lockerId,
        Func<CancellationToken, Task> action,
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                await ExecuteWithLockerLockOptionalAsync(lockerId, action, cancellationToken);
                return;
            }
            catch (DbUpdateException) when (attempt < maxAttempts && dbContext.Database.CurrentTransaction is null)
            {
                foreach (var entry in dbContext.ChangeTracker.Entries<LockerDispatch>().ToList())
                {
                    if (entry.State == EntityState.Added)
                    {
                        entry.State = EntityState.Detached;
                    }
                }
            }
        }
    }

    internal static async Task AttachOrCreateDispatchCoreAsync(
        ApplicationDbContext dbContext,
        Incident incident,
        Locker locker,
        DateTimeOffset now,
        List<Guid> pushIds,
        bool notifyReporter,
        CancellationToken cancellationToken)
    {
        LockerDispatch? existing = await dbContext.LockerDispatches
            .Include(d => d.OperatorUser)
                .ThenInclude(u => u!.ResidentProfile)
            .Where(d => d.LockerId == locker.Id &&
                        (d.Status == LockerDispatchStatus.Queued ||
                         d.Status == LockerDispatchStatus.EnRoute ||
                         d.Status == LockerDispatchStatus.OnSite))
            .OrderByDescending(d => d.Status)
            .ThenBy(d => d.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);

        if (existing is null)
        {
            LockerDispatch created = new()
            {
                Id = Guid.NewGuid(),
                LockerId = locker.Id,
                Locker = locker,
                OperatorUserId = null,
                Status = LockerDispatchStatus.Queued,
                Version = 1,
                CreatedAt = now,
                UpdatedAt = now
            };
            dbContext.LockerDispatches.Add(created);
            incident.LockerDispatchId = created.Id;
            incident.LockerDispatch = created;
            if (incident.Status != IncidentStatus.Resolved &&
                incident.Status != IncidentStatus.Escalated &&
                incident.WorkflowStage != IncidentWorkflowStage.WaitingMaintenance)
            {
                incident.WorkflowStage = incident.RequiresSiteVisit
                    ? IncidentWorkflowStage.QueuedForSiteVisit
                    : IncidentWorkflowStage.Submitted;
            }
            return;
        }

        incident.LockerDispatchId = existing.Id;
        incident.LockerDispatch = existing;

        if (incident.Status != IncidentStatus.Investigating ||
            incident.WorkflowStage == IncidentWorkflowStage.WaitingMaintenance)
        {
            if (incident.Status == IncidentStatus.Open && incident.RequiresSiteVisit)
            {
                incident.WorkflowStage = IncidentWorkflowStage.QueuedForSiteVisit;
            }
            return;
        }

        bool hasOpenMaintenance = await dbContext.MaintenanceRequests.AnyAsync(
            m => m.IncidentId == incident.Id &&
                 (m.Status == MaintenanceStatus.Open || m.Status == MaintenanceStatus.InProgress),
            cancellationToken);
        if (hasOpenMaintenance)
        {
            incident.WorkflowStage = IncidentWorkflowStage.WaitingMaintenance;
            return;
        }

        if (existing.Status == LockerDispatchStatus.EnRoute)
        {
            bool alreadySyncedEnRoute = incident.WorkflowStage == IncidentWorkflowStage.OperatorEnRoute &&
                await dbContext.IncidentActions.AnyAsync(
                    a => a.IncidentId == incident.Id &&
                         (a.ActionType == "OperatorEnRoute" || a.ActionType == "DispatchSyncedEnRoute") &&
                         (!existing.DepartedAt.HasValue || a.CreatedAt >= existing.DepartedAt.Value),
                    cancellationToken);
            incident.WorkflowStage = IncidentWorkflowStage.OperatorEnRoute;
            if (alreadySyncedEnRoute)
            {
                return;
            }

            string etaText = existing.EstimatedArrivalAt.HasValue
                ? $" (dự kiến đến lúc {existing.EstimatedArrivalAt.Value.ToOffset(TimeSpan.FromHours(7)):HH:mm})"
                : string.Empty;
            string note = $"Đã ghép vào chuyến hỗ trợ tại tủ {locker.Code}: nhân viên vận hành đang trên đường đến{etaText}.";
            dbContext.IncidentActions.Add(new IncidentAction
            {
                Id = Guid.NewGuid(),
                IncidentId = incident.Id,
                ActionByUserId = existing.OperatorUserId,
                ActionType = "DispatchSyncedEnRoute",
                FromStatus = null,
                ToStatus = null,
                Notes = note,
                CreatedAt = now,
                IsPublic = true
            });
            if (notifyReporter && incident.ReporterUserId.HasValue)
            {
                AddResidentInAppAndPushStatic(
                    dbContext,
                    incident.ReporterUserId.Value,
                    incident,
                    "IncidentOperatorEnRoute",
                    "Nhân viên đang đến tủ hỗ trợ",
                    note,
                    now,
                    pushIds);
            }
        }
        else if (existing.Status == LockerDispatchStatus.OnSite)
        {
            bool alreadySyncedOnSite = incident.WorkflowStage == IncidentWorkflowStage.OperatorOnSite &&
                await dbContext.IncidentActions.AnyAsync(
                    a => a.IncidentId == incident.Id &&
                         (a.ActionType == "OperatorOnSite" || a.ActionType == "DispatchSyncedOnSite") &&
                         (!existing.ArrivedAt.HasValue || a.CreatedAt >= existing.ArrivedAt.Value),
                    cancellationToken);
            incident.WorkflowStage = IncidentWorkflowStage.OperatorOnSite;
            if (alreadySyncedOnSite)
            {
                return;
            }

            string note = $"Đã tiếp nhận vào chuyến đang có mặt tại tủ {locker.Code}.";
            dbContext.IncidentActions.Add(new IncidentAction
            {
                Id = Guid.NewGuid(),
                IncidentId = incident.Id,
                ActionByUserId = existing.OperatorUserId,
                ActionType = "DispatchSyncedOnSite",
                FromStatus = null,
                ToStatus = null,
                Notes = note,
                CreatedAt = now,
                IsPublic = true
            });
            if (notifyReporter && incident.ReporterUserId.HasValue)
            {
                AddResidentInAppAndPushStatic(
                    dbContext,
                    incident.ReporterUserId.Value,
                    incident,
                    "IncidentOperatorOnSite",
                    "Nhân viên đang có mặt tại tủ",
                    note,
                    now,
                    pushIds);
            }
        }
        else
        {
            incident.WorkflowStage = IncidentWorkflowStage.QueuedForSiteVisit;
        }
    }

    private async Task<List<Incident>> SyncLockerOpenSiteIncidentsAsync(LockerDispatch dispatch, CancellationToken cancellationToken)
    {
        List<Incident> candidates = await dbContext.Incidents
            .Where(item => item.LockerId == dispatch.LockerId &&
                           item.LockerDispatchId == dispatch.Id &&
                           item.RequiresSiteVisit &&
                           item.Status == IncidentStatus.Investigating &&
                           item.WorkflowStage != IncidentWorkflowStage.WaitingMaintenance)
            .ToListAsync(cancellationToken);

        if (candidates.Count == 0)
        {
            return candidates;
        }

        List<Guid> candidateIds = candidates.Select(c => c.Id).ToList();
        List<Guid> waitingIds = await dbContext.MaintenanceRequests
            .Where(m => m.IncidentId.HasValue &&
                        candidateIds.Contains(m.IncidentId.Value) &&
                        (m.Status == MaintenanceStatus.Open || m.Status == MaintenanceStatus.InProgress))
            .Select(m => m.IncidentId!.Value)
            .Distinct()
            .ToListAsync(cancellationToken);

        return waitingIds.Count == 0
            ? candidates
            : candidates.Where(c => !waitingIds.Contains(c.Id)).ToList();
    }

    internal static async Task<bool> HasDispatchOutcomeAsync(
        ApplicationDbContext dbContext,
        Incident incident,
        CancellationToken cancellationToken)
    {
        if (incident.Status == IncidentStatus.Resolved)
        {
            return true;
        }
        if (incident.Status == IncidentStatus.Escalated)
        {
            return !await IncidentSlaEscalations.Active(dbContext)
                .AnyAsync(action => action.IncidentId == incident.Id, cancellationToken);
        }

        if (incident.WorkflowStage == IncidentWorkflowStage.WaitingMaintenance)
        {
            return await dbContext.MaintenanceRequests.AnyAsync(
                m => m.IncidentId == incident.Id &&
                     (m.Status == MaintenanceStatus.Open || m.Status == MaintenanceStatus.InProgress),
                cancellationToken);
        }

        return false;
    }

    internal static void DetachOpenSiblingsFromFinishedDispatch(
        IEnumerable<Incident> incidents,
        DateTimeOffset now)
    {
        foreach (Incident openSibling in incidents.Where(i => i.Status == IncidentStatus.Open).ToList())
        {
            openSibling.LockerDispatchId = null;
            openSibling.LockerDispatch = null;
            openSibling.WorkflowStage = openSibling.RequiresSiteVisit
                ? IncidentWorkflowStage.QueuedForSiteVisit
                : IncidentWorkflowStage.Submitted;
            openSibling.UpdatedAt = now;
        }
    }

    internal static async Task CompleteDispatchIfFinishedAsync(
        ApplicationDbContext dbContext,
        Guid dispatchId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        LockerDispatch? dispatch = await dbContext.LockerDispatches.SingleOrDefaultAsync(d => d.Id == dispatchId, cancellationToken);
        if (dispatch is null || dispatch.Status is LockerDispatchStatus.Completed or LockerDispatchStatus.Cancelled)
        {
            return;
        }

        List<Incident> linked = await dbContext.Incidents
            .Where(item => item.LockerDispatchId == dispatchId)
            .ToListAsync(cancellationToken);

        bool isActiveMovement = dispatch.Status is LockerDispatchStatus.EnRoute or LockerDispatchStatus.OnSite;
        foreach (Incident item in linked)
        {
            // Open siblings never joined EnRoute/OnSite execution, so do not block auto-completing a finished trip.
            if (isActiveMovement && item.Status == IncidentStatus.Open)
            {
                continue;
            }
            if (!await HasDispatchOutcomeAsync(dbContext, item, cancellationToken))
            {
                return;
            }
        }

        if (dispatch.Status == LockerDispatchStatus.Queued)
        {
            dispatch.Status = LockerDispatchStatus.Cancelled;
            dispatch.Notes ??= "Tất cả sự cố thuộc chuyến đã có kết quả hoặc hướng xử lý trước khi khởi hành.";
        }
        else
        {
            DetachOpenSiblingsFromFinishedDispatch(linked, now);
            dispatch.Status = LockerDispatchStatus.Completed;
            dispatch.CompletedAt = now;
        }
        dispatch.Version++;
        dispatch.UpdatedAt = now;
    }

    private IQueryable<Incident> ScopeOperational(Guid userId, string role)
    {
        var assignments = dbContext.EffectiveOperatorAssignments(timeProvider.GetUtcNow());
        return role switch
        {
            nameof(UserRole.Administrator) => dbContext.Incidents,
            nameof(UserRole.LockerOperator) => dbContext.Incidents.Where(incident =>
                incident.LockerId.HasValue &&
                assignments.Any(assignment =>
                    assignment.OperatorUserId == userId &&
                    assignment.LockerId == incident.LockerId &&
                    assignment.RevokedAt == null)),
            _ => throw new ForbiddenException(IncidentErrorCodes.AccessDenied, "Role cannot access operational incidents.")
        };
    }

    private IQueryable<IncidentAction> ClaimableSlaEscalations(Guid userId, string role) =>
        role == nameof(UserRole.LockerOperator)
            ? IncidentSlaEscalations.OperatorClaimable(dbContext, userId)
            : dbContext.IncidentActions.Where(_ => false);

    private IQueryable<Locker> ScopePermittedLockers(Guid userId, string role, DateTimeOffset now)
    {
        if (role == nameof(UserRole.Administrator))
        {
            return dbContext.Lockers;
        }
        if (role != nameof(UserRole.LockerOperator))
        {
            throw new ForbiddenException(IncidentErrorCodes.AccessDenied, "Role cannot access locker dispatches.");
        }

        var assignments = dbContext.EffectiveOperatorAssignments(now);
        return dbContext.Lockers.Where(locker =>
            assignments.Any(assignment =>
                assignment.OperatorUserId == userId &&
                assignment.LockerId == locker.Id &&
                assignment.RevokedAt == null));
    }

    private async Task<Guid?> FindIncidentLockerIdNoTrackingAsync(
        Guid userId,
        string role,
        Guid incidentId,
        CancellationToken cancellationToken)
    {
        var row = await ScopeOperational(userId, role)
            .AsNoTracking()
            .Where(incident => incident.Id == incidentId)
            .Select(incident => new { incident.Id, incident.LockerId })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException(IncidentErrorCodes.NotFound, "Incident not found.");
        return row.LockerId;
    }

    private async Task<Guid> FindDispatchLockerIdNoTrackingAsync(
        Guid userId,
        string role,
        Guid dispatchId,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        IQueryable<Locker> permitted = ScopePermittedLockers(userId, role, now);
        return await dbContext.LockerDispatches
            .AsNoTracking()
            .Where(d => d.Id == dispatchId && permitted.Any(l => l.Id == d.LockerId))
            .Select(d => (Guid?)d.LockerId)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException(IncidentErrorCodes.NotFound, "Locker dispatch not found.");
    }

    private async Task<Incident> FindOperationalIncidentAsync(
        Guid userId,
        string role,
        Guid incidentId,
        CancellationToken cancellationToken)
    {
        Incident incident = await ScopeOperational(userId, role)
            .Include(item => item.Actions)
            .SingleOrDefaultAsync(item => item.Id == incidentId, cancellationToken)
            ?? throw new NotFoundException(IncidentErrorCodes.NotFound, "Incident not found.");
        if (dbContext.Database.IsRelational() && dbContext.Database.CurrentTransaction is not null)
        {
            await dbContext.Entry(incident).ReloadAsync(cancellationToken);
        }
        return incident;
    }

    private async Task<LockerDispatch> FindOperationalDispatchAsync(
        Guid userId,
        string role,
        Guid dispatchId,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        IQueryable<Locker> permitted = ScopePermittedLockers(userId, role, now);
        LockerDispatch dispatch = await dbContext.LockerDispatches
            .Include(d => d.Locker)
            .Include(d => d.OperatorUser)
                .ThenInclude(u => u!.ResidentProfile)
            .Include(d => d.Incidents)
            .SingleOrDefaultAsync(d => d.Id == dispatchId && permitted.Any(l => l.Id == d.LockerId), cancellationToken)
            ?? throw new NotFoundException(IncidentErrorCodes.NotFound, "Locker dispatch not found.");
        if (dbContext.Database.IsRelational() && dbContext.Database.CurrentTransaction is not null)
        {
            await dbContext.Entry(dispatch).ReloadAsync(cancellationToken);
        }
        return dispatch;
    }

    private async Task<User> LoadActorAsync(Guid userId, CancellationToken cancellationToken) =>
        await dbContext.Users
            .AsNoTracking()
            .Include(u => u.ResidentProfile)
            .SingleAsync(u => u.Id == userId, cancellationToken);

    private IQueryable<Incident> BaseIncidentQuery() =>
        IncludeIncidentListRelations(dbContext.Incidents.AsNoTracking());

    private static IQueryable<Incident> IncludeIncidentListRelations(IQueryable<Incident> query) => query
        .Include(item => item.Locker)
        .Include(item => item.Parcel)
        .Include(item => item.ReturnRequest)
        .Include(item => item.ReporterUser)
            .ThenInclude(user => user!.ResidentProfile)
        .Include(item => item.AssignedOperatorUser)
            .ThenInclude(user => user!.ResidentProfile)
        .Include(item => item.LockerDispatch)
            .ThenInclude(dispatch => dispatch!.OperatorUser)
                .ThenInclude(user => user!.ResidentProfile);

    private static IReadOnlyCollection<IncidentListItemResponse> MapResidentListItems(List<Incident> incidents) =>
        incidents.Select(incident => new IncidentListItemResponse(
            incident.Id,
            incident.Type,
            incident.Source,
            incident.Status,
            incident.Title,
            incident.LockerId!.Value,
            incident.Locker!.Code,
            incident.Locker.Address,
            incident.ParcelId,
            incident.Parcel?.ParcelCode,
            incident.ReturnRequestId,
            incident.ReturnRequest?.ReturnCode,
            incident.PaymentTransactionId,
            null,
            incident.CreatedAt,
            incident.UpdatedAt,
            string.IsNullOrEmpty(incident.ReferenceCode) ? MakeReferenceCode(incident.Id) : incident.ReferenceCode,
            incident.Category ?? IncidentPlaybookCatalog.InferFromType(incident.Type).Category,
            IncidentSlaService.GetPriority(incident.Type).ToString(),
            incident.HandlingMode,
            incident.WorkflowStage,
            incident.RequiresSiteVisit,
            null,
            false,
            null,
            MapReporterDispatchSummary(incident.LockerDispatch, incident))).ToList();

    private async Task<IReadOnlyCollection<IncidentListItemResponse>> MapListItemsAsync(
        List<Incident> incidents,
        SlaPolicyContext slaContext,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        List<Guid> dispatchIds = incidents
            .Where(i => i.LockerDispatchId.HasValue)
            .Select(i => i.LockerDispatchId!.Value)
            .Distinct()
            .ToList();

        Dictionary<Guid, int> dispatchOpenCounts = dispatchIds.Count == 0
            ? new Dictionary<Guid, int>()
            : await dbContext.Incidents.AsNoTracking()
                .Where(i => i.LockerDispatchId.HasValue && dispatchIds.Contains(i.LockerDispatchId.Value) && i.Status != IncidentStatus.Resolved)
                .GroupBy(i => i.LockerDispatchId!.Value)
                .Select(g => new { DispatchId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.DispatchId, x => x.Count, cancellationToken);

        return incidents.Select(incident =>
        {
            var (dueAt, isOverdue) = ComputeSlaDue(
                incident.Type, incident.Status, incident.CreatedAt, incident.AcknowledgedAt, incident.AssignedOperatorUserId, slaContext, now);
            IncidentPriority priority = IncidentSlaService.GetPriority(incident.Type);
            LockerDispatchSummaryDto? activeDispatch = incident.LockerDispatch is not null &&
                incident.LockerDispatch.Status is LockerDispatchStatus.Queued or LockerDispatchStatus.EnRoute or LockerDispatchStatus.OnSite
                ? MapDispatchSummary(incident.LockerDispatch, dispatchOpenCounts.GetValueOrDefault(incident.LockerDispatch.Id))
                : null;
            (string? reporterName, _) = ResolveReporterContact(incident);

            return new IncidentListItemResponse(
                incident.Id,
                incident.Type,
                incident.Source,
                incident.Status,
                incident.Title,
                incident.LockerId!.Value,
                incident.Locker!.Code,
                incident.Locker.Address,
                incident.ParcelId,
                incident.Parcel?.ParcelCode,
                incident.ReturnRequestId,
                incident.ReturnRequest?.ReturnCode,
                incident.PaymentTransactionId,
                incident.AssignedOperatorUserId,
                incident.CreatedAt,
                incident.UpdatedAt,
                string.IsNullOrEmpty(incident.ReferenceCode) ? MakeReferenceCode(incident.Id) : incident.ReferenceCode,
                incident.Category ?? IncidentPlaybookCatalog.InferFromType(incident.Type).Category,
                priority.ToString(),
                incident.HandlingMode,
                incident.WorkflowStage,
                incident.RequiresSiteVisit,
                dueAt,
                isOverdue,
                incident.AssignedOperatorUser is null ? null : GetUserName(incident.AssignedOperatorUser),
                activeDispatch,
                reporterName);
        }).ToList();
    }

    private async Task<IncidentDetailResponse> LoadResidentDetailAsync(Guid incidentId, CancellationToken cancellationToken)
    {
        Incident incident = await dbContext.Incidents
            .AsNoTracking()
            .Include(item => item.Locker)
            .Include(item => item.LockerCompartment)
            .Include(item => item.Parcel)
            .Include(item => item.ReturnRequest)
            .Include(item => item.LockerDispatch)
            .Include(item => item.Actions)
            .SingleAsync(item => item.Id == incidentId, cancellationToken);

        string category = incident.Category ?? IncidentPlaybookCatalog.InferFromType(incident.Type).Category;
        LockerDispatchSummaryDto? activeDispatch = MapReporterDispatchSummary(incident.LockerDispatch, incident);
        List<IncidentActionResponse> publicActions = MapPublicActions(incident.Actions, incident);

        return new IncidentDetailResponse(
            incident.Id,
            incident.Type,
            incident.Source,
            incident.Status,
            incident.Title,
            incident.Description,
            incident.EvidenceUrl,
            null,
            incident.LockerId!.Value,
            incident.Locker!.Code,
            incident.Locker.Address,
            incident.LockerCompartmentId,
            incident.LockerCompartment?.Code,
            incident.ParcelId,
            incident.Parcel?.ParcelCode,
            incident.ReturnRequestId,
            incident.ReturnRequest?.ReturnCode,
            incident.PaymentTransactionId,
            null,
            null,
            incident.Status == IncidentStatus.Resolved ? incident.ResolutionSummary : null,
            incident.EscalatedAt,
            incident.ResolvedAt,
            incident.CreatedAt,
            incident.UpdatedAt,
            publicActions,
            string.IsNullOrEmpty(incident.ReferenceCode) ? MakeReferenceCode(incident.Id) : incident.ReferenceCode,
            category,
            IncidentSlaService.GetPriority(incident.Type).ToString(),
            incident.HandlingMode,
            incident.WorkflowStage,
            incident.RequiresSiteVisit,
            incident.AcknowledgedAt,
            null,
            false,
            activeDispatch,
            null);
    }

    private async Task<IncidentDetailResponse> LoadDetailAsync(
        Guid incidentId,
        Guid viewerUserId,
        string viewerRole,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        SlaPolicyContext slaContext = await LoadSlaContextAsync(now, cancellationToken);

        Incident incident = await dbContext.Incidents
            .AsNoTracking()
            .Include(item => item.Locker)
            .Include(item => item.LockerCompartment)
            .Include(item => item.Parcel)
            .Include(item => item.ReturnRequest)
            .Include(item => item.ReporterUser)
                .ThenInclude(user => user!.ResidentProfile)
            .Include(item => item.AssignedOperatorUser)
                .ThenInclude(user => user!.ResidentProfile)
            .Include(item => item.LockerDispatch)
                .ThenInclude(dispatch => dispatch!.OperatorUser)
                    .ThenInclude(user => user!.ResidentProfile)
            .Include(item => item.MaintenanceRequests)
            .Include(item => item.Actions)
                .ThenInclude(action => action.ActionByUser)
                    .ThenInclude(user => user!.ResidentProfile)
            .SingleAsync(item => item.Id == incidentId, cancellationToken);

        LockerDispatch? linkedActiveDispatch = incident.LockerDispatch is not null &&
            incident.LockerDispatch.Status is LockerDispatchStatus.Queued or LockerDispatchStatus.EnRoute or LockerDispatchStatus.OnSite
            ? incident.LockerDispatch
            : null;
        LockerDispatch? lockerActiveDispatch = linkedActiveDispatch ?? (incident.LockerId.HasValue
            ? await dbContext.LockerDispatches
                .AsNoTracking()
                .Include(d => d.OperatorUser)
                    .ThenInclude(u => u!.ResidentProfile)
                .Where(d => d.LockerId == incident.LockerId.Value &&
                            (d.Status == LockerDispatchStatus.Queued ||
                             d.Status == LockerDispatchStatus.EnRoute ||
                             d.Status == LockerDispatchStatus.OnSite))
                .OrderByDescending(d => d.Status)
                .ThenBy(d => d.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken)
            : null);

        LockerDispatchSummaryDto? activeDispatch = null;
        if (linkedActiveDispatch is not null)
        {
            int count = await dbContext.Incidents.AsNoTracking()
                .CountAsync(x => x.LockerDispatchId == incident.LockerDispatchId && x.Status != IncidentStatus.Resolved, cancellationToken);
            activeDispatch = MapDispatchSummary(linkedActiveDispatch, count);
        }

        IncidentPriority priority = IncidentSlaService.GetPriority(incident.Type);
        var (dueAt, isOverdue) = ComputeSlaDue(
            incident.Type, incident.Status, incident.CreatedAt, incident.AcknowledgedAt, incident.AssignedOperatorUserId, slaContext, now);
        string category = incident.Category ?? IncidentPlaybookCatalog.InferFromType(incident.Type).Category;
        (string? reporterName, string? reporterPhone) = ResolveReporterContact(incident);

        MaintenanceRequest? linkedMaintenance = incident.MaintenanceRequests
            .OrderByDescending(m => m.Status is MaintenanceStatus.Open or MaintenanceStatus.InProgress ? 1 : 0)
            .ThenByDescending(m => m.UpdatedAt)
            .FirstOrDefault();
        Guid? slaEscalationId = incident.Status == IncidentStatus.Escalated
            ? await ClaimableSlaEscalations(viewerUserId, viewerRole)
                .Where(action => action.IncidentId == incident.Id)
                .Select(action => (Guid?)action.Id)
                .SingleOrDefaultAsync(cancellationToken)
            : null;
        IReadOnlyList<string> allowedActions = ComputeAllowedActions(incident, viewerUserId, viewerRole,
            linkedMaintenance, lockerActiveDispatch, slaEscalationId.HasValue);
        string nextActionLabel = ComputeNextActionLabel(incident, viewerUserId, viewerRole, linkedMaintenance, allowedActions, lockerActiveDispatch);

        return new IncidentDetailResponse(
            incident.Id,
            incident.Type,
            incident.Source,
            incident.Status,
            incident.Title,
            incident.Description,
            incident.EvidenceUrl,
            reporterPhone,
            incident.LockerId!.Value,
            incident.Locker!.Code,
            incident.Locker.Address,
            incident.LockerCompartmentId,
            incident.LockerCompartment?.Code,
            incident.ParcelId,
            incident.Parcel?.ParcelCode,
            incident.ReturnRequestId,
            incident.ReturnRequest?.ReturnCode,
            incident.PaymentTransactionId,
            incident.AssignedOperatorUserId,
            incident.AssignedOperatorUser is null ? null : GetUserName(incident.AssignedOperatorUser),
            incident.ResolutionSummary,
            incident.EscalatedAt,
            incident.ResolvedAt,
            incident.CreatedAt,
            incident.UpdatedAt,
            incident.Actions
                .OrderBy(action => action.CreatedAt)
                .Select(action => new IncidentActionResponse(
                    action.Id,
                    action.ActionByUserId ?? Guid.Empty,
                    action.ActionByUser is null ? SystemActorName : GetUserName(action.ActionByUser),
                    IncidentSlaEscalations.DisplayActionType(action.ActionType),
                    action.FromStatus,
                    action.ToStatus,
                    action.Notes,
                    action.CreatedAt,
                    action.IsPublic))
                .ToList(),
            string.IsNullOrEmpty(incident.ReferenceCode) ? MakeReferenceCode(incident.Id) : incident.ReferenceCode,
            category,
            priority.ToString(),
            incident.HandlingMode,
            incident.WorkflowStage,
            incident.RequiresSiteVisit,
            incident.AcknowledgedAt,
            dueAt,
            isOverdue,
            activeDispatch,
            IncidentPlaybookCatalog.ToPlaybookDto(incident.Type, category),
            reporterName,
            linkedMaintenance?.Id,
            linkedMaintenance?.Status.ToString(),
            nextActionLabel,
            allowedActions,
            slaEscalationId);
    }

    private async Task<LockerDispatchQueueItemResponse> LoadDispatchQueueItemAsync(Guid dispatchId, CancellationToken cancellationToken)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        SlaPolicyContext slaContext = await LoadSlaContextAsync(now, cancellationToken);
        LockerDispatch dispatch = await dbContext.LockerDispatches
            .AsNoTracking()
            .Include(d => d.Locker)
            .Include(d => d.OperatorUser)
                .ThenInclude(u => u!.ResidentProfile)
            .Include(d => d.Incidents)
                .ThenInclude(i => i.LockerCompartment)
            .SingleAsync(d => d.Id == dispatchId, cancellationToken);
        return MapDispatchQueueItem(dispatch, slaContext, now);
    }

    private static LockerDispatchSummaryDto MapDispatchSummary(LockerDispatch dispatch, int affectedCount) => new(
        dispatch.Id,
        dispatch.Status,
        dispatch.OperatorUserId,
        dispatch.OperatorUser is null ? null : GetUserName(dispatch.OperatorUser),
        dispatch.EstimatedMinutes,
        dispatch.EstimatedArrivalAt,
        dispatch.DepartedAt,
        dispatch.ArrivedAt,
        affectedCount,
        dispatch.Version);

    private static LockerDispatchSummaryDto? MapReporterDispatchSummary(LockerDispatch? dispatch, Incident incident)
    {
        if (dispatch is null ||
            dispatch.Status is not (LockerDispatchStatus.Queued or LockerDispatchStatus.EnRoute or LockerDispatchStatus.OnSite) ||
            incident.Status is IncidentStatus.Open or IncidentStatus.Resolved or IncidentStatus.Escalated ||
            incident.WorkflowStage is not (IncidentWorkflowStage.QueuedForSiteVisit or IncidentWorkflowStage.OperatorEnRoute or IncidentWorkflowStage.OperatorOnSite))
        {
            return null;
        }

        bool showEta = dispatch.Status is LockerDispatchStatus.EnRoute or LockerDispatchStatus.OnSite;
        DateTimeOffset? lastReopenAt = incident.Actions
            .Where(a => a.ActionType == "StatusChanged" &&
                        a.FromStatus == IncidentStatus.Escalated &&
                        a.ToStatus == IncidentStatus.Investigating)
            .OrderByDescending(a => a.CreatedAt)
            .Select(a => (DateTimeOffset?)a.CreatedAt)
            .FirstOrDefault();
        DateTimeOffset? lastPostMaintAt = incident.Actions
            .Where(a => a.ActionType is "MaintenanceClosed" or "MaintenanceCancelled")
            .OrderByDescending(a => a.CreatedAt)
            .Select(a => (DateTimeOffset?)a.CreatedAt)
            .FirstOrDefault();
        DateTimeOffset? cycleResetAt = lastReopenAt.HasValue && lastPostMaintAt.HasValue
            ? (lastReopenAt.Value > lastPostMaintAt.Value ? lastReopenAt.Value : lastPostMaintAt.Value)
            : lastReopenAt ?? lastPostMaintAt;

        DateTimeOffset? ticketDepartedAt = null;
        if (showEta)
        {
            DateTimeOffset cycleFloor = cycleResetAt ?? DateTimeOffset.MinValue;
            if (dispatch.DepartedAt.HasValue && dispatch.DepartedAt.Value > cycleFloor)
            {
                cycleFloor = dispatch.DepartedAt.Value;
            }
            if (dispatch.Status == LockerDispatchStatus.EnRoute)
            {
                ticketDepartedAt = incident.Actions
                    .Where(a => a.ActionType is "OperatorEnRoute" or "DispatchSyncedEnRoute" &&
                                a.CreatedAt >= cycleFloor)
                    .OrderByDescending(a => a.CreatedAt)
                    .Select(a => (DateTimeOffset?)a.CreatedAt)
                    .FirstOrDefault() ?? dispatch.DepartedAt;
            }
            else
            {
                // Keep LateJoinAtOnSite and post-maintenance OnSite returns without a stale departure milestone.
                ticketDepartedAt = incident.Actions
                    .Where(a => a.ActionType is "OperatorEnRoute" or "DispatchSyncedEnRoute" &&
                                a.CreatedAt >= cycleFloor)
                    .OrderByDescending(a => a.CreatedAt)
                    .Select(a => (DateTimeOffset?)a.CreatedAt)
                    .FirstOrDefault();
            }
        }

        DateTimeOffset? ticketArrivedAt = null;
        if (dispatch.Status == LockerDispatchStatus.OnSite)
        {
            DateTimeOffset arriveFloor = cycleResetAt ?? DateTimeOffset.MinValue;
            DateTimeOffset tripArriveFloor = dispatch.ArrivedAt ?? dispatch.CreatedAt;
            if (tripArriveFloor > arriveFloor)
            {
                arriveFloor = tripArriveFloor;
            }
            ticketArrivedAt = incident.Actions
                .Where(a => a.ActionType is "OperatorOnSite" or "DispatchSyncedOnSite" &&
                            a.CreatedAt >= arriveFloor)
                .OrderByDescending(a => a.CreatedAt)
                .Select(a => (DateTimeOffset?)a.CreatedAt)
                .FirstOrDefault() ?? (cycleResetAt.HasValue && cycleResetAt.Value > tripArriveFloor ? cycleResetAt : dispatch.ArrivedAt);
        }
        return new LockerDispatchSummaryDto(
            dispatch.Id,
            dispatch.Status,
            null,
            null,
            showEta ? dispatch.EstimatedMinutes : null,
            showEta ? dispatch.EstimatedArrivalAt : null,
            ticketDepartedAt,
            ticketArrivedAt,
            0,
            dispatch.Version);
    }

    private static readonly HashSet<string> PublicMilestoneActionTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Created",
        "StatusChanged",
        "SiteVisitRequested",
        "DispatchAssigned",
        "OperatorEnRoute",
        "DispatchEtaUpdated",
        "OperatorOnSite",
        "DispatchSynced",
        "DispatchSyncedEnRoute",
        "DispatchSyncedOnSite",
        "MaintenanceCreated",
        "MaintenanceClosed",
        "MaintenanceCancelled",
        "EmergencyUnlockAttempted",
        "SiteVisitAutoQueued",
        "AutoResolved"
    };

    private static List<IncidentActionResponse> MapPublicActions(IEnumerable<IncidentAction> actions, Incident incident) =>
        actions
            .Where(a => a.IsPublic && PublicMilestoneActionTypes.Contains(a.ActionType))
            .OrderBy(a => a.CreatedAt)
            .Select(a => new IncidentActionResponse(
                a.Id,
                Guid.Empty,
                SystemActorName,
                a.ActionType,
                a.FromStatus,
                a.ToStatus,
                FormatPublicMilestoneNote(a, incident),
                a.CreatedAt,
                true))
            .ToList();

    private static string FormatPublicMilestoneNote(IncidentAction action, Incident incident) => action.ActionType switch
    {
        "Created" => "Hệ thống đã nhận báo cáo.",
        "StatusChanged" when action.ToStatus == IncidentStatus.Investigating => "Nhân viên vận hành đã tiếp nhận và đang kiểm tra sự cố.",
        "StatusChanged" when action.ToStatus == IncidentStatus.Escalated => "Sự cố đã được chuyển cấp để xử lý tiếp.",
        "StatusChanged" when action.ToStatus == IncidentStatus.Resolved =>
            incident.Status == IncidentStatus.Resolved && !string.IsNullOrWhiteSpace(incident.ResolutionSummary)
                ? incident.ResolutionSummary
                : "Sự cố đã được giải quyết.",
        "SiteVisitRequested" => "Sự cố đã được xếp lịch hỗ trợ kiểm tra trực tiếp tại tủ.",
        "DispatchAssigned" => "Đã phân công nhân viên hỗ trợ đến tủ.",
        "OperatorEnRoute" => "Nhân viên vận hành đang di chuyển đến tủ.",
        "DispatchEtaUpdated" => string.IsNullOrWhiteSpace(action.Notes)
            ? "Đã cập nhật thời gian dự kiến nhân viên đến tủ."
            : action.Notes,
        "OperatorOnSite" => "Nhân viên vận hành đã có mặt tại tủ.",
        "DispatchSynced" => "Đã ghép vào chuyến hỗ trợ tại tủ.",
        "DispatchSyncedEnRoute" => "Đã ghép vào chuyến đang di chuyển tới tủ.",
        "DispatchSyncedOnSite" => "Nhân viên vận hành đã tiếp nhận vào chuyến đang có mặt tại tủ.",
        "MaintenanceCreated" => "Đã tạo yêu cầu bảo trì kỹ thuật để xử lý sự cố.",
        "MaintenanceClosed" => "Đã hoàn tất bước bảo trì kỹ thuật.",
        "MaintenanceCancelled" => "Đã hủy yêu cầu bảo trì kỹ thuật và chuyển xử lý tiếp.",
        "EmergencyUnlockAttempted" => "Đã thử mở khóa ngăn tủ từ xa.",
        "SiteVisitAutoQueued" => "Đã xếp lịch nhân viên đến tủ kiểm tra.",
        "AutoResolved" => "Sự cố đã được tự động đóng sau khi thiết bị xác nhận an toàn.",
        _ => string.Empty
    };

    private static bool MatchesGuestSession(Incident incident, string sessionHash)
    {
        if (incident.DeliveryRequestId.HasValue &&
            incident.DeliveryRequest is not null &&
            string.Equals(incident.DeliveryRequest.GuestSessionTokenHash, sessionHash, StringComparison.Ordinal))
        {
            return true;
        }
        if (incident.ReturnRequestId.HasValue &&
            incident.ReturnRequest is not null &&
            string.Equals(incident.ReturnRequest.ShipperSessionTokenHash, sessionHash, StringComparison.Ordinal))
        {
            return true;
        }
        return false;
    }

    private static (string? Name, string? Phone) ResolveReporterContact(Incident incident) =>
        incident.Source switch
        {
            IncidentSource.System => (SystemActorName, null),
            IncidentSource.Resident => (
                string.IsNullOrWhiteSpace(incident.ReporterUser?.ResidentProfile?.FullName)
                    ? "Chưa có thông tin"
                    : incident.ReporterUser.ResidentProfile.FullName,
                string.IsNullOrWhiteSpace(incident.ReporterUser?.PhoneNumber)
                    ? "Chưa có thông tin"
                    : incident.ReporterUser.PhoneNumber),
            _ => (
                string.IsNullOrWhiteSpace(incident.ReporterName) ? "Chưa có thông tin" : incident.ReporterName,
                string.IsNullOrWhiteSpace(incident.ReporterPhone) ? "Chưa có thông tin" : incident.ReporterPhone)
        };

    private static IReadOnlyList<string> ComputeAllowedActions(
        Incident incident,
        Guid viewerUserId,
        string viewerRole,
        MaintenanceRequest? linkedMaintenance,
        LockerDispatch? activeLockerDispatch,
        bool canClaimSlaEscalation)
    {
        List<string> actions = [];
        if (incident.Status == IncidentStatus.Resolved)
        {
            return actions;
        }

        bool isAdmin = viewerRole == nameof(UserRole.Administrator);
        bool isOperator = viewerRole == nameof(UserRole.LockerOperator);
        if (incident.Status == IncidentStatus.Escalated)
        {
            if (isAdmin)
            {
                actions.Add("add_note");
                actions.Add("reopen");
                actions.Add("resolve");
                actions.Add("assign_ticket");
            }
            else if (canClaimSlaEscalation)
            {
                actions.Add("acknowledge");
            }
            return actions;
        }

        actions.Add("add_note");
        if (incident.Status == IncidentStatus.Open)
        {
            actions.Add("acknowledge");
        }
        if (incident.Status == IncidentStatus.Investigating)
        {
            actions.Add("resolve");
        }
        actions.Add("escalate");

        if (isAdmin)
        {
            actions.Add("assign_ticket");
        }
        if (incident.LockerCompartmentId.HasValue)
        {
            actions.Add("emergency_unlock");
        }
        if (!incident.RequiresSiteVisit && incident.LockerId.HasValue)
        {
            actions.Add("request_site_visit");
        }

        bool hasOpenMaintenance = linkedMaintenance is not null &&
            linkedMaintenance.Status is MaintenanceStatus.Open or MaintenanceStatus.InProgress;
        if (!hasOpenMaintenance && incident.LockerId.HasValue)
        {
            actions.Add("create_maintenance");
        }

        LockerDispatch? activeDispatch = activeLockerDispatch is not null &&
            activeLockerDispatch.Status is LockerDispatchStatus.Queued or LockerDispatchStatus.EnRoute or LockerDispatchStatus.OnSite
            ? activeLockerDispatch
            : null;
        bool isAttachedToActiveDispatch = activeDispatch is not null && incident.LockerDispatchId == activeDispatch.Id;

        bool canStartSiteVisit = isOperator &&
            incident.Status == IncidentStatus.Investigating &&
            incident.WorkflowStage != IncidentWorkflowStage.WaitingMaintenance &&
            !hasOpenMaintenance &&
            incident.LockerId.HasValue &&
            (activeDispatch is null ||
             (activeDispatch.Status == LockerDispatchStatus.Queued &&
              (!activeDispatch.OperatorUserId.HasValue || activeDispatch.OperatorUserId == viewerUserId)) ||
             (!isAttachedToActiveDispatch &&
              activeDispatch.Status is LockerDispatchStatus.EnRoute or LockerDispatchStatus.OnSite));
        if (canStartSiteVisit)
        {
            actions.Add("start_site_visit");
        }

        if (activeDispatch is not null && isAttachedToActiveDispatch)
        {
            if (isAdmin && activeDispatch.Status == LockerDispatchStatus.Queued)
            {
                actions.Add("assign_dispatch");
            }
            if (canStartSiteVisit && activeDispatch.Status == LockerDispatchStatus.Queued)
            {
                actions.Add("depart_dispatch");
            }
            if (isOperator && activeDispatch.OperatorUserId == viewerUserId)
            {
                if (activeDispatch.Status == LockerDispatchStatus.EnRoute)
                {
                    actions.Add("arrive_dispatch");
                    actions.Add("update_dispatch_eta");
                }
            }
            if ((isAdmin || (isOperator && activeDispatch.OperatorUserId == viewerUserId)) &&
                activeDispatch.Status is LockerDispatchStatus.EnRoute or LockerDispatchStatus.OnSite)
            {
                actions.Add("complete_dispatch");
            }
        }

        return actions;
    }

    private static string ComputeNextActionLabel(
        Incident incident,
        Guid viewerUserId,
        string viewerRole,
        MaintenanceRequest? linkedMaintenance,
        IReadOnlyList<string> allowedActions,
        LockerDispatch? activeLockerDispatch)
    {
        if (incident.Status == IncidentStatus.Resolved)
        {
            return "Sự cố đã được giải quyết.";
        }
        if (incident.Status == IncidentStatus.Escalated)
        {
            if (allowedActions.Contains("acknowledge"))
            {
                return "Sự cố tự động chuyển cấp do quá hạn. Bạn có thể tiếp nhận xử lý.";
            }
            return viewerRole == nameof(UserRole.Administrator)
                ? "Sự cố đang chuyển cấp — Admin kiểm tra và xử lý hoặc trả về Đang xử lý."
                : "Sự cố đã chuyển cấp lên Admin xử lý.";
        }
        bool hasOpenMaintenance = linkedMaintenance is not null &&
            linkedMaintenance.Status is MaintenanceStatus.Open or MaintenanceStatus.InProgress;
        if (incident.WorkflowStage == IncidentWorkflowStage.WaitingMaintenance || hasOpenMaintenance)
        {
            return linkedMaintenance is not null
                ? $"Đang chờ hoàn tất phiếu bảo trì #{linkedMaintenance.Id.ToString("N")[..8].ToUpperInvariant()}."
                : "Đang chờ hoàn tất phiếu bảo trì.";
        }

        LockerDispatch? activeDispatch = activeLockerDispatch is not null &&
            activeLockerDispatch.Status is LockerDispatchStatus.Queued or LockerDispatchStatus.EnRoute or LockerDispatchStatus.OnSite
            ? activeLockerDispatch
            : null;
        bool isAttachedToActiveDispatch = activeDispatch is not null && incident.LockerDispatchId == activeDispatch.Id;

        if (activeDispatch is not null && isAttachedToActiveDispatch)
        {
            string? dispatchAssignee = activeDispatch.OperatorUser is not null
                ? GetUserName(activeDispatch.OperatorUser)
                : null;
            return activeDispatch.Status switch
            {
                LockerDispatchStatus.Queued when incident.Status == IncidentStatus.Open =>
                    "Tiếp nhận sự cố trước khi bắt đầu đến tủ.",
                LockerDispatchStatus.Queued when !activeDispatch.OperatorUserId.HasValue =>
                    viewerRole == nameof(UserRole.Administrator)
                        ? "Chờ tới tủ — Operator phụ trách tủ có thể bấm Bắt đầu đến tủ hoặc Admin giao chuyến."
                        : "Chờ tới tủ — bấm Bắt đầu đến tủ và chọn thời gian dự kiến khi xuất phát.",
                LockerDispatchStatus.Queued when activeDispatch.OperatorUserId == viewerUserId =>
                    "Chuyến đã giao cho bạn — bấm Bắt đầu đến tủ và chọn thời gian dự kiến khi xuất phát.",
                LockerDispatchStatus.Queued =>
                    dispatchAssignee is not null
                        ? $"Chuyến đã giao cho {dispatchAssignee} — chờ xuất phát đến tủ."
                        : "Chuyến đã được giao cho nhân viên vận hành khác — chờ xuất phát đến tủ.",
                LockerDispatchStatus.EnRoute when allowedActions.Contains("arrive_dispatch") =>
                    "Đang di chuyển tới tủ — bấm Xác nhận đã tới tủ khi có mặt.",
                LockerDispatchStatus.EnRoute =>
                    $"{dispatchAssignee ?? "Nhân viên vận hành"} đang di chuyển tới tủ.",
                LockerDispatchStatus.OnSite when incident.Status == IncidentStatus.Open =>
                    activeDispatch.OperatorUserId == viewerUserId
                        ? "Đã tới tủ — bấm Tiếp nhận để kiểm tra và ghi kết quả sự cố."
                        : $"{dispatchAssignee ?? "Nhân viên vận hành"} đã có mặt tại tủ — cần tiếp nhận và ghi kết quả sự cố.",
                LockerDispatchStatus.OnSite when activeDispatch.OperatorUserId == viewerUserId =>
                    "Đã tới tủ — kiểm tra và ghi kết quả từng sự cố.",
                LockerDispatchStatus.OnSite =>
                    $"{dispatchAssignee ?? "Nhân viên vận hành"} đã có mặt tại tủ — đang kiểm tra và chờ ghi kết quả sự cố.",
                _ => "Tiếp tục xử lý và ghi kết quả."
            };
        }

        if (incident.Status == IncidentStatus.Investigating &&
            activeDispatch is not null &&
            activeDispatch.Status == LockerDispatchStatus.Queued &&
            activeDispatch.OperatorUserId.HasValue &&
            activeDispatch.OperatorUserId != viewerUserId)
        {
            string queuedAssignee = activeDispatch.OperatorUser is not null
                ? GetUserName(activeDispatch.OperatorUser)
                : "nhân viên vận hành khác";
            return $"Tủ đang có chuyến chờ giao cho {queuedAssignee} — chưa thể tự xuất phát cho sự cố này.";
        }
        if (incident.Status == IncidentStatus.Open)
        {
            return "Tiếp nhận sự cố và kiểm tra thông tin liên quan.";
        }
        return incident.HandlingMode == IncidentHandlingMode.RemoteThenOnSite
            ? "Thử xử lý từ xa theo hướng dẫn; nếu cần kiểm tra trực tiếp, bấm Bắt đầu đến tủ."
            : "Xử lý theo hướng dẫn và ghi nhận kết quả.";
    }

    private static LockerDispatchQueueItemResponse MapDispatchQueueItem(
        LockerDispatch dispatch,
        SlaPolicyContext slaContext,
        DateTimeOffset now)
    {
        List<Incident> activeIncidents = dispatch.Incidents
            .Where(i => i.Status != IncidentStatus.Resolved)
            .OrderBy(i => PriorityRank(IncidentSlaService.GetPriority(i.Type).ToString()))
            .ThenBy(i => i.CreatedAt)
            .ToList();

        List<LockerDispatchIncidentItemDto> mappedIncidents = activeIncidents.Select(i =>
        {
            IncidentPriority priority = IncidentSlaService.GetPriority(i.Type);
            var (dueAt, isOverdue) = ComputeSlaDue(
                i.Type, i.Status, i.CreatedAt, i.AcknowledgedAt, i.AssignedOperatorUserId, slaContext, now);
            return new LockerDispatchIncidentItemDto(
                i.Id,
                string.IsNullOrEmpty(i.ReferenceCode) ? MakeReferenceCode(i.Id) : i.ReferenceCode,
                i.Type,
                i.Category ?? IncidentPlaybookCatalog.InferFromType(i.Type).Category,
                priority.ToString(),
                i.Status,
                i.WorkflowStage,
                i.Source,
                i.Title,
                i.LockerCompartment?.Code,
                i.CreatedAt,
                dueAt,
                isOverdue);
        }).ToList();

        string highestPriority = mappedIncidents.Count > 0
            ? mappedIncidents.OrderBy(i => PriorityRank(i.Priority)).First().Priority
            : "Medium";
        DateTimeOffset? earliestDue = mappedIncidents
            .Where(i => i.DueAt.HasValue)
            .Select(i => i.DueAt)
            .OrderBy(d => d)
            .FirstOrDefault();
        bool anyOverdue = mappedIncidents.Any(i => i.IsOverdue);
        int affectedResidents = activeIncidents
            .Where(i => i.ReporterUserId.HasValue)
            .Select(i => i.ReporterUserId!.Value)
            .Distinct()
            .Count();
        if (affectedResidents == 0)
        {
            affectedResidents = activeIncidents.Count;
        }

        return new LockerDispatchQueueItemResponse(
            dispatch.Id,
            dispatch.LockerId,
            dispatch.Locker.Code,
            dispatch.Locker.Address,
            dispatch.Locker.ConnectionStatus,
            dispatch.Locker.OperationalStatus,
            dispatch.Status,
            dispatch.OperatorUserId,
            dispatch.OperatorUser is null ? null : GetUserName(dispatch.OperatorUser),
            dispatch.EstimatedMinutes,
            dispatch.EstimatedArrivalAt,
            dispatch.DepartedAt,
            dispatch.ArrivedAt,
            dispatch.CompletedAt,
            dispatch.Notes,
            highestPriority,
            earliestDue,
            anyOverdue,
            mappedIncidents.Count,
            affectedResidents,
            dispatch.CreatedAt,
            dispatch.UpdatedAt,
            mappedIncidents,
            dispatch.Version,
            dispatch.AssignedByUserId,
            dispatch.AssignedAt);
    }

    private sealed record SlaPolicyContext(SystemPolicy? Policy, IncidentSlaOptions Options);

    private async Task<SlaPolicyContext> LoadSlaContextAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        IncidentSlaOptions opts = slaOptions?.Value ?? new IncidentSlaOptions();
        SystemPolicy? policy = await dbContext.SystemPolicies.AsNoTracking()
            .SingleOrDefaultAsync(item => item.IsActive && item.EffectiveFrom <= now && (item.EffectiveTo == null || now < item.EffectiveTo), cancellationToken);
        return new SlaPolicyContext(policy, opts);
    }

    private static (DateTimeOffset? DueAt, bool IsOverdue) ComputeSlaDue(
        string type,
        IncidentStatus status,
        DateTimeOffset createdAt,
        DateTimeOffset? acknowledgedAt,
        Guid? assignedOperatorUserId,
        SlaPolicyContext context,
        DateTimeOffset now)
    {
        if (status == IncidentStatus.Resolved || !context.Options.Enabled)
        {
            return (null, false);
        }

        IncidentPriority priority = IncidentSlaService.GetPriority(type);
        SlaTargets targets = IncidentSlaService.TargetsFor(priority, context.Policy, context.Options);
        bool awaitingAck = status == IncidentStatus.Open && acknowledgedAt is null;
        int minutes = awaitingAck ? targets.AcknowledgeMinutes : targets.ResolveMinutes;
        DateTimeOffset dueAt = createdAt.AddMinutes(minutes);
        return (dueAt, dueAt <= now);
    }

    private static int DispatchStatusRank(LockerDispatchStatus status) => status switch
    {
        LockerDispatchStatus.OnSite => 0,
        LockerDispatchStatus.EnRoute => 1,
        LockerDispatchStatus.Queued => 2,
        LockerDispatchStatus.Completed => 3,
        _ => 4
    };

    private static int PriorityRank(string priority) => priority switch
    {
        "Critical" => 0,
        "High" => 1,
        "Medium" => 2,
        _ => 3
    };

    private static string MakeReferenceCode(Guid id) => $"INC-{id.ToString("N")[..8].ToUpperInvariant()}";

    private static bool IsValidTransition(IncidentStatus current, IncidentStatus next, string role) =>
        current switch
        {
            IncidentStatus.Open => next is IncidentStatus.Investigating or IncidentStatus.Escalated,
            IncidentStatus.Investigating => next is IncidentStatus.Resolved or IncidentStatus.Escalated,
            IncidentStatus.Escalated when role == nameof(UserRole.Administrator) =>
                next is IncidentStatus.Investigating or IncidentStatus.Resolved,
            _ => false
        };

    private void AddResidentInAppAndPush(
        Guid userId,
        Incident incident,
        string type,
        string title,
        string message,
        DateTimeOffset now,
        List<Guid> pushIds) =>
        AddResidentInAppAndPushStatic(dbContext, userId, incident, type, title, message, now, pushIds);

    private static void AddResidentInAppAndPushStatic(
        ApplicationDbContext dbContext,
        Guid userId,
        Incident incident,
        string type,
        string title,
        string message,
        DateTimeOffset now,
        List<Guid> pushIds)
    {
        dbContext.Notifications.Add(CreateNotification(userId, incident, type, title, message, now));
        Notification push = new()
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            IncidentId = incident.Id,
            ParcelId = incident.ParcelId,
            PaymentTransactionId = incident.PaymentTransactionId,
            Type = type,
            Channel = NotificationChannel.Push,
            Title = title,
            Message = message,
            DeliveryStatus = NotificationDeliveryStatus.Pending,
            CreatedAt = now
        };
        dbContext.Notifications.Add(push);
        pushIds.Add(push.Id);
    }

    private async Task SendPushBatchAsync(List<Guid> pushIds, CancellationToken cancellationToken)
    {
        if (pushNotificationService is null || pushIds.Count == 0) return;
        foreach (Guid id in pushIds)
        {
            await pushNotificationService.TrySendAsync(id, cancellationToken);
        }
    }

    private static Notification CreateNotification(
        Guid userId,
        Incident incident,
        string type,
        string title,
        string message,
        DateTimeOffset now) => new()
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            IncidentId = incident.Id,
            ParcelId = incident.ParcelId,
            PaymentTransactionId = incident.PaymentTransactionId,
            Type = type,
            Channel = NotificationChannel.InApp,
            Title = title,
            Message = message,
            DeliveryStatus = NotificationDeliveryStatus.Sent,
            SentAt = now,
            CreatedAt = now
        };

    private async Task PublishAsync(Incident incident, CancellationToken cancellationToken)
    {
        if (realtimeNotifier is null) return;
        RealtimeEvent message = new("IncidentUpdated", incident.Id, incident.LockerId,
            incident.Status.ToString(), incident.Title, incident.UpdatedAt);
        if (incident.LockerId.HasValue)
            await realtimeNotifier.PublishToLockerAsync(incident.LockerId.Value, message, cancellationToken);
        if (incident.ReporterUserId.HasValue)
            await realtimeNotifier.PublishToUserAsync(incident.ReporterUserId.Value, message, cancellationToken);
    }

    private async Task PublishDispatchAndIncidentsAsync(
        LockerDispatch dispatch,
        IReadOnlyCollection<Incident> affected,
        CancellationToken cancellationToken)
    {
        if (realtimeNotifier is null) return;
        RealtimeEvent dispatchEvent = new("IncidentUpdated", dispatch.Id, dispatch.LockerId,
            dispatch.Status.ToString(), $"Dispatch {dispatch.Locker.Code}: {dispatch.Status}", dispatch.UpdatedAt);
        await realtimeNotifier.PublishToLockerAsync(dispatch.LockerId, dispatchEvent, cancellationToken);
        foreach (Incident incident in affected)
        {
            await PublishAsync(incident, cancellationToken);
        }
    }

    private static string GetUserName(User user) =>
        user.ResidentProfile?.FullName ?? user.PhoneNumber ?? user.Email ?? user.Id.ToString();

    private static string RequireValue(string? value, string parameterName, int maxLength) =>
        NormalizeOptional(value, parameterName, maxLength)
        ?? throw BadRequestException.For(parameterName, $"{parameterName} is required.");

    private static string? NormalizeOptional(string? value, string parameterName, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        string trimmed = value.Trim();
        if (trimmed.Length > maxLength)
        {
            throw BadRequestException.For(parameterName, $"{parameterName} must not exceed {maxLength} characters.");
        }
        return trimmed;
    }

    private static string? ValidateOptionalUrl(string? value)
    {
        string? url = NormalizeOptional(value, "EvidenceUrl", 2048);
        if (url is not null &&
            (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
             (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
        {
            throw BadRequestException.For("evidenceUrl", "EvidenceUrl must be an absolute HTTP or HTTPS URL.");
        }
        return url;
    }
}
