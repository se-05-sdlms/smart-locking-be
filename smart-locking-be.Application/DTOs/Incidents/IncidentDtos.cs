using smart_locking_be.Domain.Enums;

namespace smart_locking_be.Application.DTOs.Incidents;

public sealed record CreateIncidentRequest(
    string Type,
    string Title,
    string Description,
    Guid? ParcelId = null,
    Guid? ReturnRequestId = null,
    Guid? PaymentTransactionId = null,
    Guid? LockerId = null,
    Guid? LockerCompartmentId = null,
    string? EvidenceUrl = null,
    string? Category = null);

public sealed record UpdateIncidentStatusRequest(
    IncidentStatus Status,
    string? Notes = null,
    string? ResolutionSummary = null,
    Guid? ExpectedSlaEscalationId = null);

public sealed record AddIncidentActionRequest(string Notes);

public sealed record AssignIncidentOperatorRequest(
    Guid OperatorUserId,
    string? Notes = null);

public sealed record RequestSiteVisitRequest(string? Notes = null);

public sealed record AssignLockerDispatchRequest(
    Guid OperatorUserId,
    Guid? ExpectedOperatorUserId = null,
    int? ExpectedVersion = null,
    string? Notes = null);

public sealed record CancelLockerDispatchRequest(string Reason);

public sealed record DispatchOperatorCandidateDto(
    Guid UserId,
    string FullName,
    string? PhoneNumber,
    string? Email);

public sealed record IncidentActionResponse(
    Guid Id,
    Guid ActionByUserId,
    string ActionByName,
    string ActionType,
    IncidentStatus? FromStatus,
    IncidentStatus? ToStatus,
    string? Notes,
    DateTimeOffset CreatedAt,
    bool IsPublic = true);

public sealed record LockerDispatchSummaryDto(
    Guid Id,
    LockerDispatchStatus Status,
    Guid? OperatorUserId,
    string? OperatorName,
    int? EstimatedMinutes,
    DateTimeOffset? EstimatedArrivalAt,
    DateTimeOffset? DepartedAt,
    DateTimeOffset? ArrivedAt,
    int AffectedIncidentCount,
    int Version = 1);

public sealed record IncidentPlaybookStepDto(
    int Order,
    string Title,
    string Description);

public sealed record IncidentPlaybookDto(
    string Category,
    string CategoryLabel,
    IncidentHandlingMode HandlingMode,
    string Summary,
    IReadOnlyList<IncidentPlaybookStepDto> Steps);

public sealed record IncidentListItemResponse(
    Guid Id,
    string Type,
    IncidentSource Source,
    IncidentStatus Status,
    string Title,
    Guid LockerId,
    string LockerCode,
    string LockerAddress,
    Guid? ParcelId,
    string? ParcelCode,
    Guid? ReturnRequestId,
    string? ReturnCode,
    Guid? PaymentTransactionId,
    Guid? AssignedOperatorUserId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string ReferenceCode = "",
    string? Category = null,
    string Priority = "Medium",
    IncidentHandlingMode HandlingMode = IncidentHandlingMode.Remote,
    IncidentWorkflowStage WorkflowStage = IncidentWorkflowStage.Submitted,
    bool RequiresSiteVisit = false,
    DateTimeOffset? DueAt = null,
    bool IsOverdue = false,
    string? AssignedOperatorName = null,
    LockerDispatchSummaryDto? ActiveDispatch = null,
    string? ReporterName = null);

public sealed record IncidentDetailResponse(
    Guid Id,
    string Type,
    IncidentSource Source,
    IncidentStatus Status,
    string Title,
    string Description,
    string? EvidenceUrl,
    string? ReporterPhone,
    Guid LockerId,
    string LockerCode,
    string LockerAddress,
    Guid? LockerCompartmentId,
    string? LockerCompartmentCode,
    Guid? ParcelId,
    string? ParcelCode,
    Guid? ReturnRequestId,
    string? ReturnCode,
    Guid? PaymentTransactionId,
    Guid? AssignedOperatorUserId,
    string? AssignedOperatorName,
    string? ResolutionSummary,
    DateTimeOffset? EscalatedAt,
    DateTimeOffset? ResolvedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyCollection<IncidentActionResponse> Actions,
    string ReferenceCode = "",
    string? Category = null,
    string Priority = "Medium",
    IncidentHandlingMode HandlingMode = IncidentHandlingMode.Remote,
    IncidentWorkflowStage WorkflowStage = IncidentWorkflowStage.Submitted,
    bool RequiresSiteVisit = false,
    DateTimeOffset? AcknowledgedAt = null,
    DateTimeOffset? DueAt = null,
    bool IsOverdue = false,
    LockerDispatchSummaryDto? ActiveDispatch = null,
    IncidentPlaybookDto? Playbook = null,
    string? ReporterName = null,
    Guid? LinkedMaintenanceRequestId = null,
    string? LinkedMaintenanceStatus = null,
    string? NextActionLabel = null,
    IReadOnlyList<string>? AllowedActions = null,
    Guid? SlaEscalationId = null);

public sealed record IncidentSummaryResponse(
    int Total,
    int Open,
    int Investigating,
    int QueuedForSiteVisit,
    int EnRoute,
    int OnSite,
    int Escalated,
    int Resolved,
    int Overdue,
    int? AwaitingAcknowledgement = null);

public sealed record CreateGuestIncidentRequest(
    string LockerCode,
    string Type,
    string Title,
    string Description,
    Guid? DeliveryRequestId = null,
    Guid? ReturnRequestId = null,
    Guid? LockerCompartmentId = null,
    string? EvidenceUrl = null,
    string? ContactPhone = null,
    string? Category = null,
    string? ContactName = null);

public sealed record GuestIncidentResponse(
    Guid Id,
    string ReferenceCode,
    IncidentStatus Status,
    DateTimeOffset CreatedAt,
    string? LookupToken = null);

public sealed record GuestIncidentActionDto(
    string ActionType,
    string? Notes,
    DateTimeOffset CreatedAt);

public sealed record GuestIncidentStatusResponse(
    Guid Id,
    string ReferenceCode,
    string Type,
    string? Category,
    IncidentStatus Status,
    IncidentWorkflowStage WorkflowStage,
    string Title,
    string LockerCode,
    string LockerAddress,
    string? CompartmentCode,
    string? ResolutionSummary,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ResolvedAt,
    LockerDispatchSummaryDto? ActiveDispatch,
    IReadOnlyList<GuestIncidentActionDto> Timeline);

public sealed record LockerDispatchIncidentItemDto(
    Guid Id,
    string ReferenceCode,
    string Type,
    string? Category,
    string Priority,
    IncidentStatus Status,
    IncidentWorkflowStage WorkflowStage,
    IncidentSource Source,
    string Title,
    string? CompartmentCode,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DueAt,
    bool IsOverdue);

public sealed record LockerDispatchQueueItemResponse(
    Guid Id,
    Guid LockerId,
    string LockerCode,
    string LockerAddress,
    LockerConnectionStatus LockerConnectionStatus,
    LockerOperationalStatus LockerOperationalStatus,
    LockerDispatchStatus Status,
    Guid? OperatorUserId,
    string? OperatorName,
    int? EstimatedMinutes,
    DateTimeOffset? EstimatedArrivalAt,
    DateTimeOffset? DepartedAt,
    DateTimeOffset? ArrivedAt,
    DateTimeOffset? CompletedAt,
    string? Notes,
    string HighestPriority,
    DateTimeOffset? EarliestDueAt,
    bool IsOverdue,
    int OpenIncidentCount,
    int AffectedResidentCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<LockerDispatchIncidentItemDto> Incidents,
    int Version = 1,
    Guid? AssignedByUserId = null,
    DateTimeOffset? AssignedAt = null);

public sealed record DepartLockerDispatchRequest(
    int? EstimatedMinutes = null,
    string? Notes = null,
    string? IdempotencyKey = null);

public sealed record UpdateLockerDispatchEtaRequest(
    int? EstimatedMinutes = null,
    string? Notes = null,
    string? IdempotencyKey = null);

public sealed record ArriveLockerDispatchRequest(
    string? Notes = null);

public sealed record CompleteLockerDispatchRequest(
    string? ResolutionSummary = null,
    bool ResolveAllLinkedIncidents = false);
