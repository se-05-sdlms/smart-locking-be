using Microsoft.EntityFrameworkCore;
using Npgsql;
using smart_locking_be.Application.DTOs.Dashboards;
using smart_locking_be.Application.Exceptions;
using smart_locking_be.Application.Forecast;
using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure.Persistence;
using smart_locking_be.Infrastructure.Services;

namespace smart_locking_be.Tests.Services;

public sealed class AdminForecastServiceTests
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    [Fact]
    public async Task EmptyDatabase_ReturnsForecastWindowWithoutRiskLockers()
    {
        await using var db = CreateDb();

        var response = await new AdminForecastService(db).GetForecastAsync();

        Assert.Equal(7, response.HorizonDays);
        Assert.Equal(7, response.DailyForecast.Count);
        Assert.Empty(response.AtRiskLockers);
    }

    [Theory]
    [InlineData(2026, 1, 1)]
    [InlineData(2026, 2, 2)]
    [InlineData(2026, 3, 3)]
    [InlineData(2026, 4, 4)]
    [InlineData(2026, 5, 5)]
    [InlineData(2026, 6, 6)]
    [InlineData(2026, 7, 7)]
    [InlineData(2026, 8, 8)]
    [InlineData(2026, 9, 9)]
    [InlineData(2026, 10, 10)]
    [InlineData(2026, 11, 11)]
    [InlineData(2026, 12, 12)]
    public void DemandEventDate_UsesSaleCalendar(int year, int month, int day)
    {
        Assert.True(ForecastCalendar.IsDemandEventWindow(new DateOnly(year, month, day)));
        Assert.Equal(1.15, ForecastCalendar.GetDemandMultiplier(new DateOnly(year, month, day)));
    }

    [Theory]
    [InlineData(2026, 1, 3)]
    [InlineData(2026, 2, 4)]
    [InlineData(2026, 3, 5)]
    [InlineData(2026, 4, 6)]
    [InlineData(2026, 5, 7)]
    [InlineData(2026, 6, 8)]
    [InlineData(2026, 7, 9)]
    [InlineData(2026, 8, 10)]
    [InlineData(2026, 9, 11)]
    [InlineData(2026, 10, 12)]
    [InlineData(2026, 11, 13)]
    [InlineData(2026, 12, 14)]
    public void DaysAfterDemandEvent_UsesArrivalWindowMultiplier(int year, int month, int day)
    {
        Assert.True(ForecastCalendar.IsDemandEventWindow(new DateOnly(year, month, day)));
        Assert.Equal(1.35, ForecastCalendar.GetDemandMultiplier(new DateOnly(year, month, day)));
    }

    [Fact]
    public void OrdinaryDate_UsesBaselineMultiplier()
    {
        var date = new DateOnly(2026, 6, 18);

        Assert.False(ForecastCalendar.IsDemandEventWindow(date));
        Assert.Equal(1.0, ForecastCalendar.GetDemandMultiplier(date));
    }

    [Fact]
    public void PeakOccupancy_RemainsRiskyAfterLaterPickup()
    {
        var peak = 8;

        peak = AdminForecastService.UpdatePeak(peak, 10);
        peak = AdminForecastService.UpdatePeak(peak, 7);

        Assert.Equal(10, peak);
        Assert.Equal("critical", AdminForecastService.GetRiskLevel(peak * 10));
    }

    [Fact]
    public async Task Forecast_UsesVietnamTimezoneDatesAndSlots()
    {
        await using var db = CreateDb();
        // Now: 2026-06-15 08:00 VN (Monday)
        var now = new DateTimeOffset(2026, 6, 15, 8, 0, 0, VietnamOffset);
        var (locker, compartments, policy) = SeedLocker(db, "LCK-TZ", 10, now.AddDays(-60));

        // 4 previous Tuesdays in VN: 22:00 VN on Tue = 15:00 UTC Tue, 01:00 VN on Wed = 18:00 UTC Tue!
        // Both fall in the same UTC day, but in VN time 22:00 is Tuesday and 01:00 is Wednesday.
        for (int week = 1; week <= 4; week++)
        {
            var tuesdayNightVn = new DateTimeOffset(2026, 6, 16, 22, 0, 0, VietnamOffset).AddDays(-7 * week);
            var wednesdayEarlyVn = new DateTimeOffset(2026, 6, 17, 1, 0, 0, VietnamOffset).AddDays(-7 * week);

            SeedCompletedParcel(db, locker.Id, policy.Id, compartments[0].Id, null, tuesdayNightVn, tuesdayNightVn.AddDays(1));
            SeedCompletedParcel(db, locker.Id, policy.Id, compartments[1].Id, null, wednesdayEarlyVn, wednesdayEarlyVn.AddDays(1));
        }

        await db.SaveChangesAsync();

        var service = new AdminForecastService(db, new FixedTimeProvider(now));
        var forecast = await service.GetForecastAsync(3);

        // Day 1 is Tuesday 2026-06-16 (VN): should see 1 incoming (from 22:00 VN), not 2!
        var tuesdayForecast = forecast.DailyForecast.Single(d => d.Date == new DateOnly(2026, 6, 16));
        var wednesdayForecast = forecast.DailyForecast.Single(d => d.Date == new DateOnly(2026, 6, 17));
        Assert.Equal(1, tuesdayForecast.ForecastIncomingParcels);
        Assert.Equal(1, wednesdayForecast.ForecastIncomingParcels);
    }

    [Fact]
    public async Task Forecast_ComputesExactAllocatableMatchingAllocationRules()
    {
        await using var db = CreateDb();
        var now = new DateTimeOffset(2026, 6, 15, 9, 0, 0, VietnamOffset);
        var (locker, compartments, policy) = SeedLocker(db, "LCK-ALLOC", 10, now.AddDays(-30));

        // 6 compartments occupied by active parcels
        for (int i = 0; i < 6; i++)
        {
            SeedActiveParcel(db, locker.Id, policy.Id, compartments[i].Id, null, now.AddHours(-20), ParcelStatus.Stored);
        }

        // 1 compartment blocked by active ReturnRequest
        db.ReturnRequests.Add(new ReturnRequest
        {
            Id = Guid.NewGuid(),
            ResidentProfileId = Guid.NewGuid(),
            LockerId = locker.Id,
            AllocatedCompartmentId = compartments[6].Id,
            ReturnCode = "RET-1",
            Status = ReturnRequestStatus.Deposited,
            CreatedAt = now.AddHours(-2),
            UpdatedAt = now.AddHours(-2)
        });

        // 1 compartment held by active CompartmentReservation
        db.CompartmentReservations.Add(new CompartmentReservation
        {
            Id = Guid.NewGuid(),
            LockerCompartmentId = compartments[7].Id,
            DeliveryRequestId = Guid.NewGuid(),
            ReservedAt = now.AddMinutes(-2),
            ExpiresAt = now.AddMinutes(10),
            CreatedAt = now.AddMinutes(-2)
        });

        // 1 compartment with open door
        compartments[8].DoorStatus = DoorStatus.Open;

        // 1 remaining compartment (compartments[9]) is closed and free => allocatable = 1!
        // Also seed 1 historical week so it hits >= 85% risk and appears in AtRiskLockers
        SeedCompletedParcel(db, locker.Id, policy.Id, compartments[9].Id, null, now.AddDays(-7), now.AddDays(-6));
        await db.SaveChangesAsync();

        var service = new AdminForecastService(db, new FixedTimeProvider(now));
        var forecast = await service.GetForecastAsync();

        Assert.Equal(1, forecast.TotalAllocatableCompartments);
        var atRisk = Assert.Single(forecast.AtRiskLockers);
        Assert.Equal(6, atRisk.CurrentOccupiedCompartments);
        Assert.Equal(10, atRisk.TotalOperationalCompartments);
        Assert.Equal(1, atRisk.AllocatableCompartments);
        Assert.Equal(1, atRisk.ReturnBlockedCompartments);
        Assert.Equal(1, atRisk.ActiveReservationCount);
        Assert.Equal(1, atRisk.DoorOpenCompartments);
    }

    [Fact]
    public async Task Forecast_ComputesUnclampedShortfallAndFirstShortfallWindow()
    {
        await using var db = CreateDb();
        // Now: Monday 2026-06-15 19:00 VN
        var now = new DateTimeOffset(2026, 6, 15, 19, 0, 0, VietnamOffset);
        var (locker, compartments, policy) = SeedLocker(db, "LCK-SHORT", 10, now.AddDays(-40));

        // Currently 7 stored parcels (3 allocatable)
        for (int i = 0; i < 7; i++)
        {
            SeedActiveParcel(db, locker.Id, policy.Id, compartments[i].Id, null, now.AddHours(-24), ParcelStatus.Stored);
        }

        // For 5 previous Tuesdays in 06:00-12:00 VN slot: 6 incoming parcels each Tuesday, picked up in afternoon (slot 2)
        for (int week = 1; week <= 5; week++)
        {
            var tuesdayMorning = new DateTimeOffset(2026, 6, 16, 9, 0, 0, VietnamOffset).AddDays(-7 * week);
            for (int j = 0; j < 6; j++)
            {
                SeedCompletedParcel(db, locker.Id, policy.Id, compartments[j].Id, null, tuesdayMorning, tuesdayMorning.AddHours(6));
            }
        }

        await db.SaveChangesAsync();

        var service = new AdminForecastService(db, new FixedTimeProvider(now));
        var forecast = await service.GetForecastAsync();

        var atRisk = Assert.Single(forecast.AtRiskLockers);
        Assert.Equal("critical", atRisk.RiskLevel);
        Assert.Equal(3, atRisk.PeakShortfallCompartments); // 7 + 6 - 10 = 3
        Assert.Equal("06:00–12:00 ngày mai", atRisk.FirstShortfallLabel);
        Assert.Contains("thiếu 3 ngăn", atRisk.Reason);
    }

    [Fact]
    public async Task Forecast_ChecksArrivalsBeforePickupsAndSeparatesFirstShortfallFromPeak()
    {
        await using var db = CreateDb();
        var now = new DateTimeOffset(2026, 6, 15, 0, 0, 0, VietnamOffset);
        var (locker, compartments, policy) = SeedLocker(db, "LCK-PEAK", 10, now.AddDays(-40));
        foreach (var compartment in compartments.Take(9))
            SeedActiveParcel(db, locker.Id, policy.Id, compartment.Id, null, now.AddHours(-24), ParcelStatus.Stored);

        for (int week = 1; week <= 5; week++)
        {
            var monday = now.AddDays(-7 * week);
            foreach (var compartment in compartments.Take(3))
                SeedCompletedParcel(db, locker.Id, policy.Id, compartment.Id, null, monday.AddHours(1), monday.AddHours(5));
            foreach (var compartment in compartments.Take(6))
                SeedCompletedParcel(db, locker.Id, policy.Id, compartment.Id, null, monday.AddHours(7), monday.AddHours(11));
        }
        await db.SaveChangesAsync();

        var forecast = await new AdminForecastService(db, new FixedTimeProvider(now)).GetForecastAsync();
        var risk = Assert.Single(forecast.AtRiskLockers);
        Assert.Equal(2, risk.FirstShortfallCompartments);
        Assert.Equal("00:00–06:00 hôm nay", risk.FirstShortfallLabel);
        Assert.Equal(5, risk.PeakShortfallCompartments);
        Assert.Equal("06:00–12:00 hôm nay", risk.PeakShortfallLabel);
        Assert.All(risk.SuggestedActions!, action => Assert.Null(action.DeadlineAt));
    }

    [Fact]
    public async Task Forecast_IncludesOnlyThePartOfTheLastSlotInside48Hours()
    {
        await using var db = CreateDb();
        var now = new DateTimeOffset(2026, 6, 15, 17, 30, 0, VietnamOffset);
        var (locker, compartments, policy) = SeedLocker(db, "LCK-48H", 10, now.AddDays(-40));
        foreach (var compartment in compartments.Take(7))
            SeedActiveParcel(db, locker.Id, policy.Id, compartment.Id, null, now.AddHours(-24), ParcelStatus.Stored);

        for (int week = 1; week <= 5; week++)
        {
            var wednesday = now.AddDays(2 - 7 * week);
            foreach (var compartment in compartments.Take(6))
                SeedCompletedParcel(db, locker.Id, policy.Id, compartment.Id, null, wednesday.AddHours(-4), wednesday.AddHours(1));
        }
        await db.SaveChangesAsync();

        var forecast = await new AdminForecastService(db, new FixedTimeProvider(now)).GetForecastAsync();
        var risk = Assert.Single(forecast.AtRiskLockers);
        Assert.Equal(3, risk.FirstShortfallCompartments);
        Assert.Equal("12:00–17:30 17/06", risk.FirstShortfallLabel);
        Assert.Equal(now.AddHours(48), risk.FirstShortfallEnd);
    }

    [Fact]
    public async Task Forecast_DeduplicatesNoCompartmentRetriesWithin60Minutes()
    {
        await using var db = CreateDb();
        var now = new DateTimeOffset(2026, 6, 15, 8, 0, 0, VietnamOffset);
        var (locker, compartments, policy) = SeedLocker(db, "LCK-NC", 10, now.AddDays(-40));

        // 4 previous Tuesdays: 1 stored + 3 NoCompartment retries within 20 min for same phone => counts as 1+1 = 2
        for (int week = 1; week <= 4; week++)
        {
            var tuesdayMorning = new DateTimeOffset(2026, 6, 16, 9, 0, 0, VietnamOffset).AddDays(-7 * week);
            SeedCompletedParcel(db, locker.Id, policy.Id, compartments[0].Id, null, tuesdayMorning, tuesdayMorning.AddHours(5));

            for (int retry = 0; retry < 3; retry++)
            {
                db.DeliveryRequests.Add(new DeliveryRequest
                {
                    Id = Guid.NewGuid(),
                    LockerId = locker.Id,
                    SystemPolicyId = policy.Id,
                    RecipientPhoneSnapshot = "0901234567",
                    Status = DeliveryRequestStatus.Failed,
                    FailureCode = DeliveryRequestFailureCode.NoCompartment,
                    GuestSessionTokenHash = Guid.NewGuid().ToString("N"),
                    LastActivityAt = tuesdayMorning.AddMinutes(retry * 10),
                    SessionExpiresAt = tuesdayMorning.AddMinutes(30),
                    CreatedAt = tuesdayMorning.AddMinutes(retry * 10),
                    UpdatedAt = tuesdayMorning.AddMinutes(retry * 10)
                });
            }
        }

        await db.SaveChangesAsync();

        var service = new AdminForecastService(db, new FixedTimeProvider(now));
        var forecast = await service.GetForecastAsync();

        var tuesdayForecast = forecast.DailyForecast.Single(d => d.Date == new DateOnly(2026, 6, 16));
        Assert.Equal(2, tuesdayForecast.ForecastIncomingParcels);
    }

    [Fact]
    public async Task EarlyPickupCandidates_GroupsByResidentAndExcludesRecentlyNotified()
    {
        await using var db = CreateDb();
        var now = new DateTimeOffset(2026, 6, 15, 14, 0, 0, VietnamOffset);
        var (locker, compartments, policy) = SeedLocker(db, "LCK-CAND", 10, now.AddDays(-20));

        var resident1 = SeedResident(db, "Nguyễn Văn A");
        var resident2 = SeedResident(db, "Trần Thị B");
        var resident3 = SeedResident(db, "Lê Văn C");

        // Resident 1 has 2 parcels stored > 12h
        SeedActiveParcel(db, locker.Id, policy.Id, compartments[0].Id, resident1.ProfileId, now.AddHours(-30), ParcelStatus.Stored);
        SeedActiveParcel(db, locker.Id, policy.Id, compartments[1].Id, resident1.ProfileId, now.AddHours(-20), ParcelStatus.Stored);

        // Resident 2 has 1 parcel stored > 12h, but received ParcelPickupReminder 5 hours ago => excluded
        SeedActiveParcel(db, locker.Id, policy.Id, compartments[2].Id, resident2.ProfileId, now.AddHours(-25), ParcelStatus.Stored);
        db.Notifications.Add(new Notification
        {
            Id = Guid.NewGuid(),
            UserId = resident2.UserId,
            Type = "ParcelPickupReminder",
            Channel = NotificationChannel.InApp,
            Title = "Nhắc",
            Message = "Nhắc",
            DeliveryStatus = NotificationDeliveryStatus.Sent,
            SentAt = now.AddHours(-5),
            CreatedAt = now.AddHours(-5)
        });

        // Resident 3 has only a fresh parcel stored 2 hours ago => excluded (< 12h)
        SeedActiveParcel(db, locker.Id, policy.Id, compartments[3].Id, resident3.ProfileId, now.AddHours(-2), ParcelStatus.Stored);

        await db.SaveChangesAsync();

        var service = new AdminForecastService(db, new FixedTimeProvider(now));
        var result = await service.GetEarlyPickupCandidatesAsync(locker.Id);

        var candidate = Assert.Single(result.Candidates);
        Assert.Equal(resident1.UserId, candidate.ResidentUserId);
        Assert.Equal("Nguyễn Văn A", candidate.ResidentName);
        Assert.Equal(2, candidate.ParcelCount);
        Assert.True(candidate.RecommendedSelected);
    }

    [Fact]
    public async Task SendEarlyPickupReminders_CreatesNotificationAndAuditLog_AndSkipsOnCooldown()
    {
        await using var db = CreateDb();
        var now = new DateTimeOffset(2026, 6, 15, 14, 0, 0, VietnamOffset);
        var (locker, compartments, policy) = SeedLocker(db, "LCK-SEND", 1, now.AddDays(-40));
        var adminId = Guid.NewGuid();
        var resident1 = SeedResident(db, "Cư dân 1");

        SeedActionableDemand(db, locker.Id, policy.Id, compartments[0].Id, now, resident1.ProfileId);
        await db.SaveChangesAsync();

        var service = new AdminForecastService(db, new FixedTimeProvider(now));

        var first = await service.SendEarlyPickupRemindersAsync(
            adminId,
            locker.Id,
            new SendEarlyPickupRemindersRequest([resident1.UserId], "06:00–12:00 ngày mai"));

        Assert.Equal(1, first.SentCount);
        Assert.Equal(0, first.SkippedCount);

        var notification = await db.Notifications.SingleAsync(n => n.UserId == resident1.UserId);
        Assert.Equal("ProactiveEarlyPickupSuggestion", notification.Type);
        Assert.Contains("LCK-SEND", notification.Message);

        var audit = await db.AuditLogs.SingleAsync(a => a.Action == "Forecast.EarlyPickupRemindersSent");
        Assert.Equal(locker.Id, audit.EntityId);
        Assert.Equal(adminId, audit.ActorUserId);

        // Second call within 18 hours skips the same resident
        var second = await service.SendEarlyPickupRemindersAsync(
            adminId,
            locker.Id,
            new SendEarlyPickupRemindersRequest([resident1.UserId], "06:00–12:00 ngày mai"));

        Assert.Equal(0, second.SentCount);
        Assert.Equal(1, second.SkippedCount);
        Assert.Single(await db.AuditLogs.ToListAsync());

        var activeParcel = await db.Parcels.SingleAsync(parcel => parcel.Status == ParcelStatus.Stored);
        activeParcel.Status = ParcelStatus.Retrieved;
        activeParcel.RetrievedAt = now;
        await db.SaveChangesAsync();
        var stale = await Assert.ThrowsAsync<ConflictException>(() => service.SendEarlyPickupRemindersAsync(
            adminId, locker.Id, new SendEarlyPickupRemindersRequest([resident1.UserId])));
        Assert.Equal("Forecast.RiskCleared", stale.ErrorCode);
        Assert.Single(await db.Notifications.ToListAsync());

        locker.OperationalStatus = LockerOperationalStatus.Inactive;
        await db.SaveChangesAsync();
        var unavailable = await Assert.ThrowsAsync<ConflictException>(() => service.SendEarlyPickupRemindersAsync(
            adminId, locker.Id, new SendEarlyPickupRemindersRequest([resident1.UserId])));
        Assert.Equal("Forecast.LockerUnavailable", unavailable.ErrorCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendEarlyPickupReminders_MixedDeadlines_UsesSameParcelTargetAndNoSharedDeadline(bool usePush)
    {
        await using var db = CreateDb();
        var now = new DateTimeOffset(2026, 6, 15, 14, 0, 0, VietnamOffset);
        var (locker, compartments, policy) = SeedLocker(db, "LCK-MIXED", 1, now.AddDays(-40));
        var resident = SeedResident(db, "Cư dân thử nghiệm");
        SeedActionableDemand(db, locker.Id, policy.Id, compartments[0].Id, now, resident.ProfileId);
        SeedActiveParcel(db, locker.Id, policy.Id, compartments[0].Id, resident.ProfileId, now.AddHours(-50), ParcelStatus.Overdue);
        SeedActiveParcel(db, locker.Id, policy.Id, compartments[0].Id, resident.ProfileId, now.AddHours(-49), ParcelStatus.Overdue);
        await db.SaveChangesAsync();
        var overdue = await db.Parcels.Where(parcel => parcel.Status == ParcelStatus.Overdue)
            .OrderBy(parcel => parcel.StoredAt).ToListAsync();
        var target = overdue[0];
        overdue[1].PickupDueAt = now.AddHours(-3);
        await db.SaveChangesAsync();

        var clock = new FixedTimeProvider(now);
        using var httpClient = new HttpClient();
        var push = usePush ? new ExpoPushNotificationService(db, httpClient, clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ExpoPushNotificationService>.Instance) : null;
        var service = new AdminForecastService(db, clock, push);
        var candidates = await service.GetEarlyPickupCandidatesAsync(locker.Id);
        Assert.Contains("Xem hạn nhận và phí (nếu có) của từng kiện", candidates.PreviewMessageTemplate);
        Assert.DoesNotContain("vẫn giữ nguyên đến", candidates.PreviewMessageTemplate);
        var result = await service.SendEarlyPickupRemindersAsync(Guid.NewGuid(), locker.Id,
            new SendEarlyPickupRemindersRequest([resident.UserId], CustomNote: "Ghi chú mẫu"));

        Assert.Equal(1, result.SentCount);
        var notifications = await db.Notifications.Where(item => item.UserId == resident.UserId).ToListAsync();
        Assert.Equal(usePush ? 2 : 1, notifications.Count);
        foreach (var notification in notifications)
        {
            Assert.Equal(target.Id, notification.ParcelId);
            Assert.Equal(target.DeliveryRequestId, notification.DeliveryRequestId);
            Assert.Contains("3 kiện hàng", notification.Message);
            Assert.DoesNotContain("vẫn giữ nguyên đến", notification.Message);
            Assert.Contains("Xem hạn nhận và phí (nếu có) của từng kiện", notification.Message);
            Assert.Contains("Ghi chú mẫu", notification.Message);
        }
        Assert.Single(notifications.Select(item => item.Message).Distinct());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NotifyOperatorForCapacity_ValidatesAssignmentAndCooldown(bool usePush)
    {
        await using var db = CreateDb();
        var now = new DateTimeOffset(2026, 6, 15, 14, 0, 0, VietnamOffset);
        var (locker, compartments, policy) = SeedLocker(db, "LCK-OP", 1, now.AddDays(-40));
        SeedActionableDemand(db, locker.Id, policy.Id, compartments[0].Id, now);
        var adminId = Guid.NewGuid();
        await db.SaveChangesAsync();

        var clock = new FixedTimeProvider(now);
        using var httpClient = new HttpClient();
        var push = usePush ? new ExpoPushNotificationService(db, httpClient, clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ExpoPushNotificationService>.Instance) : null;
        var service = new AdminForecastService(db, clock, push);

        var unassigned = await Assert.ThrowsAsync<ConflictException>(() =>
            service.NotifyOperatorForCapacityAsync(adminId, locker.Id, new NotifyForecastOperatorRequest(1, Guid.NewGuid())));
        Assert.Equal("Forecast.NoAssignedOperator", unassigned.ErrorCode);

        // Assign an active LockerOperator
        var opUser = new User
        {
            Id = Guid.NewGuid(),
            Email = "op@boxora.vn",
            Role = UserRole.LockerOperator,
            Status = UserStatus.Active,
            CreatedAt = now.AddDays(-10),
            UpdatedAt = now.AddDays(-10)
        };
        db.Users.Add(opUser);
        db.OperatorAssignments.Add(new OperatorAssignment
        {
            Id = Guid.NewGuid(),
            LockerId = locker.Id,
            OperatorUserId = opUser.Id,
            AssignedByUserId = adminId,
            AssignedAt = now.AddDays(-5)
        });
        await db.SaveChangesAsync();

        var forecast = await service.GetForecastAsync();
        var risk = Assert.Single(forecast.AtRiskLockers);
        var notifyAction = risk.SuggestedActions!.Single(action => action.ActionType == "NotifyOperator");

        var changed = await Assert.ThrowsAsync<ConflictException>(() =>
            service.NotifyOperatorForCapacityAsync(adminId, locker.Id, new NotifyForecastOperatorRequest(1, Guid.NewGuid())));
        Assert.Equal("Forecast.OperatorChanged", changed.ErrorCode);

        var elapsed = await Assert.ThrowsAsync<ConflictException>(() =>
            service.NotifyOperatorForCapacityAsync(adminId, locker.Id, new NotifyForecastOperatorRequest(1, opUser.Id, now.AddMinutes(-1))));
        Assert.Equal("Forecast.DeadlineElapsed", elapsed.ErrorCode);
        Assert.Empty(await db.Notifications.ToListAsync());

        var response = await service.NotifyOperatorForCapacityAsync(
            adminId,
            locker.Id,
            new NotifyForecastOperatorRequest(
                notifyAction.TargetCompartmentsToFree,
                opUser.Id,
                notifyAction.DeadlineAt,
                "Kiểm tra ngăn kẹt",
                risk.ForecastSnapshot));

        Assert.Equal(opUser.Id, response.OperatorUserId);
        Assert.Equal("op@boxora.vn", response.OperatorName);

        var notifications = await db.Notifications.Where(n => n.UserId == opUser.Id).ToListAsync();
        Assert.Equal(usePush ? 2 : 1, notifications.Count);
        Assert.All(notifications, item => Assert.Equal(locker.Id, item.LockerId));
        var notification = Assert.Single(notifications, item => item.Channel == NotificationChannel.InApp);
        Assert.Equal("CapacityActionAssigned", notification.Type);
        Assert.Contains("LCK-OP", notification.Message);

        var inbox = new NotificationService(db, new FixedTimeProvider(now));
        var alert = Assert.Single(await inbox.GetForUserAsync(opUser.Id, false, 30, default));
        Assert.Equal(locker.Id, System.Text.Json.JsonSerializer.SerializeToElement(alert).GetProperty("LockerId").GetGuid());
        Assert.Contains("Kiểm tra ngăn kẹt", alert.Message);
        Assert.Equal(locker.Id, (await inbox.MarkReadAsync(opUser.Id, alert.Id, default)).LockerId);
        Assert.Empty(await inbox.GetForUserAsync(adminId, false, 30, default));

        var audit = await db.AuditLogs.SingleAsync(a => a.Action == "Forecast.OperatorNotified");
        Assert.Equal(locker.Id, audit.EntityId);

        var cooldown = await Assert.ThrowsAsync<ConflictException>(() =>
            service.NotifyOperatorForCapacityAsync(
                adminId,
                locker.Id,
                new NotifyForecastOperatorRequest(
                    notifyAction.TargetCompartmentsToFree,
                    opUser.Id,
                    notifyAction.DeadlineAt,
                    null,
                    risk.ForecastSnapshot)));
        Assert.Equal("Forecast.OperatorRecentlyNotified", cooldown.ErrorCode);

        var activeParcel = await db.Parcels.SingleAsync(parcel => parcel.Status == ParcelStatus.Stored);
        activeParcel.Status = ParcelStatus.Retrieved;
        activeParcel.RetrievedAt = now;
        await db.SaveChangesAsync();
        var stale = await Assert.ThrowsAsync<ConflictException>(() =>
            service.NotifyOperatorForCapacityAsync(adminId, locker.Id, new NotifyForecastOperatorRequest(1, opUser.Id)));
        Assert.Equal("Forecast.RiskCleared", stale.ErrorCode);
        Assert.Equal(usePush ? 2 : 1, await db.Notifications.CountAsync());
    }

    [ForecastPostgresFact]
    public async Task ConcurrentAdminActions_NotifyEachRecipientOnlyOnce()
    {
        var connection = new NpgsqlConnectionStringBuilder(IncidentDispatchPostgreSqlConcurrencyTests.GetConnectionString())
        {
            Database = $"boxora_forecast_test_{Guid.NewGuid():N}",
        };
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connection.ConnectionString).Options;
        await using var setup = new ApplicationDbContext(options);
        await setup.Database.EnsureCreatedAsync();

        try
        {
            var now = new DateTimeOffset(2026, 6, 15, 7, 0, 0, TimeSpan.Zero);
            var (locker, compartments, policy) = SeedLocker(setup, "LCK-PG-A", 1, now.AddDays(-40));
            var (otherLocker, otherCompartments, _) = SeedLocker(setup, "LCK-PG-B", 1, now.AddDays(-40), policy);
            var resident = SeedResident(setup, "Cư dân thử nghiệm");
            var admin = new User
            {
                Id = Guid.NewGuid(),
                Email = "forecast-admin@example.test",
                Role = UserRole.Administrator,
                Status = UserStatus.Active,
                CreatedAt = now,
                UpdatedAt = now,
            };
            var op = new User
            {
                Id = Guid.NewGuid(),
                Email = "forecast-op@example.test",
                Role = UserRole.LockerOperator,
                Status = UserStatus.Active,
                CreatedAt = now,
                UpdatedAt = now,
            };
            setup.Users.AddRange(admin, op);
            policy.CreatedByUserId = admin.Id;
            setup.OperatorAssignments.Add(new OperatorAssignment
            {
                Id = Guid.NewGuid(),
                LockerId = locker.Id,
                OperatorUserId = op.Id,
                AssignedByUserId = admin.Id,
                AssignedAt = now.AddDays(-1),
            });
            SeedActionableDemand(setup, locker.Id, policy.Id, compartments[0].Id, now, resident.ProfileId);
            SeedActionableDemand(setup, otherLocker.Id, policy.Id, otherCompartments[0].Id, now, resident.ProfileId);
            await setup.SaveChangesAsync();

            await using var db1 = new ApplicationDbContext(options);
            await using var db2 = new ApplicationDbContext(options);
            var first = new AdminForecastService(db1, new FixedTimeProvider(now));
            var second = new AdminForecastService(db2, new FixedTimeProvider(now));
            var reminder = new SendEarlyPickupRemindersRequest([resident.UserId]);
            var results = await Task.WhenAll(
                first.SendEarlyPickupRemindersAsync(admin.Id, locker.Id, reminder),
                second.SendEarlyPickupRemindersAsync(admin.Id, otherLocker.Id, reminder));
            Assert.Equal(new[] { 0, 1 }, results.Select(result => result.SentCount).Order());

            var forecast = await new AdminForecastService(setup, new FixedTimeProvider(now)).GetForecastAsync();
            var risk = forecast.AtRiskLockers.Single(item => item.LockerId == locker.Id);
            var notifyAction = risk.SuggestedActions!.Single(action => action.ActionType == "NotifyOperator");
            var request = new NotifyForecastOperatorRequest(
                notifyAction.TargetCompartmentsToFree,
                op.Id,
                notifyAction.DeadlineAt,
                null,
                risk.ForecastSnapshot);
            async Task<string?> TryNotify(AdminForecastService service)
            {
                try
                {
                    await service.NotifyOperatorForCapacityAsync(admin.Id, locker.Id, request);
                    return null;
                }
                catch (ConflictException error)
                {
                    return error.ErrorCode;
                }
            }

            var alerts = await Task.WhenAll(TryNotify(first), TryNotify(second));
            Assert.Single(alerts, result => result is null);
            Assert.Single(alerts, result => result == "Forecast.OperatorRecentlyNotified");
            Assert.Equal(2, await setup.Notifications.CountAsync());
            Assert.Equal(2, await setup.AuditLogs.CountAsync());
        }
        finally
        {
            await setup.Database.EnsureDeletedAsync();
        }
    }


    [Fact]
    public async Task NotifyOperatorForCapacity_RejectsWith409WhenForecastChanges_EvenWithSameOperatorAndFutureDeadline()
    {
        await using var db = CreateDb();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 6, 15, 9, 0, 0, VietnamOffset));
        var (locker, compartments, policy) = SeedLocker(db, "LCK-STALE", 10, clock.GetUtcNow().AddDays(-40));
        var adminId = Guid.NewGuid();
        var opUser = SeedOperator(db, "op-stale@boxora.vn", clock.GetUtcNow().AddDays(-10));
        AssignOperator(db, locker.Id, opUser.Id, adminId, clock.GetUtcNow().AddDays(-5));

        // 09:00 VN: 8 stored parcels + 5 historical arrivals in 18:00-24:00 => shortfall 3 at 18:00.
        foreach (var compartment in compartments.Take(8))
        {
            SeedActiveParcel(db, locker.Id, policy.Id, compartment.Id, null, clock.GetUtcNow().AddHours(-24), ParcelStatus.Stored);
        }

        for (int week = 1; week <= 5; week++)
        {
            var evening = new DateTimeOffset(2026, 6, 15, 19, 0, 0, VietnamOffset).AddDays(-7 * week);
            for (int j = 0; j < 5; j++)
            {
                SeedCompletedParcel(db, locker.Id, policy.Id, compartments[j].Id, null, evening, evening.AddHours(6));
            }
        }

        await db.SaveChangesAsync();

        var service = new AdminForecastService(db, clock);
        var initialForecast = await service.GetForecastAsync();
        var initialRisk = Assert.Single(initialForecast.AtRiskLockers);
        var initialAction = initialRisk.SuggestedActions!.Single(action => action.ActionType == "NotifyOperator");
        Assert.Equal(3, initialAction.TargetCompartmentsToFree);
        Assert.Equal(new DateTimeOffset(2026, 6, 15, 18, 0, 0, VietnamOffset), initialAction.DeadlineAt);
        Assert.False(string.IsNullOrWhiteSpace(initialRisk.ForecastSnapshot));

        // Before 10:00 VN: 2 parcels are retrieved and 12:00-18:00 demand increases => shortfall becomes 1 at 12:00.
        clock.UtcNow = new DateTimeOffset(2026, 6, 15, 10, 0, 0, VietnamOffset);
        var retrievedParcels = await db.Parcels.Where(p => p.Status == ParcelStatus.Stored).Take(2).ToListAsync();
        foreach (var parcel in retrievedParcels)
        {
            parcel.Status = ParcelStatus.Retrieved;
            parcel.RetrievedAt = clock.GetUtcNow().AddMinutes(-5);
        }

        for (int week = 1; week <= 5; week++)
        {
            var noon = new DateTimeOffset(2026, 6, 15, 13, 0, 0, VietnamOffset).AddDays(-7 * week);
            for (int j = 0; j < 5; j++)
            {
                SeedCompletedParcel(db, locker.Id, policy.Id, compartments[j].Id, null, noon, noon.AddHours(3));
            }
        }

        await db.SaveChangesAsync();

        var latestForecast = await service.GetForecastAsync();
        var latestRisk = Assert.Single(latestForecast.AtRiskLockers);
        var latestAction = latestRisk.SuggestedActions!.Single(action => action.ActionType == "NotifyOperator");
        Assert.Equal(1, latestAction.TargetCompartmentsToFree);
        Assert.Equal(new DateTimeOffset(2026, 6, 15, 12, 0, 0, VietnamOffset), latestAction.DeadlineAt);

        var staleAttempt = await Assert.ThrowsAsync<ConflictException>(() =>
            service.NotifyOperatorForCapacityAsync(
                adminId,
                locker.Id,
                new NotifyForecastOperatorRequest(
                    initialAction.TargetCompartmentsToFree,
                    opUser.Id,
                    initialAction.DeadlineAt,
                    "Kiểm tra tủ",
                    initialRisk.ForecastSnapshot)));
        Assert.Equal("Forecast.Changed", staleAttempt.ErrorCode);

        var missingSnapshot = await Assert.ThrowsAsync<ConflictException>(() =>
            service.NotifyOperatorForCapacityAsync(
                adminId,
                locker.Id,
                new NotifyForecastOperatorRequest(
                    latestAction.TargetCompartmentsToFree,
                    opUser.Id,
                    latestAction.DeadlineAt)));
        Assert.Equal("Forecast.Changed", missingSnapshot.ErrorCode);

        Assert.Empty(await db.Notifications.ToListAsync());
        Assert.Empty(await db.AuditLogs.Where(log => log.Action == "Forecast.OperatorNotified").ToListAsync());
    }

    [Fact]
    public async Task NotifyOperatorForCapacity_PreservesAdminEditedTargetAndIgnoresRunningSlotNowDrift()
    {
        await using var db = CreateDb();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 6, 15, 8, 0, 0, VietnamOffset));
        var (locker, compartments, policy) = SeedLocker(db, "LCK-DRIFT", 8, clock.GetUtcNow().AddDays(-40));
        var adminId = Guid.NewGuid();
        var opUser = SeedOperator(db, "op-drift@boxora.vn", clock.GetUtcNow().AddDays(-10));
        AssignOperator(db, locker.Id, opUser.Id, adminId, clock.GetUtcNow().AddDays(-5));

        foreach (var compartment in compartments.Take(6))
        {
            SeedActiveParcel(db, locker.Id, policy.Id, compartment.Id, null, clock.GetUtcNow().AddHours(-24), ParcelStatus.Stored);
        }

        // 6 arrivals in 06:00-12:00 and 6 in 12:00-18:00 across 5 Mondays.
        for (int week = 1; week <= 5; week++)
        {
            var morning = new DateTimeOffset(2026, 6, 15, 9, 0, 0, VietnamOffset).AddDays(-7 * week);
            var afternoon = new DateTimeOffset(2026, 6, 15, 13, 0, 0, VietnamOffset).AddDays(-7 * week);
            for (int j = 0; j < 6; j++)
            {
                var compId = compartments[j % compartments.Count].Id;
                SeedCompletedParcel(db, locker.Id, policy.Id, compId, null, morning, morning.AddHours(2));
                SeedCompletedParcel(db, locker.Id, policy.Id, compId, null, afternoon, afternoon.AddHours(7));
            }
        }

        await db.SaveChangesAsync();

        var service = new AdminForecastService(db, clock);
        var forecastAt0800 = await service.GetForecastAsync();
        var riskAt0800 = Assert.Single(forecastAt0800.AtRiskLockers);
        var actionAt0800 = riskAt0800.SuggestedActions!.Single(action => action.ActionType == "NotifyOperator");
        Assert.Null(actionAt0800.DeadlineAt);
        Assert.Equal(new DateTimeOffset(2026, 6, 15, 8, 0, 0, VietnamOffset), riskAt0800.FirstShortfallStart);
        Assert.False(string.IsNullOrWhiteSpace(riskAt0800.ForecastSnapshot));

        // 5 minutes later in the same running slot (06:00-12:00): FirstShortfallStart ticks to 08:05, snapshot stays identical.
        clock.UtcNow = new DateTimeOffset(2026, 6, 15, 8, 5, 0, VietnamOffset);
        var forecastAt0805 = await service.GetForecastAsync();
        var riskAt0805 = Assert.Single(forecastAt0805.AtRiskLockers);
        Assert.Equal(new DateTimeOffset(2026, 6, 15, 8, 5, 0, VietnamOffset), riskAt0805.FirstShortfallStart);
        Assert.Equal(riskAt0800.ForecastSnapshot, riskAt0805.ForecastSnapshot);

        // Admin edited target (e.g. +2 buffer above suggested) still succeeds with the 08:00 snapshot.
        int adminEditedTarget = actionAt0800.TargetCompartmentsToFree + 2;
        var sent = await service.NotifyOperatorForCapacityAsync(
            adminId,
            locker.Id,
            new NotifyForecastOperatorRequest(
                adminEditedTarget,
                opUser.Id,
                actionAt0800.DeadlineAt,
                "Giải phóng thêm dự phòng",
                riskAt0800.ForecastSnapshot));
        Assert.Equal(opUser.Id, sent.OperatorUserId);

        var notification = await db.Notifications.SingleAsync();
        Assert.Contains($"{adminEditedTarget} ngăn", notification.Message);
        Assert.Contains(" ngay.", notification.Message);

        // Crossing into the next slot (12:05) changes firstSlot even when DeadlineAt remains null => old snapshot rejected.
        clock.UtcNow = new DateTimeOffset(2026, 6, 15, 12, 5, 0, VietnamOffset);
        var rolloverConflict = await Assert.ThrowsAsync<ConflictException>(() =>
            service.NotifyOperatorForCapacityAsync(
                adminId,
                locker.Id,
                new NotifyForecastOperatorRequest(
                    adminEditedTarget,
                    opUser.Id,
                    actionAt0800.DeadlineAt,
                    null,
                    riskAt0800.ForecastSnapshot)));
        Assert.Equal("Forecast.Changed", rolloverConflict.ErrorCode);
    }


    [Fact]
    public async Task NotifyOperatorForCapacity_CapsTargetAtOperationalCompartmentsAndBlocksOversizedPost()
    {
        var now = new DateTimeOffset(2026, 6, 15, 9, 0, 0, VietnamOffset);

        // Case 1: 2 operational compartments (full) and 4 predicted arrivals => shortfall 4, operator cap 2, remaining 2.
        await using (var db = CreateDb())
        {
            var (locker, compartments, policy) = SeedLocker(db, "LCK-CAP2", 2, now.AddDays(-40));
            var adminId = Guid.NewGuid();
            var opUser = SeedOperator(db, "op-cap2@boxora.vn", now.AddDays(-10));
            AssignOperator(db, locker.Id, opUser.Id, adminId, now.AddDays(-5));

            foreach (var compartment in compartments)
            {
                SeedActiveParcel(db, locker.Id, policy.Id, compartment.Id, null, now.AddHours(-24), ParcelStatus.Stored);
            }

            for (int week = 1; week <= 5; week++)
            {
                var afternoon = new DateTimeOffset(2026, 6, 15, 13, 0, 0, VietnamOffset).AddDays(-7 * week);
                for (int j = 0; j < 4; j++)
                {
                    SeedCompletedParcel(db, locker.Id, policy.Id, compartments[j % compartments.Count].Id, null, afternoon, afternoon.AddHours(6));
                }
            }

            await db.SaveChangesAsync();

            var service = new AdminForecastService(db, new FixedTimeProvider(now));
            var forecast = await service.GetForecastAsync();
            var risk = Assert.Single(forecast.AtRiskLockers);
            var earlyAction = risk.SuggestedActions!.Single(action => action.ActionType == "EarlyPickupReminder");
            var notifyAction = risk.SuggestedActions!.Single(action => action.ActionType == "NotifyOperator");

            Assert.Equal(2, risk.TotalOperationalCompartments);
            Assert.Equal(4, risk.PeakShortfallCompartments);
            Assert.Equal(4, risk.FirstShortfallCompartments);
            Assert.Equal(4, earlyAction.TargetCompartmentsToFree);
            Assert.Equal(2, notifyAction.TargetCompartmentsToFree);
            Assert.Equal(2, notifyAction.MaxTargetCompartmentsToFree);
            Assert.Equal(2, notifyAction.RemainingShortfallCompartments);

            var oversized = await Assert.ThrowsAsync<BadRequestException>(() =>
                service.NotifyOperatorForCapacityAsync(
                    adminId,
                    locker.Id,
                    new NotifyForecastOperatorRequest(
                        4,
                        opUser.Id,
                        notifyAction.DeadlineAt,
                        "Giải phóng 4 ngăn",
                        risk.ForecastSnapshot)));
            Assert.Equal(smart_locking_be.Application.Errors.CommonErrorCodes.InvalidRequest, oversized.ErrorCode);
            Assert.Empty(await db.Notifications.ToListAsync());
            Assert.Empty(await db.AuditLogs.Where(log => log.Action == "Forecast.OperatorNotified").ToListAsync());

            var valid = await service.NotifyOperatorForCapacityAsync(
                adminId,
                locker.Id,
                new NotifyForecastOperatorRequest(
                    notifyAction.TargetCompartmentsToFree,
                    opUser.Id,
                    notifyAction.DeadlineAt,
                    null,
                    risk.ForecastSnapshot));
            Assert.Equal(opUser.Id, valid.OperatorUserId);

            var notification = await db.Notifications.SingleAsync();
            Assert.Contains("2 ngăn", notification.Message);
        }

        // Case 2: TOCTOU shrink of operational compartments between GET and POST invalidates stale snapshot.
        await using (var db = CreateDb())
        {
            var (locker, compartments, policy) = SeedLocker(db, "LCK-SHRINK", 4, now.AddDays(-40));
            var adminId = Guid.NewGuid();
            var opUser = SeedOperator(db, "op-shrink@boxora.vn", now.AddDays(-10));
            AssignOperator(db, locker.Id, opUser.Id, adminId, now.AddDays(-5));

            foreach (var compartment in compartments.Take(2))
            {
                SeedActiveParcel(db, locker.Id, policy.Id, compartment.Id, null, now.AddHours(-24), ParcelStatus.Stored);
            }

            for (int week = 1; week <= 5; week++)
            {
                var afternoon = new DateTimeOffset(2026, 6, 15, 13, 0, 0, VietnamOffset).AddDays(-7 * week);
                for (int j = 0; j < 6; j++)
                {
                    SeedCompletedParcel(db, locker.Id, policy.Id, compartments[j % 2].Id, null, afternoon, afternoon.AddHours(6));
                }
            }

            await db.SaveChangesAsync();

            var service = new AdminForecastService(db, new FixedTimeProvider(now));
            var initialForecast = await service.GetForecastAsync();
            var initialRisk = Assert.Single(initialForecast.AtRiskLockers);
            var initialAction = initialRisk.SuggestedActions!.Single(action => action.ActionType == "NotifyOperator");
            Assert.Equal(4, initialAction.TargetCompartmentsToFree);

            // Shrink operational compartments 4 -> 2 and retrieve the 2 active parcels so PeakShortfall stays 4.
            compartments[2].OperationalStatus = LockerCompartmentOperationalStatus.OutOfService;
            compartments[3].OperationalStatus = LockerCompartmentOperationalStatus.OutOfService;
            foreach (var parcel in await db.Parcels.Where(p => p.Status == ParcelStatus.Stored).ToListAsync())
            {
                parcel.Status = ParcelStatus.Retrieved;
                parcel.RetrievedAt = now.AddMinutes(-5);
            }

            await db.SaveChangesAsync();

            var staleSnapshot = await Assert.ThrowsAsync<ConflictException>(() =>
                service.NotifyOperatorForCapacityAsync(
                    adminId,
                    locker.Id,
                    new NotifyForecastOperatorRequest(
                        4,
                        opUser.Id,
                        initialAction.DeadlineAt,
                        null,
                        initialRisk.ForecastSnapshot)));
            Assert.Equal("Forecast.Changed", staleSnapshot.ErrorCode);

            var refreshedForecast = await service.GetForecastAsync();
            var refreshedRisk = Assert.Single(refreshedForecast.AtRiskLockers);
            var refreshedAction = refreshedRisk.SuggestedActions!.Single(action => action.ActionType == "NotifyOperator");
            Assert.Equal(2, refreshedAction.MaxTargetCompartmentsToFree);
            Assert.Equal(2, refreshedAction.RemainingShortfallCompartments);

            await Assert.ThrowsAsync<BadRequestException>(() =>
                service.NotifyOperatorForCapacityAsync(
                    adminId,
                    locker.Id,
                    new NotifyForecastOperatorRequest(
                        4,
                        opUser.Id,
                        refreshedAction.DeadlineAt,
                        null,
                        refreshedRisk.ForecastSnapshot)));

            var sent = await service.NotifyOperatorForCapacityAsync(
                adminId,
                locker.Id,
                new NotifyForecastOperatorRequest(
                    refreshedAction.TargetCompartmentsToFree,
                    opUser.Id,
                    refreshedAction.DeadlineAt,
                    null,
                    refreshedRisk.ForecastSnapshot));
            Assert.Equal(opUser.Id, sent.OperatorUserId);
        }
    }

    [Fact]
    public async Task Forecast_AccumulatesFractionalSlotDemandAcross48HoursBeforeRounding()
    {
        await using var db = CreateDb();
        var now = new DateTimeOffset(2026, 6, 15, 0, 0, 0, VietnamOffset);
        var (locker, compartments, policy) = SeedLocker(db, "LCK-FRAC", 5, now.AddDays(-40));

        foreach (var compartment in compartments)
        {
            SeedActiveParcel(db, locker.Id, policy.Id, compartment.Id, null, now.AddHours(-24), ParcelStatus.Stored);
        }

        // Seed 2 of the past 5 weeks (week 1 and week 5 so lookback sees 5 weekday samples => 0.4/slot).
        foreach (int week in new[] { 1, 5 })
        {
            var monday = now.AddDays(-7 * week);
            var tuesday = monday.AddDays(1);
            var wednesdayPickup = monday.AddDays(2).AddHours(9);

            for (int slot = 0; slot < 4; slot++)
            {
                SeedCompletedParcel(db, locker.Id, policy.Id, compartments[0].Id, null, monday.AddHours(slot * 6 + 1), wednesdayPickup);
                SeedCompletedParcel(db, locker.Id, policy.Id, compartments[1].Id, null, tuesday.AddHours(slot * 6 + 1), wednesdayPickup);
            }
        }

        await db.SaveChangesAsync();

        var forecast = await new AdminForecastService(db, new FixedTimeProvider(now)).GetForecastAsync();
        var risk = Assert.Single(forecast.AtRiskLockers);

        Assert.Equal(1, risk.FirstShortfallCompartments);
        Assert.Equal("06:00–12:00 hôm nay", risk.FirstShortfallLabel);
        Assert.Equal(3, risk.PeakShortfallCompartments);
        Assert.Equal("12:00–18:00 ngày mai", risk.PeakShortfallLabel);
    }

    [Fact]
    public async Task Forecast_CumulativeFractionalArrivalsAndPickups_ChecksArrivalsBeforePickups()
    {
        await using var db = CreateDb();
        var now = new DateTimeOffset(2026, 6, 15, 0, 0, 0, VietnamOffset);
        var (locker, compartments, policy) = SeedLocker(db, "LCK-FRAC-IO", 5, now.AddDays(-40));

        foreach (var compartment in compartments)
        {
            SeedActiveParcel(db, locker.Id, policy.Id, compartment.Id, null, now.AddHours(-24), ParcelStatus.Stored);
        }

        // 0.4 incoming and 0.4 pickup in the same slot across all 8 slots.
        foreach (int week in new[] { 1, 5 })
        {
            var monday = now.AddDays(-7 * week);
            var tuesday = monday.AddDays(1);

            for (int slot = 0; slot < 4; slot++)
            {
                var monArr = monday.AddHours(slot * 6 + 1);
                var tueArr = tuesday.AddHours(slot * 6 + 1);
                SeedCompletedParcel(db, locker.Id, policy.Id, compartments[0].Id, null, monArr, monArr.AddHours(1));
                SeedCompletedParcel(db, locker.Id, policy.Id, compartments[1].Id, null, tueArr, tueArr.AddHours(1));
            }
        }

        await db.SaveChangesAsync();

        var forecast = await new AdminForecastService(db, new FixedTimeProvider(now)).GetForecastAsync();
        var risk = Assert.Single(forecast.AtRiskLockers);

        Assert.Equal(1, risk.FirstShortfallCompartments);
        Assert.Equal(1, risk.PeakShortfallCompartments);
        Assert.Equal("06:00–12:00 hôm nay", risk.FirstShortfallLabel);
    }

    [Fact]
    public async Task Forecast_CountsReservationsActiveAtStartOfSubsequentSlots_AndDropsAfterExpiry()
    {
        var now = new DateTimeOffset(2026, 6, 15, 5, 55, 0, VietnamOffset);
        var slot1Start = new DateTimeOffset(2026, 6, 15, 6, 0, 0, VietnamOffset);

        // Case 1: reservation 05:55-06:10 is still active at 06:00 start of 06:00-12:00 => shortfall 1.
        await using (var db = CreateDb())
        {
            var (locker, compartments, policy) = SeedLocker(db, "LCK-RES-ACTIVE", 2, now.AddDays(-40));
            SeedActiveParcel(db, locker.Id, policy.Id, compartments[0].Id, null, now.AddHours(-12), ParcelStatus.Stored);
            db.CompartmentReservations.Add(new CompartmentReservation
            {
                Id = Guid.NewGuid(),
                LockerCompartmentId = compartments[1].Id,
                DeliveryRequestId = Guid.NewGuid(),
                ReservedAt = now,
                ExpiresAt = new DateTimeOffset(2026, 6, 15, 6, 10, 0, VietnamOffset),
                CreatedAt = now
            });

            for (int week = 1; week <= 5; week++)
            {
                var mondayMorning = slot1Start.AddHours(3).AddDays(-7 * week);
                SeedCompletedParcel(db, locker.Id, policy.Id, compartments[1].Id, null, mondayMorning, mondayMorning.AddHours(4));
            }

            await db.SaveChangesAsync();

            var forecast = await new AdminForecastService(db, new FixedTimeProvider(now)).GetForecastAsync();
            var risk = Assert.Single(forecast.AtRiskLockers);
            Assert.Equal(1, risk.FirstShortfallCompartments);
            Assert.Equal(1, risk.PeakShortfallCompartments);
            Assert.Equal("06:00–12:00 hôm nay", risk.FirstShortfallLabel);
            Assert.Equal(slot1Start, risk.FirstShortfallStart);
        }

        // Case 2: reservation expires exactly at 06:00:00 => not active at 06:00 start => no shortfall.
        await using (var db = CreateDb())
        {
            var (locker, compartments, policy) = SeedLocker(db, "LCK-RES-BOUNDARY", 2, now.AddDays(-40));
            SeedActiveParcel(db, locker.Id, policy.Id, compartments[0].Id, null, now.AddHours(-12), ParcelStatus.Stored);
            db.CompartmentReservations.Add(new CompartmentReservation
            {
                Id = Guid.NewGuid(),
                LockerCompartmentId = compartments[1].Id,
                DeliveryRequestId = Guid.NewGuid(),
                ReservedAt = now,
                ExpiresAt = slot1Start,
                CreatedAt = now
            });

            for (int week = 1; week <= 5; week++)
            {
                var mondayMorning = slot1Start.AddHours(3).AddDays(-7 * week);
                SeedCompletedParcel(db, locker.Id, policy.Id, compartments[1].Id, null, mondayMorning, mondayMorning.AddHours(4));
            }

            await db.SaveChangesAsync();

            var forecast = await new AdminForecastService(db, new FixedTimeProvider(now)).GetForecastAsync();
            var risk = Assert.Single(forecast.AtRiskLockers);
            Assert.Equal(0, risk.PeakShortfallCompartments);
            Assert.Null(risk.FirstShortfallStart);
        }

        // Case 3: reservation 05:55-06:10 expired before 12:00-18:00 arrival => no shortfall.
        await using (var db = CreateDb())
        {
            var (locker, compartments, policy) = SeedLocker(db, "LCK-RES-EXPIRED", 2, now.AddDays(-40));
            SeedActiveParcel(db, locker.Id, policy.Id, compartments[0].Id, null, now.AddHours(-12), ParcelStatus.Stored);
            db.CompartmentReservations.Add(new CompartmentReservation
            {
                Id = Guid.NewGuid(),
                LockerCompartmentId = compartments[1].Id,
                DeliveryRequestId = Guid.NewGuid(),
                ReservedAt = now,
                ExpiresAt = new DateTimeOffset(2026, 6, 15, 6, 10, 0, VietnamOffset),
                CreatedAt = now
            });

            for (int week = 1; week <= 5; week++)
            {
                var mondayAfternoon = new DateTimeOffset(2026, 6, 15, 13, 0, 0, VietnamOffset).AddDays(-7 * week);
                SeedCompletedParcel(db, locker.Id, policy.Id, compartments[1].Id, null, mondayAfternoon, mondayAfternoon.AddHours(6));
            }

            await db.SaveChangesAsync();

            var forecast = await new AdminForecastService(db, new FixedTimeProvider(now)).GetForecastAsync();
            var risk = Assert.Single(forecast.AtRiskLockers);
            Assert.Equal(0, risk.PeakShortfallCompartments);
            Assert.Null(risk.FirstShortfallStart);
        }
    }

    [Fact]
    public async Task Forecast_DeduplicatesReservationsAgainstBlockedCompartmentsAndDuplicateRowsAcrossSlots()
    {
        await using var db = CreateDb();
        var now = new DateTimeOffset(2026, 6, 15, 5, 55, 0, VietnamOffset);
        var (locker, compartments, policy) = SeedLocker(db, "LCK-RES-DEDUP", 4, now.AddDays(-40));

        // C01: active parcel + reservation expiring 06:10
        SeedActiveParcel(db, locker.Id, policy.Id, compartments[0].Id, null, now.AddHours(-12), ParcelStatus.Stored);
        // C02: DoorStatus.Open + reservation expiring 06:10 (door remains blocked after 06:10)
        compartments[1].DoorStatus = DoorStatus.Open;
        // C03: active ReturnRequest + reservation expiring 06:10
        db.ReturnRequests.Add(new ReturnRequest
        {
            Id = Guid.NewGuid(),
            ResidentProfileId = Guid.NewGuid(),
            LockerId = locker.Id,
            AllocatedCompartmentId = compartments[2].Id,
            ReturnCode = "RET-DEDUP",
            Status = ReturnRequestStatus.Deposited,
            CreatedAt = now.AddHours(-1),
            UpdatedAt = now.AddHours(-1)
        });

        var expiry0610 = new DateTimeOffset(2026, 6, 15, 6, 10, 0, VietnamOffset);
        foreach (var blockedComp in compartments.Take(3))
        {
            db.CompartmentReservations.Add(new CompartmentReservation
            {
                Id = Guid.NewGuid(),
                LockerCompartmentId = blockedComp.Id,
                DeliveryRequestId = Guid.NewGuid(),
                ReservedAt = now,
                ExpiresAt = expiry0610,
                CreatedAt = now
            });
        }

        // C04: closed free compartment with TWO active reservations (06:05 and 06:20) => counted once until 06:20.
        db.CompartmentReservations.AddRange(
            new CompartmentReservation
            {
                Id = Guid.NewGuid(),
                LockerCompartmentId = compartments[3].Id,
                DeliveryRequestId = Guid.NewGuid(),
                ReservedAt = now,
                ExpiresAt = new DateTimeOffset(2026, 6, 15, 6, 5, 0, VietnamOffset),
                CreatedAt = now
            },
            new CompartmentReservation
            {
                Id = Guid.NewGuid(),
                LockerCompartmentId = compartments[3].Id,
                DeliveryRequestId = Guid.NewGuid(),
                ReservedAt = now.AddMinutes(1),
                ExpiresAt = new DateTimeOffset(2026, 6, 15, 6, 20, 0, VietnamOffset),
                CreatedAt = now.AddMinutes(1)
            });

        // 06:00-12:00: 1 arrival & 1 pickup => effectiveCapacity = 4 - 2 (C02,C03) - 1 (C04) = 1 => shortfall 1.
        // 12:00-18:00: 3 arrivals => C04 expired, C02 open door still blocks => effectiveCapacity = 2 => shortfall 2.
        for (int week = 1; week <= 5; week++)
        {
            var morning = new DateTimeOffset(2026, 6, 15, 9, 0, 0, VietnamOffset).AddDays(-7 * week);
            var afternoon = new DateTimeOffset(2026, 6, 15, 13, 0, 0, VietnamOffset).AddDays(-7 * week);
            SeedCompletedParcel(db, locker.Id, policy.Id, compartments[0].Id, null, morning, morning.AddHours(1));
            for (int j = 0; j < 3; j++)
            {
                SeedCompletedParcel(db, locker.Id, policy.Id, compartments[j].Id, null, afternoon, afternoon.AddHours(6));
            }
        }

        await db.SaveChangesAsync();

        var forecast = await new AdminForecastService(db, new FixedTimeProvider(now)).GetForecastAsync();
        var risk = Assert.Single(forecast.AtRiskLockers);

        Assert.Equal(0, risk.AllocatableCompartments);
        Assert.Equal(1, risk.ReturnBlockedCompartments);
        Assert.Equal(2, risk.ActiveReservationCount);
        Assert.Equal(0, risk.DoorOpenCompartments);
        Assert.Equal(1, risk.FirstShortfallCompartments);
        Assert.Equal("06:00–12:00 hôm nay", risk.FirstShortfallLabel);
        Assert.Equal(2, risk.PeakShortfallCompartments);
        Assert.Equal("12:00–18:00 hôm nay", risk.PeakShortfallLabel);
    }

    [Fact]
    public async Task EarlyPickupCandidates_IncludesSnapshotAndReasonMatchingForecast()
    {
        await using var db = CreateDb();
        var now = new DateTimeOffset(2026, 6, 15, 9, 0, 0, VietnamOffset);
        var (locker, compartments, policy) = SeedLocker(db, "LCK-CAND-SNAP", 4, now.AddDays(-40));
        var resident = SeedResident(db, "Nguyễn Thị Hồng");

        foreach (var compartment in compartments.Take(3))
        {
            SeedActiveParcel(db, locker.Id, policy.Id, compartment.Id, resident.ProfileId, now.AddHours(-24), ParcelStatus.Stored);
        }

        for (int week = 1; week <= 5; week++)
        {
            var afternoon = new DateTimeOffset(2026, 6, 15, 13, 0, 0, VietnamOffset).AddDays(-7 * week);
            var evening = new DateTimeOffset(2026, 6, 15, 19, 0, 0, VietnamOffset).AddDays(-7 * week);
            SeedCompletedParcel(db, locker.Id, policy.Id, compartments[0].Id, null, afternoon, afternoon.AddHours(6));
            SeedCompletedParcel(db, locker.Id, policy.Id, compartments[1].Id, null, afternoon, afternoon.AddHours(6));
            SeedCompletedParcel(db, locker.Id, policy.Id, compartments[2].Id, null, evening, evening.AddHours(2));
        }

        await db.SaveChangesAsync();

        var service = new AdminForecastService(db, new FixedTimeProvider(now));
        var forecast = await service.GetForecastAsync();
        var risk = Assert.Single(forecast.AtRiskLockers);
        var candidates = await service.GetEarlyPickupCandidatesAsync(locker.Id);

        Assert.False(string.IsNullOrWhiteSpace(risk.ForecastSnapshot));
        Assert.Equal(risk.ForecastSnapshot, candidates.ForecastSnapshot);
        Assert.Equal(risk.FirstShortfallCompartments, candidates.FirstShortfallCompartments);
        Assert.Equal(risk.PeakShortfallCompartments, candidates.PeakShortfallCompartments);
        Assert.Equal(risk.FirstShortfallLabel, candidates.FirstShortfallLabel);
        Assert.Equal(risk.PeakShortfallLabel, candidates.PeakShortfallLabel);
        Assert.Equal(risk.FirstShortfallStart, candidates.FirstShortfallStart);
        Assert.Equal(risk.Reason, candidates.Reason);
    }

    [Fact]
    public async Task SendEarlyPickupReminders_RejectsStaleOrBlankSnapshotWith409_AndAcceptsMatchingSnapshotAcrossNowDrift()
    {
        await using var db = CreateDb();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 6, 15, 8, 0, 0, VietnamOffset));
        var (locker, compartments, policy) = SeedLocker(db, "LCK-REM-STALE", 10, clock.GetUtcNow().AddDays(-40));
        var adminId = Guid.NewGuid();
        var resident = SeedResident(db, "Trần Văn Bình");

        foreach (var compartment in compartments.Take(8))
        {
            SeedActiveParcel(db, locker.Id, policy.Id, compartment.Id, resident.ProfileId, clock.GetUtcNow().AddHours(-24), ParcelStatus.Stored);
        }

        for (int week = 1; week <= 5; week++)
        {
            var evening = new DateTimeOffset(2026, 6, 15, 19, 0, 0, VietnamOffset).AddDays(-7 * week);
            for (int j = 0; j < 5; j++)
            {
                SeedCompletedParcel(db, locker.Id, policy.Id, compartments[j].Id, null, evening, evening.AddHours(6));
            }
        }

        await db.SaveChangesAsync();

        var service = new AdminForecastService(db, clock);
        var initialCandidates = await service.GetEarlyPickupCandidatesAsync(locker.Id);
        Assert.False(string.IsNullOrWhiteSpace(initialCandidates.ForecastSnapshot));

        // Blank snapshot is rejected when non-null.
        var blankConflict = await Assert.ThrowsAsync<ConflictException>(() =>
            service.SendEarlyPickupRemindersAsync(
                adminId,
                locker.Id,
                new SendEarlyPickupRemindersRequest(
                    [resident.UserId],
                    initialCandidates.FirstShortfallLabel,
                    "Lấy sớm nhé",
                    "   ")));
        Assert.Equal("Forecast.Changed", blankConflict.ErrorCode);

        // Shift forecast from 3@18:00 to 1@12:00 while locker remains at risk.
        clock.UtcNow = new DateTimeOffset(2026, 6, 15, 10, 0, 0, VietnamOffset);
        var retrieved = await db.Parcels.Where(p => p.Status == ParcelStatus.Stored).Take(2).ToListAsync();
        foreach (var parcel in retrieved)
        {
            parcel.Status = ParcelStatus.Retrieved;
            parcel.RetrievedAt = clock.GetUtcNow().AddMinutes(-5);
        }

        for (int week = 1; week <= 5; week++)
        {
            var noon = new DateTimeOffset(2026, 6, 15, 13, 0, 0, VietnamOffset).AddDays(-7 * week);
            for (int j = 0; j < 5; j++)
            {
                SeedCompletedParcel(db, locker.Id, policy.Id, compartments[j].Id, null, noon, noon.AddHours(3));
            }
        }

        await db.SaveChangesAsync();

        var staleAttempt = await Assert.ThrowsAsync<ConflictException>(() =>
            service.SendEarlyPickupRemindersAsync(
                adminId,
                locker.Id,
                new SendEarlyPickupRemindersRequest(
                    [resident.UserId],
                    initialCandidates.FirstShortfallLabel,
                    "QA: lấy trước 18:00",
                    initialCandidates.ForecastSnapshot)));
        Assert.Equal("Forecast.Changed", staleAttempt.ErrorCode);
        Assert.Empty(await db.Notifications.ToListAsync());
        Assert.Empty(await db.AuditLogs.Where(log => log.Action == "Forecast.EarlyPickupRemindersSent").ToListAsync());

        // Reload fresh snapshot at 10:00, advance clock 5 minutes within same pre-shortfall window -> still valid.
        var refreshedCandidates = await service.GetEarlyPickupCandidatesAsync(locker.Id);
        Assert.NotEqual(initialCandidates.ForecastSnapshot, refreshedCandidates.ForecastSnapshot);
        clock.UtcNow = new DateTimeOffset(2026, 6, 15, 10, 5, 0, VietnamOffset);

        var sent = await service.SendEarlyPickupRemindersAsync(
            adminId,
            locker.Id,
            new SendEarlyPickupRemindersRequest(
                [resident.UserId],
                refreshedCandidates.FirstShortfallLabel,
                "QA: lấy trước 12:00",
                refreshedCandidates.ForecastSnapshot));

        Assert.Equal(1, sent.SentCount);
        var notification = await db.Notifications.SingleAsync();
        Assert.Contains("QA: lấy trước 12:00", notification.Message);
        Assert.Single(await db.AuditLogs.Where(log => log.Action == "Forecast.EarlyPickupRemindersSent").ToListAsync());
    }

    private static User SeedOperator(ApplicationDbContext db, string email, DateTimeOffset createdAt)
    {
        var opUser = new User
        {
            Id = Guid.NewGuid(),
            Email = email,
            Role = UserRole.LockerOperator,
            Status = UserStatus.Active,
            CreatedAt = createdAt,
            UpdatedAt = createdAt
        };
        db.Users.Add(opUser);
        return opUser;
    }

    private static void AssignOperator(
        ApplicationDbContext db,
        Guid lockerId,
        Guid operatorUserId,
        Guid adminUserId,
        DateTimeOffset assignedAt)
    {
        db.OperatorAssignments.Add(new OperatorAssignment
        {
            Id = Guid.NewGuid(),
            LockerId = lockerId,
            OperatorUserId = operatorUserId,
            AssignedByUserId = adminUserId,
            AssignedAt = assignedAt
        });
    }

    private static void SeedActionableDemand(
        ApplicationDbContext db, Guid lockerId, Guid policyId, Guid compartmentId, DateTimeOffset now,
        Guid? residentProfileId = null)
    {
        SeedActiveParcel(db, lockerId, policyId, compartmentId, residentProfileId, now.AddHours(-24), ParcelStatus.Stored);
        var tuesdayMorning = new DateTimeOffset(2026, 6, 16, 9, 0, 0, VietnamOffset).ToOffset(now.Offset);
        for (int week = 1; week <= 5; week++)
        {
            DateTimeOffset historicalArrival = tuesdayMorning.AddDays(-7 * week);
            SeedCompletedParcel(db, lockerId, policyId, compartmentId, residentProfileId, historicalArrival, historicalArrival.AddHours(2));
        }
    }

    private sealed class ForecastPostgresFactAttribute : FactAttribute
    {
        public ForecastPostgresFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(IncidentDispatchPostgreSqlConcurrencyTests.GetConnectionString()))
                Skip = "Configure a disposable PostgreSQL test database via SMART_LOCKING_TEST_POSTGRES.";
        }
    }

    private static ApplicationDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static (Locker Locker, List<LockerCompartment> Compartments, SystemPolicy Policy) SeedLocker(
        ApplicationDbContext db,
        string code,
        int compartmentCount,
        DateTimeOffset createdAt,
        SystemPolicy? existingPolicy = null)
    {
        var locker = new Locker
        {
            Id = Guid.NewGuid(),
            Code = code,
            Address = "123 Test Street",
            RecoveryAddress = "456 Recovery",
            DeviceIdentifier = $"DEV-{code}",
            OperationalStatus = LockerOperationalStatus.Operational,
            ConnectionStatus = LockerConnectionStatus.Online,
            CreatedAt = createdAt,
            UpdatedAt = createdAt
        };
        db.Lockers.Add(locker);

        var compartments = new List<LockerCompartment>(compartmentCount);
        for (int i = 1; i <= compartmentCount; i++)
        {
            var comp = new LockerCompartment
            {
                Id = Guid.NewGuid(),
                LockerId = locker.Id,
                Code = $"C{i:00}",
                HardwareCode = $"C{i:00}",
                HardwareChannel = i,
                OperationalStatus = LockerCompartmentOperationalStatus.Operational,
                DoorStatus = DoorStatus.Closed,
                CreatedAt = createdAt,
                UpdatedAt = createdAt
            };
            compartments.Add(comp);
            db.LockerCompartments.Add(comp);
        }

        var policy = existingPolicy ?? new SystemPolicy
        {
            Id = Guid.NewGuid(),
            Version = 1,
            IsActive = true,
            EffectiveFrom = createdAt,
            OverdueStartAfterHours = 48,
            MaxStorageHours = 96,
            PickupReminderStartDay = 2,
            CompartmentReservationMinutes = 15,
            GuestSessionTimeoutMinutes = 15,
            ManualApprovalTimeoutMinutes = 10,
            OtpMaxAttempts = 5,
            OtpLockoutMinutes = 15,
            CreatedAt = createdAt
        };
        if (existingPolicy is null) db.SystemPolicies.Add(policy);

        return (locker, compartments, policy);
    }

    private static (Guid UserId, Guid ProfileId) SeedResident(ApplicationDbContext db, string fullName)
    {
        var userId = Guid.NewGuid();
        var profileId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        db.Users.Add(new User
        {
            Id = userId,
            PhoneNumber = $"09{Random.Shared.Next(10000000, 99999999)}",
            Role = UserRole.Resident,
            Status = UserStatus.Active,
            CreatedAt = now,
            UpdatedAt = now
        });

        db.ResidentProfiles.Add(new ResidentProfile
        {
            Id = profileId,
            UserId = userId,
            FullName = fullName,
            CreatedAt = now,
            UpdatedAt = now
        });

        return (userId, profileId);
    }

    private static void SeedActiveParcel(
        ApplicationDbContext db,
        Guid lockerId,
        Guid policyId,
        Guid compartmentId,
        Guid? residentProfileId,
        DateTimeOffset storedAt,
        ParcelStatus status)
    {
        var request = new DeliveryRequest
        {
            Id = Guid.NewGuid(),
            LockerId = lockerId,
            SystemPolicyId = policyId,
            ResidentProfileId = residentProfileId,
            AllocatedCompartmentId = compartmentId,
            Status = DeliveryRequestStatus.Deposited,
            GuestSessionTokenHash = Guid.NewGuid().ToString("N"),
            LastActivityAt = storedAt,
            SessionExpiresAt = storedAt.AddMinutes(30),
            AllocatedAt = storedAt.AddMinutes(-5),
            DepositedAt = storedAt,
            CreatedAt = storedAt.AddMinutes(-5),
            UpdatedAt = storedAt
        };
        db.DeliveryRequests.Add(request);

        db.Parcels.Add(new Parcel
        {
            Id = Guid.NewGuid(),
            DeliveryRequestId = request.Id,
            ParcelCode = $"PCL-{Guid.NewGuid().ToString("N")[..8]}",
            Status = status,
            StoredAt = storedAt,
            PickupDueAt = storedAt.AddHours(48),
            MaxStorageUntil = storedAt.AddHours(96),
            CreatedAt = storedAt,
            UpdatedAt = storedAt
        });
    }

    private static void SeedCompletedParcel(
        ApplicationDbContext db,
        Guid lockerId,
        Guid policyId,
        Guid compartmentId,
        Guid? residentProfileId,
        DateTimeOffset storedAt,
        DateTimeOffset retrievedAt)
    {
        var request = new DeliveryRequest
        {
            Id = Guid.NewGuid(),
            LockerId = lockerId,
            SystemPolicyId = policyId,
            ResidentProfileId = residentProfileId,
            AllocatedCompartmentId = compartmentId,
            Status = DeliveryRequestStatus.Deposited,
            GuestSessionTokenHash = Guid.NewGuid().ToString("N"),
            LastActivityAt = storedAt,
            SessionExpiresAt = storedAt.AddMinutes(30),
            AllocatedAt = storedAt.AddMinutes(-5),
            DepositedAt = storedAt,
            CompartmentReleasedAt = retrievedAt,
            CreatedAt = storedAt.AddMinutes(-5),
            UpdatedAt = retrievedAt
        };
        db.DeliveryRequests.Add(request);

        db.Parcels.Add(new Parcel
        {
            Id = Guid.NewGuid(),
            DeliveryRequestId = request.Id,
            ParcelCode = $"PCL-{Guid.NewGuid().ToString("N")[..8]}",
            Status = ParcelStatus.Retrieved,
            StoredAt = storedAt,
            PickupDueAt = storedAt.AddHours(48),
            MaxStorageUntil = storedAt.AddHours(96),
            RetrievedAt = retrievedAt,
            CreatedAt = storedAt,
            UpdatedAt = retrievedAt
        });
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = initialUtcNow;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
