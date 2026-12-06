using smart_locking_be.Domain.Enums;

namespace smart_locking_be.Application.DTOs.Returns;

public sealed record CreateReturnRequest(string ImageUrl, string? Note, string? RecipientPhone = null);
public sealed record ResolveReturnRecipientRequest(string Phone);
public sealed record ResolveReturnRecipientResponse(bool Registered, string? FullName, string Phone);
public sealed record OpenCompartmentRequest(string? ScannedLockerCode = null);
public sealed record ReturnUnlockResponse(Guid ReturnRequestId, string CompartmentCode, Guid AccessEventId, DateTimeOffset ReservationExpiresAt);
public sealed record ValidateReturnPickupRequest(string LockerCode, string PickupCode);
public sealed record ReturnPickupSessionResponse(Guid ReturnRequestId, string GuestSessionToken, string LockerCode, string CompartmentCode, string ImageUrl, DateTimeOffset ExpiresAt, bool Completed = false);
public sealed record ReturnRequestResponse(
    Guid Id,
    string PickupCode,
    string ImageUrl,
    string? Note,
    ReturnRequestStatus Status,
    string LockerCode,
    string LockerAddress,
    string? CompartmentCode,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ReservationExpiresAt,
    DateTimeOffset? ResidentDepositedAt,
    DateTimeOffset? ShipperPickedUpAt,
    bool CanCancel = false,
    ReturnCancellationResponse? Cancellation = null,
    string? RecipientPhone = null,
    string? RecipientName = null);

public sealed record IncomingReturnResponse(
    Guid Id,
    ReturnRequestStatus Status,
    string SenderName,
    Guid LockerId,
    string LockerCode,
    string LockerName,
    string LockerAddress,
    string? CompartmentCode,
    string ImageUrl,
    string? Note,
    string PickupCode,
    DateTimeOffset? DepositedAt,
    DateTimeOffset? PickedUpAt);

public sealed record ReturnCancellationResponse(string Status, DateTimeOffset RequestedAt, DateTimeOffset? CompletedAt, bool CanRetrieve, string Message);
