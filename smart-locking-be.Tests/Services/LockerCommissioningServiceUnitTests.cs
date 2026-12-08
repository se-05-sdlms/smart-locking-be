using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using smart_locking_be.Application.DTOs.Lockers;
using smart_locking_be.Application.Exceptions;
using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure.Options;
using smart_locking_be.Infrastructure.Persistence;
using smart_locking_be.Infrastructure.Services;

namespace smart_locking_be.Tests.Services;

public sealed class LockerCommissioningServiceUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
    private const string FirmwareVersion = "1.0.0";
    private const string HardwareModel = "ESP32-S3";
    private const string FirmwareSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    [Trait("Category", "LOCKER-COMMISSIONING")]
    public async Task GetAsync_MissingLocker_ThrowsNotFound()
    {
        await using var db = CreateDbContext();
        var service = CreateService(db);

        await Assert.ThrowsAsync<NotFoundException>(() => service.GetAsync(Guid.NewGuid()));
    }

    [Fact]
    [Trait("Category", "LOCKER-COMMISSIONING")]
    public async Task FourStepCommissioning_ValidSequence_ReachesHandedOverAndOperational()
    {
        await using var db = CreateDbContext();
        Guid actorId = Guid.NewGuid();
        Locker locker = SeedLocker(db);
        db.Set<LockerCommissioning>().Add(new LockerCommissioning
        {
            LockerId = locker.Id,
            Stage = LockerCommissioningStage.Declared,
            Revision = 1,
            CreatedAt = Now.AddMinutes(-10),
            UpdatedAt = Now.AddMinutes(-10)
        });
        await db.SaveChangesAsync();

        var service = CreateService(db);

        LockerCommissioningResponse bound = await service.BindAsync(
            actorId, locker.Id, new BindCommissioningDeviceRequest(1, "DEV-001", "bound"));
        Assert.Equal(LockerCommissioningStage.AwaitingDevice, bound.Stage);

        LockerCommissioningResponse configured = await service.ConfigureAsync(
            actorId, locker.Id, new ConfigureCommissioningRequest(2, FirmwareVersion, HardwareModel, FirmwareSha, true, "configured"));
        Assert.Equal(LockerCommissioningStage.Configuring, configured.Stage);

        LockerCommissioningResponse verified = await service.VerifyAsync(
            actorId, locker.Id, new VerifyCommissioningRequest(3, true, true, "verified"));
        Assert.Equal(LockerCommissioningStage.Verified, verified.Stage);

        LockerCommissioningResponse handedOver = await service.HandoverAsync(
            actorId, locker.Id, new HandoverCommissioningRequest(4, true, "handed over"));
        Assert.Equal(LockerCommissioningStage.HandedOver, handedOver.Stage);

        Locker updatedLocker = await db.Lockers.SingleAsync(l => l.Id == locker.Id);
        Assert.Equal(LockerOperationalStatus.Operational, updatedLocker.OperationalStatus);
    }

    [Fact]
    [Trait("Category", "LOCKER-COMMISSIONING")]
    public async Task VerifyAsync_BeforeConfigure_ThrowsBadRequest()
    {
        await using var db = CreateDbContext();
        Locker locker = SeedLocker(db);
        db.Set<LockerCommissioning>().Add(new LockerCommissioning
        {
            LockerId = locker.Id,
            Stage = LockerCommissioningStage.Declared,
            Revision = 1,
            CreatedAt = Now,
            UpdatedAt = Now
        });
        await db.SaveChangesAsync();

        var service = CreateService(db);

        await Assert.ThrowsAsync<ConflictException>(() =>
            service.VerifyAsync(Guid.NewGuid(), locker.Id, new VerifyCommissioningRequest(1, true, true, null)));
    }

    private static LockerCommissioningService CreateService(ApplicationDbContext db) =>
        new(
            db,
            Options.Create(new LockerCommissioningOptions
            {
                FirmwareVersion = FirmwareVersion,
                HardwareModel = HardwareModel,
                Sha256 = FirmwareSha,
                DownloadUrl = "https://github.com/se-05-sdlms/fw/releases/download/v1.0.0/fw.bin",
                InstallationGuideUrl = "https://github.com/se-05-sdlms/fw",
                ObservationFreshnessSeconds = 300
            }),
            new FixedTimeProvider(Now));

    private static ApplicationDbContext CreateDbContext() => new(
        new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static Locker SeedLocker(ApplicationDbContext db)
    {
        var locker = new Locker
        {
            Id = Guid.NewGuid(),
            Code = "LK-01",
            Address = "123 Main St",
            DeviceIdentifier = "DEV-001",
            LastSeenAt = Now,
            OperationalStatus = LockerOperationalStatus.OutOfService
        };
        var compartment = new LockerCompartment
        {
            Id = Guid.NewGuid(),
            LockerId = locker.Id,
            Locker = locker,
            Code = "C-01",
            HardwareCode = "CH-1",
            HardwareChannel = 1,
            DoorStatus = DoorStatus.Closed,
            DoorStatusObservedAt = Now,
            OperationalStatus = LockerCompartmentOperationalStatus.Operational
        };
        db.AddRange(locker, compartment);
        return locker;
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
