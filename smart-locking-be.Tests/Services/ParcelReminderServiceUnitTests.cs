using Microsoft.EntityFrameworkCore;
using smart_locking_be.Application.Interfaces.Services;
using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure.Persistence;
using smart_locking_be.Infrastructure.Services;

namespace smart_locking_be.Tests.Services;

public sealed class ParcelReminderServiceUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    [Trait("Category", "PARCEL-REMINDER")]
    public async Task SendDailyRemindersAsync_EligibleParcel_EnqueuesAndSendsOncePerDay()
    {
        await using var db = CreateDbContext();
        Guid residentUserId = Guid.NewGuid();
        var locker = new Locker { Id = Guid.NewGuid(), Code = "LK-01", Address = "123 Main St" };
        var resident = new ResidentProfile { Id = Guid.NewGuid(), UserId = residentUserId, FullName = "Resident" };
        var policy = new SystemPolicy
        {
            Id = Guid.NewGuid(),
            OverdueStartAfterHours = 24,
            MaxStorageHours = 72,
            PickupReminderStartDay = 1,
            IsActive = true
        };
        var request = new DeliveryRequest
        {
            Id = Guid.NewGuid(),
            LockerId = locker.Id,
            Locker = locker,
            ResidentProfileId = resident.Id,
            ResidentProfile = resident,
            SystemPolicyId = policy.Id,
            SystemPolicy = policy
        };
        var request2 = new DeliveryRequest
        {
            Id = Guid.NewGuid(),
            LockerId = locker.Id,
            Locker = locker,
            ResidentProfileId = resident.Id,
            ResidentProfile = resident,
            SystemPolicyId = policy.Id,
            SystemPolicy = policy
        };
        var eligible = new Parcel
        {
            Id = Guid.NewGuid(),
            DeliveryRequestId = request.Id,
            DeliveryRequest = request,
            ParcelCode = "P-ELIGIBLE",
            Status = ParcelStatus.Stored,
            StoredAt = Now.AddHours(-30),
            PickupDueAt = Now.AddHours(-6),
            MaxStorageUntil = Now.AddHours(42)
        };
        var retrieved = new Parcel
        {
            Id = Guid.NewGuid(),
            DeliveryRequestId = request2.Id,
            DeliveryRequest = request2,
            ParcelCode = "P-DONE",
            Status = ParcelStatus.Retrieved,
            StoredAt = Now.AddHours(-30),
            PickupDueAt = Now.AddHours(-6),
            MaxStorageUntil = Now.AddHours(42)
        };
        db.AddRange(locker, resident, policy, request, request2, eligible, retrieved);
        await db.SaveChangesAsync();

        var push = new StubPushNotificationService(db, Now);
        var service = new ParcelReminderService(db, new FixedTimeProvider(Now), push);

        int firstRun = await service.SendDailyRemindersAsync();
        int secondRun = await service.SendDailyRemindersAsync();

        Assert.Equal(1, firstRun);
        Assert.Equal(0, secondRun);
        Assert.Equal(1, push.SentCount);
    }

    private static ApplicationDbContext CreateDbContext() => new(
        new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubPushNotificationService(ApplicationDbContext db, DateTimeOffset now) : IPushNotificationService
    {
        public int SentCount { get; private set; }

        public Guid EnqueueDeliveryApprovalRequest(Guid residentUserId, Guid deliveryRequestId, string lockerCode) => Guid.NewGuid();
        public Guid EnqueueReturnNotification(Guid residentUserId, Guid returnRequestId, string type, string title, string message) => Guid.NewGuid();
        public Task<int> RetryPendingDeliveryApprovalNotificationsAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Guid EnqueueParcelTransferred(Guid residentUserId, Guid deliveryRequestId, Guid parcelId, string collectionAddress) => Guid.NewGuid();
        public Guid EnqueueParcelStored(Guid residentUserId, Guid deliveryRequestId, Guid parcelId, string lockerCode, string compartmentCode) => Guid.NewGuid();
        public Guid EnqueueProactiveEarlyPickupSuggestion(Guid residentUserId, Guid deliveryRequestId, Guid parcelId, string message) => Guid.NewGuid();
        public Guid EnqueueOperatorCapacityAlert(Guid operatorUserId, Guid lockerId, string lockerCode, int targetCompartmentsToFree, DateTimeOffset? deadlineAt, string? note = null) => Guid.NewGuid();

        public Guid EnqueueParcelPickupReminder(Guid residentUserId, Guid deliveryRequestId, Guid parcelId, string lockerCode, int daysUntilTransfer, bool isOverdue)
        {
            Guid id = Guid.NewGuid();
            db.Notifications.Add(new Notification
            {
                Id = id,
                UserId = residentUserId,
                ParcelId = parcelId,
                DeliveryRequestId = deliveryRequestId,
                Type = "ParcelPickupReminder",
                Channel = NotificationChannel.InApp,
                Title = "Reminder",
                Message = "Pick up your parcel",
                CreatedAt = now
            });
            return id;
        }

        public Task TrySendAsync(Guid notificationId, CancellationToken cancellationToken = default)
        {
            SentCount++;
            return Task.CompletedTask;
        }
    }
}
