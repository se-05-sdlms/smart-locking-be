using Microsoft.EntityFrameworkCore;
using smart_locking_be.Application.DTOs.DeviceInstallations;
using smart_locking_be.Application.Exceptions;
using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure.Persistence;
using smart_locking_be.Infrastructure.Services;

namespace smart_locking_be.Tests.Services;

public sealed class DeviceInstallationServiceUnitTests
{
    [Fact]
    [Trait("Category", "DEVICE-INSTALLATION")]
    public async Task RegisterAsync_NewDevice_PersistsActiveInstallation()
    {
        await using var db = CreateDbContext();
        Guid userId = Guid.NewGuid();
        db.Users.Add(ActiveResident(userId));
        await db.SaveChangesAsync();

        var service = new DeviceInstallationService(db);

        DeviceInstallationResponse response = await service.RegisterAsync(
            userId,
            new RegisterDeviceInstallationRequest(" install-1 ", "ExponentPushToken[abc123]", " android "));

        Assert.Equal("install-1", response.InstallationId);
        Assert.Equal("ExponentPushToken[abc123]", response.ExpoPushToken);
        Assert.Equal("Android", response.Platform);
        Assert.True(response.IsActive);
        Assert.Equal(1, await db.DeviceInstallations.CountAsync());
    }

    [Fact]
    [Trait("Category", "DEVICE-INSTALLATION")]
    public async Task RegisterAsync_InactiveOrNonResidentUser_ThrowsForbidden()
    {
        await using var db = CreateDbContext();
        Guid userId = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = userId,
            Email = "inactive@example.com",
            PasswordHash = "hash",
            Role = UserRole.Administrator,
            Status = UserStatus.Active
        });
        await db.SaveChangesAsync();

        var service = new DeviceInstallationService(db);

        await Assert.ThrowsAsync<ForbiddenException>(() => service.RegisterAsync(
            userId,
            new RegisterDeviceInstallationRequest("install-1", "ExpoPushToken[abc]", "ios")));
    }

    [Fact]
    [Trait("Category", "DEVICE-INSTALLATION")]
    public async Task RegisterAsync_TokenOwnedByAnotherInstallation_ThrowsConflict()
    {
        await using var db = CreateDbContext();
        Guid userId = Guid.NewGuid();
        db.Users.Add(ActiveResident(userId));
        db.DeviceInstallations.AddRange(
            new DeviceInstallation
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                InstallationId = "install-1",
                ExpoPushToken = "ExpoPushToken[token-1]",
                Platform = "Android",
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            },
            new DeviceInstallation
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                InstallationId = "install-2",
                ExpoPushToken = "ExpoPushToken[token-2]",
                Platform = "iOS",
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
        await db.SaveChangesAsync();

        var service = new DeviceInstallationService(db);

        await Assert.ThrowsAsync<ConflictException>(() => service.RegisterAsync(
            userId,
            new RegisterDeviceInstallationRequest("install-2", "ExpoPushToken[token-1]", "ios")));
    }

    [Theory]
    [InlineData("invalid-token", "android")]
    [InlineData("ExpoPushToken[abc]", "windows")]
    [Trait("Category", "DEVICE-INSTALLATION")]
    public async Task RegisterAsync_InvalidTokenOrPlatform_ThrowsBadRequest(string token, string platform)
    {
        await using var db = CreateDbContext();
        Guid userId = Guid.NewGuid();
        db.Users.Add(ActiveResident(userId));
        await db.SaveChangesAsync();

        var service = new DeviceInstallationService(db);

        await Assert.ThrowsAsync<BadRequestException>(() => service.RegisterAsync(
            userId,
            new RegisterDeviceInstallationRequest("install-1", token, platform)));
    }

    [Fact]
    [Trait("Category", "DEVICE-INSTALLATION")]
    public async Task DeactivateAsync_ExistingInstallation_SetsInactive()
    {
        await using var db = CreateDbContext();
        Guid userId = Guid.NewGuid();
        db.DeviceInstallations.Add(new DeviceInstallation
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            InstallationId = "install-1",
            ExpoPushToken = "ExpoPushToken[abc]",
            Platform = "Android",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var service = new DeviceInstallationService(db);
        await service.DeactivateAsync(userId, "install-1");

        DeviceInstallation stored = await db.DeviceInstallations.SingleAsync();
        Assert.False(stored.IsActive);
    }

    [Fact]
    [Trait("Category", "DEVICE-INSTALLATION")]
    public async Task DeactivateAsync_MissingInstallation_ThrowsNotFound()
    {
        await using var db = CreateDbContext();
        var service = new DeviceInstallationService(db);

        await Assert.ThrowsAsync<NotFoundException>(() =>
            service.DeactivateAsync(Guid.NewGuid(), "missing-install"));
    }

    private static ApplicationDbContext CreateDbContext() => new(
        new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static User ActiveResident(Guid userId) => new()
    {
        Id = userId,
        Email = $"resident-{userId:N}@example.com",
        PasswordHash = "hash",
        Role = UserRole.Resident,
        Status = UserStatus.Active
    };
}
