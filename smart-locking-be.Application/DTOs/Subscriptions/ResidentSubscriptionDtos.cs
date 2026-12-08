namespace smart_locking_be.Application.DTOs.Subscriptions;

public sealed record ResidentSubscriptionResponse(Guid Id, Guid PlanId, string PlanName, DateTimeOffset StartDate, DateTimeOffset EndDate, string Status, decimal Price, string? ExternalOrderCode, DateTimeOffset? PaidAt,
    string? PlanCode = null, int? DurationDays = null, int? MaxActiveParcels = null, bool RequiresBenefitsReconciliation = false);
public sealed record SubscribePlanRequest(Guid PlanId, Guid? LockerId = null);
/// <summary>
/// Activated = true for a free plan that took effect immediately; CheckoutUrl is empty and OrderCode/Amount are 0 then.
/// </summary>
public sealed record SubscriptionCheckoutResponse(Guid SubscriptionId, string CheckoutUrl, long OrderCode, decimal Amount, bool Activated = false, string? QrCode = null);

public sealed record LockerSubscriptionPlanOption(
    Guid Id,
    string Code,
    string Name,
    string? Description,
    decimal Price,
    int DurationDays,
    int MaxActiveParcels,
    bool IsEligible,
    string? IneligibleReason = null,
    bool IsRenewal = false);

public sealed record LockerSubscriptionOptionsResponse(
    Guid LockerId,
    string LockerCode,
    string LockerName,
    string LockerAddress,
    int TotalCompartments,
    int AvailableCompartments,
    IReadOnlyList<LockerSubscriptionPlanOption> Plans);
