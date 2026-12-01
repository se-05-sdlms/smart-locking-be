using smart_locking_be.Application.DTOs.Incidents;
using smart_locking_be.Domain.Enums;

namespace smart_locking_be.Application.Interfaces.Services;

public interface IIncidentService
{
    Task<IncidentDetailResponse> CreateResidentIncidentAsync(
        Guid residentUserId,
        CreateIncidentRequest request,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<IncidentListItemResponse>> GetResidentIncidentsAsync(
        Guid residentUserId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<IncidentListItemResponse>> GetOperationalIncidentsAsync(
        Guid userId,
        string role,
        IncidentStatus? status,
        Guid? lockerId = null,
        string? type = null,
        Guid? assignedOperatorUserId = null,
        bool? requiresSiteVisit = null,
        bool includeResolved = true,
        CancellationToken cancellationToken = default,
        bool awaitingAcknowledgement = false);

    Task<IncidentSummaryResponse> GetOperationalSummaryAsync(
        Guid userId,
        string role,
        CancellationToken cancellationToken = default);

    Task<IncidentDetailResponse> GetIncidentAsync(
        Guid userId,
        string role,
        Guid incidentId,
        CancellationToken cancellationToken = default);

    Task<IncidentDetailResponse> AddActionAsync(
        Guid userId,
        string role,
        Guid incidentId,
        AddIncidentActionRequest request,
        CancellationToken cancellationToken = default);

    Task<IncidentDetailResponse> UpdateStatusAsync(
        Guid userId,
        string role,
        Guid incidentId,
        UpdateIncidentStatusRequest request,
        CancellationToken cancellationToken = default);

    Task<IncidentDetailResponse> AssignOperatorAsync(
        Guid adminUserId,
        Guid incidentId,
        AssignIncidentOperatorRequest request,
        CancellationToken cancellationToken = default);

    Task<IncidentDetailResponse> RequestSiteVisitAsync(
        Guid userId,
        string role,
        Guid incidentId,
        RequestSiteVisitRequest request,
        CancellationToken cancellationToken = default);

    Task<IncidentDetailResponse> StartSiteVisitAsync(
        Guid userId,
        string role,
        Guid incidentId,
        DepartLockerDispatchRequest request,
        CancellationToken cancellationToken = default);

    Task<GuestIncidentResponse> CreateGuestIncidentAsync(
        CreateGuestIncidentRequest request,
        string? guestSessionToken,
        CancellationToken cancellationToken = default);

    Task<GuestIncidentStatusResponse> GetGuestIncidentByReferenceAsync(
        string referenceCode,
        string? lockerCode = null,
        string? lookupToken = null,
        string? guestSessionToken = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<LockerDispatchQueueItemResponse>> GetDispatchQueueAsync(
        Guid userId,
        string role,
        bool includeCompleted = false,
        Guid? lockerId = null,
        bool assignedToMe = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<DispatchOperatorCandidateDto>> GetDispatchCandidatesAsync(
        Guid adminUserId,
        Guid lockerId,
        CancellationToken cancellationToken = default);

    Task<LockerDispatchQueueItemResponse> AssignDispatchAsync(
        Guid adminUserId,
        Guid dispatchId,
        AssignLockerDispatchRequest request,
        CancellationToken cancellationToken = default);

    Task<LockerDispatchQueueItemResponse> CancelDispatchAsync(
        Guid adminUserId,
        Guid dispatchId,
        CancelLockerDispatchRequest request,
        CancellationToken cancellationToken = default);

    Task<LockerDispatchQueueItemResponse> DepartDispatchAsync(
        Guid userId,
        string role,
        Guid dispatchId,
        DepartLockerDispatchRequest request,
        CancellationToken cancellationToken = default);

    Task<LockerDispatchQueueItemResponse> UpdateDispatchEtaAsync(
        Guid userId,
        string role,
        Guid dispatchId,
        UpdateLockerDispatchEtaRequest request,
        CancellationToken cancellationToken = default);

    Task<LockerDispatchQueueItemResponse> ArriveDispatchAsync(
        Guid userId,
        string role,
        Guid dispatchId,
        ArriveLockerDispatchRequest request,
        CancellationToken cancellationToken = default);

    Task<LockerDispatchQueueItemResponse> CompleteDispatchAsync(
        Guid userId,
        string role,
        Guid dispatchId,
        CompleteLockerDispatchRequest request,
        CancellationToken cancellationToken = default);
}
