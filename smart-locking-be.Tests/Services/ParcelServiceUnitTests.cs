using Microsoft.EntityFrameworkCore;
using smart_locking_be.Application.DTOs.Notifications;
using smart_locking_be.Application.DTOs.Parcels;
using smart_locking_be.Application.Exceptions;
using smart_locking_be.Application.Interfaces.Services;
using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure.Persistence;
using smart_locking_be.Infrastructure.Services;

namespace smart_locking_be.Tests.Services;

public sealed class ParcelServiceUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    [Trait("Category", "PARCEL")]
    public async Task GetParcelsAsync_ResidentActiveView_FiltersByResidentAndStatus()
    {
        await using var db = CreateDbContext();
        Guid residentUserId = Guid.NewGuid();
        Parcel stored = SeedParcel(db, residentUserId, ParcelStatus.Stored, Now.AddDays(1), "P-ACTIVE");
        SeedParcel(db, residentUserId, ParcelStatus.Retrieved, Now.AddDays(1), "P-DONE");
        SeedParcel(db, Guid.NewGuid(), ParcelStatus.Stored, Now.AddDays(1), "P-OTHER");
        await db.SaveChangesAsync();

        var service = new ParcelService(db, new StubPushNotificationService(), new FixedTimeProvider(Now));

        var result = await service.GetParcelsAsync(
            residentUserId, nameof(UserRole.Resident), ParcelListView.Active, null, null, null, default);

        ParcelListItemResponse item = Assert.Single(result);
        Assert.Equal(stored.Id, item.Id);
        Assert.Equal("P-ACTIVE", item.ParcelCode);
    }

    [Fact]
    [Trait("Category", "PARCEL")]
    public async Task GetParcelAsync_WrongResident_ThrowsNotFound()
    {
        await using var db = CreateDbContext();
        Parcel parcel = SeedParcel(db, Guid.NewGuid(), ParcelStatus.Stored, Now.AddDays(1));
        await db.SaveChangesAsync();

        var service = new ParcelService(db, new StubPushNotificationService(), new FixedTimeProvider(Now));

        await Assert.ThrowsAsync<NotFoundException>(() =>
            service.GetParcelAsync(Guid.NewGuid(), nameof(UserRole.Resident), parcel.Id, default));
    }

    [Fact]
    [Trait("Category", "PARCEL")]
    public async Task GetHistoryAsync_ReturnsOrderedHistoryAndRejectsMissingParcel()
    {
        await using var db = CreateDbContext();
        Guid residentUserId = Guid.NewGuid();
        Parcel parcel = SeedParcel(db, residentUserId, ParcelStatus.Stored, Now.AddDays(1));
        db.ParcelStatusHistories.AddRange(
            new ParcelStatusHistory
            {
                Id = Guid.NewGuid(),
                ParcelId = parcel.Id,
                FromStatus = null,
                ToStatus = ParcelStatus.Stored,
                Reason = "Deposited",
                ChangedAt = Now.AddHours(-2)
            },
            new ParcelStatusHistory
            {
                Id = Guid.NewGuid(),
                ParcelId = parcel.Id,
                FromStatus = ParcelStatus.Stored,
                ToStatus = ParcelStatus.Overdue,
                Reason = "Overdue",
                ChangedAt = Now.AddHours(-1)
            });
        await db.SaveChangesAsync();

        var service = new ParcelService(db, new StubPushNotificationService(), new FixedTimeProvider(Now));

        var history = await service.GetHistoryAsync(residentUserId, nameof(UserRole.Resident), parcel.Id, default);
        Assert.Equal(2, history.Count);
        Assert.Equal(ParcelStatus.Overdue, history.First().ToStatus);

        await Assert.ThrowsAsync<NotFoundException>(() =>
            service.GetHistoryAsync(residentUserId, nameof(UserRole.Resident), Guid.NewGuid(), default));
    }

    [Fact]
    [Trait("Category", "PARCEL")]
    public async Task TransferOverdueAsync_EligibleParcel_TransitionsToRemovedAndReleasesCompartment()
    {
        await using var db = CreateDbContext();
        Guid adminId = Guid.NewGuid();
        Guid residentUserId = Guid.NewGuid();
        Parcel parcel = SeedParcel(db, residentUserId, ParcelStatus.Overdue, Now.AddHours(-1));
        db.CompartmentReservations.Add(new CompartmentReservation
        {
            Id = Guid.NewGuid(),
            DeliveryRequestId = parcel.DeliveryRequestId,
            LockerCompartmentId = parcel.DeliveryRequest.AllocatedCompartmentId!.Value,
            ReservedAt = Now.AddDays(-2),
            ExpiresAt = Now.AddDays(1)
        });
        await db.SaveChangesAsync();

        var push = new StubPushNotificationService();
        var service = new ParcelService(db, push, new FixedTimeProvider(Now));

        OverdueTransferResponse response = await service.TransferOverdueAsync(
            adminId, nameof(UserRole.Administrator), parcel.Id);

        Assert.Equal(nameof(ParcelStatus.Removed), response.Status);
        Parcel updated = await db.Parcels.SingleAsync(p => p.Id == parcel.Id);
        Assert.Equal(ParcelStatus.Removed, updated.Status);
        Assert.Equal(Now, updated.RemovedAt);
        Assert.NotNull((await db.CompartmentReservations.SingleAsync()).ReleasedAt);
        Assert.True(push.TransferredEnqueued);
    }

    [Fact]
    [Trait("Category", "PARCEL")]
    public async Task TransferOverdueAsync_NotYetExpiredStorage_ThrowsConflict()
    {
        await using var db = CreateDbContext();
        Parcel parcel = SeedParcel(db, Guid.NewGuid(), ParcelStatus.Stored, Now.AddHours(2));
        await db.SaveChangesAsync();

        var service = new ParcelService(db, new StubPushNotificationService(), new FixedTimeProvider(Now));

        await Assert.ThrowsAsync<ConflictException>(() =>
            service.TransferOverdueAsync(Guid.NewGuid(), nameof(UserRole.Administrator), parcel.Id));
    }

    [Fact]
    [Trait("Category", "PARCEL")]
    public async Task FinalizeRetrievalAsync_StoredParcel_TransitionsToRetrievedAndIsIdempotent()
    {
        await using var db = CreateDbContext();
        Guid residentUserId = Guid.NewGuid();
        Parcel parcel = SeedParcel(db, residentUserId, ParcelStatus.Stored, Now.AddDays(1));
        await db.SaveChangesAsync();

        var service = new ParcelService(db, new StubPushNotificationService(), new FixedTimeProvider(Now));

        await service.FinalizeRetrievalAsync(parcel.Id, residentUserId, Now);
        await service.FinalizeRetrievalAsync(parcel.Id, residentUserId, Now.AddMinutes(5));

        Parcel updated = await db.Parcels.SingleAsync(p => p.Id == parcel.Id);
        Assert.Equal(ParcelStatus.Retrieved, updated.Status);
        Assert.Equal(Now, updated.RetrievedAt);
        Assert.Equal(1, await db.ParcelStatusHistories.CountAsync(h => h.ParcelId == parcel.Id));
    }

    [Fact]
    [Trait("Category", "PARCEL")]
    public async Task FinalizeRetrievalAsync_MissingParcel_ThrowsNotFound()
    {
        await using var db = CreateDbContext();
        var service = new ParcelService(db, new StubPushNotificationService(), new FixedTimeProvider(Now));

        await Assert.ThrowsAsync<NotFoundException>(() =>
            service.FinalizeRetrievalAsync(Guid.NewGuid(), Guid.NewGuid(), Now));
    }

    private static ApplicationDbContext CreateDbContext() => new(
        new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static Parcel SeedParcel(
        ApplicationDbContext db,
        Guid residentUserId,
        ParcelStatus status,
        DateTimeOffset maxStorageUntil,
        string code = "PARCEL-001")
    {
        var locker = new Locker
        {
            Id = Guid.NewGuid(),
            Code = "LK-01",
            Address = "123 Main St",
            RecoveryAddress = "Lobby Desk"
        };
        var compartment = new LockerCompartment
        {
            Id = Guid.NewGuid(),
            LockerId = locker.Id,
            Locker = locker,
            Code = "C-01",
            HardwareChannel = 1
        };
        var resident = new ResidentProfile
        {
            Id = Guid.NewGuid(),
            UserId = residentUserId,
            FullName = "Resident"
        };
        var policy = new SystemPolicy
        {
            Id = Guid.NewGuid(),
            IsActive = true
        };
        var request = new DeliveryRequest
        {
            Id = Guid.NewGuid(),
            LockerId = locker.Id,
            Locker = locker,
            AllocatedCompartmentId = compartment.Id,
            AllocatedCompartment = compartment,
            ResidentProfileId = resident.Id,
            ResidentProfile = resident,
            SystemPolicyId = policy.Id,
            SystemPolicy = policy,
            Status = DeliveryRequestStatus.Allocated
        };
        var parcel = new Parcel
        {
            Id = Guid.NewGuid(),
            DeliveryRequestId = request.Id,
            DeliveryRequest = request,
            ParcelCode = code,
            Status = status,
            StoredAt = Now.AddHours(-5),
            PickupDueAt = Now.AddHours(12),
            MaxStorageUntil = maxStorageUntil,
            CreatedAt = Now.AddHours(-5),
            UpdatedAt = Now.AddHours(-5)
        };

        db.AddRange(locker, compartment, resident, policy, request, parcel);
        return parcel;
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubPushNotificationService : IPushNotificationService
    {
        public bool TransferredEnqueued { get; private set; }

        public Guid EnqueueDeliveryApprovalRequest(Guid residentUserId, Guid deliveryRequestId, string lockerCode) => Guid.NewGuid();
        public Guid EnqueueReturnNotification(Guid residentUserId, Guid returnRequestId, string type, string title, string message) => Guid.NewGuid();
        public Task TrySendAsync(Guid notificationId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<int> RetryPendingDeliveryApprovalNotificationsAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Guid EnqueueParcelTransferred(Guid residentUserId, Guid deliveryRequestId, Guid parcelId, string collectionAddress)
        {
            TransferredEnqueued = true;
            return Guid.NewGuid();
        }
        public Guid EnqueueParcelStored(Guid residentUserId, Guid deliveryRequestId, Guid parcelId, string lockerCode, string compartmentCode) => Guid.NewGuid();
        public Guid EnqueueParcelPickupReminder(Guid residentUserId, Guid deliveryRequestId, Guid parcelId, string lockerCode, int daysUntilTransfer, bool isOverdue) => Guid.NewGuid();
        public Guid EnqueueProactiveEarlyPickupSuggestion(Guid residentUserId, Guid deliveryRequestId, Guid parcelId, string message) => Guid.NewGuid();
        public Guid EnqueueOperatorCapacityAlert(Guid operatorUserId, Guid lockerId, string lockerCode, int targetCompartmentsToFree, DateTimeOffset? deadlineAt, string? note = null) => Guid.NewGuid();
    }
}
