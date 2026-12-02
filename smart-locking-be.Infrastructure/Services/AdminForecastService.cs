using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using smart_locking_be.Application.DTOs.Dashboards;
using smart_locking_be.Application.DTOs.Notifications;
using smart_locking_be.Application.Errors;
using smart_locking_be.Application.Exceptions;
using smart_locking_be.Application.Forecast;
using smart_locking_be.Application.Interfaces.Services;
using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure.Persistence;

namespace smart_locking_be.Infrastructure.Services;

public sealed class AdminForecastService(
    ApplicationDbContext dbContext,
    TimeProvider? timeProvider = null,
    IPushNotificationService? pushNotificationService = null,
    IOperationsRealtimeNotifier? realtimeNotifier = null) : IAdminForecastService
{
    private const int LookbackDays = 90;
    private const int FallbackLookbackDays = 30;
    private const int MinSameWeekdaySamples = 4;
    private const int DefaultHorizonDays = 7;
    private const int HighRiskPercent = 85;
    private const int CriticalRiskPercent = 95;
    private const int EarlyPickupMinStoredHours = 12;
    private const int EarlyPickupCooldownHours = 18;
    private const int OperatorAlertCooldownHours = 2;
    private const int NoCompartmentDedupMinutes = 60;
    private const int ShortTermWindowHours = 48;
    private const int SlotHours = 6;
    private const int SlotsPerDay = 4;

    private const string EarlyPickupReminderAction = "Forecast.EarlyPickupRemindersSent";
    private const string OperatorNotifiedAction = "Forecast.OperatorNotified";
    private const string ProactiveEarlyPickupType = "ProactiveEarlyPickupSuggestion";
    private const string OperatorCapacityAlertType = "CapacityActionAssigned";

    private static readonly string[] EarlyPickupCooldownTypes =
    [
        "ParcelPickupReminder",
        "ParcelClearanceWarning",
        ProactiveEarlyPickupType
    ];

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<AdminForecastResponse> GetForecastAsync(
        int horizonDays = DefaultHorizonDays,
        CancellationToken cancellationToken = default)
    {
        horizonDays = Math.Clamp(horizonDays, 3, 14);
        DateTimeOffset now = _timeProvider.GetUtcNow();
        DateOnly todayLocal = ParcelTimeline.GetVietnamDate(now);

        ForecastComputationContext context = await LoadForecastContextAsync(now, lockerFilterId: null, cancellationToken);
        Dictionary<Guid, LockerCapacitySnapshot> snapshots = BuildLockerSnapshots(context, now);

        List<DailyForecastResponse> dailyForecast = ComputeDailyForecast(context, snapshots, todayLocal, horizonDays, out Dictionary<Guid, (int PeakOccupied, DateOnly PeakDate)> peak7DayByLocker);
        Dictionary<Guid, ShortTermLockerSimulation> shortTermByLocker = SimulateShortTerm48Hours(context, snapshots, now);

        List<LockerForecastProjection> riskCandidates = context.Lockers
            .Select(locker => BuildRiskProjection(
                locker.Id,
                locker.Code,
                snapshots[locker.Id],
                shortTermByLocker[locker.Id],
                peak7DayByLocker[locker.Id],
                todayLocal))
            .Where(item => item.PeakShortfallCompartments > 0 || GetRiskLevel(item.ForecastOccupancyPercent) != "normal")
            .OrderByDescending(item => item.PeakShortfallCompartments)
            .ThenByDescending(item => item.ForecastOccupancyPercent)
            .Take(6)
            .ToList();

        List<LockerForecastResponse> atRiskLockers = await EnrichAtRiskLockersAsync(riskCandidates, context, now, cancellationToken);

        int totalOperational = snapshots.Values.Sum(s => s.TotalOperational);
        int currentOccupied = snapshots.Values.Sum(s => s.CurrentParcelOccupied);
        int totalAllocatable = snapshots.Values.Sum(s => s.AllocatableNow);
        int peakOccupied = dailyForecast.Count == 0
            ? currentOccupied
            : dailyForecast.Max(item => item.ForecastOccupiedCompartments);

        return new AdminForecastResponse(
            now,
            horizonDays,
            currentOccupied,
            totalOperational,
            peakOccupied,
            Percentage(peakOccupied, totalOperational),
            dailyForecast,
            atRiskLockers,
            totalAllocatable);
    }

    public async Task<EarlyPickupCandidatesResponse> GetEarlyPickupCandidatesAsync(
        Guid lockerId,
        CancellationToken cancellationToken = default)
    {
        var locker = await dbContext.Lockers
            .AsNoTracking()
            .Where(item => item.Id == lockerId)
            .Select(item => new { item.Id, item.Code })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException(LockerErrorCodes.NotFound, "Locker not found.");

        DateTimeOffset now = _timeProvider.GetUtcNow();
        ForecastComputationContext context = await LoadForecastContextAsync(now, locker.Id, cancellationToken);
        Dictionary<Guid, LockerCapacitySnapshot> snapshots = BuildLockerSnapshots(context, now);
        LockerCapacitySnapshot snapshot = snapshots.TryGetValue(locker.Id, out LockerCapacitySnapshot? found)
            ? found
            : LockerCapacitySnapshot.Empty;

        Dictionary<Guid, ShortTermLockerSimulation> simMap = SimulateShortTerm48Hours(context, snapshots, now);
        ShortTermLockerSimulation simulation = simMap.TryGetValue(locker.Id, out ShortTermLockerSimulation? sim)
            ? sim
            : ShortTermLockerSimulation.Empty(snapshot.CurrentParcelOccupied);

        IReadOnlyList<EligibleResidentGroup> groups = await LoadEligibleResidentGroupsAsync(
            locker.Id,
            now,
            residentUserFilter: null,
            cancellationToken);

        int recommendLimit = Math.Max(1, simulation.PeakShortfall > 0 ? simulation.PeakShortfall + 2 : 3);
        List<EarlyPickupCandidateResponse> candidates = groups
            .Select((group, index) => new EarlyPickupCandidateResponse(
                group.ResidentUserId,
                group.ResidentName,
                group.ParcelCount,
                group.OldestStoredAt,
                group.NearestPickupDueAt,
                group.NearestMaxStorageUntil,
                group.IsOverdue,
                index < recommendLimit))
            .ToList();

        string previewTemplate = BuildEarlyPickupMessage(locker.Code, 0, simulation.FirstShortfallLabel, null);
        DateTimeOffset? deadlineAt = GetActionDeadline(simulation.FirstShortfallStart, now);
        string? forecastSnapshot = BuildForecastSnapshot(
            snapshot.TotalOperational,
            simulation.PeakShortfall,
            simulation.PeakShortfallSlotStart,
            simulation.FirstShortfall,
            simulation.FirstShortfallSlotStart,
            deadlineAt);
        string? reason = BuildShortfallReason(simulation);

        return new EarlyPickupCandidatesResponse(
            locker.Id,
            locker.Code,
            snapshot.AllocatableNow,
            simulation.PeakShortfall,
            simulation.FirstShortfallLabel,
            simulation.FirstShortfallStart,
            previewTemplate,
            candidates,
            simulation.FirstShortfall,
            simulation.PeakShortfallLabel,
            reason,
            forecastSnapshot);
    }

    public async Task<SendEarlyPickupRemindersResponse> SendEarlyPickupRemindersAsync(
        Guid adminUserId,
        Guid lockerId,
        SendEarlyPickupRemindersRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        List<Guid> requestedIds = request.ResidentUserIds?
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList() ?? [];
        if (requestedIds.Count == 0)
        {
            throw new BadRequestException(CommonErrorCodes.InvalidRequest, "Cần chọn ít nhất một cư dân để gửi nhắc lấy sớm.");
        }

        await using IDbContextTransaction? transaction = await BeginForecastActionAsync(lockerId, cancellationToken);
        if (dbContext.Database.IsNpgsql())
        {
            foreach (Guid residentId in requestedIds.Order())
            {
                string lockKey = $"Forecast.EarlyPickup:{residentId:D}";
                await dbContext.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", cancellationToken);
            }
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        (LockerSummary locker, LockerCapacitySnapshot snapshot, ShortTermLockerSimulation simulation) = await RequireActionableRiskAsync(lockerId, now, cancellationToken);
        if (request.ExpectedForecastSnapshot is not null)
        {
            DateTimeOffset? currentDeadlineAt = GetActionDeadline(simulation.FirstShortfallStart, now);
            string? currentSnapshot = BuildForecastSnapshot(
                snapshot.TotalOperational,
                simulation.PeakShortfall,
                simulation.PeakShortfallSlotStart,
                simulation.FirstShortfall,
                simulation.FirstShortfallSlotStart,
                currentDeadlineAt);
            if (string.IsNullOrWhiteSpace(request.ExpectedForecastSnapshot) ||
                !string.Equals(request.ExpectedForecastSnapshot, currentSnapshot, StringComparison.Ordinal))
            {
                throw new ConflictException(
                    "Forecast.Changed",
                    "Dự báo đã thay đổi. Hãy tải lại thông tin mới nhất trước khi gửi.");
            }
        }

        IReadOnlyList<EligibleResidentGroup> eligibleGroups = await LoadEligibleResidentGroupsAsync(
            locker.Id,
            now,
            requestedIds.ToHashSet(),
            cancellationToken);

        List<Guid> pushIds = [];
        int sentCount = 0;

        foreach (EligibleResidentGroup group in eligibleGroups)
        {
            string message = BuildEarlyPickupMessage(locker.Code, group.ParcelCount, simulation.FirstShortfallLabel, request.CustomNote);
            if (pushNotificationService is not null)
            {
                Guid pushId = pushNotificationService.EnqueueProactiveEarlyPickupSuggestion(
                    group.ResidentUserId,
                    group.TopDeliveryRequestId,
                    group.TopParcelId,
                    message);
                pushIds.Add(pushId);
            }
            else
            {
                AddFallbackInAppNotification(
                    group.ResidentUserId,
                    group.TopDeliveryRequestId,
                    group.TopParcelId,
                    ProactiveEarlyPickupType,
                    "Gợi ý lấy bưu kiện sớm",
                    message,
                    now);
            }

            sentCount++;
        }

        int skippedCount = requestedIds.Count - sentCount;
        if (sentCount == 0)
        {
            return new SendEarlyPickupRemindersResponse(locker.Id, 0, skippedCount, now);
        }

        dbContext.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            ActorUserId = adminUserId,
            Action = EarlyPickupReminderAction,
            EntityType = nameof(Locker),
            EntityId = locker.Id,
            Result = AuditLogResult.Succeeded,
            Details = $"LockerCode={locker.Code};Sent={sentCount};Skipped={skippedCount}",
            OccurredAt = now
        });

        await dbContext.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);

        if (pushNotificationService is not null)
        {
            foreach (Guid pushId in pushIds)
            {
                await pushNotificationService.TrySendAsync(pushId, cancellationToken);
            }
        }

        return new SendEarlyPickupRemindersResponse(locker.Id, sentCount, skippedCount, now);
    }

    public async Task<NotifyForecastOperatorResponse> NotifyOperatorForCapacityAsync(
        Guid adminUserId,
        Guid lockerId,
        NotifyForecastOperatorRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.TargetCompartmentsToFree < 1)
        {
            throw new BadRequestException(CommonErrorCodes.InvalidRequest, "Số ngăn cần giải phóng phải lớn hơn hoặc bằng 1.");
        }

        await using IDbContextTransaction? transaction = await BeginForecastActionAsync(lockerId, cancellationToken, lockAssignments: true);
        DateTimeOffset now = _timeProvider.GetUtcNow();
        (LockerSummary locker, LockerCapacitySnapshot snapshot, ShortTermLockerSimulation simulation) = await RequireActionableRiskAsync(lockerId, now, cancellationToken);
        if (snapshot.TotalOperational < 1)
        {
            throw new ConflictException(
                "Forecast.NoOperationalCompartments",
                "Tủ hiện không còn ngăn hoạt động để giải phóng. Hãy mở lại dự báo để kiểm tra lại.");
        }

        if (request.DeadlineAt <= now)
        {
            throw new ConflictException("Forecast.DeadlineElapsed", "Hạn xử lý đã qua. Hãy mở lại dự báo để xác nhận thời điểm mới.");
        }

        var assignedOperator = await (
            from assignment in dbContext.EffectiveOperatorAssignments(now)
            join user in dbContext.Users.AsNoTracking() on assignment.OperatorUserId equals user.Id
            where assignment.LockerId == locker.Id &&
                  user.Status == UserStatus.Active &&
                  user.Role == UserRole.LockerOperator
            select new
            {
                user.Id,
                FullName = user.ResidentProfile != null
                    ? user.ResidentProfile.FullName
                    : user.PhoneNumber ?? user.Email ?? "Operator"
            })
            .OrderBy(item => item.FullName)
            .ThenBy(item => item.Id)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new ConflictException(
                "Forecast.NoAssignedOperator",
                "Tủ này chưa có Operator phụ trách hiệu lực. Vui lòng phân công Operator trước.");

        if (request.ExpectedOperatorUserId != assignedOperator.Id)
        {
            throw new ConflictException("Forecast.OperatorChanged", "Operator phụ trách đã thay đổi. Hãy mở lại dự báo để xác nhận người nhận.");
        }

        DateTimeOffset? currentDeadlineAt = GetActionDeadline(simulation.FirstShortfallStart, now);
        string? currentSnapshot = BuildForecastSnapshot(
            snapshot.TotalOperational,
            simulation.PeakShortfall,
            simulation.PeakShortfallSlotStart,
            simulation.FirstShortfall,
            simulation.FirstShortfallSlotStart,
            currentDeadlineAt);
        if (string.IsNullOrWhiteSpace(request.ExpectedForecastSnapshot) ||
            !string.Equals(request.ExpectedForecastSnapshot, currentSnapshot, StringComparison.Ordinal) ||
            request.DeadlineAt != currentDeadlineAt)
        {
            throw new ConflictException(
                "Forecast.Changed",
                "Dự báo đã thay đổi. Hãy mở lại hộp thoại để kiểm tra lại trước khi gửi.");
        }

        if (request.TargetCompartmentsToFree > snapshot.TotalOperational)
        {
            throw new BadRequestException(
                CommonErrorCodes.InvalidRequest,
                $"Số ngăn cần giải phóng không được vượt quá {snapshot.TotalOperational} ngăn hoạt động của tủ.");
        }

        DateTimeOffset cooldownStart = now.AddHours(-OperatorAlertCooldownHours);
        string operatorMarker = $";OperatorUserId={assignedOperator.Id};";
        bool recentlyNotified = await dbContext.AuditLogs
            .AsNoTracking()
            .AnyAsync(log =>
                log.EntityType == nameof(Locker) &&
                log.EntityId == locker.Id &&
                log.Action == OperatorNotifiedAction &&
                log.Result == AuditLogResult.Succeeded &&
                log.OccurredAt >= cooldownStart &&
                log.Details != null && log.Details.Contains(operatorMarker),
                cancellationToken);
        if (recentlyNotified)
        {
            throw new ConflictException(
                "Forecast.OperatorRecentlyNotified",
                "Operator đã được thông báo về tủ này trong vòng 2 giờ gần đây.");
        }

        Guid? pushId = null;
        if (pushNotificationService is not null)
        {
            pushId = pushNotificationService.EnqueueOperatorCapacityAlert(
                assignedOperator.Id,
                locker.Id,
                locker.Code,
                request.TargetCompartmentsToFree,
                request.DeadlineAt,
                request.Note);
        }
        else
        {
            AddFallbackInAppNotification(
                assignedOperator.Id,
                null,
                null,
                OperatorCapacityAlertType,
                $"Cảnh báo tủ {locker.Code} sắp đầy",
                BuildFallbackOperatorMessage(locker.Code, request.TargetCompartmentsToFree, request.DeadlineAt, request.Note),
                now,
                lockerId: locker.Id);
        }

        dbContext.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            ActorUserId = adminUserId,
            Action = OperatorNotifiedAction,
            EntityType = nameof(Locker),
            EntityId = locker.Id,
            Result = AuditLogResult.Succeeded,
            Details = $"LockerCode={locker.Code};OperatorUserId={assignedOperator.Id};Target={request.TargetCompartmentsToFree}",
            OccurredAt = now
        });

        await dbContext.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);

        if (pushNotificationService is not null && pushId.HasValue)
        {
            await pushNotificationService.TrySendAsync(pushId.Value, cancellationToken);
        }
        else if (realtimeNotifier is not null)
        {
            await realtimeNotifier.PublishToUserAsync(
                assignedOperator.Id,
                new RealtimeEvent(
                    OperatorCapacityAlertType,
                    locker.Id,
                    locker.Id,
                    "Created",
                    BuildFallbackOperatorMessage(locker.Code, request.TargetCompartmentsToFree, request.DeadlineAt, request.Note),
                    now),
                cancellationToken);
        }

        return new NotifyForecastOperatorResponse(locker.Id, assignedOperator.Id, assignedOperator.FullName, now);
    }

    private async Task<IDbContextTransaction?> BeginForecastActionAsync(
        Guid lockerId,
        CancellationToken cancellationToken,
        bool lockAssignments = false)
    {
        if (!dbContext.Database.IsNpgsql()) return null;

        IDbContextTransaction transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            if (lockAssignments)
            {
                await dbContext.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock({EffectiveOperatorAssignmentQueries.AllocationLock})", cancellationToken);
            }

            await LockerAvailability.LockScopeAsync(dbContext, lockerId, cancellationToken);
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    private async Task<(LockerSummary Locker, LockerCapacitySnapshot Snapshot, ShortTermLockerSimulation Simulation)> RequireActionableRiskAsync(
        Guid lockerId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ForecastComputationContext context = await LoadForecastContextAsync(now, lockerId, cancellationToken);
        LockerSummary? locker = context.Lockers.SingleOrDefault();
        if (locker is null)
        {
            if (!await dbContext.Lockers.AnyAsync(item => item.Id == lockerId, cancellationToken))
                throw new NotFoundException(LockerErrorCodes.NotFound, "Locker not found.");

            throw new ConflictException("Forecast.LockerUnavailable", "Tủ hiện ngưng vận hành. Dự báo sẽ được làm mới.");
        }

        var snapshots = BuildLockerSnapshots(context, now);
        LockerCapacitySnapshot snapshot = snapshots[lockerId];
        ShortTermLockerSimulation simulation = SimulateShortTerm48Hours(context, snapshots, now)[lockerId];
        if (simulation.PeakShortfall == 0)
        {
            throw new ConflictException("Forecast.RiskCleared", "Tủ hiện không còn dự báo thiếu ngăn trong 48 giờ tới.");
        }

        return (locker, snapshot, simulation);
    }

    private async Task<ForecastComputationContext> LoadForecastContextAsync(
        DateTimeOffset now,
        Guid? lockerFilterId,
        CancellationToken cancellationToken)
    {
        DateTimeOffset historyStart = now.AddDays(-LookbackDays);

        IQueryable<Locker> lockerQuery = dbContext.OperationalLockers().AsNoTracking();
        if (lockerFilterId.HasValue)
        {
            lockerQuery = lockerQuery.Where(item => item.Id == lockerFilterId.Value);
        }

        List<LockerSummary> lockers = await lockerQuery
            .Select(locker => new LockerSummary(locker.Id, locker.Code))
            .ToListAsync(cancellationToken);

        if (lockers.Count == 0)
        {
            return ForecastComputationContext.Empty;
        }

        HashSet<Guid> lockerIds = lockers.Select(item => item.Id).ToHashSet();

        List<CompartmentSummary> compartments = await dbContext.OperationalCompartments()
            .AsNoTracking()
            .Where(item => lockerIds.Contains(item.LockerId))
            .Select(item => new CompartmentSummary(item.Id, item.LockerId, item.DoorStatus))
            .ToListAsync(cancellationToken);

        List<ParcelHistoryRow> parcels = await dbContext.Parcels
            .AsNoTracking()
            .Where(parcel =>
                lockerIds.Contains(parcel.DeliveryRequest.LockerId) &&
                (parcel.StoredAt >= historyStart ||
                 (parcel.RetrievedAt.HasValue && parcel.RetrievedAt.Value >= historyStart) ||
                 parcel.Status == ParcelStatus.Stored ||
                 parcel.Status == ParcelStatus.Overdue))
            .Select(parcel => new ParcelHistoryRow(
                parcel.Status,
                parcel.StoredAt,
                parcel.RetrievedAt,
                parcel.MaxStorageUntil,
                parcel.DeliveryRequest.LockerId,
                parcel.DeliveryRequest.AllocatedCompartmentId,
                parcel.DeliveryRequest.ResidentProfile != null
                    ? parcel.DeliveryRequest.ResidentProfile.UserId
                    : (Guid?)null))
            .ToListAsync(cancellationToken);

        List<ReturnBlockRow> activeReturns = await dbContext.ReturnRequests
            .AsNoTracking()
            .Where(request =>
                lockerIds.Contains(request.LockerId) &&
                request.AllocatedCompartmentId.HasValue &&
                (request.Status == ReturnRequestStatus.Allocated || request.Status == ReturnRequestStatus.Deposited))
            .Select(request => new ReturnBlockRow(request.LockerId, request.AllocatedCompartmentId!.Value))
            .ToListAsync(cancellationToken);

        List<ReservationRow> activeReservations = await dbContext.CompartmentReservations
            .AsNoTracking()
            .Where(reservation =>
                lockerIds.Contains(reservation.LockerCompartment.LockerId) &&
                reservation.ReleasedAt == null &&
                reservation.ExpiresAt > now)
            .Select(reservation => new ReservationRow(
                reservation.LockerCompartment.LockerId,
                reservation.LockerCompartmentId,
                reservation.ExpiresAt))
            .ToListAsync(cancellationToken);

        List<NoCompartmentRow> rawNoCompartment = await dbContext.DeliveryRequests
            .AsNoTracking()
            .Where(request =>
                lockerIds.Contains(request.LockerId) &&
                request.Status == DeliveryRequestStatus.Failed &&
                request.FailureCode == DeliveryRequestFailureCode.NoCompartment &&
                request.UpdatedAt >= historyStart)
            .Select(request => new NoCompartmentRow(
                request.Id,
                request.LockerId,
                request.RecipientPhoneSnapshot,
                request.UpdatedAt))
            .ToListAsync(cancellationToken);

        List<NoCompartmentRow> unmetDemands = DeduplicateNoCompartment(rawNoCompartment);

        Dictionary<(Guid LockerId, DateOnly Date), int> incomingByDay = [];
        Dictionary<(Guid LockerId, DateOnly Date, int Slot), int> incomingBySlot = [];
        Dictionary<(Guid LockerId, DateOnly Date), int> pickedUpByDay = [];
        Dictionary<(Guid LockerId, DateOnly Date, int Slot), int> pickedUpBySlot = [];
        Dictionary<Guid, DateOnly> earliestActivityDate = [];

        static void TrackEarliest(Dictionary<Guid, DateOnly> earliest, Guid lockerId, DateOnly date)
        {
            if (!earliest.TryGetValue(lockerId, out DateOnly current) || date < current)
            {
                earliest[lockerId] = date;
            }
        }

        static void IncrementDay(Dictionary<(Guid, DateOnly), int> map, Guid lockerId, DateOnly date) =>
            map[(lockerId, date)] = map.GetValueOrDefault((lockerId, date)) + 1;

        static void IncrementSlot(Dictionary<(Guid, DateOnly, int), int> map, Guid lockerId, DateOnly date, int slot) =>
            map[(lockerId, date, slot)] = map.GetValueOrDefault((lockerId, date, slot)) + 1;

        foreach (ParcelHistoryRow parcel in parcels)
        {
            if (parcel.StoredAt >= historyStart)
            {
                DateTimeOffset localStored = ParcelTimeline.ToVietnamTime(parcel.StoredAt);
                DateOnly date = DateOnly.FromDateTime(localStored.DateTime);
                int slot = GetSlotIndex(localStored.Hour);
                IncrementDay(incomingByDay, parcel.LockerId, date);
                IncrementSlot(incomingBySlot, parcel.LockerId, date, slot);
                TrackEarliest(earliestActivityDate, parcel.LockerId, date);
            }

            if (parcel.RetrievedAt.HasValue && parcel.RetrievedAt.Value >= historyStart)
            {
                DateTimeOffset localRetrieved = ParcelTimeline.ToVietnamTime(parcel.RetrievedAt.Value);
                DateOnly date = DateOnly.FromDateTime(localRetrieved.DateTime);
                int slot = GetSlotIndex(localRetrieved.Hour);
                IncrementDay(pickedUpByDay, parcel.LockerId, date);
                IncrementSlot(pickedUpBySlot, parcel.LockerId, date, slot);
                TrackEarliest(earliestActivityDate, parcel.LockerId, date);
            }
        }

        foreach (NoCompartmentRow unmet in unmetDemands)
        {
            DateTimeOffset localUnmet = ParcelTimeline.ToVietnamTime(unmet.OccurredAt);
            DateOnly date = DateOnly.FromDateTime(localUnmet.DateTime);
            int slot = GetSlotIndex(localUnmet.Hour);
            IncrementDay(incomingByDay, unmet.LockerId, date);
            IncrementSlot(incomingBySlot, unmet.LockerId, date, slot);
            TrackEarliest(earliestActivityDate, unmet.LockerId, date);
        }

        return new ForecastComputationContext(
            lockers,
            compartments,
            parcels,
            activeReturns,
            activeReservations,
            incomingByDay,
            incomingBySlot,
            pickedUpByDay,
            pickedUpBySlot,
            earliestActivityDate);
    }

    private static List<NoCompartmentRow> DeduplicateNoCompartment(List<NoCompartmentRow> raw)
    {
        if (raw.Count == 0)
        {
            return raw;
        }

        List<NoCompartmentRow> kept = [];
        TimeSpan window = TimeSpan.FromMinutes(NoCompartmentDedupMinutes);

        foreach (var group in raw.GroupBy(item => (
            item.LockerId,
            Key: string.IsNullOrWhiteSpace(item.RecipientPhoneSnapshot)
                ? item.DeliveryRequestId.ToString("N")
                : item.RecipientPhoneSnapshot.Trim())))
        {
            DateTimeOffset? lastKeptAt = null;
            foreach (NoCompartmentRow row in group.OrderBy(item => item.OccurredAt))
            {
                if (!lastKeptAt.HasValue || row.OccurredAt - lastKeptAt.Value >= window)
                {
                    kept.Add(row);
                    lastKeptAt = row.OccurredAt;
                }
            }
        }

        return kept;
    }

    private static Dictionary<Guid, LockerCapacitySnapshot> BuildLockerSnapshots(
        ForecastComputationContext context,
        DateTimeOffset now)
    {
        Dictionary<Guid, List<CompartmentSummary>> compartmentsByLocker = context.Compartments
            .GroupBy(item => item.LockerId)
            .ToDictionary(group => group.Key, group => group.ToList());

        Dictionary<Guid, List<ParcelHistoryRow>> activeParcelsByLocker = context.Parcels
            .Where(parcel => parcel.Status is ParcelStatus.Stored or ParcelStatus.Overdue)
            .GroupBy(parcel => parcel.LockerId)
            .ToDictionary(group => group.Key, group => group.ToList());

        Dictionary<Guid, HashSet<Guid>> returnCompartmentsByLocker = context.ActiveReturns
            .GroupBy(item => item.LockerId)
            .ToDictionary(group => group.Key, group => group.Select(x => x.CompartmentId).ToHashSet());

        Dictionary<Guid, Dictionary<Guid, DateTimeOffset>> reservationExpiriesByLocker = context.ActiveReservations
            .GroupBy(item => item.LockerId)
            .ToDictionary(
                group => group.Key,
                group => group
                    .GroupBy(item => item.CompartmentId)
                    .ToDictionary(compGroup => compGroup.Key, compGroup => compGroup.Max(item => item.ExpiresAt)));

        Dictionary<Guid, LockerCapacitySnapshot> result = new(context.Lockers.Count);
        foreach (LockerSummary locker in context.Lockers)
        {
            List<CompartmentSummary> lockerCompartments = compartmentsByLocker.GetValueOrDefault(locker.Id) ?? [];
            HashSet<Guid> operationalIds = lockerCompartments.Select(c => c.Id).ToHashSet();
            int totalOperational = lockerCompartments.Count;

            List<ParcelHistoryRow> activeParcels = activeParcelsByLocker.GetValueOrDefault(locker.Id) ?? [];
            int overdueCount = activeParcels.Count(p => p.Status == ParcelStatus.Overdue);

            HashSet<Guid> parcelCompartmentIds = activeParcels
                .Where(p => p.AllocatedCompartmentId.HasValue && operationalIds.Contains(p.AllocatedCompartmentId.Value))
                .Select(p => p.AllocatedCompartmentId!.Value)
                .ToHashSet();

            // Support minimal test data where active parcels may not carry AllocatedCompartmentId.
            int unlinkedParcelCount = activeParcels.Count(p => !p.AllocatedCompartmentId.HasValue);
            int currentParcelOccupied = Math.Min(totalOperational, parcelCompartmentIds.Count + unlinkedParcelCount);

            HashSet<Guid> returnBlockedIds = (returnCompartmentsByLocker.GetValueOrDefault(locker.Id) ?? [])
                .Where(id => operationalIds.Contains(id) && !parcelCompartmentIds.Contains(id))
                .ToHashSet();

            Dictionary<Guid, DateTimeOffset> lockerReservations = reservationExpiriesByLocker.GetValueOrDefault(locker.Id) ?? [];
            HashSet<Guid> reservationIds = lockerReservations.Keys
                .Where(id => operationalIds.Contains(id) && !parcelCompartmentIds.Contains(id) && !returnBlockedIds.Contains(id))
                .ToHashSet();

            HashSet<Guid> persistentDoorOpenIds = lockerCompartments
                .Where(c =>
                    c.DoorStatus != DoorStatus.Closed &&
                    !parcelCompartmentIds.Contains(c.Id) &&
                    !returnBlockedIds.Contains(c.Id))
                .Select(c => c.Id)
                .ToHashSet();

            int doorOpenCount = persistentDoorOpenIds.Count(id => !reservationIds.Contains(id));
            int persistentBlocked = returnBlockedIds.Count + persistentDoorOpenIds.Count;
            List<DateTimeOffset> simulationReservationExpiries = reservationIds
                .Where(id => !persistentDoorOpenIds.Contains(id))
                .Select(id => lockerReservations[id])
                .ToList();

            int allocatableNow = Math.Max(
                0,
                totalOperational - currentParcelOccupied - returnBlockedIds.Count - reservationIds.Count - doorOpenCount);

            result[locker.Id] = new LockerCapacitySnapshot(
                totalOperational,
                currentParcelOccupied,
                allocatableNow,
                doorOpenCount,
                reservationIds.Count,
                returnBlockedIds.Count,
                overdueCount,
                persistentBlocked,
                simulationReservationExpiries);
        }

        return result;
    }

    private static List<DailyForecastResponse> ComputeDailyForecast(
        ForecastComputationContext context,
        IReadOnlyDictionary<Guid, LockerCapacitySnapshot> snapshots,
        DateOnly todayLocal,
        int horizonDays,
        out Dictionary<Guid, (int PeakOccupied, DateOnly PeakDate)> peak7DayByLocker)
    {
        var dailyForecast = new List<DailyForecastResponse>(horizonDays);
        Dictionary<Guid, int> projectedOccupiedByLocker = context.Lockers.ToDictionary(
            locker => locker.Id,
            locker => snapshots[locker.Id].CurrentParcelOccupied);

        peak7DayByLocker = context.Lockers.ToDictionary(
            locker => locker.Id,
            locker => (snapshots[locker.Id].CurrentParcelOccupied, todayLocal));

        int totalCapacity = snapshots.Values.Sum(item => item.TotalOperational);

        for (int offset = 1; offset <= horizonDays; offset++)
        {
            DateOnly date = todayLocal.AddDays(offset);
            bool demandEvent = ForecastCalendar.IsDemandEventWindow(date);
            double multiplier = ForecastCalendar.GetDemandMultiplier(date);
            int totalIncoming = 0;
            int totalPickedUp = 0;

            foreach (LockerSummary locker in context.Lockers)
            {
                LockerCapacitySnapshot snapshot = snapshots[locker.Id];
                int effectiveCapacity = Math.Max(0, snapshot.TotalOperational - snapshot.PersistentBlocked);
                int incoming = ForecastDayCount(context, context.IncomingByDay, locker.Id, todayLocal, date, multiplier, out _);
                int pickedUp = ForecastDayCount(context, context.PickedUpByDay, locker.Id, todayLocal, date, 1.0, out _);
                totalIncoming += incoming;
                totalPickedUp += pickedUp;

                int nextOccupied = Math.Clamp(projectedOccupiedByLocker[locker.Id] + incoming - pickedUp, 0, effectiveCapacity);
                projectedOccupiedByLocker[locker.Id] = nextOccupied;

                int currentPeak = peak7DayByLocker[locker.Id].PeakOccupied;
                if (nextOccupied > currentPeak)
                {
                    peak7DayByLocker[locker.Id] = (nextOccupied, date);
                }
            }

            int occupied = projectedOccupiedByLocker.Values.Sum();
            dailyForecast.Add(new DailyForecastResponse(
                date,
                totalIncoming,
                totalPickedUp,
                occupied,
                Percentage(occupied, totalCapacity),
                demandEvent));
        }

        return dailyForecast;
    }

    private static Dictionary<Guid, ShortTermLockerSimulation> SimulateShortTerm48Hours(
        ForecastComputationContext context,
        IReadOnlyDictionary<Guid, LockerCapacitySnapshot> snapshots,
        DateTimeOffset now)
    {
        DateTimeOffset nowLocal = ParcelTimeline.ToVietnamTime(now);
        DateOnly todayLocal = DateOnly.FromDateTime(nowLocal.DateTime);
        int currentSlot = GetSlotIndex(nowLocal.Hour);
        DateTimeOffset horizonEnd = nowLocal.AddHours(ShortTermWindowHours);

        Dictionary<Guid, ShortTermLockerSimulation> results = new(context.Lockers.Count);

        foreach (LockerSummary locker in context.Lockers)
        {
            LockerCapacitySnapshot snapshot = snapshots[locker.Id];
            int rawOccupied = snapshot.CurrentParcelOccupied;
            int peakRawOccupied = rawOccupied;
            int peakShortfall = 0;
            int firstShortfall = 0;
            string? peakShortfallLabel = null;
            DateTimeOffset? firstShortfallStart = null;
            DateTimeOffset? firstShortfallEnd = null;
            string? firstShortfallLabel = null;
            DateTimeOffset? firstShortfallSlotStart = null;
            DateTimeOffset? peakShortfallSlotStart = null;
            string confidence = "low";

            double cumulativeIncomingExpected = 0d;
            int cumulativeIncomingRounded = 0;
            double cumulativePickedUpExpected = 0d;
            int cumulativePickedUpRounded = 0;

            DateOnly cursorDate = todayLocal;
            int cursorSlot = currentSlot;

            while (true)
            {
                (DateTimeOffset slotStart, DateTimeOffset slotEnd) = GetSlotBounds(cursorDate, cursorSlot);
                if (slotStart >= horizonEnd) break;

                DateTimeOffset windowStart = slotStart < nowLocal ? nowLocal : slotStart;
                DateTimeOffset windowEnd = slotEnd > horizonEnd ? horizonEnd : slotEnd;
                double fraction = (windowEnd - windowStart).TotalHours / SlotHours;

                double multiplier = ForecastCalendar.GetDemandMultiplier(cursorDate);
                double incomingExpected = ForecastSlotAverage(context, context.IncomingBySlot, locker.Id, todayLocal, cursorDate, cursorSlot, out string incomingConfidence) * multiplier;
                double pickedUpExpected = ForecastSlotAverage(context, context.PickedUpBySlot, locker.Id, todayLocal, cursorDate, cursorSlot, out _);
                confidence = HigherConfidence(confidence, incomingConfidence);

                cumulativeIncomingExpected += incomingExpected * fraction;
                int nextIncomingRounded = RoundCumulative(cumulativeIncomingExpected);
                int slotIncoming = nextIncomingRounded - cumulativeIncomingRounded;
                cumulativeIncomingRounded = nextIncomingRounded;

                cumulativePickedUpExpected += pickedUpExpected * fraction;
                int nextPickedUpRounded = RoundCumulative(cumulativePickedUpExpected);
                int slotPickedUp = nextPickedUpRounded - cumulativePickedUpRounded;
                cumulativePickedUpRounded = nextPickedUpRounded;

                // Within a slot the exact order is unknown. Check arrivals before crediting pickups.
                int slotPeak = rawOccupied + slotIncoming;
                peakRawOccupied = Math.Max(peakRawOccupied, slotPeak);

                int reservedForStep = snapshot.CountActiveReservationsAt(windowStart);
                int effectiveCapacity = Math.Max(0, snapshot.TotalOperational - snapshot.PersistentBlocked - reservedForStep);
                int shortfall = Math.Max(0, slotPeak - effectiveCapacity);

                if (shortfall > 0)
                {
                    string windowLabel = FormatSlotLabel(todayLocal, cursorDate, windowStart, windowEnd);
                    if (!firstShortfallStart.HasValue)
                    {
                        firstShortfall = shortfall;
                        firstShortfallStart = windowStart;
                        firstShortfallEnd = windowEnd;
                        firstShortfallLabel = windowLabel;
                        firstShortfallSlotStart = slotStart;
                    }

                    if (shortfall > peakShortfall)
                    {
                        peakShortfall = shortfall;
                        peakShortfallLabel = windowLabel;
                        peakShortfallSlotStart = slotStart;
                    }
                }

                rawOccupied = Math.Max(0, slotPeak - slotPickedUp);
                cursorSlot++;
                if (cursorSlot >= SlotsPerDay)
                {
                    cursorSlot = 0;
                    cursorDate = cursorDate.AddDays(1);
                }
            }

            results[locker.Id] = new ShortTermLockerSimulation(
                peakRawOccupied,
                peakShortfall,
                firstShortfallStart,
                firstShortfallEnd,
                firstShortfallLabel,
                confidence,
                firstShortfall,
                peakShortfallLabel,
                firstShortfallSlotStart,
                peakShortfallSlotStart);
        }

        return results;
    }

    private static int ForecastDayCount(
        ForecastComputationContext context,
        IReadOnlyDictionary<(Guid LockerId, DateOnly Date), int> values,
        Guid lockerId,
        DateOnly todayLocal,
        DateOnly targetDate,
        double multiplier,
        out string confidence)
    {
        if (!context.EarliestActivityDate.TryGetValue(lockerId, out DateOnly earliestDate))
        {
            confidence = "low";
            return 0;
        }

        DateOnly historyFloor = todayLocal.AddDays(-LookbackDays);
        if (earliestDate > historyFloor)
        {
            historyFloor = earliestDate;
        }

        int sameWeekdaySamples = 0;
        int sameWeekdayTotal = 0;
        for (int offset = 7; offset <= LookbackDays; offset += 7)
        {
            DateOnly historicalDate = targetDate.AddDays(-offset);
            if (historicalDate >= todayLocal || historicalDate < historyFloor)
            {
                continue;
            }

            sameWeekdayTotal += values.GetValueOrDefault((lockerId, historicalDate));
            sameWeekdaySamples++;
        }

        if (sameWeekdaySamples >= MinSameWeekdaySamples)
        {
            confidence = sameWeekdaySamples >= 6 ? "high" : "medium";
            return (int)Math.Round(sameWeekdayTotal / (double)sameWeekdaySamples * multiplier, MidpointRounding.AwayFromZero);
        }

        DateOnly fallbackFloor = todayLocal.AddDays(-FallbackLookbackDays);
        if (earliestDate > fallbackFloor)
        {
            fallbackFloor = earliestDate;
        }

        int observedDays = 0;
        int fallbackTotal = 0;
        for (DateOnly day = fallbackFloor; day < todayLocal; day = day.AddDays(1))
        {
            fallbackTotal += values.GetValueOrDefault((lockerId, day));
            observedDays++;
        }

        if (observedDays == 0)
        {
            confidence = "low";
            return 0;
        }

        confidence = observedDays >= 5 ? "medium" : "low";
        return (int)Math.Round(fallbackTotal / (double)observedDays * multiplier, MidpointRounding.AwayFromZero);
    }

    private static double ForecastSlotAverage(
        ForecastComputationContext context,
        IReadOnlyDictionary<(Guid LockerId, DateOnly Date, int Slot), int> values,
        Guid lockerId,
        DateOnly todayLocal,
        DateOnly targetDate,
        int slot,
        out string confidence)
    {
        if (!context.EarliestActivityDate.TryGetValue(lockerId, out DateOnly earliestDate))
        {
            confidence = "low";
            return 0d;
        }

        DateOnly historyFloor = todayLocal.AddDays(-LookbackDays);
        if (earliestDate > historyFloor)
        {
            historyFloor = earliestDate;
        }

        int sameWeekdaySamples = 0;
        int sameWeekdayTotal = 0;
        for (int offset = 7; offset <= LookbackDays; offset += 7)
        {
            DateOnly historicalDate = targetDate.AddDays(-offset);
            if (historicalDate >= todayLocal || historicalDate < historyFloor)
            {
                continue;
            }

            sameWeekdayTotal += values.GetValueOrDefault((lockerId, historicalDate, slot));
            sameWeekdaySamples++;
        }

        if (sameWeekdaySamples >= MinSameWeekdaySamples)
        {
            confidence = sameWeekdaySamples >= 6 ? "high" : "medium";
            return sameWeekdayTotal / (double)sameWeekdaySamples;
        }

        DateOnly fallbackFloor = todayLocal.AddDays(-FallbackLookbackDays);
        if (earliestDate > fallbackFloor)
        {
            fallbackFloor = earliestDate;
        }

        int observedDays = 0;
        int fallbackTotal = 0;
        for (DateOnly day = fallbackFloor; day < todayLocal; day = day.AddDays(1))
        {
            fallbackTotal += values.GetValueOrDefault((lockerId, day, slot));
            observedDays++;
        }

        if (observedDays == 0)
        {
            confidence = "low";
            return 0d;
        }

        confidence = observedDays >= 5 ? "medium" : "low";
        return fallbackTotal / (double)observedDays;
    }

    private static LockerForecastProjection BuildRiskProjection(
        Guid lockerId,
        string lockerCode,
        LockerCapacitySnapshot snapshot,
        ShortTermLockerSimulation shortTerm,
        (int PeakOccupied, DateOnly PeakDate) peak7Day,
        DateOnly todayLocal)
    {
        int cappedShortTermPeak = Math.Min(shortTerm.PeakRawOccupied, snapshot.TotalOperational);
        int forecastOccupied = Math.Max(peak7Day.PeakOccupied, cappedShortTermPeak);
        int unavailableNow = Math.Max(0, snapshot.TotalOperational - snapshot.AllocatableNow);
        int currentUnavailablePercent = Percentage(unavailableNow, snapshot.TotalOperational);
        int forecastPercent = Math.Max(
            Percentage(forecastOccupied, snapshot.TotalOperational),
            currentUnavailablePercent);
        string riskLevel = shortTerm.PeakShortfall > 0 ? "critical" : GetRiskLevel(forecastPercent);

        string? shortfallReason = BuildShortfallReason(shortTerm);
        string reason;
        if (shortfallReason is not null)
        {
            reason = shortfallReason;
        }
        else if (currentUnavailablePercent >= HighRiskPercent && currentUnavailablePercent > Percentage(forecastOccupied, snapshot.TotalOperational))
        {
            reason = $"Hiện chỉ còn {snapshot.AllocatableNow}/{snapshot.TotalOperational} ngăn cấp được (bao gồm ngăn giữ chỗ, trả hàng hoặc cửa mở).";
        }
        else if (ForecastCalendar.IsDemandEventWindow(peak7Day.PeakDate))
        {
            reason = $"Dự kiến đạt {forecastPercent}% vào {peak7Day.PeakDate:dd/MM} (cửa sổ sau ngày sale).";
        }
        else
        {
            reason = $"Dự kiến đạt {forecastPercent}% công suất vào {FormatDateShort(todayLocal, peak7Day.PeakDate)} dựa trên lịch sử giao nhận.";
        }

        return new LockerForecastProjection(
            lockerId,
            lockerCode,
            snapshot,
            forecastOccupied,
            forecastPercent,
            riskLevel,
            reason,
            shortTerm.PeakShortfall,
            shortTerm.FirstShortfallStart,
            shortTerm.FirstShortfallEnd,
            shortTerm.FirstShortfallLabel,
            shortTerm.Confidence,
            shortTerm.FirstShortfall,
            shortTerm.PeakShortfallLabel,
            shortTerm.FirstShortfallSlotStart,
            shortTerm.PeakShortfallSlotStart);
    }

    private async Task<List<LockerForecastResponse>> EnrichAtRiskLockersAsync(
        IReadOnlyList<LockerForecastProjection> riskCandidates,
        ForecastComputationContext context,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (riskCandidates.Count == 0)
        {
            return [];
        }

        HashSet<Guid> atRiskIds = riskCandidates.Select(item => item.LockerId).ToHashSet();

        var operatorAssignments = await (
            from assignment in dbContext.EffectiveOperatorAssignments(now)
            join user in dbContext.Users.AsNoTracking() on assignment.OperatorUserId equals user.Id
            where atRiskIds.Contains(assignment.LockerId) &&
                  user.Status == UserStatus.Active &&
                  user.Role == UserRole.LockerOperator
            select new
            {
                assignment.LockerId,
                user.Id,
                FullName = user.ResidentProfile != null
                    ? user.ResidentProfile.FullName
                    : user.PhoneNumber ?? user.Email ?? "Operator"
            })
            .OrderBy(item => item.FullName)
            .ThenBy(item => item.Id)
            .ToListAsync(cancellationToken);

        Dictionary<Guid, ForecastAssignedOperatorResponse> operatorByLocker = operatorAssignments
            .GroupBy(item => item.LockerId)
            .ToDictionary(
                group => group.Key,
                group => new ForecastAssignedOperatorResponse(group.First().Id, group.First().FullName));

        DateTimeOffset reminderCooldownStart = now.AddHours(-EarlyPickupCooldownHours);
        List<(Guid UserId, DateTimeOffset CreatedAt)> recentCooldownNotifications = await dbContext.Notifications
            .AsNoTracking()
            .Where(notification =>
                notification.Channel == NotificationChannel.InApp &&
                notification.CreatedAt >= reminderCooldownStart &&
                EarlyPickupCooldownTypes.Contains(notification.Type))
            .Select(notification => new ValueTuple<Guid, DateTimeOffset>(notification.UserId, notification.CreatedAt))
            .ToListAsync(cancellationToken);
        HashSet<Guid> recentlyRemindedUserIds = recentCooldownNotifications.Select(x => x.UserId).ToHashSet();

        List<AuditLog> recentAuditLogs = await dbContext.AuditLogs
            .AsNoTracking()
            .Where(log =>
                log.EntityType == nameof(Locker) &&
                log.EntityId.HasValue &&
                atRiskIds.Contains(log.EntityId.Value) &&
                log.Result == AuditLogResult.Succeeded &&
                (log.Action == EarlyPickupReminderAction || log.Action == OperatorNotifiedAction))
            .OrderByDescending(log => log.OccurredAt)
            .ToListAsync(cancellationToken);

        Dictionary<(Guid LockerId, string Action), DateTimeOffset> lastActionByLocker = [];
        foreach (AuditLog log in recentAuditLogs)
        {
            var key = (log.EntityId!.Value, log.Action);
            lastActionByLocker.TryAdd(key, log.OccurredAt);
        }

        DateTimeOffset minStoredCutoff = now.AddHours(-EarlyPickupMinStoredHours);

        List<LockerForecastResponse> responses = new(riskCandidates.Count);
        foreach (LockerForecastProjection candidate in riskCandidates)
        {
            int eligibleResidentCount = context.Parcels
                .Where(parcel =>
                    parcel.LockerId == candidate.LockerId &&
                    (parcel.Status == ParcelStatus.Stored || parcel.Status == ParcelStatus.Overdue) &&
                    parcel.MaxStorageUntil > now &&
                    (parcel.Status == ParcelStatus.Overdue || parcel.StoredAt <= minStoredCutoff) &&
                    parcel.ResidentUserId.HasValue &&
                    !recentlyRemindedUserIds.Contains(parcel.ResidentUserId.Value))
                .Select(parcel => parcel.ResidentUserId!.Value)
                .Distinct()
                .Count();

            LockerCapacitySnapshot snap = candidate.Snapshot;
            int peakShortfall = candidate.PeakShortfallCompartments;
            int maxOperatorTarget = snap.TotalOperational;
            int operatorTargetToFree = Math.Min(peakShortfall, maxOperatorTarget);
            int remainingShortfallAfterMax = Math.Max(0, peakShortfall - maxOperatorTarget);
            DateTimeOffset? deadlineAt = GetActionDeadline(candidate.FirstShortfallStart, now);
            string? forecastSnapshot = BuildForecastSnapshot(
                snap.TotalOperational,
                candidate.PeakShortfallCompartments,
                candidate.PeakShortfallSlotStart,
                candidate.FirstShortfallCompartments,
                candidate.FirstShortfallSlotStart,
                deadlineAt);

            ForecastAssignedOperatorResponse? assignedOperator = operatorByLocker.GetValueOrDefault(candidate.LockerId);
            DateTimeOffset? lastEarlyReminderAt = lastActionByLocker.TryGetValue((candidate.LockerId, EarlyPickupReminderAction), out DateTimeOffset reminderAt)
                ? reminderAt
                : null;
            DateTimeOffset? lastOperatorAlertAt = lastActionByLocker.TryGetValue((candidate.LockerId, OperatorNotifiedAction), out DateTimeOffset operatorAt)
                ? operatorAt
                : null;

            string reminderDesc = eligibleResidentCount > 0
                ? $"Có {eligibleResidentCount} cư dân phù hợp (lưu > {EarlyPickupMinStoredHours}h, chưa nhắc gần đây)."
                : "Hiện chưa có cư dân phù hợp hoặc đã được nhắc gần đây.";

            string operatorDesc = assignedOperator is not null
                ? $"Giao {assignedOperator.FullName} kiểm tra {snap.DoorOpen} ngăn cửa mở và {snap.OverdueCount} kiện quá hạn."
                : "Tủ chưa có Operator phụ trách hiệu lực. Cần phân công trước khi gửi yêu cầu.";

            List<ForecastSuggestedActionResponse> actions = (peakShortfall == 0 || maxOperatorTarget == 0) ? [] :
            [
                new ForecastSuggestedActionResponse(
                    "EarlyPickupReminder",
                    "Nhắc cư dân lấy sớm",
                    reminderDesc,
                    peakShortfall,
                    deadlineAt,
                    lastEarlyReminderAt,
                    EligibleResidentCount: eligibleResidentCount),
                new ForecastSuggestedActionResponse(
                    "NotifyOperator",
                    "Báo Operator kiểm tra tủ",
                    operatorDesc,
                    operatorTargetToFree,
                    deadlineAt,
                    lastOperatorAlertAt,
                    OverdueParcelCount: snap.OverdueCount,
                    DoorOpenCompartmentCount: snap.DoorOpen,
                    MaxTargetCompartmentsToFree: maxOperatorTarget,
                    RemainingShortfallCompartments: remainingShortfallAfterMax)
            ];

            responses.Add(new LockerForecastResponse(
                candidate.LockerId,
                candidate.LockerCode,
                snap.CurrentParcelOccupied,
                snap.TotalOperational,
                candidate.ForecastOccupied,
                candidate.ForecastOccupancyPercent,
                candidate.RiskLevel,
                candidate.Reason,
                snap.AllocatableNow,
                snap.DoorOpen,
                snap.ActiveReservation,
                snap.ReturnBlocked,
                candidate.PeakShortfallCompartments,
                candidate.FirstShortfallStart,
                candidate.FirstShortfallEnd,
                candidate.FirstShortfallLabel,
                candidate.Confidence,
                assignedOperator,
                actions,
                candidate.FirstShortfallCompartments,
                candidate.PeakShortfallLabel,
                forecastSnapshot));
        }

        return responses;
    }

    private async Task<IReadOnlyList<EligibleResidentGroup>> LoadEligibleResidentGroupsAsync(
        Guid lockerId,
        DateTimeOffset now,
        HashSet<Guid>? residentUserFilter,
        CancellationToken cancellationToken)
    {
        DateTimeOffset minStoredCutoff = now.AddHours(-EarlyPickupMinStoredHours);
        DateTimeOffset cooldownCutoff = now.AddHours(-EarlyPickupCooldownHours);

        List<Guid> recentlyNotifiedUsers = await dbContext.Notifications
            .AsNoTracking()
            .Where(notification =>
                notification.Channel == NotificationChannel.InApp &&
                notification.CreatedAt >= cooldownCutoff &&
                EarlyPickupCooldownTypes.Contains(notification.Type))
            .Select(notification => notification.UserId)
            .Distinct()
            .ToListAsync(cancellationToken);
        HashSet<Guid> cooldownSet = recentlyNotifiedUsers.ToHashSet();

        var activeParcels = await dbContext.Parcels
            .AsNoTracking()
            .Where(parcel =>
                parcel.DeliveryRequest.LockerId == lockerId &&
                (parcel.Status == ParcelStatus.Stored || parcel.Status == ParcelStatus.Overdue) &&
                parcel.MaxStorageUntil > now &&
                (parcel.Status == ParcelStatus.Overdue || parcel.StoredAt <= minStoredCutoff) &&
                parcel.DeliveryRequest.ResidentProfile != null)
            .Select(parcel => new
            {
                parcel.Id,
                parcel.DeliveryRequestId,
                parcel.Status,
                parcel.StoredAt,
                parcel.PickupDueAt,
                parcel.MaxStorageUntil,
                ResidentUserId = parcel.DeliveryRequest.ResidentProfile!.UserId,
                ResidentName = parcel.DeliveryRequest.ResidentProfile.FullName
            })
            .ToListAsync(cancellationToken);

        return activeParcels
            .Where(item => !cooldownSet.Contains(item.ResidentUserId))
            .Where(item => residentUserFilter is null || residentUserFilter.Contains(item.ResidentUserId))
            .GroupBy(item => item.ResidentUserId)
            .Select(group =>
            {
                var topParcel = group
                    .OrderByDescending(item => item.Status == ParcelStatus.Overdue)
                    .ThenBy(item => item.StoredAt)
                    .ThenBy(item => item.PickupDueAt)
                    .First();

                return new EligibleResidentGroup(
                    group.Key,
                    group.First().ResidentName,
                    group.Count(),
                    group.Min(item => item.StoredAt),
                    group.Min(item => item.PickupDueAt),
                    group.Min(item => item.MaxStorageUntil),
                    group.Any(item => item.Status == ParcelStatus.Overdue),
                    topParcel.DeliveryRequestId,
                    topParcel.Id);
            })
            .OrderByDescending(item => item.IsOverdue)
            .ThenBy(item => item.OldestStoredAt)
            .ThenBy(item => item.NearestPickupDueAt)
            .ToList();
    }

    private void AddFallbackInAppNotification(
        Guid userId,
        Guid? deliveryRequestId,
        Guid? parcelId,
        string type,
        string title,
        string message,
        DateTimeOffset now,
        Guid? lockerId = null)
    {
        dbContext.Notifications.Add(new Notification
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            DeliveryRequestId = deliveryRequestId,
            ParcelId = parcelId,
            LockerId = lockerId,
            Type = type,
            Channel = NotificationChannel.InApp,
            Title = title,
            Message = message,
            DeliveryStatus = NotificationDeliveryStatus.Sent,
            SentAt = now,
            CreatedAt = now
        });
    }

    private static string BuildEarlyPickupMessage(
        string lockerCode,
        int parcelCount,
        string? shortfallWindowLabel,
        string? customNote)
    {
        string windowSegment = string.IsNullOrWhiteSpace(shortfallWindowLabel) ? "thời gian tới" : shortfallWindowLabel.Trim();
        string countText = parcelCount > 1 ? $"{parcelCount} kiện hàng" : "kiện hàng";
        string trimmedNote = string.IsNullOrWhiteSpace(customNote) ? string.Empty : $" {customNote.Trim()}";
        return $"Tủ {lockerCode} dự kiến đông vào {windowSegment}. Nếu thuận tiện, bạn có thể ghé lấy {countText} sớm nhé. Xem hạn nhận và phí (nếu có) của từng kiện trong ứng dụng.{trimmedNote}";
    }

    private static string BuildFallbackOperatorMessage(
        string lockerCode,
        int targetCompartmentsToFree,
        DateTimeOffset? deadlineAt,
        string? note)
    {
        string deadlineSegment = deadlineAt.HasValue
            ? $" trước {ParcelTimeline.ToVietnamTime(deadlineAt.Value):HH:mm dd/MM}"
            : " ngay";
        string trimmedNote = string.IsNullOrWhiteSpace(note) ? string.Empty : $" Ghi chú: {note.Trim()}";
        return $"Tủ {lockerCode} cần kiểm tra và giải phóng khoảng {targetCompartmentsToFree} ngăn{deadlineSegment}.{trimmedNote}";
    }

    private static int GetSlotIndex(int localHour) => Math.Clamp(localHour / SlotHours, 0, SlotsPerDay - 1);

    private static (DateTimeOffset Start, DateTimeOffset End) GetSlotBounds(DateOnly localDate, int slot)
    {
        DateTimeOffset startLocal = new DateTimeOffset(
            localDate.Year,
            localDate.Month,
            localDate.Day,
            0,
            0,
            0,
            ParcelTimeline.VietnamOffset).AddHours(slot * SlotHours);
        return (startLocal, startLocal.AddHours(SlotHours));
    }

    private static string FormatSlotLabel(DateOnly todayLocal, DateOnly targetDate, DateTimeOffset start, DateTimeOffset end)
    {
        string endTime = DateOnly.FromDateTime(end.DateTime) == targetDate ? $"{end:HH:mm}" : "24:00";
        return $"{start:HH:mm}–{endTime} {FormatDateShort(todayLocal, targetDate)}";
    }

    private static string FormatDateShort(DateOnly todayLocal, DateOnly targetDate)
    {
        if (targetDate == todayLocal) return "hôm nay";
        if (targetDate == todayLocal.AddDays(1)) return "ngày mai";
        return targetDate.ToString("dd/MM");
    }

    private static string HigherConfidence(string left, string right) =>
        (left, right) switch
        {
            ("high", _) or (_, "high") => "high",
            ("medium", _) or (_, "medium") => "medium",
            _ => "low"
        };

    private static int RoundCumulative(double value) =>
        (int)Math.Round(Math.Round(value, 9, MidpointRounding.AwayFromZero), MidpointRounding.AwayFromZero);

    private static string? BuildShortfallReason(ShortTermLockerSimulation shortTerm)
    {
        if (shortTerm.PeakShortfall <= 0 || shortTerm.FirstShortfallLabel is null)
        {
            return null;
        }

        string reason = $"Bắt đầu thiếu {shortTerm.FirstShortfall} ngăn vào {shortTerm.FirstShortfallLabel}.";
        if (shortTerm.PeakShortfallLabel != shortTerm.FirstShortfallLabel)
        {
            reason += $" Thiếu nhiều nhất {shortTerm.PeakShortfall} ngăn vào {shortTerm.PeakShortfallLabel}.";
        }

        return reason;
    }

    private static DateTimeOffset? GetActionDeadline(DateTimeOffset? firstShortfallStart, DateTimeOffset now) =>
        firstShortfallStart > now ? firstShortfallStart : null;

    private static string? BuildForecastSnapshot(
        int totalOperational,
        int peakShortfall,
        DateTimeOffset? peakShortfallSlotStart,
        int firstShortfall,
        DateTimeOffset? firstShortfallSlotStart,
        DateTimeOffset? deadlineAt)
    {
        if (peakShortfall <= 0 || totalOperational <= 0)
        {
            return null;
        }

        static string FormatInstant(DateTimeOffset? instant) =>
            instant.HasValue
                ? ParcelTimeline.ToVietnamTime(instant.Value).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture)
                : "none";

        return $"v1|cap={totalOperational}|peak={peakShortfall}|peakSlot={FormatInstant(peakShortfallSlotStart)}|first={firstShortfall}|firstSlot={FormatInstant(firstShortfallSlotStart)}|deadline={FormatInstant(deadlineAt)}";
    }

    private static int Percentage(int value, int total) =>
        total > 0 ? (int)Math.Round(value * 100d / total, MidpointRounding.AwayFromZero) : 0;

    internal static int UpdatePeak(int currentPeak, int projectedOccupied) =>
        Math.Max(currentPeak, projectedOccupied);

    internal static string GetRiskLevel(int occupancyPercent) =>
        occupancyPercent >= CriticalRiskPercent ? "critical" : occupancyPercent >= HighRiskPercent ? "high" : "normal";

    private sealed record LockerSummary(Guid Id, string Code);

    private sealed record CompartmentSummary(Guid Id, Guid LockerId, DoorStatus DoorStatus);

    private sealed record ParcelHistoryRow(
        ParcelStatus Status,
        DateTimeOffset StoredAt,
        DateTimeOffset? RetrievedAt,
        DateTimeOffset MaxStorageUntil,
        Guid LockerId,
        Guid? AllocatedCompartmentId,
        Guid? ResidentUserId);

    private sealed record ReturnBlockRow(Guid LockerId, Guid CompartmentId);

    private sealed record ReservationRow(Guid LockerId, Guid CompartmentId, DateTimeOffset ExpiresAt);

    private sealed record NoCompartmentRow(
        Guid DeliveryRequestId,
        Guid LockerId,
        string? RecipientPhoneSnapshot,
        DateTimeOffset OccurredAt);

    private sealed record LockerCapacitySnapshot(
        int TotalOperational,
        int CurrentParcelOccupied,
        int AllocatableNow,
        int DoorOpen,
        int ActiveReservation,
        int ReturnBlocked,
        int OverdueCount,
        int PersistentBlocked,
        IReadOnlyList<DateTimeOffset> SimulationReservationExpiries)
    {
        public static LockerCapacitySnapshot Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0, []);

        public int CountActiveReservationsAt(DateTimeOffset at) =>
            SimulationReservationExpiries.Count(expiresAt => expiresAt > at);
    }

    private sealed record ShortTermLockerSimulation(
        int PeakRawOccupied,
        int PeakShortfall,
        DateTimeOffset? FirstShortfallStart,
        DateTimeOffset? FirstShortfallEnd,
        string? FirstShortfallLabel,
        string Confidence,
        int FirstShortfall,
        string? PeakShortfallLabel,
        DateTimeOffset? FirstShortfallSlotStart = null,
        DateTimeOffset? PeakShortfallSlotStart = null)
    {
        public static ShortTermLockerSimulation Empty(int currentOccupied) =>
            new(currentOccupied, 0, null, null, null, "low", 0, null, null, null);
    }

    private sealed record LockerForecastProjection(
        Guid LockerId,
        string LockerCode,
        LockerCapacitySnapshot Snapshot,
        int ForecastOccupied,
        int ForecastOccupancyPercent,
        string RiskLevel,
        string Reason,
        int PeakShortfallCompartments,
        DateTimeOffset? FirstShortfallStart,
        DateTimeOffset? FirstShortfallEnd,
        string? FirstShortfallLabel,
        string Confidence,
        int FirstShortfallCompartments,
        string? PeakShortfallLabel,
        DateTimeOffset? FirstShortfallSlotStart = null,
        DateTimeOffset? PeakShortfallSlotStart = null);

    private sealed record EligibleResidentGroup(
        Guid ResidentUserId,
        string ResidentName,
        int ParcelCount,
        DateTimeOffset OldestStoredAt,
        DateTimeOffset NearestPickupDueAt,
        DateTimeOffset NearestMaxStorageUntil,
        bool IsOverdue,
        Guid TopDeliveryRequestId,
        Guid TopParcelId);

    private sealed record ForecastComputationContext(
        IReadOnlyList<LockerSummary> Lockers,
        IReadOnlyList<CompartmentSummary> Compartments,
        IReadOnlyList<ParcelHistoryRow> Parcels,
        IReadOnlyList<ReturnBlockRow> ActiveReturns,
        IReadOnlyList<ReservationRow> ActiveReservations,
        IReadOnlyDictionary<(Guid LockerId, DateOnly Date), int> IncomingByDay,
        IReadOnlyDictionary<(Guid LockerId, DateOnly Date, int Slot), int> IncomingBySlot,
        IReadOnlyDictionary<(Guid LockerId, DateOnly Date), int> PickedUpByDay,
        IReadOnlyDictionary<(Guid LockerId, DateOnly Date, int Slot), int> PickedUpBySlot,
        IReadOnlyDictionary<Guid, DateOnly> EarliestActivityDate)
    {
        public static ForecastComputationContext Empty { get; } = new(
            [],
            [],
            [],
            [],
            [],
            new Dictionary<(Guid, DateOnly), int>(),
            new Dictionary<(Guid, DateOnly, int), int>(),
            new Dictionary<(Guid, DateOnly), int>(),
            new Dictionary<(Guid, DateOnly, int), int>(),
            new Dictionary<Guid, DateOnly>());
    }
}
