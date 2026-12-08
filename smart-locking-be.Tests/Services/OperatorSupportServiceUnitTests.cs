using Microsoft.EntityFrameworkCore;
using smart_locking_be.Application.DTOs.Users;
using smart_locking_be.Application.Exceptions;
using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure.Persistence;
using smart_locking_be.Infrastructure.Services;

namespace smart_locking_be.Tests.Services;

public sealed class OperatorSupportServiceUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    [Trait("Category", "OPERATOR-SUPPORT")]
    public async Task GetPublicAsync_UnknownCode_ThrowsNotFound()
    {
        await using var db = CreateDbContext();
        var service = new OperatorSupportService(db, new FixedTimeProvider(Now));

        await Assert.ThrowsAsync<NotFoundException>(() => service.GetPublicAsync("MISSING", default));
    }

    [Fact]
    [Trait("Category", "OPERATOR-SUPPORT")]
    public async Task SaveSettingsAsync_And_GetPublicAsync_ReturnsFallbackSupportSettings()
    {
        await using var db = CreateDbContext();
        Guid adminId = Guid.NewGuid();
        var locker = new Locker { Id = Guid.NewGuid(), Code = "LK-01", Address = "123 Main St" };
        db.Lockers.Add(locker);
        await db.SaveChangesAsync();

        var service = new OperatorSupportService(db, new FixedTimeProvider(Now));
        await service.SaveSettingsAsync(adminId, locker.Id,
            new SaveLockerSupportSettingsRequest("Lobby Desk", "0901234567", "Call lobby desk", "08:00-18:00"), default);

        LockerSupportResponse support = await service.GetPublicAsync("LK-01", default);
        Assert.True(support.IsAvailable);
        Assert.True(support.IsFallback);
        Assert.Equal("0901234567", support.PhoneNumber);
    }

    [Fact]
    [Trait("Category", "OPERATOR-SUPPORT")]
    public async Task SaveContactAsync_And_GetContactAsync_PersistsForOperator()
    {
        await using var db = CreateDbContext();
        Guid adminId = Guid.NewGuid();
        Guid operatorId = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = operatorId,
            Email = "op@example.com",
            PasswordHash = "hash",
            Role = UserRole.LockerOperator,
            Status = UserStatus.Active
        });
        await db.SaveChangesAsync();

        var service = new OperatorSupportService(db, new FixedTimeProvider(Now));
        OperatorSupportContactResponse saved = await service.SaveContactAsync(
            adminId,
            operatorId,
            new SaveOperatorSupportContactRequest("Operator A", "0909876543", true, 420, 127, 480, 1080, "Call anytime"),
            default);

        OperatorSupportContactResponse? loaded = await service.GetContactAsync(operatorId, default);
        Assert.NotNull(loaded);
        Assert.Equal(saved.WorkPhoneNumber, loaded!.WorkPhoneNumber);
        Assert.Equal("Operator A", loaded.DisplayName);
    }

    [Fact]
    [Trait("Category", "OPERATOR-SUPPORT")]
    public async Task GetForUserAsync_UnrelatedResident_ThrowsForbidden()
    {
        await using var db = CreateDbContext();
        var locker = new Locker { Id = Guid.NewGuid(), Code = "LK-01", Address = "123 Main St" };
        db.Lockers.Add(locker);
        await db.SaveChangesAsync();

        var service = new OperatorSupportService(db, new FixedTimeProvider(Now));

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            service.GetForUserAsync(Guid.NewGuid(), nameof(UserRole.Resident), locker.Id, default));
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
