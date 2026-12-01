using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure.Persistence;

namespace smart_locking_be.Infrastructure.Services;

internal static class IncidentSlaEscalations
{
    internal const string AuditAction = "Incident.SlaEscalated";
    internal const string AcknowledgeBreach = "SlaAcknowledgeEscalated";
    internal const string ResolveBreach = "SlaResolveEscalated";

    internal static IQueryable<IncidentAction> Recorded(ApplicationDbContext db) =>
        db.IncidentActions.Where(action =>
            action.ToStatus == IncidentStatus.Escalated &&
            action.ActionByUserId == null &&
            (action.ActionType == AcknowledgeBreach || action.ActionType == ResolveBreach ||
             (action.ActionType == "StatusChanged" && db.AuditLogs.Any(audit =>
                 audit.EntityId == action.IncidentId && audit.EntityType == nameof(Incident) &&
                 audit.Action == AuditAction && audit.ActorUserId == null &&
                 audit.Result == AuditLogResult.Succeeded && audit.OccurredAt == action.CreatedAt))));

    internal static IQueryable<IncidentAction> Active(ApplicationDbContext db) =>
        from action in Recorded(db)
        join incident in db.Incidents on action.IncidentId equals incident.Id
        where incident.Status == IncidentStatus.Escalated && incident.EscalatedAt == action.CreatedAt &&
            !db.IncidentActions.Any(other => other.IncidentId == incident.Id && other.Id != action.Id &&
                other.ToStatus == IncidentStatus.Escalated && other.CreatedAt >= action.CreatedAt)
        select action;

    internal static IQueryable<IncidentAction> OperatorClaimable(ApplicationDbContext db, Guid operatorId) =>
        from action in Active(db)
        join incident in db.Incidents on action.IncidentId equals incident.Id
        where incident.LockerId.HasValue &&
            (incident.AssignedOperatorUserId == null || incident.AssignedOperatorUserId == operatorId ||
             !db.IncidentActions.Any(assignment => assignment.IncidentId == incident.Id &&
                 assignment.ActionType == "OperatorAssigned" && assignment.CreatedAt >= action.CreatedAt))
        select action;

    internal static string DisplayActionType(string actionType) =>
        actionType is AcknowledgeBreach or ResolveBreach ? "StatusChanged" : actionType;

    internal static DateTimeOffset After(DateTimeOffset now, DateTimeOffset? earlier)
    {
        if (earlier is not DateTimeOffset previous)
        {
            return now;
        }
        // PostgreSQL stores timestamps to microsecond precision.
        DateTimeOffset firstLaterInstant = previous.AddTicks(10);
        return firstLaterInstant > now ? firstLaterInstant : now;
    }
}
