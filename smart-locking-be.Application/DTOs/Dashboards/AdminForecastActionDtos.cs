namespace smart_locking_be.Application.DTOs.Dashboards;

public sealed record ForecastAssignedOperatorResponse(
    Guid UserId,
    string FullName);

public sealed record ForecastSuggestedActionResponse(
    string ActionType,
    string Title,
    string Description,
    int TargetCompartmentsToFree,
    DateTimeOffset? DeadlineAt,
    DateTimeOffset? LastExecutedAt,
    int? EligibleResidentCount = null,
    int? OverdueParcelCount = null,
    int? DoorOpenCompartmentCount = null,
    int? MaxTargetCompartmentsToFree = null,
    int? RemainingShortfallCompartments = null);

public sealed record EarlyPickupCandidateResponse(
    Guid ResidentUserId,
    string ResidentName,
    int ParcelCount,
    DateTimeOffset OldestStoredAt,
    DateTimeOffset NearestPickupDueAt,
    DateTimeOffset NearestMaxStorageUntil,
    bool IsOverdue,
    bool RecommendedSelected);

public sealed record EarlyPickupCandidatesResponse(
    Guid LockerId,
    string LockerCode,
    int AllocatableCompartments,
    int PeakShortfallCompartments,
    string? FirstShortfallLabel,
    DateTimeOffset? FirstShortfallStart,
    string PreviewMessageTemplate,
    IReadOnlyList<EarlyPickupCandidateResponse> Candidates,
    int? FirstShortfallCompartments = null,
    string? PeakShortfallLabel = null,
    string? Reason = null,
    string? ForecastSnapshot = null);

public sealed record SendEarlyPickupRemindersRequest(
    IReadOnlyList<Guid> ResidentUserIds,
    string? ShortfallWindowLabel = null,
    string? CustomNote = null,
    string? ExpectedForecastSnapshot = null);

public sealed record SendEarlyPickupRemindersResponse(
    Guid LockerId,
    int SentCount,
    int SkippedCount,
    DateTimeOffset ExecutedAt);

public sealed record NotifyForecastOperatorRequest(
    int TargetCompartmentsToFree,
    Guid ExpectedOperatorUserId,
    DateTimeOffset? DeadlineAt = null,
    string? Note = null,
    string? ExpectedForecastSnapshot = null);

public sealed record NotifyForecastOperatorResponse(
    Guid LockerId,
    Guid OperatorUserId,
    string OperatorName,
    DateTimeOffset NotifiedAt);
