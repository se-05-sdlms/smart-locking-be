using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using smart_locking_be.Application.DTOs.Payments;
using smart_locking_be.Application.DTOs.Subscriptions;
using smart_locking_be.Application.Exceptions;
using smart_locking_be.Application.Interfaces.Services;
using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure.Options;
using smart_locking_be.Infrastructure.Persistence;
using smart_locking_be.Infrastructure.Services;

namespace smart_locking_be.Tests.Services;

public sealed class ResidentSubscriptionServiceUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    [Trait("Category", "RESIDENT-SUBSCRIPTION")]
    public async Task SubscribeAsync_PaidPlan_CreatesPendingSubscriptionAndCheckout()
    {
        await using var db = CreateDbContext();
        (Guid userId, Guid lockerId, Guid planId) = SeedResidentLockerAndPlan(db, price: 50000m);
        await db.SaveChangesAsync();

        var service = CreateService(db, new StubPaymentGatewayService());

        SubscriptionCheckoutResponse response = await service.SubscribeAsync(
            userId, new SubscribePlanRequest(planId, lockerId));

        Assert.False(response.Activated);
        Assert.Equal("https://pay.example.com/sub", response.CheckoutUrl);
        Assert.Equal(50000m, response.Amount);
        ResidentSubscription stored = await db.ResidentSubscriptions.SingleAsync();
        Assert.Equal(SubscriptionStatus.PendingPayment, stored.Status);
    }

    [Fact]
    [Trait("Category", "RESIDENT-SUBSCRIPTION")]
    public async Task ActivateSubscriptionAsync_ValidPayment_ActivatesSubscriptionAndAssignsCompartments()
    {
        await using var db = CreateDbContext();
        (Guid userId, Guid lockerId, Guid planId) = SeedResidentLockerAndPlan(db, price: 50000m, maxParcels: 1);
        ResidentProfile resident = await db.ResidentProfiles.SingleAsync();
        var sub = new ResidentSubscription
        {
            Id = Guid.NewGuid(),
            ResidentProfileId = resident.Id,
            SubscriptionPlanId = planId,
            TargetLockerId = lockerId,
            Status = SubscriptionStatus.PendingPayment,
            ExternalOrderCode = "555666",
            PriceSnapshot = 50000m,
            DurationDaysSnapshot = 30,
            MaxActiveParcelsSnapshot = 1,
            StartDate = Now,
            EndDate = Now.AddDays(30),
            CreatedAt = Now,
            UpdatedAt = Now
        };
        db.ResidentSubscriptions.Add(sub);
        await db.SaveChangesAsync();

        var service = CreateService(db, new StubPaymentGatewayService());
        await service.ActivateSubscriptionAsync(new PayOSWebhookData(555666, 50000, "REF-555", "00", "VND"));

        ResidentSubscription updated = await db.ResidentSubscriptions.SingleAsync(s => s.Id == sub.Id);
        Assert.Equal(SubscriptionStatus.Active, updated.Status);
        Assert.Equal(Now, updated.PaidAt);
        LockerCompartment compartment = await db.LockerCompartments.FirstAsync(c => c.LockerId == lockerId);
        Assert.Equal(resident.Id, compartment.AssignedResidentProfileId);
    }

    [Fact]
    [Trait("Category", "RESIDENT-SUBSCRIPTION")]
    public async Task GetCurrentAsync_And_GetHistoryAsync_ReturnsActiveAndHistory()
    {
        await using var db = CreateDbContext();
        (Guid userId, Guid lockerId, Guid planId) = SeedResidentLockerAndPlan(db, price: 50000m);
        ResidentProfile resident = await db.ResidentProfiles.SingleAsync();
        db.ResidentSubscriptions.AddRange(
            new ResidentSubscription
            {
                Id = Guid.NewGuid(),
                ResidentProfileId = resident.Id,
                SubscriptionPlanId = planId,
                TargetLockerId = lockerId,
                Status = SubscriptionStatus.Active,
                StartDate = Now.AddDays(-1),
                EndDate = Now.AddDays(29),
                CreatedAt = Now.AddDays(-1)
            },
            new ResidentSubscription
            {
                Id = Guid.NewGuid(),
                ResidentProfileId = resident.Id,
                SubscriptionPlanId = planId,
                TargetLockerId = lockerId,
                Status = SubscriptionStatus.Expired,
                StartDate = Now.AddDays(-40),
                EndDate = Now.AddDays(-10),
                CreatedAt = Now.AddDays(-40)
            });
        await db.SaveChangesAsync();

        var service = CreateService(db, new StubPaymentGatewayService());

        ResidentSubscriptionResponse? current = await service.GetCurrentAsync(userId);
        IReadOnlyList<ResidentSubscriptionResponse> history = await service.GetHistoryAsync(userId);

        Assert.NotNull(current);
        Assert.Equal(nameof(SubscriptionStatus.Active), current!.Status);
        Assert.Equal(2, history.Count);
    }

    [Fact]
    [Trait("Category", "RESIDENT-SUBSCRIPTION")]
    public async Task ExpireOutdatedSubscriptionsAsync_ExpiresEndedAndReleasesUnoccupiedCompartment()
    {
        await using var db = CreateDbContext();
        (_, Guid lockerId, Guid planId) = SeedResidentLockerAndPlan(db, price: 50000m);
        ResidentProfile resident = await db.ResidentProfiles.SingleAsync();
        LockerCompartment compartment = await db.LockerCompartments.FirstAsync(c => c.LockerId == lockerId);
        compartment.AssignedResidentProfileId = resident.Id;
        db.ResidentSubscriptions.Add(new ResidentSubscription
        {
            Id = Guid.NewGuid(),
            ResidentProfileId = resident.Id,
            SubscriptionPlanId = planId,
            TargetLockerId = lockerId,
            Status = SubscriptionStatus.Active,
            StartDate = Now.AddDays(-31),
            EndDate = Now.AddDays(-1),
            CreatedAt = Now.AddDays(-31)
        });
        await db.SaveChangesAsync();

        var service = CreateService(db, new StubPaymentGatewayService());
        int count = await service.ExpireOutdatedSubscriptionsAsync();

        Assert.Equal(1, count);
        Assert.Equal(SubscriptionStatus.Expired, (await db.ResidentSubscriptions.SingleAsync()).Status);
        Assert.Null((await db.LockerCompartments.SingleAsync(c => c.Id == compartment.Id)).AssignedResidentProfileId);
    }

    private static ResidentSubscriptionService CreateService(ApplicationDbContext db, IPaymentGatewayService gateway) =>
        new(
            db,
            gateway,
            Options.Create(new PayOSOptions
            {
                ReturnUrl = "https://app.example.com/sub-ok",
                CancelUrl = "https://app.example.com/sub-cancel"
            }),
            new FixedTimeProvider(Now));

    private static ApplicationDbContext CreateDbContext() => new(
        new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static (Guid UserId, Guid LockerId, Guid PlanId) SeedResidentLockerAndPlan(
        ApplicationDbContext db, decimal price, int maxParcels = 1)
    {
        Guid userId = Guid.NewGuid();
        var resident = new ResidentProfile
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            FullName = "Resident"
        };
        var locker = new Locker
        {
            Id = Guid.NewGuid(),
            Code = "LK-01",
            Address = "123 Main St",
            OperationalStatus = LockerOperationalStatus.Operational
        };
        var compartment = new LockerCompartment
        {
            Id = Guid.NewGuid(),
            LockerId = locker.Id,
            Locker = locker,
            Code = "C-01",
            HardwareChannel = 1,
            OperationalStatus = LockerCompartmentOperationalStatus.Operational
        };
        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(),
            Code = "BASIC",
            Name = "Basic",
            Price = price,
            DurationDays = 30,
            MaxActiveParcels = maxParcels,
            IsActive = true,
            CreatedAt = Now,
            UpdatedAt = Now
        };
        db.AddRange(resident, locker, compartment, plan);
        db.SaveChanges();
        return (userId, locker.Id, plan.Id);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubPaymentGatewayService : IPaymentGatewayService
    {
        public Task<CreatePaymentLinkResult> CreatePaymentLinkAsync(CreatePaymentLinkRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CreatePaymentLinkResult("https://pay.example.com/sub", "link-sub", "qr-sub"));

        public Task<string> GetPaymentLinkStatusAsync(long orderCode, CancellationToken cancellationToken = default) =>
            Task.FromResult("PENDING");

        public Task<string> CancelPaymentLinkAsync(long orderCode, CancellationToken cancellationToken = default) =>
            Task.FromResult("CANCELLED");

        public Task<PaymentGatewayInformation> GetPaymentLinkInformationAsync(long orderCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PaymentGatewayInformation(orderCode, 50000, 0, 50000, "PENDING", []));

        public PayOSWebhookData VerifyWebhook(PayOSWebhookPayload payload) =>
            new(1, 50000, "REF", "00", "VND");
    }
}
