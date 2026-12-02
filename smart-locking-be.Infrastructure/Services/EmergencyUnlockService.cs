using Microsoft.EntityFrameworkCore;
using smart_locking_be.Application.DTOs.Lockers;
using smart_locking_be.Application.DTOs.Operations;
using smart_locking_be.Application.Interfaces.Services;
using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure.Persistence;

namespace smart_locking_be.Infrastructure.Services;

public sealed class EmergencyUnlockService(
    ApplicationDbContext dbContext,
    ILockerAccessService lockerAccessService,
    TimeProvider timeProvider) : IEmergencyUnlockService
{
    public async Task<EmergencyUnlockResponse> CreateAsync(
        Guid userId,
        string role,
        EmergencyUnlockRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length < 10)
            throw BadRequestException.For("reason", "Emergency unlock reason must contain at least 10 characters.");
        await EnsureAccessAsync(userId, role, request.LockerId, cancellationToken);
        LockerCompartment compartment = await dbContext.LockerCompartments.SingleOrDefaultAsync(
            item => item.Id == request.CompartmentId && item.LockerId == request.LockerId,
            cancellationToken) ?? throw new NotFoundException(LockerErrorCodes.InvalidCompartment, "Locker compartment not found.");

        DateTimeOffset now = timeProvider.GetUtcNow();
        EmergencyUnlock entity;
        Incident? linked = null;

        await using (var unlockTx = dbContext.Database.IsRelational() && dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null)
        {
            await EmergencyUnlockLock.TryAcquireCommandSlotAsync(dbContext, compartment.Id, cancellationToken);
            await EmergencyUnlockLock.AcquireAsync(dbContext, compartment.Id, cancellationToken);

            await EnsureAccessAsync(userId, role, request.LockerId, cancellationToken);
            if (request.IncidentId.HasValue)
            {
                linked = await dbContext.Incidents.SingleOrDefaultAsync(
                    incident => incident.Id == request.IncidentId.Value &&
                                incident.LockerId == request.LockerId &&
                                incident.LockerCompartmentId == request.CompartmentId,
                    cancellationToken)
                    ?? throw new BadRequestException(IncidentErrorCodes.InvalidLink, "Incident does not match the locker or compartment being opened.");
                if (dbContext.Database.IsRelational())
                {
                    await dbContext.Entry(linked).ReloadAsync(cancellationToken);
                }
                if (linked.Status == IncidentStatus.Resolved)
                {
                    throw new ConflictException(IncidentErrorCodes.InvalidState, "Resolved incidents cannot trigger emergency unlock.");
                }
                if (linked.Status == IncidentStatus.Escalated && role != nameof(UserRole.Administrator))
                {
                    throw new ForbiddenException(IncidentErrorCodes.AccessDenied, "Escalated incidents can only be handled by an administrator.");
                }
            }

            entity = new EmergencyUnlock
            {
                Id = Guid.NewGuid(),
                OperatorUserId = userId,
                LockerId = request.LockerId,
                LockerCompartmentId = compartment.Id,
                IncidentId = request.IncidentId,
                Reason = request.Reason.Trim(),
                Result = EmergencyUnlockResult.Pending,
                RequestedAt = now
            };
            dbContext.EmergencyUnlocks.Add(entity);
            OpenLockerResponse opened = await lockerAccessService.OpenAsync(new OpenLockerRequest(
                request.LockerId, compartment.Id, userId, null, null, null,
                LockerAccessType.OperatorEmergency, LockerAccessMethod.OperatorAuthorization,
                null, "Operator Web"), cancellationToken);
            entity.Result = opened.Result == LockerAccessResult.Succeeded
                ? EmergencyUnlockResult.Succeeded
                : EmergencyUnlockResult.Failed;
            entity.CompletedAt = timeProvider.GetUtcNow();

            dbContext.AuditLogs.Add(new AuditLog
            {
                Id = Guid.NewGuid(),
                ActorUserId = userId,
                Action = "Locker.EmergencyUnlock",
                EntityType = nameof(LockerCompartment),
                EntityId = compartment.Id,
                Result = entity.Result == EmergencyUnlockResult.Succeeded
                    ? AuditLogResult.Succeeded
                    : AuditLogResult.Failed,
                Details = $"LockerId={request.LockerId}; Result={entity.Result}; Reason={entity.Reason}",
                OccurredAt = now
            });
            await dbContext.SaveChangesAsync(cancellationToken);
            if (unlockTx is not null) await unlockTx.CommitAsync(cancellationToken);
        }

        if (linked is not null)
        {
            // Run post-unlock incident/dispatch updates in a separate Locker-scoped transaction so Tx1's
            // compartment row lock never overlaps with LockScopeAsync (avoiding AB/BA deadlocks with door signals).
            await LockerAvailability.ExecuteWithLockerLockOptionalAsync(dbContext, request.LockerId, async ct =>
            {
                if (dbContext.Database.IsRelational())
                {
                    await dbContext.Entry(linked).ReloadAsync(ct);
                }
                if (linked.Status == IncidentStatus.Resolved || linked.Status == IncidentStatus.Escalated)
                {
                    return;
                }

                IncidentStatus prevStatus = linked.Status;
                if (linked.Status == IncidentStatus.Open)
                {
                    linked.Status = IncidentStatus.Investigating;
                }
                linked.AcknowledgedAt ??= now;
                linked.UpdatedAt = now;

                if (entity.Result == EmergencyUnlockResult.Succeeded)
                {
                    if (linked.WorkflowStage is IncidentWorkflowStage.Submitted or IncidentWorkflowStage.Acknowledged)
                    {
                        linked.WorkflowStage = IncidentWorkflowStage.RemoteTroubleshooting;
                    }
                    dbContext.IncidentActions.Add(new IncidentAction
                    {
                        Id = Guid.NewGuid(),
                        IncidentId = linked.Id,
                        ActionByUserId = userId,
                        ActionType = "EmergencyUnlockAttempted",
                        FromStatus = prevStatus != linked.Status ? prevStatus : null,
                        ToStatus = prevStatus != linked.Status ? linked.Status : null,
                        Notes = $"Đã gửi lệnh mở khóa khẩn cấp ngăn {compartment.Code} từ xa (Thành công).",
                        CreatedAt = now,
                        IsPublic = true
                    });
                }
                else
                {
                    linked.RequiresSiteVisit = true;
                    Locker locker = await dbContext.Lockers.SingleAsync(l => l.Id == request.LockerId, ct);
                    List<Guid> pushIds = [];
                    await IncidentService.AttachOrCreateDispatchCoreAsync(
                        dbContext,
                        linked,
                        locker,
                        now,
                        pushIds,
                        notifyReporter: false,
                        ct);

                    dbContext.IncidentActions.Add(new IncidentAction
                    {
                        Id = Guid.NewGuid(),
                        IncidentId = linked.Id,
                        ActionByUserId = userId,
                        ActionType = "SiteVisitAutoQueued",
                        FromStatus = prevStatus != linked.Status ? prevStatus : null,
                        ToStatus = prevStatus != linked.Status ? linked.Status : null,
                        Notes = $"Mở khóa khẩn cấp ngăn {compartment.Code} từ xa không thành công. Hệ thống đã chuyển sự cố vào hàng đợi tới tủ.",
                        CreatedAt = now,
                        IsPublic = true
                    });
                }

                await dbContext.SaveChangesAsync(ct);
            }, cancellationToken);
        }

        return new EmergencyUnlockResponse(entity.Id, entity.Result, compartment.Code, entity.RequestedAt);
    }

    private async Task EnsureAccessAsync(Guid userId, string role, Guid lockerId, CancellationToken cancellationToken)
    {
        if (role == nameof(UserRole.Administrator)) return;
        if (role != nameof(UserRole.LockerOperator) ||
            !await dbContext.EffectiveOperatorAssignments(timeProvider.GetUtcNow()).AnyAsync(item =>
                item.OperatorUserId == userId && item.LockerId == lockerId && item.RevokedAt == null,
                cancellationToken))
            throw new ForbiddenException(LockerErrorCodes.AccessDenied, "Locker is outside your operational scope.");
    }
}
