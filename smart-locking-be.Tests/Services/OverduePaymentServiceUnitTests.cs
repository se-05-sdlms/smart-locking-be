using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using smart_locking_be.Application.DTOs.Payments;
using smart_locking_be.Application.Exceptions;
using smart_locking_be.Application.Interfaces.Services;
using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure.Options;
using smart_locking_be.Infrastructure.Persistence;
using smart_locking_be.Infrastructure.Services;

namespace smart_locking_be.Tests.Services;

public sealed class OverduePaymentServiceUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    [Trait("Category", "OVERDUE-PAYMENT")]
    public async Task CreateCheckoutAsync_ValidOutstandingCharge_CreatesPendingTransactionAndCheckoutUrl()
    {
        await using var db = CreateDbContext();
        Guid residentUserId = Guid.NewGuid();
        OverdueCharge charge = SeedCharge(db, residentUserId, OverdueChargeStatus.Outstanding, 15000m);
        await db.SaveChangesAsync();

        var gateway = new StubPaymentGatewayService();
        var service = CreateService(db, gateway);

        OverduePaymentResponse response = await service.CreateCheckoutAsync(residentUserId, charge.Id);

        Assert.Equal(PaymentTransactionStatus.Pending, response.Status);
        Assert.Equal("https://pay.example.com/checkout", response.CheckoutUrl);
        Assert.Equal(15000m, response.Amount);
        Assert.Equal(1, await db.PaymentTransactions.CountAsync());
    }

    [Fact]
    [Trait("Category", "OVERDUE-PAYMENT")]
    public async Task CreateCheckoutAsync_AlreadyPaidCharge_ThrowsConflict()
    {
        await using var db = CreateDbContext();
        Guid residentUserId = Guid.NewGuid();
        OverdueCharge charge = SeedCharge(db, residentUserId, OverdueChargeStatus.Paid, 15000m);
        await db.SaveChangesAsync();

        var service = CreateService(db, new StubPaymentGatewayService());

        await Assert.ThrowsAsync<ConflictException>(() =>
            service.CreateCheckoutAsync(residentUserId, charge.Id));
    }

    [Fact]
    [Trait("Category", "OVERDUE-PAYMENT")]
    public async Task GetAsync_And_GetHistoryAsync_ReturnsResidentTransactionsAndRejectsForeign()
    {
        await using var db = CreateDbContext();
        Guid residentUserId = Guid.NewGuid();
        OverdueCharge charge = SeedCharge(db, residentUserId, OverdueChargeStatus.Outstanding, 10000m);
        var tx = new PaymentTransaction
        {
            Id = Guid.NewGuid(),
            OverdueChargeId = charge.Id,
            OverdueCharge = charge,
            ExternalOrderCode = "123456",
            Amount = 10000m,
            Currency = "VND",
            Status = PaymentTransactionStatus.Pending,
            RequestedAt = Now
        };
        db.PaymentTransactions.Add(tx);
        await db.SaveChangesAsync();

        var service = CreateService(db, new StubPaymentGatewayService());

        OverduePaymentResponse single = await service.GetAsync(residentUserId, tx.Id);
        IReadOnlyList<OverduePaymentResponse> history = await service.GetHistoryAsync(residentUserId);

        Assert.Equal(tx.Id, single.Id);
        Assert.Single(history);
        await Assert.ThrowsAsync<NotFoundException>(() => service.GetAsync(Guid.NewGuid(), tx.Id));
    }

    [Fact]
    [Trait("Category", "OVERDUE-PAYMENT")]
    public async Task TryCompleteAsync_ValidWebhook_MarksChargePaidAndIsIdempotent()
    {
        await using var db = CreateDbContext();
        Guid residentUserId = Guid.NewGuid();
        OverdueCharge charge = SeedCharge(db, residentUserId, OverdueChargeStatus.Outstanding, 20000m);
        var tx = new PaymentTransaction
        {
            Id = Guid.NewGuid(),
            OverdueChargeId = charge.Id,
            OverdueCharge = charge,
            ExternalOrderCode = "987654",
            Amount = 20000m,
            Currency = "VND",
            Status = PaymentTransactionStatus.Pending,
            RequestedAt = Now.AddMinutes(-2)
        };
        db.PaymentTransactions.Add(tx);
        await db.SaveChangesAsync();

        var service = CreateService(db, new StubPaymentGatewayService());
        var webhook = new PayOSWebhookData(987654, 20000, "REF-987654", "00", "VND");

        Assert.True(await service.TryCompleteAsync(webhook));
        Assert.True(await service.TryCompleteAsync(webhook));
        Assert.False(await service.TryCompleteAsync(new PayOSWebhookData(111111, 20000, "REF-X", "00", "VND")));

        OverdueCharge updatedCharge = await db.OverdueCharges.SingleAsync(c => c.Id == charge.Id);
        PaymentTransaction updatedTx = await db.PaymentTransactions.SingleAsync(t => t.Id == tx.Id);
        Assert.Equal(OverdueChargeStatus.Paid, updatedCharge.Status);
        Assert.Equal(PaymentTransactionStatus.Success, updatedTx.Status);
    }

    private static OverduePaymentService CreateService(ApplicationDbContext db, IPaymentGatewayService gateway) =>
        new(
            db,
            gateway,
            Options.Create(new PayOSOptions
            {
                OverdueReturnUrl = "https://app.example.com/return",
                OverdueCancelUrl = "https://app.example.com/cancel"
            }),
            new FixedTimeProvider(Now),
            NullLogger<OverduePaymentService>.Instance);

    private static ApplicationDbContext CreateDbContext() => new(
        new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static OverdueCharge SeedCharge(
        ApplicationDbContext db,
        Guid residentUserId,
        OverdueChargeStatus status,
        decimal amount)
    {
        var resident = new ResidentProfile
        {
            Id = Guid.NewGuid(),
            UserId = residentUserId,
            FullName = "Resident"
        };
        var request = new DeliveryRequest
        {
            Id = Guid.NewGuid(),
            LockerId = Guid.NewGuid(),
            SystemPolicyId = Guid.NewGuid(),
            ResidentProfileId = resident.Id,
            ResidentProfile = resident
        };
        var parcel = new Parcel
        {
            Id = Guid.NewGuid(),
            DeliveryRequestId = request.Id,
            DeliveryRequest = request,
            ParcelCode = "P-001",
            Status = ParcelStatus.Overdue,
            PickupDueAt = Now.AddHours(-3),
            MaxStorageUntil = Now.AddHours(24)
        };
        var charge = new OverdueCharge
        {
            Id = Guid.NewGuid(),
            ParcelId = parcel.Id,
            Parcel = parcel,
            Amount = amount,
            RatePerHourSnapshot = 5000m,
            Currency = "VND",
            Status = status
        };
        db.AddRange(resident, request, parcel, charge);
        return charge;
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubPaymentGatewayService : IPaymentGatewayService
    {
        public Task<CreatePaymentLinkResult> CreatePaymentLinkAsync(CreatePaymentLinkRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CreatePaymentLinkResult("https://pay.example.com/checkout", "link-1", "qr-data"));

        public Task<string> GetPaymentLinkStatusAsync(long orderCode, CancellationToken cancellationToken = default) =>
            Task.FromResult("PENDING");

        public Task<string> CancelPaymentLinkAsync(long orderCode, CancellationToken cancellationToken = default) =>
            Task.FromResult("CANCELLED");

        public Task<PaymentGatewayInformation> GetPaymentLinkInformationAsync(long orderCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PaymentGatewayInformation(orderCode, 15000, 0, 15000, "PENDING", []));

        public PayOSWebhookData VerifyWebhook(PayOSWebhookPayload payload) =>
            new(1, 15000, "REF", "00", "VND");
    }
}
