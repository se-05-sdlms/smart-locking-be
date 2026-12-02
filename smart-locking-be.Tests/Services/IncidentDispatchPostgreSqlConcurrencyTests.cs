using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using smart_locking_be.Application.DTOs.Incidents;
using smart_locking_be.Application.DTOs.Lockers;
using smart_locking_be.Application.Exceptions;
using smart_locking_be.Application.Interfaces.Services;
using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure.Auth;
using smart_locking_be.Infrastructure.Options;
using smart_locking_be.Infrastructure.Persistence;
using smart_locking_be.Infrastructure.Services;

namespace smart_locking_be.Tests.Services;

/// <summary>
/// PostgreSQL relational concurrency &amp; unique partial index regression tests.
/// Prepared for execution against a disposable PostgreSQL instance via SMART_LOCKING_TEST_POSTGRES (or BOXORA_TEST_PG_CONNECTION).
/// </summary>
public sealed class IncidentDispatchPostgreSqlConcurrencyTests : IAsyncLifetime
{
    private readonly string databaseName = $"smart_locking_incident_pg_test_{Guid.NewGuid():N}";
    private string connectionString = string.Empty;
    private string adminConnectionString = string.Empty;

    internal static string? GetConnectionString() =>
        Environment.GetEnvironmentVariable("SMART_LOCKING_TEST_POSTGRES")
        ?? Environment.GetEnvironmentVariable("BOXORA_TEST_PG_CONNECTION");

    public async Task InitializeAsync()
    {
        string? configured = GetConnectionString();
        if (string.IsNullOrWhiteSpace(configured)) return;
        var builder = new NpgsqlConnectionStringBuilder(configured) { Database = "postgres" };
        adminConnectionString = builder.ConnectionString;
        await using var admin = new NpgsqlConnection(adminConnectionString);
        await admin.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", admin);
        await create.ExecuteNonQueryAsync();
        builder.Database = databaseName;
        connectionString = builder.ConnectionString;
        await using var setupDb = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connectionString).Options);
        await setupDb.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        if (string.IsNullOrEmpty(adminConnectionString)) return;
        await using var admin = new NpgsqlConnection(adminConnectionString);
        await admin.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{databaseName}\" WITH (FORCE)", admin);
        await drop.ExecuteNonQueryAsync();
    }

    [IncidentPostgresFact]
    public async Task ConcurrentSiteVisitCreation_ProducesSingleActiveDispatchViaRowLockAndUniqueIndex()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(connectionString)
            .Options;

        await using var setupDb = new ApplicationDbContext(options);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        var locker = new Locker
        {
            Id = Guid.NewGuid(),
            Code = $"LK-PG-{Guid.NewGuid():N}"[..14],
            Address = "PG Concurrency Test",
            OperationalStatus = LockerOperationalStatus.Operational,
            ConnectionStatus = LockerConnectionStatus.Offline,
            CreatedAt = now,
            UpdatedAt = now
        };
        var res1 = new User
        {
            Id = Guid.NewGuid(),
            PhoneNumber = $"09{Random.Shared.Next(10000000, 99999999)}",
            Email = $"{Guid.NewGuid():N}@pg.test",
            PasswordHash = "h",
            Role = UserRole.Resident,
            Status = UserStatus.Active,
            CreatedAt = now,
            UpdatedAt = now
        };
        var res2 = new User
        {
            Id = Guid.NewGuid(),
            PhoneNumber = $"09{Random.Shared.Next(10000000, 99999999)}",
            Email = $"{Guid.NewGuid():N}@pg.test",
            PasswordHash = "h",
            Role = UserRole.Resident,
            Status = UserStatus.Active,
            CreatedAt = now,
            UpdatedAt = now
        };
        setupDb.Lockers.Add(locker);
        setupDb.Users.AddRange(res1, res2);
        setupDb.ResidentProfiles.AddRange(
            new ResidentProfile { Id = Guid.NewGuid(), UserId = res1.Id, FullName = "PG Res 1", RegisteredLockerId = locker.Id, CreatedAt = now, UpdatedAt = now },
            new ResidentProfile { Id = Guid.NewGuid(), UserId = res2.Id, FullName = "PG Res 2", RegisteredLockerId = locker.Id, CreatedAt = now, UpdatedAt = now });
        await setupDb.SaveChangesAsync();

        await using var dbA = new ApplicationDbContext(options);
        await using var dbB = new ApplicationDbContext(options);
        var svcA = new IncidentService(dbA, TimeProvider.System, new Sha256TokenHashService(), null, Options.Create(new IncidentSlaOptions()));
        var svcB = new IncidentService(dbB, TimeProvider.System, new Sha256TokenHashService(), null, Options.Create(new IncidentSlaOptions()));

        var taskA = svcA.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest("Locker", "Tủ lỗi A", "Mất nguồn A", LockerId: locker.Id));
        var taskB = svcB.CreateResidentIncidentAsync(res2.Id, new CreateIncidentRequest("Locker", "Tủ lỗi B", "Mất nguồn B", LockerId: locker.Id));
        var results = await Task.WhenAll(taskA, taskB);

        Assert.Null(results[0].ActiveDispatch);
        Assert.Null(results[1].ActiveDispatch);

        List<Incident> saved = await setupDb.Incidents.AsNoTracking()
            .Where(i => i.Id == results[0].Id || i.Id == results[1].Id)
            .ToListAsync();
        Assert.Equal(2, saved.Count);
        Assert.All(saved, i => Assert.NotNull(i.LockerDispatchId));
        Assert.Equal(saved[0].LockerDispatchId, saved[1].LockerDispatchId);

        int activeCount = await setupDb.LockerDispatches.CountAsync(
            d => d.LockerId == locker.Id &&
                 (d.Status == LockerDispatchStatus.Queued || d.Status == LockerDispatchStatus.EnRoute || d.Status == LockerDispatchStatus.OnSite));
        Assert.Equal(1, activeCount);
    }

    [IncidentPostgresFact]
    public async Task LockerScopeLock_DoesNotDeadlockWithLockerAccessServiceParcelLockAndForeignKeyInsert()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(connectionString)
            .Options;

        await using var setupDb = new ApplicationDbContext(options);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        var locker = new Locker
        {
            Id = Guid.NewGuid(),
            Code = $"LK-LK-{Guid.NewGuid():N}"[..14],
            DeviceIdentifier = $"DEV-{Guid.NewGuid():N}"[..12],
            Address = "PG Lock Compatibility Test",
            OperationalStatus = LockerOperationalStatus.Operational,
            ConnectionStatus = LockerConnectionStatus.Online,
            CreatedAt = now,
            UpdatedAt = now
        };
        var comp = new LockerCompartment
        {
            Id = Guid.NewGuid(),
            LockerId = locker.Id,
            Code = "C01",
            HardwareChannel = 1,
            OperationalStatus = LockerCompartmentOperationalStatus.Operational,
            CreatedAt = now,
            UpdatedAt = now
        };
        var user = new User
        {
            Id = Guid.NewGuid(),
            PhoneNumber = $"09{Random.Shared.Next(10000000, 99999999)}",
            Email = $"{Guid.NewGuid():N}@pg.test",
            PasswordHash = "h",
            Role = UserRole.Resident,
            Status = UserStatus.Active,
            CreatedAt = now,
            UpdatedAt = now
        };
        var resident = new ResidentProfile
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            FullName = "PG Lock Resident",
            RegisteredLockerId = locker.Id,
            CreatedAt = now,
            UpdatedAt = now
        };
        SystemPolicy? policy = await setupDb.SystemPolicies.FirstOrDefaultAsync();
        if (policy is null)
        {
            int nextVersion = (await setupDb.SystemPolicies.MaxAsync(p => (int?)p.Version) ?? 0) + 1;
            policy = new SystemPolicy
            {
                Id = Guid.NewGuid(),
                Version = nextVersion,
                DefaultApprovalMode = DeliveryApprovalMode.Auto,
                GuestSessionTimeoutMinutes = 15,
                ManualApprovalTimeoutMinutes = 10,
                CompartmentReservationMinutes = 10,
                OverdueStartAfterHours = 24,
                OverdueFeePerHour = 5000m,
                Currency = "VND",
                MaxStorageHours = 72,
                ClearanceEligibilityAfterHours = 120,
                ClearanceNoticeBeforeHours = 24,
                PickupReminderStartDay = 5,
                OtpMaxAttempts = 5,
                OtpLockoutMinutes = 15,
                EnableOtp = true,
                EnableRemoteUnlock = true,
                EffectiveFrom = now.AddDays(-1),
                IsActive = false,
                CreatedByUserId = user.Id,
                CreatedAt = now
            };
            setupDb.SystemPolicies.Add(policy);
        }
        var delivery = new DeliveryRequest
        {
            Id = Guid.NewGuid(),
            LockerId = locker.Id,
            ResidentProfileId = resident.Id,
            SystemPolicyId = policy.Id,
            AllocatedCompartmentId = comp.Id,
            GuestSessionTokenHash = $"hash-{Guid.NewGuid():N}",
            Status = DeliveryRequestStatus.Deposited,
            LastActivityAt = now,
            SessionExpiresAt = now.AddHours(1),
            CreatedAt = now,
            UpdatedAt = now
        };
        var parcel = new Parcel
        {
            Id = Guid.NewGuid(),
            DeliveryRequestId = delivery.Id,
            ParcelCode = $"P-{Guid.NewGuid():N}"[..10],
            Status = ParcelStatus.Stored,
            StoredAt = now,
            PickupDueAt = now.AddHours(24),
            MaxStorageUntil = now.AddHours(72),
            CreatedAt = now,
            UpdatedAt = now
        };
        setupDb.Lockers.Add(locker);
        setupDb.LockerCompartments.Add(comp);
        setupDb.Users.Add(user);
        setupDb.ResidentProfiles.Add(resident);
        setupDb.DeliveryRequests.Add(delivery);
        setupDb.Parcels.Add(parcel);
        await setupDb.SaveChangesAsync();

        await using var dbLockerScope = new ApplicationDbContext(options);
        await using var dbAccess = new ApplicationDbContext(options);
        await using var txLocker = await dbLockerScope.Database.BeginTransactionAsync();
        await LockerAvailability.LockScopeAsync(dbLockerScope, locker.Id, CancellationToken.None);

        // Keep txLocker open while dbAccess acquires ParcelTransitionLock and inserts LockerAccessEvent (FK KEY SHARE on Locker).
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var accessService = new LockerAccessService(dbAccess, new NoopCommandDispatcher(), TimeProvider.System);
        OpenLockerResponse openResponse = await accessService.OpenAsync(
            new OpenLockerRequest(
                locker.Id,
                comp.Id,
                user.Id,
                null,
                parcel.Id,
                null,
                LockerAccessType.ResidentPickup,
                LockerAccessMethod.RemoteApp,
                null,
                null),
            timeoutCts.Token);

        Assert.Equal(LockerAccessResult.Succeeded, openResponse.Result);
        Assert.True(await setupDb.LockerAccessEvents.AnyAsync(e => e.Id == openResponse.AccessEventId, timeoutCts.Token));

        // ParcelTransitionLock returns null when joining an existing transaction and preserves CurrentTransaction.
        await using var txParcel = await ParcelTransitionLock.AcquireAsync(dbLockerScope, parcel.Id, timeoutCts.Token);
        Assert.Null(txParcel);
        Assert.Equal(txLocker.TransactionId, dbLockerScope.Database.CurrentTransaction?.TransactionId);
        await txLocker.CommitAsync();
    }

    [IncidentPostgresFact]
    public async Task PostgreSqlConcurrentAdminAndOperatorAcceptance_RecordsOneTransition()
    {
        var dbOptions = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connectionString).Options;
        await using var setup = new ApplicationDbContext(dbOptions);
        var clock = new IncidentDispatchWorkflowUnitTests.MutableTimeProvider(DateTimeOffset.UtcNow);
        var (admin, op, _, locker, _, _, resident, _, _) = IncidentDispatchWorkflowUnitTests.SeedScenario(setup, clock.GetUtcNow());
        var settings = Options.Create(new IncidentSlaOptions());
        var setupService = new IncidentService(setup, clock, new Sha256TokenHashService(), null, settings);
        const string opRole = nameof(UserRole.LockerOperator);
        var incident = await setupService.CreateResidentIncidentAsync(resident.Id,
            new CreateIncidentRequest("Other", "SLA race", "Acknowledge race", LockerId: locker.Id, Category: "Other"));
        clock.Advance(TimeSpan.FromHours(9));
        var assigned = await setupService.AssignOperatorAsync(admin.Id, incident.Id, new AssignIncidentOperatorRequest(op.Id));
        Assert.Equal(1, (await new IncidentSlaService(setup, settings, clock).RunAsync()).Escalated);
        var detail = await setupService.GetIncidentAsync(op.Id, opRole, incident.Id);
        Assert.NotNull(detail.SlaEscalationId);
        Assert.True(detail.EscalatedAt > assigned.UpdatedAt);
        var queue = await setupService.GetOperationalIncidentsAsync(op.Id, opRole, status: null, awaitingAcknowledgement: true);
        Assert.Equal(incident.Id, Assert.Single(queue).Id);
        Assert.Equal(1, (await setupService.GetOperationalSummaryAsync(op.Id, opRole)).AwaitingAcknowledgement);
        clock.Advance(TimeSpan.FromMinutes(1));

        await using var adminDb = new ApplicationDbContext(dbOptions);
        await using var opDb = new ApplicationDbContext(dbOptions);
        var adminService = new IncidentService(adminDb, clock, new Sha256TokenHashService(), null, settings);
        var opService = new IncidentService(opDb, clock, new Sha256TokenHashService(), null, settings);
        var opClaim = new UpdateIncidentStatusRequest(IncidentStatus.Investigating, ExpectedSlaEscalationId: detail.SlaEscalationId);
        var adminClaim = adminService.UpdateStatusAsync(admin.Id, nameof(UserRole.Administrator), incident.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
        var opResult = Record.ExceptionAsync(() => opService.UpdateStatusAsync(op.Id, opRole, incident.Id, opClaim));
        await Task.WhenAll(adminClaim, opResult);
        Assert.Equal(IncidentStatus.Investigating, (await adminClaim).Status);
        Exception? rejected = await opResult;
        if (rejected is not null)
        {
            Assert.IsType<ConflictException>(rejected);
        }

        var action = await setup.IncidentActions.AsNoTracking().SingleAsync(a => a.IncidentId == incident.Id &&
            a.FromStatus == IncidentStatus.Escalated && a.ToStatus == IncidentStatus.Investigating);
        Assert.Equal(rejected is null ? op.Id : admin.Id, action.ActionByUserId);
        Assert.Equal(IncidentStatus.Investigating, (await setupService.GetIncidentAsync(op.Id, opRole, incident.Id)).Status);
    }

    private sealed class NoopCommandDispatcher : ILockerCommandDispatcher
    {
        public Task DispatchUnlockAsync(LockerUnlockCommand command, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class IncidentPostgresFactAttribute : FactAttribute
    {
        public IncidentPostgresFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(GetConnectionString()))
            {
                Skip = "Set SMART_LOCKING_TEST_POSTGRES (or BOXORA_TEST_PG_CONNECTION) to an account allowed to create disposable PostgreSQL test databases.";
            }
        }
    }
}
