using smart_locking_be.Application.DTOs.Dashboards;

namespace smart_locking_be.Application.Interfaces.Services;

public interface IAdminForecastService
{
    Task<AdminForecastResponse> GetForecastAsync(
        int horizonDays = 7,
        CancellationToken cancellationToken = default);

    Task<EarlyPickupCandidatesResponse> GetEarlyPickupCandidatesAsync(
        Guid lockerId,
        CancellationToken cancellationToken = default);

    Task<SendEarlyPickupRemindersResponse> SendEarlyPickupRemindersAsync(
        Guid adminUserId,
        Guid lockerId,
        SendEarlyPickupRemindersRequest request,
        CancellationToken cancellationToken = default);

    Task<NotifyForecastOperatorResponse> NotifyOperatorForCapacityAsync(
        Guid adminUserId,
        Guid lockerId,
        NotifyForecastOperatorRequest request,
        CancellationToken cancellationToken = default);
}
