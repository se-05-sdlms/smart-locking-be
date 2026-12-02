namespace smart_locking_be.Application.DTOs.Dashboards;

public sealed record AdminForecastResponse(
    DateTimeOffset GeneratedAt,
    int HorizonDays,
    int CurrentOccupiedCompartments,
    int TotalOperationalCompartments,
    int ForecastPeakOccupiedCompartments,
    int ForecastPeakOccupancyPercent,
    IReadOnlyList<DailyForecastResponse> DailyForecast,
    IReadOnlyList<LockerForecastResponse> AtRiskLockers,
    int TotalAllocatableCompartments = 0);

public sealed record DailyForecastResponse(
    DateOnly Date,
    int ForecastIncomingParcels,
    int ForecastPickedUpParcels,
    int ForecastOccupiedCompartments,
    int ForecastOccupancyPercent,
    bool IsDemandEventDay);

public sealed record LockerForecastResponse(
    Guid LockerId,
    string LockerCode,
    int CurrentOccupiedCompartments,
    int TotalOperationalCompartments,
    int ForecastOccupiedCompartments,
    int ForecastOccupancyPercent,
    string RiskLevel,
    string Reason,
    int AllocatableCompartments = 0,
    int DoorOpenCompartments = 0,
    int ActiveReservationCount = 0,
    int ReturnBlockedCompartments = 0,
    int PeakShortfallCompartments = 0,
    DateTimeOffset? FirstShortfallStart = null,
    DateTimeOffset? FirstShortfallEnd = null,
    string? FirstShortfallLabel = null,
    string Confidence = "medium",
    ForecastAssignedOperatorResponse? AssignedOperator = null,
    IReadOnlyList<ForecastSuggestedActionResponse>? SuggestedActions = null,
    int FirstShortfallCompartments = 0,
    string? PeakShortfallLabel = null,
    string? ForecastSnapshot = null);
