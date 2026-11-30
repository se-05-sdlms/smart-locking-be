using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using smart_locking_be.Application.DTOs.Common;
using smart_locking_be.Application.DTOs.Notifications;
using smart_locking_be.Application.DTOs.Operations;
using smart_locking_be.Application.Interfaces.Services;
using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure.Persistence;

namespace smart_locking_be.Infrastructure.Services;

public sealed class MaintenanceService(ApplicationDbContext dbContext, TimeProvider timeProvider,
    IOperationsRealtimeNotifier? realtimeNotifier = null,
    IPushNotificationService? pushNotificationService = null) : IMaintenanceService
{
    public async Task<PagedResult<MaintenanceResponse>> GetAsync(
        Guid userId, string role, Guid? lockerId = null, Guid? compartmentId = null,
        MaintenanceStatus? status = null, MaintenancePriority? priority = null,
        DateTimeOffset? from = null, DateTimeOffset? to = null,
        CancellationToken cancellationToken = default, int pageNumber = 1, int pageSize = 20)
    {
        if (status.HasValue && !Enum.IsDefined(status.Value))
            throw BadRequestException.For("status", "Maintenance status is invalid.");
        if (priority.HasValue && !Enum.IsDefined(priority.Value))
            throw BadRequestException.For("priority", "Maintenance priority is invalid.");
        if (from.HasValue && to.HasValue && to <= from)
            throw BadRequestException.For("to", "The end must be after the start.");
        IQueryable<MaintenanceRequest> query = Scope(userId, role)
            .Include(item => item.Locker)
            .Include(item => item.LockerCompartment);
        if (lockerId.HasValue) query = query.Where(item => item.LockerId == lockerId);
        if (compartmentId.HasValue) query = query.Where(item => item.LockerCompartmentId == compartmentId);
        if (status.HasValue) query = query.Where(item => item.Status == status);
        if (priority.HasValue) query = query.Where(item => item.Priority == priority);
        if (from.HasValue) query = query.Where(item => item.CreatedAt >= from);
        if (to.HasValue) query = query.Where(item => item.CreatedAt < to);
        pageNumber = Math.Max(pageNumber, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);
        int totalCount = await query.CountAsync(cancellationToken);
        MaintenanceResponse[] items = (await query.OrderByDescending(item => item.UpdatedAt)
            .Skip((pageNumber - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken))
            .Select(Map).ToArray();
        return new PagedResult<MaintenanceResponse>(items, totalCount, pageNumber, pageSize);
    }

    public async Task<MaintenanceDetailResponse> GetByIdAsync(
        Guid userId, string role, Guid id, CancellationToken cancellationToken = default)
    {
        MaintenanceRequest item = await Scope(userId, role)
            .Include(candidate => candidate.Locker)
            .Include(candidate => candidate.LockerCompartment)
            .Include(candidate => candidate.Activities)
            .SingleOrDefaultAsync(candidate => candidate.Id == id, cancellationToken)
            ?? throw new NotFoundException(MaintenanceErrorCodes.NotFound, "Maintenance request not found.");
        return new MaintenanceDetailResponse(Map(item), item.Activities
            .OrderBy(activity => activity.CreatedAt)
            .Select(activity => new MaintenanceActivityResponse(
                activity.Id, activity.ActionByUserId, activity.ActionType,
                activity.FromStatus, activity.ToStatus, activity.Notes, activity.CreatedAt))
            .ToList());
    }

    public async Task<MaintenanceResponse> CreateAsync(Guid userId, string role, CreateMaintenanceRequest request, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(request.Priority))
            throw BadRequestException.For("priority", "Maintenance priority is invalid.");
        if (string.IsNullOrWhiteSpace(request.Description))
            throw BadRequestException.For("description", "Maintenance description is required.");

        await using IDbContextTransaction? transaction = dbContext.Database.IsRelational() && dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken) : null;
        await LockerAvailability.LockScopeAsync(dbContext, request.LockerId, cancellationToken);
        await EnsureAccessAsync(userId, role, request.LockerId, cancellationToken);
        if (!await dbContext.Lockers.AnyAsync(item => item.Id == request.LockerId, cancellationToken))
            throw new NotFoundException(LockerErrorCodes.NotFound, "Locker not found.");
        if (request.CompartmentId.HasValue && !await dbContext.LockerCompartments.AnyAsync(
            item => item.Id == request.CompartmentId && item.LockerId == request.LockerId,
            cancellationToken))
            throw new NotFoundException(LockerErrorCodes.InvalidCompartment, "Locker compartment not found.");
        if (request.IncidentId.HasValue && !await dbContext.Incidents.AsNoTracking().AnyAsync(item =>
            item.Id == request.IncidentId && item.LockerId == request.LockerId &&
            item.LockerCompartmentId == request.CompartmentId, cancellationToken))
            throw new BadRequestException(MaintenanceErrorCodes.InvalidRequest, "Incident does not match the locker or compartment under maintenance.");
        DateTimeOffset now = timeProvider.GetUtcNow();
        MaintenanceRequest entity = new()
        {
            Id = Guid.NewGuid(),
            LockerId = request.LockerId,
            LockerCompartmentId = request.CompartmentId,
            CreatedByUserId = userId,
            IncidentId = request.IncidentId,
            Priority = request.Priority,
            Status = MaintenanceStatus.Open,
            Description = request.Description.Trim(),
            CreatedAt = now,
            UpdatedAt = now
        };
        entity.Activities.Add(new MaintenanceActivity
        {
            Id = Guid.NewGuid(),
            ActionByUserId = userId,
            ActionType = "Created",
            ToStatus = MaintenanceStatus.Open,
            CreatedAt = now
        });
        dbContext.MaintenanceRequests.Add(entity);
        if (request.IncidentId.HasValue)
        {
            Incident? linkedIncident = await dbContext.Incidents.SingleOrDefaultAsync(i => i.Id == request.IncidentId.Value, cancellationToken);
            if (linkedIncident is not null && dbContext.Database.IsRelational())
            {
                await dbContext.Entry(linkedIncident).ReloadAsync(cancellationToken);
            }
            if (linkedIncident is null || linkedIncident.Status == IncidentStatus.Resolved)
            {
                throw new ConflictException(IncidentErrorCodes.InvalidState, "Cannot link a maintenance request to a resolved incident.");
            }
            if (linkedIncident.Status == IncidentStatus.Escalated && role != nameof(UserRole.Administrator))
            {
                throw new ForbiddenException(IncidentErrorCodes.AccessDenied, "Escalated incidents can only be updated by an administrator.");
            }
            IncidentStatus prev = linkedIncident.Status;
            if (linkedIncident.Status == IncidentStatus.Open)
            {
                linkedIncident.Status = IncidentStatus.Investigating;
            }
            linkedIncident.AcknowledgedAt ??= now;
            linkedIncident.WorkflowStage = IncidentWorkflowStage.WaitingMaintenance;
            linkedIncident.UpdatedAt = now;
            dbContext.IncidentActions.Add(new IncidentAction
            {
                Id = Guid.NewGuid(),
                IncidentId = linkedIncident.Id,
                ActionByUserId = userId,
                ActionType = "MaintenanceCreated",
                FromStatus = prev != linkedIncident.Status ? prev : null,
                ToStatus = prev != linkedIncident.Status ? linkedIncident.Status : null,
                Notes = $"Đã tạo phiếu bảo trì kỹ thuật cho sự cố này: {entity.Description}",
                CreatedAt = now,
                IsPublic = true
            });
            AddAudit(userId, "Maintenance.Created", entity.Id, entity.Description, now);
            await dbContext.SaveChangesAsync(cancellationToken);
            if (linkedIncident.LockerDispatchId.HasValue)
            {
                await IncidentService.CompleteDispatchIfFinishedAsync(dbContext, linkedIncident.LockerDispatchId.Value, now, cancellationToken);
                await dbContext.SaveChangesAsync(cancellationToken);
            }
        }
        else
        {
            AddAudit(userId, "Maintenance.Created", entity.Id, entity.Description, now);
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        await PublishChangedAsync(entity, now, cancellationToken);
        return await LoadAsync(entity.Id, cancellationToken);
    }

    public async Task<MaintenanceResponse> UpdateAsync(Guid userId, string role, Guid id, UpdateMaintenanceRequest request, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(request.Status))
            throw BadRequestException.For("status", "Maintenance status is invalid.");
        // Read only the scope first, then acquire the parent lock before loading mutable state.
        Guid lockerId = await Scope(userId, role).Where(item => item.Id == id)
            .Select(item => (Guid?)item.LockerId).SingleOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException(MaintenanceErrorCodes.NotFound, "Maintenance request not found.");
        await using IDbContextTransaction? transaction = dbContext.Database.IsRelational() && dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken) : null;
        await LockerAvailability.LockScopeAsync(dbContext, lockerId, cancellationToken);
        MaintenanceRequest entity = await dbContext.MaintenanceRequests
            .SingleOrDefaultAsync(item => item.Id == id, cancellationToken)
            ?? throw new NotFoundException(MaintenanceErrorCodes.NotFound, "Maintenance request not found.");
        if (dbContext.Database.IsRelational()) await dbContext.Entry(entity).ReloadAsync(cancellationToken);
        await EnsureAccessAsync(userId, role, entity.LockerId, cancellationToken);
        if (entity.Status == request.Status)
            return await LoadAsync(id, cancellationToken);
        if (entity.Status is MaintenanceStatus.Closed or MaintenanceStatus.Cancelled || request.Status == MaintenanceStatus.Open)
            throw new ConflictException(MaintenanceErrorCodes.InvalidRequest, "The maintenance status transition is not allowed.");
        if (request.Status == MaintenanceStatus.Closed && string.IsNullOrWhiteSpace(request.ResolutionSummary))
            throw BadRequestException.For("result", "Maintenance result is required when closing a request.");
        if (request.Status == MaintenanceStatus.Cancelled && string.IsNullOrWhiteSpace(request.Notes))
            throw BadRequestException.For("notes", "A cancellation reason is required.");
        DateTimeOffset now = timeProvider.GetUtcNow();
        MaintenanceStatus previous = entity.Status;
        entity.Status = request.Status;
        entity.ResolutionSummary = request.ResolutionSummary?.Trim() ?? entity.ResolutionSummary;
        entity.UpdatedAt = now;
        entity.ClosedAt = request.Status == MaintenanceStatus.Closed ? now : null;
        dbContext.MaintenanceActivities.Add(new MaintenanceActivity
        {
            Id = Guid.NewGuid(),
            MaintenanceRequestId = id,
            ActionByUserId = userId,
            ActionType = "StatusChanged",
            FromStatus = previous,
            ToStatus = request.Status,
            Notes = request.Notes?.Trim(),
            CreatedAt = now
        });
        AddAudit(userId, "Maintenance.StatusChanged", id, $"{previous} -> {request.Status}", now);
        List<Guid> pushIds = [];
        Incident? syncedIncident = null;
        if (entity.IncidentId.HasValue && request.Status is MaintenanceStatus.Closed or MaintenanceStatus.Cancelled)
        {
            bool hasOtherOpenMaintenance = await dbContext.MaintenanceRequests.AnyAsync(
                m => m.IncidentId == entity.IncidentId.Value &&
                     m.Id != entity.Id &&
                     (m.Status == MaintenanceStatus.Open || m.Status == MaintenanceStatus.InProgress),
                cancellationToken);
            Incident? linkedIncident = hasOtherOpenMaintenance
                ? null
                : await dbContext.Incidents.SingleOrDefaultAsync(i => i.Id == entity.IncidentId.Value, cancellationToken);
            if (linkedIncident is not null &&
                linkedIncident.Status != IncidentStatus.Resolved &&
                linkedIncident.Status != IncidentStatus.Escalated &&
                linkedIncident.WorkflowStage == IncidentWorkflowStage.WaitingMaintenance)
            {
                // Persist closed/cancelled maintenance status under locker lock before sync queries MaintenanceRequests.
                await dbContext.SaveChangesAsync(cancellationToken);

                LockerDispatch? attachedDispatch = linkedIncident.LockerDispatchId.HasValue
                    ? await dbContext.LockerDispatches.SingleOrDefaultAsync(
                        d => d.Id == linkedIncident.LockerDispatchId.Value,
                        cancellationToken)
                    : null;
                bool hadActiveDispatchLink = attachedDispatch is not null &&
                    attachedDispatch.Status is LockerDispatchStatus.Queued or LockerDispatchStatus.EnRoute or LockerDispatchStatus.OnSite;
                if (!hadActiveDispatchLink && linkedIncident.LockerDispatchId.HasValue)
                {
                    // Clear stale terminal dispatch FK so post-maintenance triage uses only active locker dispatch state.
                    linkedIncident.LockerDispatchId = null;
                    linkedIncident.LockerDispatch = null;
                }

                linkedIncident.WorkflowStage = linkedIncident.RequiresSiteVisit
                    ? IncidentWorkflowStage.QueuedForSiteVisit
                    : IncidentWorkflowStage.Acknowledged;
                linkedIncident.UpdatedAt = now;

                dbContext.IncidentActions.Add(new IncidentAction
                {
                    Id = Guid.NewGuid(),
                    IncidentId = linkedIncident.Id,
                    ActionByUserId = userId,
                    ActionType = request.Status == MaintenanceStatus.Closed ? "MaintenanceClosed" : "MaintenanceCancelled",
                    Notes = request.Status == MaintenanceStatus.Closed
                        ? $"Phiếu bảo trì đã đóng ({entity.ResolutionSummary}). Vui lòng kiểm tra và đóng sự cố."
                        : $"Phiếu bảo trì đã hủy ({request.Notes?.Trim()}). Vui lòng xác định hướng xử lý tiếp theo.",
                    CreatedAt = now,
                    IsPublic = true
                });

                LockerDispatch? lockerActiveDispatch = await dbContext.LockerDispatches
                    .Include(d => d.OperatorUser)
                        .ThenInclude(u => u!.ResidentProfile)
                    .Where(d => d.LockerId == entity.LockerId &&
                                (d.Status == LockerDispatchStatus.Queued ||
                                 d.Status == LockerDispatchStatus.EnRoute ||
                                 d.Status == LockerDispatchStatus.OnSite))
                    .OrderByDescending(d => d.Status)
                    .ThenBy(d => d.CreatedAt)
                    .FirstOrDefaultAsync(cancellationToken);

                if (lockerActiveDispatch is not null &&
                    linkedIncident.Status == IncidentStatus.Investigating &&
                    (hadActiveDispatchLink || linkedIncident.RequiresSiteVisit))
                {
                    Locker locker = await dbContext.Lockers.SingleAsync(l => l.Id == entity.LockerId, cancellationToken);
                    await IncidentService.AttachOrCreateDispatchCoreAsync(
                        dbContext,
                        linkedIncident,
                        locker,
                        now,
                        pushIds,
                        notifyReporter: true,
                        cancellationToken);
                }

                syncedIncident = linkedIncident;
            }
        }
        await dbContext.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        if (pushNotificationService is not null)
        {
            foreach (Guid pushId in pushIds)
            {
                await pushNotificationService.TrySendAsync(pushId, cancellationToken);
            }
        }
        if (syncedIncident is not null && realtimeNotifier is not null)
        {
            RealtimeEvent incidentEvent = new(
                "IncidentUpdated",
                syncedIncident.Id,
                syncedIncident.LockerId,
                syncedIncident.Status.ToString(),
                syncedIncident.Title,
                syncedIncident.UpdatedAt);
            if (syncedIncident.LockerId.HasValue)
            {
                await realtimeNotifier.PublishToLockerAsync(syncedIncident.LockerId.Value, incidentEvent, cancellationToken);
            }
            if (syncedIncident.ReporterUserId.HasValue)
            {
                await realtimeNotifier.PublishToUserAsync(syncedIncident.ReporterUserId.Value, incidentEvent, cancellationToken);
            }
        }
        await PublishChangedAsync(entity, now, cancellationToken);
        return await LoadAsync(id, cancellationToken);
    }

    private IQueryable<MaintenanceRequest> Scope(Guid userId, string role)
    {
        var assignments = dbContext.EffectiveOperatorAssignments(timeProvider.GetUtcNow());
        return role switch
        {
            nameof(UserRole.Administrator) => dbContext.MaintenanceRequests,
            nameof(UserRole.LockerOperator) => dbContext.MaintenanceRequests.Where(item =>
                assignments.Any(assignment =>
                    assignment.OperatorUserId == userId && assignment.LockerId == item.LockerId && assignment.RevokedAt == null)),
            _ => throw new ForbiddenException(LockerErrorCodes.AccessDenied, "Locker is outside your operational scope.")
        };
    }

    private async Task EnsureAccessAsync(Guid userId, string role, Guid lockerId, CancellationToken cancellationToken)
    {
        if (role == nameof(UserRole.Administrator)) return;
        if (role != nameof(UserRole.LockerOperator) || !await dbContext.EffectiveOperatorAssignments(timeProvider.GetUtcNow()).AnyAsync(item =>
            item.OperatorUserId == userId && item.LockerId == lockerId && item.RevokedAt == null,
            cancellationToken))
            throw new ForbiddenException(LockerErrorCodes.AccessDenied, "Locker is outside your operational scope.");
    }

    private void AddAudit(Guid userId, string action, Guid id, string details, DateTimeOffset now) =>
        dbContext.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            ActorUserId = userId,
            Action = action,
            EntityType = nameof(MaintenanceRequest),
            EntityId = id,
            Result = AuditLogResult.Succeeded,
            Details = details,
            OccurredAt = now
        });

    private async Task PublishChangedAsync(MaintenanceRequest entity, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (realtimeNotifier is not null)
            await realtimeNotifier.PublishToLockerAsync(entity.LockerId,
                new RealtimeEvent("MaintenanceChanged", entity.Id, entity.LockerId, entity.Status.ToString(),
                    "Maintenance changed; refresh locker and compartment availability.", now), cancellationToken);
    }

    private async Task<MaintenanceResponse> LoadAsync(Guid id, CancellationToken cancellationToken) =>
        Map(await dbContext.MaintenanceRequests.Include(item => item.Locker)
            .Include(item => item.LockerCompartment).SingleAsync(item => item.Id == id, cancellationToken));

    private static MaintenanceResponse Map(MaintenanceRequest item) => new(
        item.Id, item.Locker.Code, item.LockerCompartment?.Code, item.Priority,
        item.Status, item.Description, item.ResolutionSummary, item.CreatedAt, item.UpdatedAt);
}
