namespace smart_locking_be.Application.Interfaces.Services;

public sealed record SimulatedCloseResult(
    Guid DeliveryRequestId,
    string LockerCode,
    string? CompartmentCode,
    string Status,
    Guid? ParcelId,
    DateTimeOffset? DepositedAt,
    bool AlreadyDeposited);

public interface ILockerDoorStatusHandler
{
    Task HandleDoorStatusAsync(
        string deviceIdentifier,
        int hardwareChannel,
        string status,
        CancellationToken cancellationToken = default);

    Task<SimulatedCloseResult> SimulateDeliveryCloseAsync(
        Guid deliveryRequestId,
        string guestSessionTokenHash,
        string allowedLockerCode,
        CancellationToken cancellationToken = default);
}
