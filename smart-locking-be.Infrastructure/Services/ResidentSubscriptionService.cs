using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using smart_locking_be.Application.DTOs.Payments;
using smart_locking_be.Application.DTOs.Subscriptions;
using smart_locking_be.Application.Interfaces.Services;
using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure.Options;
using smart_locking_be.Infrastructure.Persistence;
using System.Globalization;
using System.Security.Cryptography;

namespace smart_locking_be.Infrastructure.Services;

public sealed class ResidentSubscriptionService(ApplicationDbContext db, IPaymentGatewayService gateway,
    IOptions<PayOSOptions> options, TimeProvider clock) : IResidentSubscriptionService
{
    public async Task<SubscriptionCheckoutResponse> SubscribeAsync(Guid userId, SubscribePlanRequest request, CancellationToken cancellationToken = default)
    {
        var resident = await db.ResidentProfiles.AsNoTracking().SingleOrDefaultAsync(r => r.UserId == userId, cancellationToken)
            ?? throw new NotFoundException(UserErrorCodes.NotFound, "Resident profile not found.");
        var plan = await db.SubscriptionPlans.AsNoTracking().SingleOrDefaultAsync(p => p.Id == request.PlanId && p.IsActive, cancellationToken)
            ?? throw new NotFoundException(SubscriptionErrorCodes.NotFound, "Subscription plan is unavailable.");

        DateTimeOffset now = clock.GetUtcNow();
        var currentActive = await db.ResidentSubscriptions.AsNoTracking()
            .Where(s => s.ResidentProfileId == resident.Id && s.Status == SubscriptionStatus.Active && s.EndDate > now)
            .OrderByDescending(s => s.EndDate)
            .FirstOrDefaultAsync(cancellationToken);

        Guid targetLockerId;
        bool isRenewal = false;
        if (currentActive is not null)
        {
            if (currentActive.SubscriptionPlanId != plan.Id ||
                (request.LockerId.HasValue && resident.RegisteredLockerId.HasValue && request.LockerId.Value != resident.RegisteredLockerId.Value))
            {
                throw new ConflictException("subscription/change_not_allowed",
                    "Chỉ có thể gia hạn cùng gói tại tủ hiện tại. Muốn đổi gói hoặc đổi tủ, vui lòng chờ gói cũ hết hạn và lấy hết đồ trong ngăn.");
            }
            targetLockerId = resident.RegisteredLockerId ?? request.LockerId ?? throw BadRequestException.For("lockerId", "Vui lòng chọn tủ cố định.");
            isRenewal = true;
        }
        else
        {
            targetLockerId = request.LockerId.HasValue && request.LockerId.Value != Guid.Empty
                ? request.LockerId.Value
                : resident.RegisteredLockerId ?? throw BadRequestException.For("lockerId", "Vui lòng chọn tủ cố định để đăng ký gói.");

            bool hasActiveItemsOnOtherLocker = await db.Parcels.AsNoTracking()
                .AnyAsync(p => p.DeliveryRequest.ResidentProfileId == resident.Id &&
                               p.DeliveryRequest.LockerId != targetLockerId &&
                               (p.Status == ParcelStatus.Stored || p.Status == ParcelStatus.Overdue), cancellationToken)
                || await db.ReturnRequests.AsNoTracking()
                .AnyAsync(r => r.ResidentProfileId == resident.Id &&
                               r.LockerId != targetLockerId &&
                               (r.Status == ReturnRequestStatus.Allocated || r.Status == ReturnRequestStatus.Deposited), cancellationToken);
            if (hasActiveItemsOnOtherLocker)
            {
                throw new ConflictException("subscription/active_items_in_locker",
                    "Bạn vẫn còn đồ trong ngăn tủ cũ. Vui lòng lấy hết đồ trước khi đổi sang tủ khác.");
            }

            bool lockerOperational = await db.OperationalLockers().AnyAsync(l => l.Id == targetLockerId, cancellationToken);
            if (!lockerOperational)
                throw new ConflictException(LockerErrorCodes.NotOperational, "Tủ đã chọn hiện không hoạt động.");

            int availableCompartments = await db.LockerCompartments.AsNoTracking()
                .CountAsync(c => c.LockerId == targetLockerId &&
                                 c.OperationalStatus == LockerCompartmentOperationalStatus.Operational &&
                                 (c.AssignedResidentProfileId == null || c.AssignedResidentProfileId == resident.Id), cancellationToken);
            DateTimeOffset pendingCutoff = now.AddMinutes(-15);
            int pendingReservedSlots = await db.ResidentSubscriptions.AsNoTracking()
                .Where(s => s.TargetLockerId == targetLockerId &&
                            s.ResidentProfileId != resident.Id &&
                            s.Status == SubscriptionStatus.PendingPayment &&
                            s.CreatedAt >= pendingCutoff)
                .SumAsync(s => (int?)(s.MaxActiveParcelsSnapshot ?? 1), cancellationToken) ?? 0;
            int netAvailable = Math.Max(0, availableCompartments - pendingReservedSlots);
            if (netAvailable < plan.MaxActiveParcels)
            {
                throw new ConflictException("subscription/insufficient_compartments",
                    netAvailable == 0
                        ? "Tủ này đã hết ngăn trống. Vui lòng chọn tủ khác."
                        : $"Tủ này chỉ còn {netAvailable} ngăn trống, không đủ cho gói {plan.MaxActiveParcels} ngăn.");
            }
        }

        if (plan.Price == 0) return await ActivateFreePlanAsync(resident.Id, plan, targetLockerId, isRenewal, cancellationToken);
        if (plan.Price <= 0 || plan.Price > int.MaxValue || decimal.Truncate(plan.Price) != plan.Price)
            throw new BadRequestException(SubscriptionErrorCodes.InvalidPayment, "PayOS payment requires a positive VND amount.");
        if (!IsHttpUrl(options.Value.ReturnUrl) || !IsHttpUrl(options.Value.CancelUrl))
            throw new InternalServerException("A valid PayOS payment URL is not configured.");

        await using var creationTransaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        if (db.Database.IsRelational())
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"ResidentProfile\" WHERE \"Id\" = {resident.Id} FOR UPDATE", cancellationToken);
        // Re-read after locking; account changes serialize on this same resident row.
        resident = await db.ResidentProfiles.AsNoTracking().SingleAsync(r => r.Id == resident.Id, cancellationToken);
        // Random positive 52-bit code stays exact in JavaScript and works across API instances.
        long orderCode = (BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8)) & 0x000FFFFFFFFFFFFF) + 1;
        var subscription = new ResidentSubscription
        {
            Id = Guid.NewGuid(),
            ResidentProfileId = resident.Id,
            SubscriptionPlanId = plan.Id,
            TargetLockerId = targetLockerId,
            Status = SubscriptionStatus.PendingPayment,
            PriceSnapshot = plan.Price,
            PlanCodeSnapshot = plan.Code,
            PlanNameSnapshot = plan.Name,
            DurationDaysSnapshot = plan.DurationDays,
            MaxActiveParcelsSnapshot = plan.MaxActiveParcels,
            BenefitsSnapshotRecordedAt = now,
            ExternalOrderCode = orderCode.ToString(CultureInfo.InvariantCulture),
            // Preserve the purchased duration in the pending interval, independent of later plan edits.
            StartDate = now,
            EndDate = now.AddDays(plan.DurationDays),
            CreatedAt = now,
            UpdatedAt = now
        };
        db.ResidentSubscriptions.Add(subscription);
        // Persist first so fast webhooks or an ambiguous provider timeout remain recoverable.
        await db.SaveChangesAsync(cancellationToken);
        if (creationTransaction is not null) await creationTransaction.CommitAsync(cancellationToken);
        var link = await gateway.CreatePaymentLinkAsync(new(orderCode, checked((int)plan.Price), "Subscription",
            options.Value.ReturnUrl, options.Value.CancelUrl), cancellationToken);
        return new(subscription.Id, link.CheckoutUrl, orderCode, plan.Price, QrCode: link.QrCode);
    }

    // A free plan needs no PayOS checkout: it takes effect immediately and queues after any current period.
    private async Task<SubscriptionCheckoutResponse> ActivateFreePlanAsync(Guid residentId, SubscriptionPlan plan, Guid targetLockerId, bool isRenewal, CancellationToken cancellationToken)
    {
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        if (db.Database.IsRelational())
        {
            // Same lock as paid activation so concurrent subscribes for one resident cannot stack twice.
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"ResidentProfile\" WHERE \"Id\" = {residentId} FOR UPDATE", cancellationToken);
        }

        DateTimeOffset now = clock.GetUtcNow();
        var active = await db.ResidentSubscriptions.AsNoTracking()
            .Where(s => s.ResidentProfileId == residentId && s.Status == SubscriptionStatus.Active && s.EndDate > now)
            .Select(s => new { s.SubscriptionPlanId, s.EndDate }).ToListAsync(cancellationToken);
        // Free periods must not be farmed: one running or queued period per free plan.
        if (active.Any(s => s.SubscriptionPlanId == plan.Id))
            throw new ConflictException(SubscriptionErrorCodes.AlreadyExists, "Gói miễn phí này đang hoạt động.");

        DateTimeOffset start = active.Count > 0 ? active.Max(s => s.EndDate) : now;
        var subscription = new ResidentSubscription
        {
            Id = Guid.NewGuid(),
            ResidentProfileId = residentId,
            SubscriptionPlanId = plan.Id,
            TargetLockerId = targetLockerId,
            Status = SubscriptionStatus.Active,
            PriceSnapshot = 0,
            PlanCodeSnapshot = plan.Code,
            PlanNameSnapshot = plan.Name,
            DurationDaysSnapshot = plan.DurationDays,
            MaxActiveParcelsSnapshot = plan.MaxActiveParcels,
            BenefitsSnapshotRecordedAt = now,
            StartDate = start,
            EndDate = start.AddDays(plan.DurationDays),
            CreatedAt = now,
            UpdatedAt = now
        };
        db.ResidentSubscriptions.Add(subscription);
        if (!isRenewal)
        {
            await AssignFixedCompartmentsAsync(residentId, targetLockerId, plan.MaxActiveParcels, now, cancellationToken);
        }
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return new(subscription.Id, string.Empty, 0, 0, Activated: true);
    }

    public async Task ActivateSubscriptionAsync(PayOSWebhookData payment, CancellationToken cancellationToken = default)
    {
        if (payment.Code != "00" || payment.Currency != "VND" || payment.Amount <= 0 || string.IsNullOrWhiteSpace(payment.Reference) || payment.Reference.Length > 200)
            throw new BadRequestException(SubscriptionErrorCodes.InvalidPayment, "Payment information is invalid.");
        string orderCode = payment.OrderCode.ToString(CultureInfo.InvariantCulture);
        Guid residentId = await db.ResidentSubscriptions.AsNoTracking().Where(s => s.ExternalOrderCode == orderCode)
            .Select(s => s.ResidentProfileId).SingleOrDefaultAsync(cancellationToken);
        if (residentId == Guid.Empty) throw new NotFoundException(SubscriptionErrorCodes.NotFound, "Subscription not found.");

        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        if (db.Database.IsRelational())
        {
            // Serialize all activations for this resident, including different order codes, across API instances.
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"ResidentProfile\" WHERE \"Id\" = {residentId} FOR UPDATE", cancellationToken);
        }
        var subscription = await db.ResidentSubscriptions.SingleAsync(s => s.ExternalOrderCode == orderCode, cancellationToken);
        if (db.Database.IsRelational()) await db.Entry(subscription).ReloadAsync(cancellationToken);
        if (subscription.PriceSnapshot != payment.Amount) throw new BadRequestException(SubscriptionErrorCodes.InvalidPayment, "Payment amount does not match.");
        if (subscription.PaidAt.HasValue) return;
        // A verified late settlement may arrive after provider-confirmed expiry/cancellation.
        if (subscription.Status is not (SubscriptionStatus.PendingPayment or SubscriptionStatus.Cancelled))
            throw new ConflictException(SubscriptionErrorCodes.InvalidState, "Subscription is not awaiting payment.");
        DateTimeOffset now = clock.GetUtcNow();
        DateTimeOffset? latestEnd = await db.ResidentSubscriptions.AsNoTracking()
            .Where(s => s.ResidentProfileId == residentId && s.Status == SubscriptionStatus.Active && s.EndDate > now)
            .MaxAsync(s => (DateTimeOffset?)s.EndDate, cancellationToken);
        TimeSpan duration = subscription.DurationDaysSnapshot is int days
            ? TimeSpan.FromDays(days) : subscription.EndDate - subscription.StartDate;
        if (duration <= TimeSpan.Zero) throw new InternalServerException("Subscription duration is invalid.");
        subscription.StartDate = latestEnd ?? now;
        subscription.EndDate = subscription.StartDate.Add(duration);
        subscription.Status = SubscriptionStatus.Active;
        subscription.PaidAt = now;
        subscription.ExternalTransactionId = payment.Reference;
        subscription.UpdatedAt = now;
        if (latestEnd is null && subscription.TargetLockerId.HasValue)
        {
            int slots = subscription.MaxActiveParcelsSnapshot ?? 1;
            await AssignFixedCompartmentsAsync(residentId, subscription.TargetLockerId.Value, slots, now, cancellationToken);
        }
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
    }

    public async Task<ResidentSubscriptionResponse?> GetCurrentAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = clock.GetUtcNow();
        var row = await db.ResidentSubscriptions.AsNoTracking()
            .Where(s => s.ResidentProfile.UserId == userId && s.Status == SubscriptionStatus.Active && s.StartDate <= now && s.EndDate > now)
            .OrderBy(s => s.StartDate).FirstOrDefaultAsync(cancellationToken);
        return row is null ? null : Map(row);
    }

    public async Task<IReadOnlyList<ResidentSubscriptionResponse>> GetHistoryAsync(Guid userId, CancellationToken cancellationToken = default) =>
        (await db.ResidentSubscriptions.AsNoTracking()
            .Where(s => s.ResidentProfile.UserId == userId).OrderByDescending(s => s.CreatedAt)
            .ToListAsync(cancellationToken)).Select(Map).ToArray();

    public async Task<LockerSubscriptionOptionsResponse> GetLockerSubscriptionOptionsAsync(Guid? userId, Guid lockerId, CancellationToken cancellationToken = default)
    {
        var locker = await db.Lockers.AsNoTracking()
            .Include(l => l.Compartments)
            .SingleOrDefaultAsync(l => l.Id == lockerId, cancellationToken)
            ?? throw new NotFoundException(LockerErrorCodes.NotFound, "Không tìm thấy tủ.");

        int totalCompartments = locker.Compartments.Count(c => c.OperationalStatus == LockerCompartmentOperationalStatus.Operational);
        int availableCompartments = locker.Compartments.Count(c => c.OperationalStatus == LockerCompartmentOperationalStatus.Operational && c.AssignedResidentProfileId == null);

        Guid? currentActivePlanId = null;
        Guid? registeredLockerId = null;
        if (userId.HasValue && userId.Value != Guid.Empty)
        {
            DateTimeOffset now = clock.GetUtcNow();
            var resident = await db.ResidentProfiles.AsNoTracking()
                .Where(r => r.UserId == userId.Value)
                .Select(r => new { r.Id, r.RegisteredLockerId })
                .FirstOrDefaultAsync(cancellationToken);
            if (resident is not null)
            {
                registeredLockerId = resident.RegisteredLockerId;
                currentActivePlanId = await db.ResidentSubscriptions.AsNoTracking()
                    .Where(s => s.ResidentProfileId == resident.Id && s.Status == SubscriptionStatus.Active && s.EndDate > now)
                    .OrderByDescending(s => s.EndDate)
                    .Select(s => (Guid?)s.SubscriptionPlanId)
                    .FirstOrDefaultAsync(cancellationToken);
            }
        }

        var plans = await db.SubscriptionPlans.AsNoTracking()
            .Where(p => p.IsActive)
            .OrderBy(p => p.MaxActiveParcels)
            .ThenBy(p => p.Price)
            .ToListAsync(cancellationToken);

        var options = plans.Select(p =>
        {
            bool isSameActiveFree = currentActivePlanId.HasValue && currentActivePlanId.Value == p.Id && p.Price == 0;
            bool isRenewal = currentActivePlanId.HasValue && currentActivePlanId.Value == p.Id && registeredLockerId == lockerId && p.Price > 0;
            bool isEligible = isRenewal || (!currentActivePlanId.HasValue && availableCompartments >= p.MaxActiveParcels);
            string? reason = isEligible ? null :
                isSameActiveFree ? "Gói miễn phí này đang hoạt động." :
                currentActivePlanId.HasValue ? "Bạn đang có gói hoạt động, chỉ có thể gia hạn cùng gói tại tủ hiện tại." :
                availableCompartments == 0 ? "Tủ đã hết ngăn trống." :
                $"Tủ chỉ còn {availableCompartments} ngăn trống.";
            return new LockerSubscriptionPlanOption(p.Id, p.Code, p.Name, p.Description, p.Price, p.DurationDays, p.MaxActiveParcels, isEligible, reason, isRenewal);
        }).ToArray();

        return new LockerSubscriptionOptionsResponse(locker.Id, locker.Code, locker.Code, locker.Address, totalCompartments, availableCompartments, options);
    }

    public async Task<int> ExpireOutdatedSubscriptionsAsync(CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = clock.GetUtcNow();
        var query = db.ResidentSubscriptions.Where(s => s.Status == SubscriptionStatus.Active && s.EndDate < now);
        // ponytail: tracked expiry keeps each status change auditable; revisit bulk updates if volume grows.
        var expired = await query.ToListAsync(cancellationToken);
        foreach (var subscription in expired) { subscription.Status = SubscriptionStatus.Expired; subscription.UpdatedAt = now; }
        await db.SaveChangesAsync(cancellationToken);

        var affectedResidentIds = expired.Select(s => s.ResidentProfileId).Distinct().ToArray();
        if (affectedResidentIds.Length > 0)
        {
            var stillActiveResidentIds = await db.ResidentSubscriptions.AsNoTracking()
                .Where(s => affectedResidentIds.Contains(s.ResidentProfileId) && s.Status == SubscriptionStatus.Active && s.EndDate >= now)
                .Select(s => s.ResidentProfileId)
                .Distinct()
                .ToListAsync(cancellationToken);
            var releaseResidentIds = affectedResidentIds.Except(stillActiveResidentIds).ToArray();
            if (releaseResidentIds.Length > 0)
            {
                var compartments = await db.LockerCompartments
                    .Where(c => c.AssignedResidentProfileId != null && releaseResidentIds.Contains(c.AssignedResidentProfileId.Value))
                    .ToListAsync(cancellationToken);
                foreach (var c in compartments)
                {
                    bool hasItems = await db.Parcels.AsNoTracking().AnyAsync(p => p.DeliveryRequest.AllocatedCompartmentId == c.Id && (p.Status == ParcelStatus.Stored || p.Status == ParcelStatus.Overdue), cancellationToken)
                        || await db.ReturnRequests.AsNoTracking().AnyAsync(r => r.AllocatedCompartmentId == c.Id && (r.Status == ReturnRequestStatus.Allocated || r.Status == ReturnRequestStatus.Deposited), cancellationToken);
                    if (!hasItems)
                    {
                        c.AssignedResidentProfileId = null;
                        c.UpdatedAt = now;
                    }
                }
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        return expired.Count;
    }

    private async Task AssignFixedCompartmentsAsync(Guid residentId, Guid targetLockerId, int count, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (db.Database.IsRelational())
        {
            await LockerAvailability.LockScopeAsync(db, targetLockerId, cancellationToken);
        }

        var resident = await db.ResidentProfiles.SingleAsync(r => r.Id == residentId, cancellationToken);
        resident.RegisteredLockerId = targetLockerId;
        resident.UpdatedAt = now;

        var existingAssigned = await db.LockerCompartments
            .Where(c => c.AssignedResidentProfileId == residentId)
            .OrderBy(c => c.Code)
            .ToListAsync(cancellationToken);

        var occupiedIds = new HashSet<Guid>();
        if (existingAssigned.Count > 0)
        {
            var existingIds = existingAssigned.Select(c => c.Id).ToArray();
            var parcelCompIds = await db.Parcels.AsNoTracking()
                .Where(p => p.DeliveryRequest.AllocatedCompartmentId != null &&
                            existingIds.Contains(p.DeliveryRequest.AllocatedCompartmentId.Value) &&
                            (p.Status == ParcelStatus.Stored || p.Status == ParcelStatus.Overdue))
                .Select(p => p.DeliveryRequest.AllocatedCompartmentId!.Value)
                .ToListAsync(cancellationToken);
            var returnCompIds = await db.ReturnRequests.AsNoTracking()
                .Where(r => r.AllocatedCompartmentId != null &&
                            existingIds.Contains(r.AllocatedCompartmentId.Value) &&
                            (r.Status == ReturnRequestStatus.Allocated || r.Status == ReturnRequestStatus.Deposited))
                .Select(r => r.AllocatedCompartmentId!.Value)
                .ToListAsync(cancellationToken);
            foreach (var id in parcelCompIds) occupiedIds.Add(id);
            foreach (var id in returnCompIds) occupiedIds.Add(id);
        }

        // Unassign empty compartments on other lockers or non-operational compartments on target locker.
        var keptOnTarget = new List<LockerCompartment>();
        foreach (var comp in existingAssigned)
        {
            if (comp.LockerId == targetLockerId && comp.OperationalStatus == LockerCompartmentOperationalStatus.Operational)
            {
                keptOnTarget.Add(comp);
            }
            else if (!occupiedIds.Contains(comp.Id))
            {
                comp.AssignedResidentProfileId = null;
                comp.UpdatedAt = now;
            }
        }

        // If downgrading (e.g., 2 -> 1), release excess empty compartments on target locker.
        if (keptOnTarget.Count > count)
        {
            int toRelease = keptOnTarget.Count - count;
            foreach (var comp in keptOnTarget.Where(c => !occupiedIds.Contains(c.Id)).Take(toRelease).ToList())
            {
                comp.AssignedResidentProfileId = null;
                comp.UpdatedAt = now;
                keptOnTarget.Remove(comp);
            }
            return;
        }

        int needed = count - keptOnTarget.Count;
        if (needed <= 0) return;

        var available = await db.LockerCompartments
            .Where(c => c.LockerId == targetLockerId &&
                        c.OperationalStatus == LockerCompartmentOperationalStatus.Operational &&
                        c.AssignedResidentProfileId == null)
            .OrderBy(c => c.Code)
            .ToListAsync(cancellationToken);
        if (available.Count < needed)
        {
            throw new ConflictException("subscription/insufficient_compartments",
                $"Tủ chỉ còn {available.Count} ngăn trống, không đủ để cấp {count} ngăn cố định.");
        }
        foreach (var comp in available.OrderBy(_ => Random.Shared.Next()).Take(needed))
        {
            comp.AssignedResidentProfileId = residentId;
            comp.UpdatedAt = now;
        }
    }

    private static bool IsHttpUrl(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
    private static ResidentSubscriptionResponse Map(ResidentSubscription s) => new(s.Id, s.SubscriptionPlanId,
        s.PlanNameSnapshot ?? "Historical plan - benefits need reconciliation",
        s.StartDate, s.EndDate, s.Status.ToString(), s.PriceSnapshot, s.ExternalOrderCode, s.PaidAt,
        s.PlanCodeSnapshot, s.DurationDaysSnapshot, s.MaxActiveParcelsSnapshot,
        s.BenefitsSnapshotRecordedAt is null || s.PlanNameSnapshot is null ||
        s.DurationDaysSnapshot is null || s.MaxActiveParcelsSnapshot is null);
}
