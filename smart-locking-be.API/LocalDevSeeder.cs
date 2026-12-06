using Microsoft.EntityFrameworkCore;
using smart_locking_be.Application.Interfaces.Services;
using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure.Persistence;

namespace smart_locking_be.API;

public static class LocalDevSeeder
{
    public static async Task SeedIfEmptyAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        if (await db.Users.AnyAsync()) return;

        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHashService>();
        var now = DateTimeOffset.UtcNow;
        var passwordHash = hasher.HashPassword("admin123@");

        // 1. System Policy
        var policy = new SystemPolicy
        {
            Id = Guid.NewGuid(),
            Version = 1,
            IsActive = true,
            DefaultApprovalMode = DeliveryApprovalMode.Manual,
            GuestSessionTimeoutMinutes = 30,
            ManualApprovalTimeoutMinutes = 15,
            CompartmentReservationMinutes = 10,
            OtpMaxAttempts = 5,
            OtpLockoutMinutes = 15,
            OverdueStartAfterHours = 24,
            MaxStorageHours = 48,
            ClearanceEligibilityAfterHours = 48,
            ClearanceNoticeBeforeHours = 24,
            PickupReminderStartDay = 1,
            OverdueFeePerHour = 2000m,
            Currency = "VND",
            EnableRemoteUnlock = true,
            IncidentCriticalAcknowledgeMinutes = 15,
            IncidentCriticalResolveMinutes = 60,
            IncidentHighAcknowledgeMinutes = 30,
            IncidentHighResolveMinutes = 240,
            IncidentMediumAcknowledgeMinutes = 120,
            IncidentMediumResolveMinutes = 1440,
            IncidentLowAcknowledgeMinutes = 480,
            IncidentLowResolveMinutes = 4320,
            EffectiveFrom = now,
            CreatedAt = now
        };
        db.SystemPolicies.Add(policy);

        // 2. Subscription Plans
        var plan1 = new SubscriptionPlan
        {
            Id = Guid.NewGuid(),
            Code = "SLOT_1_MONTHLY",
            Name = "Gói 1 Ngăn (1 Tháng)",
            Description = "Cấp cố định 1 ngăn tủ trong 30 ngày. Phù hợp nhu cầu cá nhân.",
            Price = 0m,
            DurationDays = 30,
            MaxActiveParcels = 1,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now
        };
        var plan2 = new SubscriptionPlan
        {
            Id = Guid.NewGuid(),
            Code = "SLOT_2_MONTHLY",
            Name = "Gói 2 Ngăn (1 Tháng)",
            Description = "Cấp cố định 2 ngăn tủ trong 30 ngày. Thoải mái nhận và gửi nhiều đơn cùng lúc.",
            Price = 0m,
            DurationDays = 30,
            MaxActiveParcels = 2,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.SubscriptionPlans.AddRange(plan1, plan2);

        // 3. Users: Admin, Operator, Residents
        var adminUser = new User
        {
            Id = Guid.NewGuid(),
            Email = "admin@gmail.com",
            PhoneNumber = "0905111001",
            PasswordHash = passwordHash,
            Role = UserRole.Administrator,
            Status = UserStatus.Active,
            CreatedAt = now,
            UpdatedAt = now
        };
        var operatorUser = new User
        {
            Id = Guid.NewGuid(),
            Email = "test@gmail.com",
            PhoneNumber = "0905111002",
            PasswordHash = passwordHash,
            Role = UserRole.LockerOperator,
            Status = UserStatus.Active,
            CreatedAt = now,
            UpdatedAt = now
        };

        var res1User = new User { Id = Guid.NewGuid(), Email = "ngocanh.pham@gmail.com", PhoneNumber = "0900000001", PasswordHash = passwordHash, Role = UserRole.Resident, Status = UserStatus.Active, CreatedAt = now, UpdatedAt = now };
        var res2User = new User { Id = Guid.NewGuid(), Email = "minhkhoa.vo@gmail.com", PhoneNumber = "0900000002", PasswordHash = passwordHash, Role = UserRole.Resident, Status = UserStatus.Active, CreatedAt = now, UpdatedAt = now };
        var res3User = new User { Id = Guid.NewGuid(), Email = "thuha.nguyen@gmail.com", PhoneNumber = "0900000003", PasswordHash = passwordHash, Role = UserRole.Resident, Status = UserStatus.Active, CreatedAt = now, UpdatedAt = now };
        var res4User = new User { Id = Guid.NewGuid(), Email = "quocbao.dang@gmail.com", PhoneNumber = "0900000004", PasswordHash = passwordHash, Role = UserRole.Resident, Status = UserStatus.Active, CreatedAt = now, UpdatedAt = now };
        var res5User = new User { Id = Guid.NewGuid(), Email = "thanhha.tran@gmail.com", PhoneNumber = "0900000005", PasswordHash = passwordHash, Role = UserRole.Resident, Status = UserStatus.Active, CreatedAt = now, UpdatedAt = now };
        var res6User = new User { Id = Guid.NewGuid(), Email = "hoanglong.le@gmail.com", PhoneNumber = "0900000006", PasswordHash = passwordHash, Role = UserRole.Resident, Status = UserStatus.Active, CreatedAt = now, UpdatedAt = now };

        db.Users.AddRange(adminUser, operatorUser, res1User, res2User, res3User, res4User, res5User, res6User);
        policy.CreatedByUser = adminUser;

        // 4. Lockers (3 lockers in Da Nang)
        var locker1 = new Locker
        {
            Id = Guid.NewGuid(),
            Code = "FPTU-DN",
            Address = "Khu đô thị FPT City, Ngũ Hành Sơn, Đà Nẵng",
            RecoveryAddress = "Phòng Bảo vệ Tòa Alpha, ĐH FPT Đà Nẵng",
            DeviceIdentifier = "ESP32-FPTU-DN-01",
            OperationalStatus = LockerOperationalStatus.Operational,
            ConnectionStatus = LockerConnectionStatus.Online,
            CreatedAt = now,
            UpdatedAt = now
        };
        var locker2 = new Locker
        {
            Id = Guid.NewGuid(),
            Code = "FPT-PLAZA-1",
            Address = "Tòa nhà FPT Plaza 1, Võ Quý Huân, Ngũ Hành Sơn, Đà Nẵng",
            RecoveryAddress = "Quầy Lễ tân Sảnh A, FPT Plaza 1",
            DeviceIdentifier = "ESP32-FPT-PLAZA-1",
            OperationalStatus = LockerOperationalStatus.Operational,
            ConnectionStatus = LockerConnectionStatus.Online,
            CreatedAt = now,
            UpdatedAt = now
        };
        var locker3 = new Locker
        {
            Id = Guid.NewGuid(),
            Code = "FPT-PLAZA-2",
            Address = "Tòa nhà FPT Plaza 2, Trần Quốc Vượng, Ngũ Hành Sơn, Đà Nẵng",
            RecoveryAddress = "Quầy Lễ tân Sảnh B, FPT Plaza 2",
            DeviceIdentifier = "ESP32-FPT-PLAZA-2",
            OperationalStatus = LockerOperationalStatus.Operational,
            ConnectionStatus = LockerConnectionStatus.Online,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.Lockers.AddRange(locker1, locker2, locker3);

        // 5. Resident Profiles
        var res1Profile = new ResidentProfile { Id = Guid.NewGuid(), UserId = res1User.Id, RegisteredLockerId = locker1.Id, FullName = "Phạm Ngọc Anh", DeliveryApprovalMode = DeliveryApprovalMode.Manual, CreatedAt = now, UpdatedAt = now };
        var res2Profile = new ResidentProfile { Id = Guid.NewGuid(), UserId = res2User.Id, RegisteredLockerId = null, FullName = "Võ Minh Khoa", DeliveryApprovalMode = DeliveryApprovalMode.Manual, CreatedAt = now, UpdatedAt = now };
        var res3Profile = new ResidentProfile { Id = Guid.NewGuid(), UserId = res3User.Id, RegisteredLockerId = locker1.Id, FullName = "Nguyễn Thị Thu Hà", DeliveryApprovalMode = DeliveryApprovalMode.Manual, CreatedAt = now, UpdatedAt = now };
        var res4Profile = new ResidentProfile { Id = Guid.NewGuid(), UserId = res4User.Id, RegisteredLockerId = locker1.Id, FullName = "Đặng Quốc Bảo", DeliveryApprovalMode = DeliveryApprovalMode.Manual, CreatedAt = now, UpdatedAt = now };
        var res5Profile = new ResidentProfile { Id = Guid.NewGuid(), UserId = res5User.Id, RegisteredLockerId = locker3.Id, FullName = "Trần Thanh Hà", DeliveryApprovalMode = DeliveryApprovalMode.Manual, CreatedAt = now, UpdatedAt = now };
        var res6Profile = new ResidentProfile { Id = Guid.NewGuid(), UserId = res6User.Id, RegisteredLockerId = locker3.Id, FullName = "Lê Hoàng Long", DeliveryApprovalMode = DeliveryApprovalMode.Manual, CreatedAt = now, UpdatedAt = now };
        db.ResidentProfiles.AddRange(res1Profile, res2Profile, res3Profile, res4Profile, res5Profile, res6Profile);

        // 6. Compartments
        // FPTU-DN: 6 compartments -> A01,A02 (res1), A03,A04 (res3), A05 (res4), A06 (FREE -> only 1 left!)
        var fptuComps = new[]
        {
            CreateComp(locker1.Id, "A01", 1, res1Profile.Id, now),
            CreateComp(locker1.Id, "A02", 2, res1Profile.Id, now),
            CreateComp(locker1.Id, "A03", 3, res3Profile.Id, now),
            CreateComp(locker1.Id, "A04", 4, res3Profile.Id, now),
            CreateComp(locker1.Id, "A05", 5, res4Profile.Id, now),
            CreateComp(locker1.Id, "A06", 6, null, now),
        };
        // FPT-PLAZA-1: 6 compartments -> all 6 FREE
        var plaza1Comps = Enumerable.Range(1, 6).Select(i => CreateComp(locker2.Id, $"B0{i}", i, null, now)).ToArray();
        // FPT-PLAZA-2: 4 compartments -> all 4 FULL (res5 x2, res6 x2)
        var plaza2Comps = new[]
        {
            CreateComp(locker3.Id, "C01", 1, res5Profile.Id, now),
            CreateComp(locker3.Id, "C02", 2, res5Profile.Id, now),
            CreateComp(locker3.Id, "C03", 3, res6Profile.Id, now),
            CreateComp(locker3.Id, "C04", 4, res6Profile.Id, now),
        };
        db.LockerCompartments.AddRange(fptuComps);
        db.LockerCompartments.AddRange(plaza1Comps);
        db.LockerCompartments.AddRange(plaza2Comps);

        // 7. Active Subscriptions
        db.ResidentSubscriptions.AddRange(
            CreateSub(res1Profile.Id, plan2, locker1.Id, now),
            CreateSub(res3Profile.Id, plan2, locker1.Id, now),
            CreateSub(res4Profile.Id, plan1, locker1.Id, now),
            CreateSub(res5Profile.Id, plan2, locker3.Id, now),
            CreateSub(res6Profile.Id, plan2, locker3.Id, now)
        );

        await db.SaveChangesAsync();
    }

    private static LockerCompartment CreateComp(Guid lockerId, string code, int ch, Guid? residentId, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        LockerId = lockerId,
        AssignedResidentProfileId = residentId,
        Code = code,
        HardwareCode = $"HW-{code}",
        HardwareChannel = ch,
        OperationalStatus = LockerCompartmentOperationalStatus.Operational,
        DoorStatus = DoorStatus.Closed,
        CreatedAt = now,
        UpdatedAt = now
    };

    private static ResidentSubscription CreateSub(Guid residentId, SubscriptionPlan plan, Guid lockerId, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        ResidentProfileId = residentId,
        SubscriptionPlanId = plan.Id,
        TargetLockerId = lockerId,
        Status = SubscriptionStatus.Active,
        PriceSnapshot = plan.Price,
        PlanCodeSnapshot = plan.Code,
        PlanNameSnapshot = plan.Name,
        DurationDaysSnapshot = plan.DurationDays,
        MaxActiveParcelsSnapshot = plan.MaxActiveParcels,
        BenefitsSnapshotRecordedAt = now,
        StartDate = now,
        EndDate = now.AddDays(plan.DurationDays),
        CreatedAt = now,
        UpdatedAt = now
    };
}
