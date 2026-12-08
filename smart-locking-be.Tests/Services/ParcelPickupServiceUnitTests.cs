using Microsoft.EntityFrameworkCore;
using smart_locking_be.Application.DTOs.Lockers;
using smart_locking_be.Application.DTOs.Parcels;
using smart_locking_be.Application.Exceptions;
using smart_locking_be.Application.Interfaces.Services;
using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure.Persistence;
using smart_locking_be.Infrastructure.Services;

namespace smart_locking_be.Tests.Services;

public sealed class ParcelPickupServiceUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    [Trait("Category", "PARCEL-PICKUP")]
    public async Task UnlockAsync_ValidResidentAndStoredParcel_DispatchesOpenAndReturnsResponse()
    {
        await using var db = CreateDbContext();
        Guid residentUserId = Guid.NewGuid();
        Parcel parcel = SeedParcel(db, residentUserId, ParcelStatus.Stored, Now.AddHours(10), enableRemoteUnlock: true);
        await db.SaveChangesAsync();

        var lockerAccess = new StubLockerAccessService();
        var service = new ParcelPickupService(db, lockerAccess, new FixedTimeProvider(Now));

        PickupUnlockResponse response = await service.UnlockAsync(
            residentUserId, parcel.Id, "127.0.0.1", "Mobile", default, "LK-01");

        Assert.Equal(parcel.Id, response.ParcelId);
        Assert.Equal(LockerAccessResult.Succeeded, response.Result);
        Assert.NotNull(lockerAccess.LastRequest);
        Assert.Equal(LockerAccessType.ResidentPickup, lockerAccess.LastRequest!.AccessType);
    }

    [Fact]
    [Trait("Category", "PARCEL-PICKUP")]
    public async Task UnlockAsync_WrongResident_ThrowsForbidden()
    {
        await using var db = CreateDbContext();
        Parcel parcel = SeedParcel(db, Guid.NewGuid(), ParcelStatus.Stored, Now.AddHours(10));
        await db.SaveChangesAsync();

        var service = new ParcelPickupService(db, new StubLockerAccessService(), new FixedTimeProvider(Now));

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            service.UnlockAsync(Guid.NewGuid(), parcel.Id, null, null));
    }

    [Fact]
    [Trait("Category", "PARCEL-PICKUP")]
    public async Task UnlockAsync_OutstandingOverdueCharge_ThrowsConflict()
    {
        await using var db = CreateDbContext();
        Guid residentUserId = Guid.NewGuid();
        Parcel parcel = SeedParcel(db, residentUserId, ParcelStatus.Overdue, Now.AddHours(10));
        db.OverdueCharges.Add(new OverdueCharge
        {
            Id = Guid.NewGuid(),
            ParcelId = parcel.Id,
            Amount = 10000,
            Currency = "VND",
            Status = OverdueChargeStatus.Outstanding
        });
        await db.SaveChangesAsync();

        var service = new ParcelPickupService(db, new StubLockerAccessService(), new FixedTimeProvider(Now));

        await Assert.ThrowsAsync<ConflictException>(() =>
            service.UnlockAsync(residentUserId, parcel.Id, null, null));
    }

    [Fact]
    [Trait("Category", "PARCEL-PICKUP")]
    public async Task UnlockAsync_QrMismatch_ThrowsConflict()
    {
        await using var db = CreateDbContext();
        Guid residentUserId = Guid.NewGuid();
        Parcel parcel = SeedParcel(db, residentUserId, ParcelStatus.Stored, Now.AddHours(10));
        await db.SaveChangesAsync();

        var service = new ParcelPickupService(db, new StubLockerAccessService(), new FixedTimeProvider(Now));

        await Assert.ThrowsAsync<ConflictException>(() =>
            service.UnlockAsync(residentUserId, parcel.Id, null, null, default, "WRONG-CODE"));
    }

    [Fact]
    [Trait("Category", "PARCEL-PICKUP")]
    public async Task ConfirmPickupAsync_ValidAccessEvent_TransitionsToRetrieved()
    {
        await using var db = CreateDbContext();
        Guid residentUserId = Guid.NewGuid();
        Parcel parcel = SeedParcel(db, residentUserId, ParcelStatus.Stored, Now.AddHours(10));
        var accessEvent = new LockerAccessEvent
        {
            Id = Guid.NewGuid(),
            LockerId = parcel.DeliveryRequest.LockerId,
            LockerCompartmentId = parcel.DeliveryRequest.AllocatedCompartmentId!.Value,
            ParcelId = parcel.Id,
            UserId = residentUserId,
            AccessType = LockerAccessType.ResidentPickup,
            AccessMethod = LockerAccessMethod.RemoteApp,
            Result = LockerAccessResult.Succeeded,
            OccurredAt = Now.AddMinutes(-1)
        };
        db.LockerAccessEvents.Add(accessEvent);
        await db.SaveChangesAsync();

        var service = new ParcelPickupService(db, new StubLockerAccessService(), new FixedTimeProvider(Now));

        PickupConfirmationResponse response = await service.ConfirmPickupAsync(accessEvent.Id);

        Assert.Equal(ParcelStatus.Retrieved, response.Status);
        Assert.Equal(Now, response.RetrievedAt);
    }

    [Fact]
    [Trait("Category", "PARCEL-PICKUP")]
    public async Task ConfirmPickupAsync_MissingOrInvalidEvent_Throws()
    {
        await using var db = CreateDbContext();
        var service = new ParcelPickupService(db, new StubLockerAccessService(), new FixedTimeProvider(Now));

        await Assert.ThrowsAsync<NotFoundException>(() => service.ConfirmPickupAsync(Guid.NewGuid()));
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
        bool enableRemoteUnlock = true)
    {
        var locker = new Locker
        {
            Id = Guid.NewGuid(),
            Code = "LK-01",
            Address = "123 Main St",
            RecoveryAddress = "Lobby"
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
            EnableRemoteUnlock = enableRemoteUnlock,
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
            ParcelCode = "P-001",
            Status = status,
            StoredAt = Now.AddHours(-2),
            PickupDueAt = Now.AddHours(5),
            MaxStorageUntil = maxStorageUntil
        };
        db.AddRange(locker, compartment, resident, policy, request, parcel);
        return parcel;
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubLockerAccessService : ILockerAccessService
    {
        public OpenLockerRequest? LastRequest { get; private set; }

        public Task<OpenLockerResponse> OpenAsync(OpenLockerRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(new OpenLockerResponse(Guid.NewGuid(), request.LockerId, request.LockerCompartmentId, "C-01", 1, LockerAccessResult.Succeeded, null, Now));
        }
    }
}
