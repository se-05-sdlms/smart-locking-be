using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using smart_locking_be.Application.DTOs.Subscriptions;
using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure.Options;
using smart_locking_be.Infrastructure.Persistence;
using smart_locking_be.Infrastructure.Services;

namespace smart_locking_be.Tests.Services;

public sealed class ParcelQuotaServiceUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    [Trait("Category", "PARCEL-QUOTA")]
    public async Task CheckAsync_LimitEnforcementDisabled_ReturnsAllowedWithoutQuerying()
    {
        await using var db = CreateDbContext();
        var service = new ParcelQuotaService(
            db,
            Options.Create(new ResidentSubscriptionOptions { EnforceParcelLimits = false }),
            new FixedTimeProvider(Now));

        ParcelQuotaResult result = await service.CheckAsync(Guid.NewGuid());

        Assert.Equal(ParcelQuotaDecision.Allowed, result.Decision);
        Assert.Equal(0, result.ActiveParcels);
        Assert.Null(result.MaxActiveParcels);
    }

    [Fact]
    [Trait("Category", "PARCEL-QUOTA")]
    public async Task CheckAsync_NoActiveSubscription_ReturnsNoActiveSubscription()
    {
        await using var db = CreateDbContext();
        Guid residentId = Guid.NewGuid();
        db.ResidentSubscriptions.Add(new ResidentSubscription
        {
            Id = Guid.NewGuid(),
            ResidentProfileId = residentId,
            SubscriptionPlanId = Guid.NewGuid(),
            Status = SubscriptionStatus.Expired,
            StartDate = Now.AddDays(-30),
            EndDate = Now.AddDays(-1),
            MaxActiveParcelsSnapshot = 5,
            BenefitsSnapshotRecordedAt = Now.AddDays(-30)
        });
        await db.SaveChangesAsync();

        var service = new ParcelQuotaService(
            db,
            Options.Create(new ResidentSubscriptionOptions { EnforceParcelLimits = true }),
            new FixedTimeProvider(Now));

        ParcelQuotaResult result = await service.CheckAsync(residentId);

        Assert.Equal(ParcelQuotaDecision.NoActiveSubscription, result.Decision);
    }

    [Fact]
    [Trait("Category", "PARCEL-QUOTA")]
    public async Task CheckAsync_ActiveSubscriptionWithoutSnapshot_ReturnsBenefitsReconciliationRequired()
    {
        await using var db = CreateDbContext();
        Guid residentId = Guid.NewGuid();
        db.ResidentSubscriptions.Add(new ResidentSubscription
        {
            Id = Guid.NewGuid(),
            ResidentProfileId = residentId,
            SubscriptionPlanId = Guid.NewGuid(),
            Status = SubscriptionStatus.Active,
            StartDate = Now.AddDays(-1),
            EndDate = Now.AddDays(29),
            MaxActiveParcelsSnapshot = 0,
            BenefitsSnapshotRecordedAt = null
        });
        await db.SaveChangesAsync();

        var service = new ParcelQuotaService(
            db,
            Options.Create(new ResidentSubscriptionOptions { EnforceParcelLimits = true }),
            new FixedTimeProvider(Now));

        ParcelQuotaResult result = await service.CheckAsync(residentId);

        Assert.Equal(ParcelQuotaDecision.BenefitsReconciliationRequired, result.Decision);
    }

    [Fact]
    [Trait("Category", "PARCEL-QUOTA")]
    public async Task CheckAsync_UnderAndAtLimit_CountsStoredParcelsAndInFlightRequests()
    {
        await using var db = CreateDbContext();
        Guid residentId = Guid.NewGuid();
        Guid lockerId = Guid.NewGuid();
        Guid policyId = Guid.NewGuid();

        db.ResidentSubscriptions.Add(new ResidentSubscription
        {
            Id = Guid.NewGuid(),
            ResidentProfileId = residentId,
            SubscriptionPlanId = Guid.NewGuid(),
            Status = SubscriptionStatus.Active,
            StartDate = Now.AddDays(-1),
            EndDate = Now.AddDays(29),
            MaxActiveParcelsSnapshot = 2,
            BenefitsSnapshotRecordedAt = Now.AddDays(-1)
        });

        var storedReq = new DeliveryRequest
        {
            Id = Guid.NewGuid(),
            ResidentProfileId = residentId,
            LockerId = lockerId,
            SystemPolicyId = policyId,
            Status = DeliveryRequestStatus.Started
        };
        var retrievedReq = new DeliveryRequest
        {
            Id = Guid.NewGuid(),
            ResidentProfileId = residentId,
            LockerId = lockerId,
            SystemPolicyId = policyId,
            Status = DeliveryRequestStatus.Started
        };
        var inFlightReq = new DeliveryRequest
        {
            Id = Guid.NewGuid(),
            ResidentProfileId = residentId,
            LockerId = lockerId,
            SystemPolicyId = policyId,
            Status = DeliveryRequestStatus.Approved
        };

        db.DeliveryRequests.AddRange(storedReq, retrievedReq, inFlightReq);
        db.Parcels.AddRange(
            new Parcel { Id = Guid.NewGuid(), DeliveryRequestId = storedReq.Id, ParcelCode = "P1", Status = ParcelStatus.Stored },
            new Parcel { Id = Guid.NewGuid(), DeliveryRequestId = retrievedReq.Id, ParcelCode = "P2", Status = ParcelStatus.Retrieved });
        await db.SaveChangesAsync();

        var service = new ParcelQuotaService(
            db,
            Options.Create(new ResidentSubscriptionOptions { EnforceParcelLimits = true }),
            new FixedTimeProvider(Now));

        ParcelQuotaResult atLimit = await service.CheckAsync(residentId);
        Assert.Equal(ParcelQuotaDecision.LimitReached, atLimit.Decision);
        Assert.Equal(2, atLimit.ActiveParcels);
        Assert.Equal(2, atLimit.MaxActiveParcels);

        inFlightReq.Status = DeliveryRequestStatus.Rejected;
        await db.SaveChangesAsync();

        ParcelQuotaResult allowed = await service.CheckAsync(residentId);
        Assert.Equal(ParcelQuotaDecision.Allowed, allowed.Decision);
        Assert.Equal(1, allowed.ActiveParcels);
        Assert.Equal(2, allowed.MaxActiveParcels);
    }

    private static ApplicationDbContext CreateDbContext() => new(
        new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
