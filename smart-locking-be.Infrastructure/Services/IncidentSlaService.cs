using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using smart_locking_be.Application.DTOs.Notifications;
using smart_locking_be.Application.Interfaces.Services;
using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure.Options;
using smart_locking_be.Infrastructure.Persistence;

namespace smart_locking_be.Infrastructure.Services;

public sealed record IncidentSlaRunResult(int Warned, int Escalated);

/// <summary>
/// SLA Escalation Monitor (SRS NSF-10, UC-16): cảnh báo ở 80% hạn và tự escalate incident quá hạn lên Administrator.
/// Mỗi incident chỉ bị escalate một lần: Status chuyển sang Escalated nên các lần chạy sau bỏ qua.
/// </summary>
public sealed class IncidentSlaService(
    ApplicationDbContext dbContext,
    IOptions<IncidentSlaOptions> options,
    TimeProvider timeProvider,
    IOperationsRealtimeNotifier? realtimeNotifier = null)
{
    internal const string AcknowledgeWarningType = "IncidentSlaAcknowledgeWarning";
    internal const string ResolveWarningType = "IncidentSlaResolveWarning";

    public static IncidentPriority GetPriority(string type) => type.ToLowerInvariant() switch
    {
        "locker" => IncidentPriority.Critical,
        "compartment" or "payment" or "retrieval" => IncidentPriority.High,
        "other" => IncidentPriority.Low,
        _ => IncidentPriority.Medium
    };

    public static SlaTargets TargetsFor(IncidentPriority priority, SystemPolicy? policy, IncidentSlaOptions defaults) =>
        policy is null ? defaults.For(priority) : priority switch
        {
            IncidentPriority.Critical => new() { AcknowledgeMinutes = policy.IncidentCriticalAcknowledgeMinutes, ResolveMinutes = policy.IncidentCriticalResolveMinutes },
            IncidentPriority.High => new() { AcknowledgeMinutes = policy.IncidentHighAcknowledgeMinutes, ResolveMinutes = policy.IncidentHighResolveMinutes },
            IncidentPriority.Low => new() { AcknowledgeMinutes = policy.IncidentLowAcknowledgeMinutes, ResolveMinutes = policy.IncidentLowResolveMinutes },
            _ => new() { AcknowledgeMinutes = policy.IncidentMediumAcknowledgeMinutes, ResolveMinutes = policy.IncidentMediumResolveMinutes }
        };

    public async Task<IncidentSlaRunResult> RunAsync(CancellationToken cancellationToken = default)
    {
        IncidentSlaOptions settings = options.Value;
        if (!settings.Enabled)
        {
            return new IncidentSlaRunResult(0, 0);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        double warningFraction = Math.Clamp(settings.WarningPercent, 1, 99) / 100d;
        var openCandidates = await dbContext.Incidents
            .AsNoTracking()
            .Where(incident => incident.Status == IncidentStatus.Open || incident.Status == IncidentStatus.Investigating)
            .Select(incident => new { incident.Id, incident.LockerId })
            .ToListAsync(cancellationToken);

        int warned = 0;
        int escalated = 0;
        foreach (var candidate in openCandidates)
        {
            Incident? publishedEscalation = null;
            await using var tx = dbContext.Database.IsRelational() && dbContext.Database.CurrentTransaction is null
                ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
                : null;
            if (candidate.LockerId.HasValue && dbContext.Database.IsRelational())
            {
                await LockerAvailability.LockScopeAsync(dbContext, candidate.LockerId.Value, cancellationToken);
            }

            Incident? incident = await dbContext.Incidents
                .SingleOrDefaultAsync(item => item.Id == candidate.Id, cancellationToken);
            if (incident is null)
            {
                if (tx is not null) await tx.CommitAsync(cancellationToken);
                continue;
            }
            if (dbContext.Database.IsRelational())
            {
                await dbContext.Entry(incident).ReloadAsync(cancellationToken);
            }
            if (incident.Status is not (IncidentStatus.Open or IncidentStatus.Investigating))
            {
                if (tx is not null) await tx.CommitAsync(cancellationToken);
                continue;
            }

            SystemPolicy? policy = await dbContext.SystemPolicies.AsNoTracking().SingleOrDefaultAsync(item => item.IsActive &&
                item.EffectiveFrom <= now && (item.EffectiveTo == null || now < item.EffectiveTo), cancellationToken);
            IncidentPriority priority = GetPriority(incident.Type);
            SlaTargets targets = TargetsFor(priority, policy, settings);
            TimeSpan sinceCreated = now - incident.CreatedAt;
            TimeSpan acknowledgeLimit = TimeSpan.FromMinutes(targets.AcknowledgeMinutes);
            TimeSpan resolveLimit = TimeSpan.FromMinutes(targets.ResolveMinutes);
            bool awaitingAcknowledge = incident.Status == IncidentStatus.Open && incident.AcknowledgedAt is null;

            string? breach = null;
            if (awaitingAcknowledge && sinceCreated >= acknowledgeLimit)
            {
                breach = $"Quá hạn tiếp nhận {targets.AcknowledgeMinutes} phút (mức {priority})";
            }
            else if (sinceCreated >= resolveLimit)
            {
                breach = $"Quá hạn giải quyết {targets.ResolveMinutes} phút (mức {priority})";
            }

            if (breach is not null)
            {
                await EscalateUnderLockAsync(incident, breach, now, cancellationToken);
                escalated++;
                publishedEscalation = incident;
            }
            else if (awaitingAcknowledge && sinceCreated >= acknowledgeLimit * warningFraction &&
                     await WarnAsync(incident, AcknowledgeWarningType,
                         $"Sự cố '{incident.Title}' sắp quá hạn tiếp nhận ({priority}).", now, cancellationToken))
            {
                warned++;
            }
            else if (sinceCreated >= resolveLimit * warningFraction &&
                     await WarnAsync(incident, ResolveWarningType,
                         $"Sự cố '{incident.Title}' sắp quá hạn giải quyết ({priority}).", now, cancellationToken))
            {
                warned++;
            }

            if (tx is not null) await tx.CommitAsync(cancellationToken);
            if (publishedEscalation is not null)
            {
                await PublishAsync(publishedEscalation, cancellationToken);
            }
        }

        return new IncidentSlaRunResult(warned, escalated);
    }

    private async Task EscalateUnderLockAsync(Incident incident, string reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        IncidentStatus previous = incident.Status;
        incident.Status = IncidentStatus.Escalated;
        incident.WorkflowStage = IncidentWorkflowStage.EscalatedToAdmin;
        incident.EscalatedAt = now;
        incident.UpdatedAt = now;
        dbContext.IncidentActions.Add(new IncidentAction
        {
            Id = Guid.NewGuid(),
            IncidentId = incident.Id,
            ActionByUserId = null,
            ActionType = "StatusChanged",
            FromStatus = previous,
            ToStatus = IncidentStatus.Escalated,
            Notes = $"Tự động chuyển cấp xử lý: {reason}",
            CreatedAt = now,
            IsPublic = false
        });
        dbContext.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            ActorUserId = null,
            Action = "Incident.SlaEscalated",
            EntityType = nameof(Incident),
            EntityId = incident.Id,
            Result = AuditLogResult.Succeeded,
            Details = reason,
            OccurredAt = now
        });

        List<Guid> administratorIds = await dbContext.Users
            .Where(user => user.Role == UserRole.Administrator && user.Status == UserStatus.Active)
            .Select(user => user.Id)
            .ToListAsync(cancellationToken);
        foreach (Guid administratorId in administratorIds)
        {
            dbContext.Notifications.Add(CreateNotification(administratorId, incident, "IncidentEscalated",
                "Sự cố quá hạn xử lý", $"{incident.Title}. {reason}.", now));
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        if (incident.LockerDispatchId.HasValue)
        {
            await IncidentService.CompleteDispatchIfFinishedAsync(dbContext, incident.LockerDispatchId.Value, now, cancellationToken);
            await dbContext.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>Gửi cảnh báo sớm một lần cho mỗi mốc; trả false nếu đã gửi hoặc không có ai để báo.</summary>
    private async Task<bool> WarnAsync(Incident incident, string type, string message, DateTimeOffset now, CancellationToken cancellationToken)
    {
        bool alreadyWarned = await dbContext.Notifications.AnyAsync(
            item => item.IncidentId == incident.Id && item.Type == type, cancellationToken);
        if (alreadyWarned)
        {
            return false;
        }

        List<Guid> recipients = [];
        if (incident.LockerId.HasValue)
        {
            recipients = await dbContext.EffectiveOperatorAssignments(timeProvider.GetUtcNow())
                .Where(assignment => assignment.LockerId == incident.LockerId && assignment.RevokedAt == null)
                .Select(assignment => assignment.OperatorUserId)
                .Distinct()
                .ToListAsync(cancellationToken);
        }

        if (recipients.Count == 0)
        {
            recipients = await dbContext.Users
                .Where(user => user.Role == UserRole.Administrator && user.Status == UserStatus.Active)
                .Select(user => user.Id)
                .ToListAsync(cancellationToken);
        }

        if (recipients.Count == 0)
        {
            return false;
        }

        foreach (Guid recipient in recipients)
        {
            dbContext.Notifications.Add(CreateNotification(recipient, incident, type, "Sự cố sắp quá hạn", message, now));
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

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

    private static Notification CreateNotification(
        Guid userId, Incident incident, string type, string title, string message, DateTimeOffset now) => new()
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
}
