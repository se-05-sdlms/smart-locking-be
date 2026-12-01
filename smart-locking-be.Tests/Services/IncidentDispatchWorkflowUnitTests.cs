using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using smart_locking_be.Application.DTOs.Incidents;
using smart_locking_be.Application.DTOs.Lockers;
using smart_locking_be.Application.DTOs.Notifications;
using smart_locking_be.Application.DTOs.Operations;
using smart_locking_be.Application.Exceptions;
using smart_locking_be.Application.Interfaces.Services;
using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure.Auth;
using smart_locking_be.Infrastructure.Options;
using smart_locking_be.Infrastructure.Persistence;
using smart_locking_be.Infrastructure.Services;

namespace smart_locking_be.Tests.Services;

public sealed class IncidentDispatchWorkflowUnitTests
{
    private static readonly DateTimeOffset BaseNow = new(2026, 11, 28, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task OnlineCannotOpenCompartment_StartsSubmitted_AdminAssignsDispatchSeparatelyAndOutcomesAreIndependent()
    {
        await using var db = CreateDbContext();
        var clock = new MutableTimeProvider(BaseNow);
        var (admin, op1, op2, locker, comp1, comp2, res1, res2, res3) = SeedScenario(db, clock.GetUtcNow());

        var service = new IncidentService(
            db,
            clock,
            new Sha256TokenHashService(),
            null,
            Options.Create(new IncidentSlaOptions()));

        // Online locker CannotOpenCompartment must start as Submitted (remote first, not auto-queued).
        var inc1 = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
            "Compartment",
            "Không mở được ngăn C01",
            "Bấm mở ngăn nhưng cửa không bật ra.",
            LockerId: locker.Id,
            LockerCompartmentId: comp1.Id,
            Category: "CannotOpenCompartment"));

        Assert.False(inc1.RequiresSiteVisit);
        Assert.Equal(IncidentWorkflowStage.Submitted, inc1.WorkflowStage);
        Assert.Null(inc1.ActiveDispatch);

        // Requesting site visit without reason is rejected; with reason it creates a Queued unassigned dispatch.
        await Assert.ThrowsAsync<BadRequestException>(() =>
            service.RequestSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), inc1.Id, new RequestSiteVisitRequest(null)));

        var inc1Queued = await service.RequestSiteVisitAsync(
            op1.Id,
            nameof(UserRole.LockerOperator),
            inc1.Id,
            new RequestSiteVisitRequest("Đã thử mở từ xa nhưng chốt cơ bị kẹt."));

        Assert.NotNull(inc1Queued.ActiveDispatch);
        Assert.Equal(LockerDispatchStatus.Queued, inc1Queued.ActiveDispatch!.Status);
        Assert.Null(inc1Queued.ActiveDispatch.OperatorUserId);
        Assert.Equal(IncidentWorkflowStage.QueuedForSiteVisit, inc1Queued.WorkflowStage);

        // Resident 2 reports LockerMalfunction (OnSiteRequired) -> attaches internally to the SAME dispatch,
        // while resident projection hides activeDispatch before acknowledgement.
        clock.Advance(TimeSpan.FromMinutes(2));
        var inc2 = await service.CreateResidentIncidentAsync(res2.Id, new CreateIncidentRequest(
            "Locker",
            "Tủ lỗi màn hình",
            "Tủ nhấp nháy không phản hồi.",
            LockerId: locker.Id,
            Category: "LockerMalfunction"));

        Assert.Null(inc2.ActiveDispatch);
        var inc2Op = await service.GetIncidentAsync(op1.Id, nameof(UserRole.LockerOperator), inc2.Id);
        Assert.Equal(inc1Queued.ActiveDispatch.Id, inc2Op.ActiveDispatch!.Id);

        // Admin cannot depart/arrive; out-of-scope op2 cannot depart or be assigned; in-scope op3 cannot depart another operator's assigned dispatch.
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            service.DepartDispatchAsync(admin.Id, nameof(UserRole.Administrator), inc1Queued.ActiveDispatch.Id, new DepartLockerDispatchRequest(15)));
        await Assert.ThrowsAsync<NotFoundException>(() =>
            service.DepartDispatchAsync(op2.Id, nameof(UserRole.LockerOperator), inc1Queued.ActiveDispatch.Id, new DepartLockerDispatchRequest(15)));
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            service.AssignDispatchAsync(admin.Id, inc1Queued.ActiveDispatch.Id, new AssignLockerDispatchRequest(op2.Id)));

        // Admin assigns dispatch to op1 (in-scope LockerOperator). Ticket owner remains independent.
        var assignedDispatch = await service.AssignDispatchAsync(
            admin.Id,
            inc1Queued.ActiveDispatch.Id,
            new AssignLockerDispatchRequest(op1.Id, ExpectedVersion: 1));
        Assert.Equal(op1.Id, assignedDispatch.OperatorUserId);

        var op3Scope = new User
        {
            Id = Guid.NewGuid(),
            PhoneNumber = "0900000088",
            Email = "0900000088@test.local",
            PasswordHash = "h",
            Role = UserRole.LockerOperator,
            Status = UserStatus.Active,
            CreatedAt = BaseNow,
            UpdatedAt = BaseNow
        };
        db.Users.Add(op3Scope);
        db.OperatorAssignments.Add(new OperatorAssignment { Id = Guid.NewGuid(), LockerId = locker.Id, OperatorUserId = op3Scope.Id, AssignedAt = BaseNow.AddDays(-1) });
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            service.DepartDispatchAsync(op3Scope.Id, nameof(UserRole.LockerOperator), assignedDispatch.Id, new DepartLockerDispatchRequest(15)));

        // Cannot jump Queued -> OnSite directly.
        await Assert.ThrowsAsync<ConflictException>(() =>
            service.ArriveDispatchAsync(op1.Id, nameof(UserRole.LockerOperator), assignedDispatch.Id, new ArriveLockerDispatchRequest()));

        // Operator departs without ETA and with internal notes -> ETA stays null and internal notes do not leak to resident
        clock.Advance(TimeSpan.FromMinutes(3));
        var queueAfterDepart = await service.DepartDispatchAsync(
            op1.Id,
            nameof(UserRole.LockerOperator),
            assignedDispatch.Id,
            new DepartLockerDispatchRequest(null, "Ghi chú nội bộ: xe hỏng nhẹ."));
        Assert.Equal(LockerDispatchStatus.EnRoute, queueAfterDepart.Status);
        Assert.Null(queueAfterDepart.EstimatedMinutes);
        Assert.Null(queueAfterDepart.EstimatedArrivalAt);

        var res1EnRoute = await service.GetIncidentAsync(res1.Id, nameof(UserRole.Resident), inc1.Id);
        Assert.DoesNotContain(res1EnRoute.Actions, a => (a.Notes ?? "").Contains("xe hỏng nhẹ"));
        Assert.DoesNotContain(db.Notifications, n => n.UserId == res1.Id && n.Message.Contains("xe hỏng nhẹ"));

        int actionCountBeforeRetry = await db.IncidentActions.CountAsync(a => a.IncidentId == inc1.Id);
        await service.DepartDispatchAsync(op1.Id, nameof(UserRole.LockerOperator), assignedDispatch.Id, new DepartLockerDispatchRequest(20));
        int actionCountAfterRetry = await db.IncidentActions.CountAsync(a => a.IncidentId == inc1.Id);
        Assert.Equal(actionCountBeforeRetry, actionCountAfterRetry);

        // Resident 3 reports LockerMalfunction while op1 is EnRoute -> remains Open without ETA/sync until operator acknowledges.
        clock.Advance(TimeSpan.FromMinutes(2));
        var inc3 = await service.CreateResidentIncidentAsync(res3.Id, new CreateIncidentRequest(
            "Locker",
            "Mất nguồn",
            "Tủ tắt nguồn.",
            LockerId: locker.Id,
            Category: "LockerMalfunction"));
        Assert.Equal(IncidentStatus.Open, inc3.Status);
        Assert.Null(inc3.AcknowledgedAt);
        Assert.Equal(IncidentWorkflowStage.QueuedForSiteVisit, inc3.WorkflowStage);
        Assert.Null(inc3.ActiveDispatch);

        // Once operator acknowledges inc3, it syncs cleanly into op1's EnRoute dispatch preserving null ETA.
        var inc3Accepted = await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), inc3.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
        Assert.Equal(assignedDispatch.Id, inc3Accepted.ActiveDispatch!.Id);
        Assert.Equal(IncidentWorkflowStage.OperatorEnRoute, inc3Accepted.WorkflowStage);
        Assert.Null(inc3Accepted.ActiveDispatch.EstimatedArrivalAt);

        // Operator arrives (only acknowledged incidents transition to OnSite; Open sibling inc2 remains Open).
        clock.Advance(TimeSpan.FromMinutes(8));
        var arrived = await service.ArriveDispatchAsync(
            op1.Id,
            nameof(UserRole.LockerOperator),
            assignedDispatch.Id,
            new ArriveLockerDispatchRequest("Đã tới tủ."));
        Assert.Equal(LockerDispatchStatus.OnSite, arrived.Status);
        var inc2BeforeAck = await db.Incidents.AsNoTracking().SingleAsync(i => i.Id == inc2.Id);
        Assert.Equal(IncidentStatus.Open, inc2BeforeAck.Status);
        Assert.Null(inc2BeforeAck.AcknowledgedAt);

        // Complete fails while any acknowledged ticket lacks an outcome.
        await Assert.ThrowsAsync<ConflictException>(() =>
            service.CompleteDispatchAsync(op1.Id, nameof(UserRole.LockerOperator), assignedDispatch.Id, new CompleteLockerDispatchRequest("Thử đóng sớm")));

        // Add internal note (must not leak to resident), resolve inc1 & inc3, escalate inc2 -> Admin handles escalation.
        await service.AddActionAsync(op1.Id, nameof(UserRole.LockerOperator), inc1.Id, new AddIncidentActionRequest("Ghi chú nội bộ kỹ thuật"));
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), inc1.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Resolved, ResolutionSummary: "Đã mở ngăn C01."));
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), inc3.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Resolved, ResolutionSummary: "Đã bật lại CB nguồn."));
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), inc2.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Escalated, Notes: "Lý do nội bộ: cần thay board."));

        // Operator cannot resolve escalated ticket.
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), inc2.Id,
                new UpdateIncidentStatusRequest(IncidentStatus.Resolved, ResolutionSummary: "Cố đóng")));

        // Resident view hides internal notes and assigned operator name.
        var res1View = await service.GetIncidentAsync(res1.Id, nameof(UserRole.Resident), inc1.Id);
        Assert.Null(res1View.AssignedOperatorName);
        Assert.DoesNotContain(res1View.Actions, a => a.ActionType == "NoteAdded");

        // Now all tickets have outcomes (Resolved/Escalated), dispatch completes cleanly without closing escalated ticket.
        var completed = await service.CompleteDispatchAsync(
            op1.Id,
            nameof(UserRole.LockerOperator),
            assignedDispatch.Id,
            new CompleteLockerDispatchRequest("Hoàn tất kiểm tra tại tủ."));
        Assert.Equal(LockerDispatchStatus.Completed, completed.Status);

        var inc2State = await db.Incidents.AsNoTracking().SingleAsync(i => i.Id == inc2.Id);
        Assert.Equal(IncidentStatus.Escalated, inc2State.Status);
    }

    [Fact]
    public async Task DispatchQueue_SortsByVisitStatusThenPriorityThenEarliestDueAtWithoutCoordinates()
    {
        await using var db = CreateDbContext();
        var clock = new MutableTimeProvider(BaseNow);
        var (_, op1, _, locker1, comp1, _, res1, _, _) = SeedScenario(db, BaseNow);

        var locker2 = new Locker
        {
            Id = Guid.NewGuid(),
            Code = "LK-TEST-02",
            Address = "Sảnh B",
            OperationalStatus = LockerOperationalStatus.Operational,
            ConnectionStatus = LockerConnectionStatus.Online,
            CreatedAt = BaseNow,
            UpdatedAt = BaseNow
        };
        db.Lockers.Add(locker2);
        db.OperatorAssignments.Add(new OperatorAssignment
        {
            Id = Guid.NewGuid(),
            LockerId = locker2.Id,
            OperatorUserId = op1.Id,
            AssignedAt = BaseNow.AddDays(-1)
        });
        db.SaveChanges();

        var service = new IncidentService(db, clock, new Sha256TokenHashService(), null, Options.Create(new IncidentSlaOptions()));

        // Compartment (High) on locker1 requires site visit via operator request
        var compartmentInc = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
            "Compartment", "Ngăn kẹt", "Không mở được", LockerId: locker1.Id, LockerCompartmentId: comp1.Id));
        await service.RequestSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), compartmentInc.Id, new RequestSiteVisitRequest("Kẹt chốt cơ khí."));

        // Locker (Critical) on locker2 created later -> must rank ahead of locker1!
        var resOther = new User
        {
            Id = Guid.NewGuid(),
            PhoneNumber = "0988888888",
            PasswordHash = "h",
            Role = UserRole.Resident,
            Status = UserStatus.Active,
            CreatedAt = BaseNow,
            UpdatedAt = BaseNow
        };
        db.Users.Add(resOther);
        db.ResidentProfiles.Add(new ResidentProfile
        {
            Id = Guid.NewGuid(),
            UserId = resOther.Id,
            FullName = "Cư dân B",
            RegisteredLockerId = locker2.Id,
            CreatedAt = BaseNow,
            UpdatedAt = BaseNow
        });
        await db.SaveChangesAsync();

        clock.Advance(TimeSpan.FromMinutes(1));
        await service.CreateResidentIncidentAsync(resOther.Id, new CreateIncidentRequest(
            "Locker", "Tủ mất nguồn", "Màn hình tắt", LockerId: locker2.Id));

        var queue = (await service.GetDispatchQueueAsync(op1.Id, nameof(UserRole.LockerOperator))).ToList();
        Assert.Equal(2, queue.Count);
        Assert.Equal("LK-TEST-02", queue[0].LockerCode);
        Assert.Equal("Critical", queue[0].HighestPriority);
        Assert.Equal("LK-TEST-01", queue[1].LockerCode);
        Assert.Equal("High", queue[1].HighestPriority);
    }

    [Fact]
    public async Task SlaAcknowledgeDeadline_EscalatesEvenWhenOperatorPreAssigned_UntilAcknowledged()
    {
        await using var db = CreateDbContext();
        var admin = new User
        {
            Id = Guid.NewGuid(),
            PhoneNumber = "0900000001",
            PasswordHash = "h",
            Role = UserRole.Administrator,
            Status = UserStatus.Active,
            CreatedAt = BaseNow,
            UpdatedAt = BaseNow
        };
        var op = new User
        {
            Id = Guid.NewGuid(),
            PhoneNumber = "0900000002",
            PasswordHash = "h",
            Role = UserRole.LockerOperator,
            Status = UserStatus.Active,
            CreatedAt = BaseNow,
            UpdatedAt = BaseNow
        };
        db.Users.AddRange(admin, op);
        db.Incidents.Add(new Incident
        {
            Id = Guid.NewGuid(),
            ReferenceCode = "INC-SLA00001",
            Type = "Locker",
            Source = IncidentSource.Resident,
            Status = IncidentStatus.Open,
            AssignedOperatorUserId = op.Id,
            AcknowledgedAt = null,
            Title = "Tủ lỗi chưa tiếp nhận",
            Description = "Mô tả",
            CreatedAt = BaseNow.AddMinutes(-20),
            UpdatedAt = BaseNow.AddMinutes(-20)
        });
        await db.SaveChangesAsync();

        var slaService = new IncidentSlaService(
            db,
            Options.Create(new IncidentSlaOptions { Critical = new SlaTargets { AcknowledgeMinutes = 15, ResolveMinutes = 60 } }),
            new MutableTimeProvider(BaseNow));

        var result = await slaService.RunAsync();
        Assert.Equal(1, result.Escalated);
        var updated = await db.Incidents.SingleAsync();
        Assert.Equal(IncidentStatus.Escalated, updated.Status);
        Assert.Equal(IncidentWorkflowStage.EscalatedToAdmin, updated.WorkflowStage);
    }

    [Fact]
    public async Task EmergencyUnlockFailure_AutoQueuesSiteVisitAndAssignAndGuestLookupWork()
    {
        await using var db = CreateDbContext();
        var clock = new MutableTimeProvider(BaseNow);
        var (admin, op1, op2, locker, comp1, _, res1, _, _) = SeedScenario(db, BaseNow);

        var service = new IncidentService(db, clock, new Sha256TokenHashService(), null, Options.Create(new IncidentSlaOptions()));
        var created = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
            "Retrieval",
            "Không mở được khi nhận hàng",
            "Bấm mở trên app báo lỗi",
            LockerId: locker.Id,
            LockerCompartmentId: comp1.Id,
            Category: "RetrievalIssue"));

        Assert.False(created.RequiresSiteVisit);

        var unlockService = new EmergencyUnlockService(
            db,
            new FailingLockerAccessService(),
            clock);
        var unlockResult = await unlockService.CreateAsync(
            op1.Id,
            nameof(UserRole.LockerOperator),
            new EmergencyUnlockRequest(locker.Id, comp1.Id, created.Id, "Thử mở khóa khẩn cấp từ xa cho cư dân"));

        Assert.Equal(EmergencyUnlockResult.Failed, unlockResult.Result);
        var reloaded = await service.GetIncidentAsync(op1.Id, nameof(UserRole.LockerOperator), created.Id);
        Assert.True(reloaded.RequiresSiteVisit);
        Assert.Equal(IncidentWorkflowStage.QueuedForSiteVisit, reloaded.WorkflowStage);
        Assert.NotNull(reloaded.ActiveDispatch);

        // Admin reassigns ticket owner to op1 (in-scope) without touching dispatch assignee
        var reassigned = await service.AssignOperatorAsync(
            admin.Id,
            created.Id,
            new AssignIncidentOperatorRequest(op1.Id, "Chuyển cho ca trực gần hơn."));
        Assert.Equal(op1.Id, reassigned.AssignedOperatorUserId);
        Assert.Null(reassigned.ActiveDispatch!.OperatorUserId);

        // Guest incident + cryptographic lookup token verification
        var guest = await service.CreateGuestIncidentAsync(
            new CreateGuestIncidentRequest(locker.Code, "Compartment", "Ngăn kẹt khi giao", "Cửa không mở", Category: "CannotOpenCompartment", ContactName: "Anh Nam", ContactPhone: "0981112223"),
            null);
        Assert.False(string.IsNullOrWhiteSpace(guest.LookupToken));

        // ReferenceCode alone without lookup token must be rejected
        await Assert.ThrowsAsync<NotFoundException>(() =>
            service.GetGuestIncidentByReferenceAsync(guest.ReferenceCode, locker.Code));

        var lookup = await service.GetGuestIncidentByReferenceAsync(guest.ReferenceCode, locker.Code, guest.LookupToken);
        Assert.Equal(guest.ReferenceCode, lookup.ReferenceCode);
        Assert.Equal(IncidentWorkflowStage.Submitted, lookup.WorkflowStage);
        Assert.Null(lookup.ActiveDispatch);
    }

    [Fact]
    public async Task LateJoinAtOnSite_KeepsDispatchSyncedOnSiteAfterResolved_AndTwoMaintenanceKeepWaitingMaintenance()
    {
        await using var db = CreateDbContext();
        var clock = new MutableTimeProvider(BaseNow);
        var (admin, op1, _, locker, comp1, comp2, res1, res2, _) = SeedScenario(db, clock.GetUtcNow());
        var service = new IncidentService(db, clock, new Sha256TokenHashService(), null, Options.Create(new IncidentSlaOptions()));
        var maintenance = new MaintenanceService(db, clock);

        var inc1 = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
            "Locker", "Tủ lỗi", "Mất nguồn", LockerId: locker.Id, Category: "LockerMalfunction"));
        var inc1Accepted = await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), inc1.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
        await service.AssignDispatchAsync(admin.Id, inc1Accepted.ActiveDispatch!.Id, new AssignLockerDispatchRequest(op1.Id));
        await service.DepartDispatchAsync(op1.Id, nameof(UserRole.LockerOperator), inc1Accepted.ActiveDispatch.Id, new DepartLockerDispatchRequest(10));
        await service.ArriveDispatchAsync(op1.Id, nameof(UserRole.LockerOperator), inc1Accepted.ActiveDispatch.Id, new ArriveLockerDispatchRequest());

        // Late-joining ticket when dispatch is already OnSite stays Open without DispatchSyncedOnSite until operator acknowledges
        var inc2 = await service.CreateResidentIncidentAsync(res2.Id, new CreateIncidentRequest(
            "Locker", "Tủ lỗi thêm", "Kẹt cửa", LockerId: locker.Id, Category: "LockerMalfunction"));
        Assert.Equal(IncidentStatus.Open, inc2.Status);
        Assert.Null(inc2.AcknowledgedAt);
        Assert.Null(inc2.ActiveDispatch);
        Assert.DoesNotContain(inc2.Actions, a => a.ActionType == "DispatchSyncedOnSite");

        // Acknowledge inc2 -> syncs once into OnSite dispatch cleanly, then resolve -> resident timeline retains DispatchSyncedOnSite
        var inc2Accepted = await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), inc2.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
        Assert.Contains(inc2Accepted.Actions, a => a.ActionType == "DispatchSyncedOnSite");
        Assert.DoesNotContain(inc2Accepted.Actions, a => a.ActionType == "OperatorEnRoute");
        var res2Synced = await service.GetIncidentAsync(res2.Id, nameof(UserRole.Resident), inc2.Id);
        Assert.Null(res2Synced.ActiveDispatch!.DepartedAt);
        Assert.NotNull(res2Synced.ActiveDispatch.ArrivedAt);

        // Resolve inc2 -> resident timeline still retains DispatchSyncedOnSite milestone
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), inc2.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Resolved, ResolutionSummary: "Đã xử lý tại tủ."));
        var res2After = await service.GetIncidentAsync(res2.Id, nameof(UserRole.Resident), inc2.Id);
        Assert.Contains(res2After.Actions, a => a.ActionType == "DispatchSyncedOnSite");
        Assert.Null(res2After.ActiveDispatch);

        // Two maintenance requests on inc1 -> closing one keeps WaitingMaintenance and open link
        var m1 = await maintenance.CreateAsync(op1.Id, nameof(UserRole.LockerOperator),
            new CreateMaintenanceRequest(locker.Id, null, inc1.Id, MaintenancePriority.High, "Phiếu 1"));
        var m2 = await maintenance.CreateAsync(op1.Id, nameof(UserRole.LockerOperator),
            new CreateMaintenanceRequest(locker.Id, null, inc1.Id, MaintenancePriority.High, "Phiếu 2"));
        await maintenance.UpdateAsync(op1.Id, nameof(UserRole.LockerOperator), m1.Id,
            new UpdateMaintenanceRequest(MaintenanceStatus.Closed, "Đóng phiếu 1", "Đã hoàn tất phiếu 1"));

        var detail = await service.GetIncidentAsync(op1.Id, nameof(UserRole.LockerOperator), inc1.Id);
        Assert.Equal(IncidentWorkflowStage.WaitingMaintenance, detail.WorkflowStage);
        Assert.Equal(m2.Id, detail.LinkedMaintenanceRequestId);
        Assert.Equal("Open", detail.LinkedMaintenanceStatus);
    }

    private static ApplicationDbContext CreateDbContext() => new(
        new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static (User admin, User op1, User op2, Locker locker, LockerCompartment comp1, LockerCompartment comp2, User res1, User res2, User res3)
        SeedScenario(ApplicationDbContext db, DateTimeOffset now)
    {
        User MakeUser(UserRole role, string phone, string name)
        {
            var u = new User
            {
                Id = Guid.NewGuid(),
                PhoneNumber = phone,
                Email = $"{phone}@test.local",
                PasswordHash = "h",
                Role = role,
                Status = UserStatus.Active,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.Users.Add(u);
            if (role != UserRole.Resident)
            {
                db.ResidentProfiles.Add(new ResidentProfile
                {
                    Id = Guid.NewGuid(),
                    UserId = u.Id,
                    FullName = name,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
            return u;
        }

        var admin = MakeUser(UserRole.Administrator, "0900000001", "Admin Test");
        var op1 = MakeUser(UserRole.LockerOperator, "0900000002", "Nhân viên Hùng");
        var op2 = MakeUser(UserRole.LockerOperator, "0900000003", "Nhân viên Lan");
        var locker = new Locker
        {
            Id = Guid.NewGuid(),
            Code = "LK-TEST-01",
            Address = "Sảnh A",
            OperationalStatus = LockerOperationalStatus.Operational,
            ConnectionStatus = LockerConnectionStatus.Online,
            CreatedAt = now,
            UpdatedAt = now
        };
        var comp1 = new LockerCompartment { Id = Guid.NewGuid(), LockerId = locker.Id, Code = "C01", HardwareCode = "C01", HardwareChannel = 1, OperationalStatus = LockerCompartmentOperationalStatus.Operational, CreatedAt = now, UpdatedAt = now };
        var comp2 = new LockerCompartment { Id = Guid.NewGuid(), LockerId = locker.Id, Code = "C02", HardwareCode = "C02", HardwareChannel = 2, OperationalStatus = LockerCompartmentOperationalStatus.Operational, CreatedAt = now, UpdatedAt = now };
        db.Lockers.Add(locker);
        db.LockerCompartments.AddRange(comp1, comp2);
        db.OperatorAssignments.Add(new OperatorAssignment
        {
            Id = Guid.NewGuid(),
            LockerId = locker.Id,
            OperatorUserId = op1.Id,
            AssignedByUserId = admin.Id,
            AssignedAt = now.AddDays(-1)
        });

        User MakeResident(string phone, string name)
        {
            var u = MakeUser(UserRole.Resident, phone, name);
            db.ResidentProfiles.Add(new ResidentProfile
            {
                Id = Guid.NewGuid(),
                UserId = u.Id,
                FullName = name,
                RegisteredLockerId = locker.Id,
                CreatedAt = now,
                UpdatedAt = now
            });
            return u;
        }

        var res1 = MakeResident("0911000001", "Cư dân A");
        var res2 = MakeResident("0911000002", "Cư dân B");
        var res3 = MakeResident("0911000003", "Cư dân C");
        db.SaveChanges();
        return (admin, op1, op2, locker, comp1, comp2, res1, res2, res3);
    }

    [Fact]
    public async Task ResidentIncidentListAndDetail_MatchDepartedAtAndArrivedAtForLateJoiningTicket()
    {
        await using var db = CreateDbContext();
        var clock = new MutableTimeProvider(BaseNow);
        var (admin, op1, _, locker, comp1, comp2, res1, res2, _) = SeedScenario(db, clock.GetUtcNow());

        var service = new IncidentService(
            db,
            clock,
            new Sha256TokenHashService(),
            null,
            Options.Create(new IncidentSlaOptions()));

        var first = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
            "Compartment",
            "Ngăn C01 kẹt",
            "Không mở được ngăn C01.",
            LockerId: locker.Id,
            LockerCompartmentId: comp1.Id,
            Category: "CannotOpenCompartment"));
        var firstQueued = await service.RequestSiteVisitAsync(
            op1.Id,
            nameof(UserRole.LockerOperator),
            first.Id,
            new RequestSiteVisitRequest("Cử kỹ thuật viên."));
        Guid dispatchId = firstQueued.ActiveDispatch!.Id;
        await service.AssignDispatchAsync(admin.Id, dispatchId, new AssignLockerDispatchRequest(op1.Id));

        clock.Advance(TimeSpan.FromMinutes(10));
        await service.DepartDispatchAsync(
            op1.Id,
            nameof(UserRole.LockerOperator),
            dispatchId,
            new DepartLockerDispatchRequest(15, "Đang di chuyển"));

        clock.Advance(TimeSpan.FromMinutes(15));
        await service.ArriveDispatchAsync(
            op1.Id,
            nameof(UserRole.LockerOperator),
            dispatchId,
            new ArriveLockerDispatchRequest("Đã tới tủ"));

        clock.Advance(TimeSpan.FromMinutes(5));
        DateTimeOffset joinAt = clock.GetUtcNow();
        var late = await service.CreateResidentIncidentAsync(res2.Id, new CreateIncidentRequest(
            "Compartment",
            "Ngăn C02 kẹt sau khi kỹ thuật viên đã tới",
            "Không mở được ngăn C02.",
            LockerId: locker.Id,
            LockerCompartmentId: comp2.Id,
            Category: "CannotOpenCompartment"));
        await service.RequestSiteVisitAsync(
            op1.Id,
            nameof(UserRole.LockerOperator),
            late.Id,
            new RequestSiteVisitRequest("Ghép vào lượt hiện trường đang OnSite."));

        var list = await service.GetResidentIncidentsAsync(res2.Id);
        var listItem = Assert.Single(list, item => item.Id == late.Id);
        var detail = await service.GetIncidentAsync(res2.Id, nameof(UserRole.Resident), late.Id);

        Assert.NotNull(listItem.ActiveDispatch);
        Assert.NotNull(detail.ActiveDispatch);
        Assert.Null(listItem.ActiveDispatch!.DepartedAt);
        Assert.Null(detail.ActiveDispatch!.DepartedAt);
        Assert.Equal(joinAt, listItem.ActiveDispatch.ArrivedAt);
        Assert.Equal(joinAt, detail.ActiveDispatch.ArrivedAt);
    }

    [Fact]
    public async Task MqttDoorClosed_CommitsClosedAndAlerts_WhenWorkerAlreadyCommittedExpiredOrReservationExpired()
    {
        string dbName = $"mqtt-expired-{Guid.NewGuid():N}";
        var dbOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        DateTimeOffset utcNow = DateTimeOffset.UtcNow;
        var notifier = new RecordingRealtimeNotifier();

        var services = new ServiceCollection();
        services.AddScoped(_ => new ApplicationDbContext(dbOptions));
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton<ITokenHashService, Sha256TokenHashService>();
        services.AddSingleton<IPushNotificationService, NoopPushNotificationService>();
        services.AddSingleton<IOperationsRealtimeNotifier>(notifier);
        services.AddScoped<LockerConnectionMonitor>();
        services.AddScoped<ICompartmentAllocationService, CompartmentAllocationService>();
        services.AddScoped<IDeliveryRequestService>(sp => new DeliveryRequestService(
            sp.GetRequiredService<ApplicationDbContext>(),
            sp.GetRequiredService<ITokenHashService>(),
            sp.GetRequiredService<IPushNotificationService>(),
            null!,
            sp.GetRequiredService<ICompartmentAllocationService>(),
            null!,
            null!,
            null!,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IOperationsRealtimeNotifier>()));
        await using var provider = services.BuildServiceProvider();

        Guid reqWorkerExpiredId;
        Guid reqAllocatedExpiredId;
        Guid comp1Id;
        Guid comp2Id;
        Guid alertId;
        string deviceId;
        {
            await using var setupScope = provider.CreateAsyncScope();
            var db = setupScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var (admin, _, _, locker, comp1, comp2, res1, res2, _) = SeedScenario(db, utcNow.AddMinutes(-20));
            locker.DeviceIdentifier = "DEV-EXP-01";
            comp1.DoorStatus = DoorStatus.Open;
            comp2.DoorStatus = DoorStatus.Open;
            deviceId = locker.DeviceIdentifier;
            comp1Id = comp1.Id;
            comp2Id = comp2.Id;

            var policy = new SystemPolicy
            {
                Id = Guid.NewGuid(),
                Version = 1,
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
                EffectiveFrom = utcNow.AddDays(-1),
                IsActive = true,
                CreatedByUserId = admin.Id,
                CreatedAt = utcNow.AddDays(-1)
            };
            var rp1Id = await db.ResidentProfiles.Where(r => r.UserId == res1.Id).Select(r => r.Id).SingleAsync();
            var rp2Id = await db.ResidentProfiles.Where(r => r.UserId == res2.Id).Select(r => r.Id).SingleAsync();

            var reqWorkerExpired = new DeliveryRequest
            {
                Id = Guid.NewGuid(),
                LockerId = locker.Id,
                ResidentProfileId = rp1Id,
                SystemPolicyId = policy.Id,
                AllocatedCompartmentId = comp1.Id,
                GuestSessionTokenHash = "h1",
                Status = DeliveryRequestStatus.Allocated,
                LastActivityAt = utcNow.AddMinutes(-15),
                SessionExpiresAt = utcNow.AddHours(1),
                ReservationExpiresAt = utcNow.AddMinutes(-5),
                CreatedAt = utcNow.AddMinutes(-15),
                UpdatedAt = utcNow.AddMinutes(-15)
            };
            var reqAllocatedExpired = new DeliveryRequest
            {
                Id = Guid.NewGuid(),
                LockerId = locker.Id,
                ResidentProfileId = rp2Id,
                SystemPolicyId = policy.Id,
                AllocatedCompartmentId = comp2.Id,
                GuestSessionTokenHash = "h2",
                Status = DeliveryRequestStatus.Allocated,
                LastActivityAt = utcNow.AddMinutes(-15),
                SessionExpiresAt = utcNow.AddHours(1),
                ReservationExpiresAt = utcNow.AddMinutes(-5),
                CreatedAt = utcNow.AddMinutes(-15),
                UpdatedAt = utcNow.AddMinutes(-15)
            };
            reqWorkerExpiredId = reqWorkerExpired.Id;
            reqAllocatedExpiredId = reqAllocatedExpired.Id;

            db.SystemPolicies.Add(policy);
            db.DeliveryRequests.AddRange(reqWorkerExpired, reqAllocatedExpired);
            db.CompartmentReservations.AddRange(
                new CompartmentReservation
                {
                    Id = Guid.NewGuid(),
                    LockerCompartmentId = comp1.Id,
                    DeliveryRequestId = reqWorkerExpired.Id,
                    ReservedAt = utcNow.AddMinutes(-15),
                    ExpiresAt = utcNow.AddMinutes(-5),
                    CreatedAt = utcNow.AddMinutes(-15)
                },
                new CompartmentReservation
                {
                    Id = Guid.NewGuid(),
                    LockerCompartmentId = comp2.Id,
                    DeliveryRequestId = reqAllocatedExpired.Id,
                    ReservedAt = utcNow.AddMinutes(-15),
                    ExpiresAt = utcNow.AddMinutes(-5),
                    CreatedAt = utcNow.AddMinutes(-15)
                });
            db.LockerAccessEvents.AddRange(
                new LockerAccessEvent
                {
                    Id = Guid.NewGuid(),
                    LockerId = locker.Id,
                    LockerCompartmentId = comp1.Id,
                    DeliveryRequestId = reqWorkerExpired.Id,
                    AccessType = LockerAccessType.ShipperDropOff,
                    AccessMethod = LockerAccessMethod.GuestSession,
                    Result = LockerAccessResult.Succeeded,
                    OccurredAt = utcNow.AddMinutes(-14)
                },
                new LockerAccessEvent
                {
                    Id = Guid.NewGuid(),
                    LockerId = locker.Id,
                    LockerCompartmentId = comp2.Id,
                    DeliveryRequestId = reqAllocatedExpired.Id,
                    AccessType = LockerAccessType.ShipperDropOff,
                    AccessMethod = LockerAccessMethod.GuestSession,
                    Result = LockerAccessResult.Succeeded,
                    OccurredAt = utcNow.AddMinutes(-14)
                });
            var alert = new Incident
            {
                Id = Guid.NewGuid(),
                LockerId = locker.Id,
                LockerCompartmentId = comp1.Id,
                ReferenceCode = "INC-DOOR-01",
                Type = "DoorOpenTooLong",
                Source = IncidentSource.System,
                Title = "Cửa mở quá lâu",
                Description = "Ngăn C01 mở quá lâu",
                Status = IncidentStatus.Open,
                WorkflowStage = IncidentWorkflowStage.Submitted,
                CreatedAt = utcNow.AddMinutes(-10),
                UpdatedAt = utcNow.AddMinutes(-10)
            };
            alertId = alert.Id;
            db.Incidents.Add(alert);
            await db.SaveChangesAsync();

            // Simulate expiration worker committing Expired + ReservationExpired for reqWorkerExpired before MQTT door-closed arrives.
            reqWorkerExpired.Status = DeliveryRequestStatus.Expired;
            reqWorkerExpired.FailureCode = DeliveryRequestFailureCode.ReservationExpired;
            reqWorkerExpired.UpdatedAt = utcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        var listener = new MqttLockerListenerService(
            new ConfigurationBuilder().Build(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<MqttLockerListenerService>.Instance);

        // Case 1: worker already committed Expired (ReservationExpired) before MQTT closed.
        await listener.HandleMessageAsync($"lockers/{deviceId}/doors/1/status", "CLOSED", CancellationToken.None);
        // Case 2: still Allocated but ReservationExpiresAt <= now when MQTT closed.
        await listener.HandleMessageAsync($"lockers/{deviceId}/doors/2/status", "CLOSED", CancellationToken.None);

        await using var verifyScope = provider.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var c1 = await verifyDb.LockerCompartments.SingleAsync(c => c.Id == comp1Id);
        var c2 = await verifyDb.LockerCompartments.SingleAsync(c => c.Id == comp2Id);
        Assert.Equal(DoorStatus.Closed, c1.DoorStatus);
        Assert.Equal(DoorStatus.Closed, c2.DoorStatus);

        var r2 = await verifyDb.DeliveryRequests.SingleAsync(r => r.Id == reqAllocatedExpiredId);
        Assert.Equal(DeliveryRequestStatus.Expired, r2.Status);
        Assert.Equal(DeliveryRequestFailureCode.ReservationExpired, r2.FailureCode);
        var comp2Reservation = await verifyDb.CompartmentReservations.SingleAsync(r => r.DeliveryRequestId == reqAllocatedExpiredId);
        Assert.NotNull(comp2Reservation.ReleasedAt);

        var resolvedAlert = await verifyDb.Incidents.SingleAsync(i => i.Id == alertId);
        Assert.Equal(IncidentStatus.Resolved, resolvedAlert.Status);
        Assert.Contains(notifier.Events, e => e.Type == "LockerDoorChanged" && e.EntityId == comp1Id);
        Assert.Contains(notifier.Events, e => e.Type == "LockerDoorChanged" && e.EntityId == comp2Id);
        Assert.Contains(notifier.Events, e => e.Type == "IncidentUpdated" && e.EntityId == alertId);

        // Standalone caller must still receive ConflictException for already-expired request.
        var deliverySvc = verifyScope.ServiceProvider.GetRequiredService<IDeliveryRequestService>();
        await Assert.ThrowsAsync<ConflictException>(() =>
            deliverySvc.FinalizeDropOffAsync(reqWorkerExpiredId, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task UpdateDispatchEta_ValidatesPermissionsAndRange_UpdatesAllOpenTicketsPreservesDepartedAtAndDeduplicatesNotifications()
    {
        await using var db = CreateDbContext();
        var clock = new MutableTimeProvider(BaseNow);
        var (admin, op1, op2, locker, comp1, comp2, res1, res2, res3) = SeedScenario(db, clock.GetUtcNow());
        var service = new IncidentService(db, clock, new Sha256TokenHashService(), null, Options.Create(new IncidentSlaOptions()));

        var inc1 = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
            "Locker", "Tủ lỗi nguồn", "Mất nguồn toàn tủ.", LockerId: locker.Id, Category: "LockerMalfunction"));
        var inc2 = await service.CreateResidentIncidentAsync(res2.Id, new CreateIncidentRequest(
            "Compartment", "Ngăn C02 kẹt", "Không mở được ngăn.", LockerId: locker.Id, LockerCompartmentId: comp2.Id, Category: "CannotOpenCompartment"));
        await service.RequestSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), inc2.Id, new RequestSiteVisitRequest("Cử kỹ thuật viên."));

        var incResolved = await service.CreateResidentIncidentAsync(res3.Id, new CreateIncidentRequest(
            "Compartment", "Ngăn C01 đã mở", "Cư dân báo nhầm.", LockerId: locker.Id, LockerCompartmentId: comp1.Id, Category: "CannotOpenCompartment"));
        await service.RequestSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), incResolved.Id, new RequestSiteVisitRequest("Kiểm tra thêm."));
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incResolved.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Resolved, ResolutionSummary: "Đã xử lý từ xa trước khi đi."));

        var guest = await service.CreateGuestIncidentAsync(
            new CreateGuestIncidentRequest(locker.Code, "Locker", "Tủ tắt màn hình", "Shipper thấy màn hình tối", Category: "LockerMalfunction"),
            null);

        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), inc1.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), guest.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));

        Guid dispatchId = (await service.GetIncidentAsync(op1.Id, nameof(UserRole.LockerOperator), inc1.Id)).ActiveDispatch!.Id;
        await service.AssignDispatchAsync(admin.Id, dispatchId, new AssignLockerDispatchRequest(op1.Id));

        // Cannot update ETA while Queued
        await Assert.ThrowsAsync<ConflictException>(() =>
            service.UpdateDispatchEtaAsync(op1.Id, nameof(UserRole.LockerOperator), dispatchId, new UpdateLockerDispatchEtaRequest(15)));

        // Depart with 10 min ETA
        clock.Advance(TimeSpan.FromMinutes(2));
        DateTimeOffset departedAt = clock.GetUtcNow();
        var afterDepart = await service.DepartDispatchAsync(op1.Id, nameof(UserRole.LockerOperator), dispatchId, new DepartLockerDispatchRequest(10));
        Assert.Equal(departedAt, afterDepart.DepartedAt);
        Assert.Equal(departedAt.AddMinutes(10), afterDepart.EstimatedArrivalAt);

        // Depart retry remains idempotent and does not reset DepartedAt or duplicate OperatorEnRoute
        clock.Advance(TimeSpan.FromMinutes(1));
        int enRouteActionsBefore = await db.IncidentActions.CountAsync(a => a.IncidentId == inc1.Id && a.ActionType == "OperatorEnRoute");
        var afterDepartRetry = await service.DepartDispatchAsync(op1.Id, nameof(UserRole.LockerOperator), dispatchId, new DepartLockerDispatchRequest(45));
        int enRouteActionsAfter = await db.IncidentActions.CountAsync(a => a.IncidentId == inc1.Id && a.ActionType == "OperatorEnRoute");
        Assert.Equal(departedAt, afterDepartRetry.DepartedAt);
        Assert.Equal(departedAt.AddMinutes(10), afterDepartRetry.EstimatedArrivalAt);
        Assert.Equal(enRouteActionsBefore, enRouteActionsAfter);

        var op3 = new User
        {
            Id = Guid.NewGuid(),
            PhoneNumber = "0900000099",
            Email = "0900000099@test.local",
            PasswordHash = "h",
            Role = UserRole.LockerOperator,
            Status = UserStatus.Active,
            CreatedAt = clock.GetUtcNow(),
            UpdatedAt = clock.GetUtcNow()
        };
        db.Users.Add(op3);
        db.OperatorAssignments.Add(new OperatorAssignment
        {
            Id = Guid.NewGuid(),
            LockerId = locker.Id,
            OperatorUserId = op3.Id,
            AssignedAt = clock.GetUtcNow().AddDays(-1)
        });
        await db.SaveChangesAsync();

        // Role, scope, assignee, and range validation
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            service.UpdateDispatchEtaAsync(admin.Id, nameof(UserRole.Administrator), dispatchId, new UpdateLockerDispatchEtaRequest(20)));
        await Assert.ThrowsAsync<NotFoundException>(() =>
            service.UpdateDispatchEtaAsync(op2.Id, nameof(UserRole.LockerOperator), dispatchId, new UpdateLockerDispatchEtaRequest(20)));
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            service.UpdateDispatchEtaAsync(op3.Id, nameof(UserRole.LockerOperator), dispatchId, new UpdateLockerDispatchEtaRequest(20)));
        await Assert.ThrowsAsync<BadRequestException>(() =>
            service.UpdateDispatchEtaAsync(op1.Id, nameof(UserRole.LockerOperator), dispatchId, new UpdateLockerDispatchEtaRequest(0)));
        await Assert.ThrowsAsync<BadRequestException>(() =>
            service.UpdateDispatchEtaAsync(op1.Id, nameof(UserRole.LockerOperator), dispatchId, new UpdateLockerDispatchEtaRequest(241)));

        // Update ETA to 30 minutes with internal note -> server computes EstimatedArrivalAt without leaking internal note
        clock.Advance(TimeSpan.FromMinutes(4));
        DateTimeOffset updateAt = clock.GetUtcNow();
        var updatedQueue = await service.UpdateDispatchEtaAsync(
            op1.Id,
            nameof(UserRole.LockerOperator),
            dispatchId,
            new UpdateLockerDispatchEtaRequest(30, "Ghi chú nội bộ: kẹt xe ngã tư"));

        Assert.Equal(departedAt, updatedQueue.DepartedAt);
        Assert.Equal(30, updatedQueue.EstimatedMinutes);
        Assert.Equal(updateAt.AddMinutes(30), updatedQueue.EstimatedArrivalAt);
        Assert.Contains("update_dispatch_eta", (await service.GetIncidentAsync(op1.Id, nameof(UserRole.LockerOperator), inc1.Id)).AllowedActions!);

        // All active tickets on dispatch see new ETA and preserved departure history; resolved ticket stays Resolved
        var res1Detail = await service.GetIncidentAsync(res1.Id, nameof(UserRole.Resident), inc1.Id);
        var res2Detail = await service.GetIncidentAsync(res2.Id, nameof(UserRole.Resident), inc2.Id);
        var guestStatus = await service.GetGuestIncidentByReferenceAsync(guest.ReferenceCode, locker.Code, guest.LookupToken);
        var resolvedCheck = await service.GetIncidentAsync(res3.Id, nameof(UserRole.Resident), incResolved.Id);

        Assert.Equal(updateAt.AddMinutes(30), res1Detail.ActiveDispatch!.EstimatedArrivalAt);
        Assert.Equal(updateAt.AddMinutes(30), res2Detail.ActiveDispatch!.EstimatedArrivalAt);
        Assert.Equal(updateAt.AddMinutes(30), guestStatus.ActiveDispatch!.EstimatedArrivalAt);
        Assert.Null(res1Detail.AssignedOperatorName);
        Assert.Null(res1Detail.ActiveDispatch.OperatorName);
        Assert.DoesNotContain(res1Detail.Actions, a => (a.Notes ?? "").Contains("kẹt xe ngã tư"));
        Assert.Equal(departedAt, res1Detail.ActiveDispatch.DepartedAt);
        Assert.Equal(IncidentStatus.Resolved, resolvedCheck.Status);
        Assert.Null(resolvedCheck.ActiveDispatch);

        // Duplicate identical update within <60s does not send duplicate notifications or duplicate DispatchEtaUpdated actions
        int notifCountBefore = await db.Notifications.CountAsync(n => n.Type == "IncidentDispatchEtaUpdated");
        int etaActionCountBefore = await db.IncidentActions.CountAsync(a => a.ActionType == "DispatchEtaUpdated");
        int versionBefore = updatedQueue.Version;
        var duplicateResult = await service.UpdateDispatchEtaAsync(
            op1.Id,
            nameof(UserRole.LockerOperator),
            dispatchId,
            new UpdateLockerDispatchEtaRequest(30));
        Assert.Equal(versionBefore, duplicateResult.Version);
        Assert.Equal(notifCountBefore, await db.Notifications.CountAsync(n => n.Type == "IncidentDispatchEtaUpdated"));
        Assert.Equal(etaActionCountBefore, await db.IncidentActions.CountAsync(a => a.ActionType == "DispatchEtaUpdated"));

        // Clearing ETA to null updates and notifies once; repeating null is idempotent
        clock.Advance(TimeSpan.FromMinutes(2));
        var cleared = await service.UpdateDispatchEtaAsync(
            op1.Id,
            nameof(UserRole.LockerOperator),
            dispatchId,
            new UpdateLockerDispatchEtaRequest(null));
        Assert.Null(cleared.EstimatedMinutes);
        Assert.Null(cleared.EstimatedArrivalAt);
        int notifAfterClear = await db.Notifications.CountAsync(n => n.Type == "IncidentDispatchEtaUpdated");
        Assert.True(notifAfterClear > notifCountBefore);

        await service.UpdateDispatchEtaAsync(op1.Id, nameof(UserRole.LockerOperator), dispatchId, new UpdateLockerDispatchEtaRequest(null));
        Assert.Equal(notifAfterClear, await db.Notifications.CountAsync(n => n.Type == "IncidentDispatchEtaUpdated"));

        // Arrival closes ETA-update window
        await service.ArriveDispatchAsync(op1.Id, nameof(UserRole.LockerOperator), dispatchId, new ArriveLockerDispatchRequest());
        await Assert.ThrowsAsync<ConflictException>(() =>
            service.UpdateDispatchEtaAsync(op1.Id, nameof(UserRole.LockerOperator), dispatchId, new UpdateLockerDispatchEtaRequest(15)));
    }

    [Fact]
    public async Task StartSiteVisit_SelfClaimsAndStartsWithoutAdmin_EnforcesScopeAndConcurrencyWithoutStealingOrDuplicating()
    {
        await using var db = CreateDbContext();
        var clock = new MutableTimeProvider(BaseNow);
        var (admin, op1, op2, locker, comp1, comp2, res1, res2, _) = SeedScenario(db, clock.GetUtcNow());

        var op3 = new User
        {
            Id = Guid.NewGuid(),
            PhoneNumber = "0900000077",
            Email = "0900000077@test.local",
            PasswordHash = "h",
            Role = UserRole.LockerOperator,
            Status = UserStatus.Active,
            CreatedAt = BaseNow,
            UpdatedAt = BaseNow
        };
        db.Users.Add(op3);
        db.ResidentProfiles.Add(new ResidentProfile
        {
            Id = Guid.NewGuid(),
            UserId = op3.Id,
            FullName = "Nhân viên Minh",
            CreatedAt = BaseNow,
            UpdatedAt = BaseNow
        });
        db.OperatorAssignments.Add(new OperatorAssignment
        {
            Id = Guid.NewGuid(),
            LockerId = locker.Id,
            OperatorUserId = op3.Id,
            AssignedAt = BaseNow.AddDays(-1)
        });
        await db.SaveChangesAsync();

        var service = new IncidentService(db, clock, new Sha256TokenHashService(), null, Options.Create(new IncidentSlaOptions()));

        var inc1 = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
            "Compartment", "Ngăn C01 kẹt", "Không mở được", LockerId: locker.Id, LockerCompartmentId: comp1.Id, Category: "CannotOpenCompartment"));
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), inc1.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));

        // Out-of-scope operator (wrong locker) is rejected
        await Assert.ThrowsAsync<NotFoundException>(() =>
            service.StartSiteVisitAsync(op2.Id, nameof(UserRole.LockerOperator), inc1.Id, new DepartLockerDispatchRequest(15, IdempotencyKey: "k-wrong")));

        // In-scope operator starts site visit directly from ticket without waiting for Admin assignment
        clock.Advance(TimeSpan.FromMinutes(2));
        DateTimeOffset departAt = clock.GetUtcNow();
        var started = await service.StartSiteVisitAsync(
            op1.Id,
            nameof(UserRole.LockerOperator),
            inc1.Id,
            new DepartLockerDispatchRequest(15, "Ghi chú nội bộ", "k-start-1"));

        Assert.NotNull(started.ActiveDispatch);
        Assert.Equal(LockerDispatchStatus.EnRoute, started.ActiveDispatch!.Status);
        Assert.Equal(op1.Id, started.ActiveDispatch.OperatorUserId);
        Assert.Equal(departAt, started.ActiveDispatch.DepartedAt);
        Assert.Equal(departAt.AddMinutes(15), started.ActiveDispatch.EstimatedArrivalAt);
        Assert.Equal(IncidentWorkflowStage.OperatorEnRoute, started.WorkflowStage);

        // Retry with same key after clock advance does not duplicate action/notification or shift ETA
        clock.Advance(TimeSpan.FromMinutes(3));
        int enRouteActionsBefore = await db.IncidentActions.CountAsync(a => a.IncidentId == inc1.Id && a.ActionType == "OperatorEnRoute");
        int notifBefore = await db.Notifications.CountAsync(n => n.IncidentId == inc1.Id && n.Type == "IncidentOperatorEnRoute");
        var retried = await service.StartSiteVisitAsync(
            op1.Id,
            nameof(UserRole.LockerOperator),
            inc1.Id,
            new DepartLockerDispatchRequest(45, IdempotencyKey: "k-start-1"));
        Assert.Equal(departAt.AddMinutes(15), retried.ActiveDispatch!.EstimatedArrivalAt);
        Assert.Equal(enRouteActionsBefore, await db.IncidentActions.CountAsync(a => a.IncidentId == inc1.Id && a.ActionType == "OperatorEnRoute"));
        Assert.Equal(notifBefore, await db.Notifications.CountAsync(n => n.IncidentId == inc1.Id && n.Type == "IncidentOperatorEnRoute"));

        // Second in-scope operator clicks StartSiteVisit on another ticket at same locker -> merges into op1's EnRoute dispatch without stealing or changing ETA
        var inc2 = await service.CreateResidentIncidentAsync(res2.Id, new CreateIncidentRequest(
            "Compartment", "Ngăn C02 kẹt", "Kẹt cửa", LockerId: locker.Id, LockerCompartmentId: comp2.Id, Category: "CannotOpenCompartment"));
        await service.UpdateStatusAsync(op3.Id, nameof(UserRole.LockerOperator), inc2.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));

        var merged = await service.StartSiteVisitAsync(
            op3.Id,
            nameof(UserRole.LockerOperator),
            inc2.Id,
            new DepartLockerDispatchRequest(60, IdempotencyKey: "k-start-op3"));
        Assert.Equal(started.ActiveDispatch.Id, merged.ActiveDispatch!.Id);
        Assert.Equal(op1.Id, merged.ActiveDispatch.OperatorUserId);
        Assert.Equal(departAt.AddMinutes(15), merged.ActiveDispatch.EstimatedArrivalAt);
        Assert.Contains(merged.Actions, a => a.ActionType == "DispatchSyncedEnRoute");
        Assert.Equal(1, await db.LockerDispatches.CountAsync(d => d.LockerId == locker.Id && (d.Status == LockerDispatchStatus.Queued || d.Status == LockerDispatchStatus.EnRoute || d.Status == LockerDispatchStatus.OnSite)));

        // Second operator attempting to start on inc1 already EnRoute under op1 gets ConflictException without overriding op1
        await Assert.ThrowsAsync<ConflictException>(() =>
            service.StartSiteVisitAsync(op3.Id, nameof(UserRole.LockerOperator), inc1.Id, new DepartLockerDispatchRequest(30)));

        // Finish this dispatch cleanly and test Queued dispatch assigned to op1 cannot be overridden by op3, while unassigned Queued dispatch can be claimed by op3
        await service.ArriveDispatchAsync(op1.Id, nameof(UserRole.LockerOperator), started.ActiveDispatch.Id, new ArriveLockerDispatchRequest());
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), inc1.Id, new UpdateIncidentStatusRequest(IncidentStatus.Resolved, ResolutionSummary: "Xong 1"));
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), inc2.Id, new UpdateIncidentStatusRequest(IncidentStatus.Resolved, ResolutionSummary: "Xong 2"));

        var incQueued = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
            "Locker", "Tủ lỗi lần 2", "Mất nguồn", LockerId: locker.Id, Category: "LockerMalfunction"));
        var incQueuedAccepted = await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incQueued.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
        await service.AssignDispatchAsync(admin.Id, incQueuedAccepted.ActiveDispatch!.Id, new AssignLockerDispatchRequest(op1.Id));
        await Assert.ThrowsAsync<ConflictException>(() =>
            service.StartSiteVisitAsync(op3.Id, nameof(UserRole.LockerOperator), incQueued.Id, new DepartLockerDispatchRequest(20)));
        var checkAssigned = await service.GetIncidentAsync(op1.Id, nameof(UserRole.LockerOperator), incQueued.Id);
        Assert.Equal(op1.Id, checkAssigned.ActiveDispatch!.OperatorUserId);
        Assert.Equal(LockerDispatchStatus.Queued, checkAssigned.ActiveDispatch.Status);
    }

    [Fact]
    public async Task UpdateDispatchEta_IdempotencyKeyDeduplicatesRetryAfterClockAdvanceAndOtherUpdates_WhileNewKeySameMinutesUpdates()
    {
        await using var db = CreateDbContext();
        var clock = new MutableTimeProvider(BaseNow);
        var (_, op1, _, locker, _, _, res1, _, _) = SeedScenario(db, clock.GetUtcNow());
        var service = new IncidentService(db, clock, new Sha256TokenHashService(), null, Options.Create(new IncidentSlaOptions()));

        var inc = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
            "Locker", "Tủ lỗi nguồn", "Mất nguồn", LockerId: locker.Id, Category: "LockerMalfunction"));
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), inc.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
        var started = await service.StartSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), inc.Id,
            new DepartLockerDispatchRequest(15, IdempotencyKey: "k-depart"));
        Guid dispatchId = started.ActiveDispatch!.Id;

        // 1. Update ETA = 30 with key1
        clock.Advance(TimeSpan.FromMinutes(2));
        DateTimeOffset t1 = clock.GetUtcNow();
        var u1 = await service.UpdateDispatchEtaAsync(op1.Id, nameof(UserRole.LockerOperator), dispatchId,
            new UpdateLockerDispatchEtaRequest(30, IdempotencyKey: "eta-k1"));
        Assert.Equal(t1.AddMinutes(30), u1.EstimatedArrivalAt);
        int etaActionsAfter1 = await db.IncidentActions.CountAsync(a => a.IncidentId == inc.Id && a.ActionType == "DispatchEtaUpdated");
        int etaNotifsAfter1 = await db.Notifications.CountAsync(n => n.IncidentId == inc.Id && n.Type == "IncidentDispatchEtaUpdated");
        Assert.Equal(1, etaActionsAfter1);
        Assert.Equal(2, etaNotifsAfter1); // InApp + Push

        // 2. Retry same key1 after >= 60 seconds (e.g. 90s lost-response retry) -> MUST NOT shift ETA or add action/notify
        clock.Advance(TimeSpan.FromSeconds(90));
        var retry1 = await service.UpdateDispatchEtaAsync(op1.Id, nameof(UserRole.LockerOperator), dispatchId,
            new UpdateLockerDispatchEtaRequest(30, IdempotencyKey: "eta-k1"));
        Assert.Equal(t1.AddMinutes(30), retry1.EstimatedArrivalAt);
        Assert.Equal(etaActionsAfter1, await db.IncidentActions.CountAsync(a => a.IncidentId == inc.Id && a.ActionType == "DispatchEtaUpdated"));
        Assert.Equal(etaNotifsAfter1, await db.Notifications.CountAsync(n => n.IncidentId == inc.Id && n.Type == "IncidentDispatchEtaUpdated"));

        // 3. Another explicit update with key2 (45 mins)
        clock.Advance(TimeSpan.FromMinutes(2));
        DateTimeOffset t2 = clock.GetUtcNow();
        var u2 = await service.UpdateDispatchEtaAsync(op1.Id, nameof(UserRole.LockerOperator), dispatchId,
            new UpdateLockerDispatchEtaRequest(45, IdempotencyKey: "eta-k2"));
        Assert.Equal(t2.AddMinutes(45), u2.EstimatedArrivalAt);
        Assert.Equal(2, await db.IncidentActions.CountAsync(a => a.IncidentId == inc.Id && a.ActionType == "DispatchEtaUpdated"));
        Assert.Equal(4, await db.Notifications.CountAsync(n => n.IncidentId == inc.Id && n.Type == "IncidentDispatchEtaUpdated"));

        // 4. Stale replay of key1 AFTER key2 -> MUST STILL be ignored
        clock.Advance(TimeSpan.FromMinutes(1));
        var staleRetry1 = await service.UpdateDispatchEtaAsync(op1.Id, nameof(UserRole.LockerOperator), dispatchId,
            new UpdateLockerDispatchEtaRequest(30, IdempotencyKey: "eta-k1"));
        Assert.Equal(t2.AddMinutes(45), staleRetry1.EstimatedArrivalAt);
        Assert.Equal(45, staleRetry1.EstimatedMinutes);
        Assert.Equal(2, await db.IncidentActions.CountAsync(a => a.IncidentId == inc.Id && a.ActionType == "DispatchEtaUpdated"));
        Assert.Equal(4, await db.Notifications.CountAsync(n => n.IncidentId == inc.Id && n.Type == "IncidentDispatchEtaUpdated"));

        // 5. New explicit action key3 with SAME 45 minutes -> MUST compute new ETA from current time and notify
        clock.Advance(TimeSpan.FromMinutes(5));
        DateTimeOffset t3 = clock.GetUtcNow();
        var u3 = await service.UpdateDispatchEtaAsync(op1.Id, nameof(UserRole.LockerOperator), dispatchId,
            new UpdateLockerDispatchEtaRequest(45, IdempotencyKey: "eta-k3"));
        Assert.Equal(t3.AddMinutes(45), u3.EstimatedArrivalAt);
        Assert.Equal(3, await db.IncidentActions.CountAsync(a => a.IncidentId == inc.Id && a.ActionType == "DispatchEtaUpdated"));
        Assert.Equal(6, await db.Notifications.CountAsync(n => n.IncidentId == inc.Id && n.Type == "IncidentDispatchEtaUpdated"));
    }

    [Fact]
    public async Task StartSiteVisit_RejectsOpenAndWaitingMaintenanceBeforeMutation_NeverImplicitlyAcknowledges_AndTailorsNextActionByViewer()
    {
        await using var db = CreateDbContext();
        var clock = new MutableTimeProvider(BaseNow);
        var (admin, op1, _, locker, comp1, comp2, res1, res2, _) = SeedScenario(db, clock.GetUtcNow());
        var op3 = new User
        {
            Id = Guid.NewGuid(),
            PhoneNumber = "0900000078",
            Email = "0900000078@test.local",
            PasswordHash = "h",
            Role = UserRole.LockerOperator,
            Status = UserStatus.Active,
            CreatedAt = BaseNow,
            UpdatedAt = BaseNow
        };
        db.Users.Add(op3);
        db.ResidentProfiles.Add(new ResidentProfile
        {
            Id = Guid.NewGuid(),
            UserId = op3.Id,
            FullName = "Nhân viên Minh",
            CreatedAt = BaseNow,
            UpdatedAt = BaseNow
        });
        db.OperatorAssignments.Add(new OperatorAssignment
        {
            Id = Guid.NewGuid(),
            LockerId = locker.Id,
            OperatorUserId = op3.Id,
            AssignedAt = BaseNow.AddDays(-1)
        });
        await db.SaveChangesAsync();

        var service = new IncidentService(db, clock, new Sha256TokenHashService(), null, Options.Create(new IncidentSlaOptions()));
        var maintenance = new MaintenanceService(db, clock);

        // 1. Open remote ticket -> allowedActions lacks start_site_visit, StartSiteVisitAsync throws ConflictException with zero side effects
        var incOpenRemote = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
            "Compartment", "Ngăn C01 kẹt", "Cửa không mở", LockerId: locker.Id, LockerCompartmentId: comp1.Id, Category: "CannotOpenCompartment"));
        var openRemoteView = await service.GetIncidentAsync(op1.Id, nameof(UserRole.LockerOperator), incOpenRemote.Id);
        Assert.NotNull(openRemoteView.AllowedActions);
        Assert.DoesNotContain("start_site_visit", openRemoteView.AllowedActions!);
        Assert.DoesNotContain("depart_dispatch", openRemoteView.AllowedActions!);

        await Assert.ThrowsAsync<ConflictException>(() =>
            service.StartSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), incOpenRemote.Id,
                new DepartLockerDispatchRequest(15, IdempotencyKey: "k-open-remote")));
        var incOpenRemoteDb = await db.Incidents.AsNoTracking().SingleAsync(i => i.Id == incOpenRemote.Id);
        Assert.Equal(IncidentStatus.Open, incOpenRemoteDb.Status);
        Assert.Null(incOpenRemoteDb.AcknowledgedAt);
        Assert.Equal(0, await db.LockerDispatches.CountAsync(d => d.LockerId == locker.Id));
        Assert.Equal(0, await db.AuditLogs.CountAsync(a => a.Action == "LockerDispatch.Departure"));

        // 2. Open auto-queued ticket (LockerMalfunction) -> also rejected with zero implicit acknowledgement or status change
        var incOpenAuto = await service.CreateResidentIncidentAsync(res2.Id, new CreateIncidentRequest(
            "Locker", "Tủ lỗi nguồn", "Mất nguồn", LockerId: locker.Id, Category: "LockerMalfunction"));
        var openAutoView = await service.GetIncidentAsync(op1.Id, nameof(UserRole.LockerOperator), incOpenAuto.Id);
        Assert.NotNull(openAutoView.AllowedActions);
        Assert.DoesNotContain("start_site_visit", openAutoView.AllowedActions!);
        Assert.DoesNotContain("depart_dispatch", openAutoView.AllowedActions!);

        await Assert.ThrowsAsync<ConflictException>(() =>
            service.StartSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), incOpenAuto.Id,
                new DepartLockerDispatchRequest(20, IdempotencyKey: "k-open-auto")));
        var incOpenAutoDb = await db.Incidents.AsNoTracking().SingleAsync(i => i.Id == incOpenAuto.Id);
        Assert.Equal(IncidentStatus.Open, incOpenAutoDb.Status);
        Assert.Null(incOpenAutoDb.AcknowledgedAt);
        Assert.Equal(LockerDispatchStatus.Queued, (await db.LockerDispatches.AsNoTracking().SingleAsync(d => d.LockerId == locker.Id)).Status);
        Assert.Equal(0, await db.Notifications.CountAsync(n => n.IncidentId == incOpenAuto.Id && n.Type == "IncidentOperatorEnRoute"));

        // 3. Acknowledge incOpenRemote -> can create maintenance -> WaitingMaintenance shares Queued dispatch with incOpenAuto
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incOpenRemote.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
        await service.RequestSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), incOpenRemote.Id,
            new RequestSiteVisitRequest("Cần kiểm tra trực tiếp"));
        await maintenance.CreateAsync(op1.Id, nameof(UserRole.LockerOperator),
            new CreateMaintenanceRequest(locker.Id, comp1.Id, incOpenRemote.Id, MaintenancePriority.High, "Hỏng bo mạch ngăn"));

        // Even while Queued dispatch still exists for incOpenAuto, WaitingMaintenance ticket CANNOT see start_site_visit or depart_dispatch
        var maintView = await service.GetIncidentAsync(op1.Id, nameof(UserRole.LockerOperator), incOpenRemote.Id);
        Assert.Equal(IncidentWorkflowStage.WaitingMaintenance, maintView.WorkflowStage);
        Assert.NotNull(maintView.ActiveDispatch);
        Assert.NotNull(maintView.AllowedActions);
        Assert.DoesNotContain("start_site_visit", maintView.AllowedActions!);
        Assert.DoesNotContain("depart_dispatch", maintView.AllowedActions!);
        Assert.Contains("phiếu bảo trì", maintView.NextActionLabel, StringComparison.OrdinalIgnoreCase);
        await Assert.ThrowsAsync<ConflictException>(() =>
            service.StartSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), incOpenRemote.Id,
                new DepartLockerDispatchRequest(15, IdempotencyKey: "k-maint")));

        // 4. Acknowledge another ticket incEligible -> Queued assigned to op1 tailors NextActionLabel for op1 vs op3
        var incEligible = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
            "Compartment", "Ngăn C02 kẹt", "Cửa kẹt", LockerId: locker.Id, LockerCompartmentId: comp2.Id, Category: "CannotOpenCompartment"));
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incEligible.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
        await service.RequestSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), incEligible.Id,
            new RequestSiteVisitRequest("Kẹt chốt cơ"));

        Guid sharedDispatchId = (await service.GetIncidentAsync(op1.Id, nameof(UserRole.LockerOperator), incEligible.Id)).ActiveDispatch!.Id;
        await service.AssignDispatchAsync(admin.Id, sharedDispatchId, new AssignLockerDispatchRequest(op1.Id));

        var op1QueuedView = await service.GetIncidentAsync(op1.Id, nameof(UserRole.LockerOperator), incEligible.Id);
        var op3QueuedView = await service.GetIncidentAsync(op3.Id, nameof(UserRole.LockerOperator), incEligible.Id);
        Assert.Contains("giao cho bạn", op1QueuedView.NextActionLabel);
        Assert.DoesNotContain("bấm Bắt đầu đến tủ", op3QueuedView.NextActionLabel);
        Assert.Contains("Nhân viên Hùng", op3QueuedView.NextActionLabel);

        // 5. Depart via StartSiteVisitAsync on eligible Investigating ticket -> must NOT implicitly acknowledge sibling Open ticket incOpenAuto
        clock.Advance(TimeSpan.FromMinutes(2));
        await service.StartSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), incEligible.Id,
            new DepartLockerDispatchRequest(15, IdempotencyKey: "k-eligible-go"));
        var siblingOpenAfterDepart = await db.Incidents.AsNoTracking().SingleAsync(i => i.Id == incOpenAuto.Id);
        Assert.Equal(IncidentStatus.Open, siblingOpenAfterDepart.Status);
        Assert.Null(siblingOpenAfterDepart.AcknowledgedAt);

        // 6. EnRoute NextActionLabel: arrive guidance only for viewer with arrive_dispatch (op1), other operator & admin see who is heading there
        var op1EnRoute = await service.GetIncidentAsync(op1.Id, nameof(UserRole.LockerOperator), incEligible.Id);
        var op3EnRoute = await service.GetIncidentAsync(op3.Id, nameof(UserRole.LockerOperator), incEligible.Id);
        var adminEnRoute = await service.GetIncidentAsync(admin.Id, nameof(UserRole.Administrator), incEligible.Id);
        Assert.Contains("arrive_dispatch", op1EnRoute.AllowedActions!);
        Assert.Contains("Xác nhận đã tới tủ", op1EnRoute.NextActionLabel);
        Assert.DoesNotContain("arrive_dispatch", op3EnRoute.AllowedActions!);
        Assert.Contains("Xác nhận đã tới tủ", op1EnRoute.NextActionLabel); // keep check explicit
        Assert.DoesNotContain("Xác nhận đã tới tủ", op3EnRoute.NextActionLabel);
        Assert.Contains("Nhân viên Hùng", op3EnRoute.NextActionLabel);
        Assert.DoesNotContain("arrive_dispatch", adminEnRoute.AllowedActions!);
        Assert.DoesNotContain("Xác nhận đã tới tủ", adminEnRoute.NextActionLabel);
        Assert.Contains("Nhân viên Hùng", adminEnRoute.NextActionLabel);

        // 7. OnSite NextActionLabel for assignee vs other viewer + Open sibling remains Open after Arrive and does not block Complete
        await service.ArriveDispatchAsync(op1.Id, nameof(UserRole.LockerOperator), sharedDispatchId, new ArriveLockerDispatchRequest());
        var siblingOpenAfterArrive = await db.Incidents.AsNoTracking().SingleAsync(i => i.Id == incOpenAuto.Id);
        Assert.Equal(IncidentStatus.Open, siblingOpenAfterArrive.Status);
        Assert.Null(siblingOpenAfterArrive.AcknowledgedAt);
        Assert.DoesNotContain(await db.IncidentActions.Where(a => a.IncidentId == incOpenAuto.Id).ToListAsync(), a => a.ActionType == "OperatorOnSite");

        var op1OnSite = await service.GetIncidentAsync(op1.Id, nameof(UserRole.LockerOperator), incEligible.Id);
        var op3OnSite = await service.GetIncidentAsync(op3.Id, nameof(UserRole.LockerOperator), incEligible.Id);
        Assert.Contains("Đã tới tủ — kiểm tra và ghi kết quả", op1OnSite.NextActionLabel);
        Assert.Contains("Nhân viên Hùng đã có mặt tại tủ", op3OnSite.NextActionLabel);

        // Resolve incEligible -> CompleteDispatchAsync succeeds cleanly without being blocked by untouched Open sibling incOpenAuto,
        // and incOpenAuto remains Open/queued for later acknowledgement & resolution.
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incEligible.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Resolved, ResolutionSummary: "Đã sửa chốt C02."));
        var completed = await service.CompleteDispatchAsync(op1.Id, nameof(UserRole.LockerOperator), sharedDispatchId,
            new CompleteLockerDispatchRequest("Hoàn tất kiểm tra tại tủ."));
        Assert.Equal(LockerDispatchStatus.Completed, completed.Status);

        var openAfterComplete = await db.Incidents.AsNoTracking().SingleAsync(i => i.Id == incOpenAuto.Id);
        Assert.Equal(IncidentStatus.Open, openAfterComplete.Status);
        Assert.Null(openAfterComplete.AcknowledgedAt);
        Assert.Null(openAfterComplete.LockerDispatchId);

        var openAutoAcceptedLater = await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incOpenAuto.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
        Assert.NotNull(openAutoAcceptedLater.ActiveDispatch);
        Assert.NotEqual(sharedDispatchId, openAutoAcceptedLater.ActiveDispatch!.Id);
    }

    [Fact]
    public async Task EtaCalculation_UsesPostLockClockAfterLockDelay_WhileReplayPreservesOriginalEtaAndDoesNotNotify()
    {
        await using var db = CreateDbContext();
        var clock = new LockDelayTimeProvider(BaseNow);
        var (_, op1, _, locker, comp1, _, res1, _, _) = SeedScenario(db, clock.GetUtcNow());
        var service = new IncidentService(db, clock, new Sha256TokenHashService(), null, Options.Create(new IncidentSlaOptions()));

        var inc = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
            "Compartment", "Ngăn C01 kẹt", "Không mở", LockerId: locker.Id, LockerCompartmentId: comp1.Id, Category: "CannotOpenCompartment"));
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), inc.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));

        // Simulate 20 minutes passing between initial no-track lookup (T0) and acquiring locker lock (T0 + 20m).
        clock.AdvanceOnNthCall(nthCall: 2, delta: TimeSpan.FromMinutes(20));
        DateTimeOffset preLockDepart = clock.GetUtcNow();
        var started = await service.StartSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), inc.Id,
            new DepartLockerDispatchRequest(15, IdempotencyKey: "k-lock-delay-depart"));

        DateTimeOffset postLockDepart = preLockDepart.AddMinutes(20);
        Assert.Equal(postLockDepart, started.ActiveDispatch!.DepartedAt);
        Assert.Equal(postLockDepart.AddMinutes(15), started.ActiveDispatch.EstimatedArrivalAt);

        // Simulate 12 minutes waiting for lock before UpdateDispatchEtaAsync enters its lock
        clock.ResetCallCounter();
        clock.AdvanceOnNthCall(nthCall: 2, delta: TimeSpan.FromMinutes(12));
        DateTimeOffset preLockEta = clock.GetUtcNow();
        var updated = await service.UpdateDispatchEtaAsync(op1.Id, nameof(UserRole.LockerOperator), started.ActiveDispatch.Id,
            new UpdateLockerDispatchEtaRequest(25, IdempotencyKey: "k-lock-delay-eta"));

        DateTimeOffset postLockEta = preLockEta.AddMinutes(12);
        Assert.Equal(postLockEta.AddMinutes(25), updated.EstimatedArrivalAt);

        // Replay with same key after another clock jump must NOT recalculate ETA or notify again
        int actionsBefore = await db.IncidentActions.CountAsync(a => a.IncidentId == inc.Id && a.ActionType == "DispatchEtaUpdated");
        int notifsBefore = await db.Notifications.CountAsync(n => n.IncidentId == inc.Id && n.Type == "IncidentDispatchEtaUpdated");
        clock.ResetCallCounter();
        clock.Advance(TimeSpan.FromMinutes(30));
        var replayed = await service.UpdateDispatchEtaAsync(op1.Id, nameof(UserRole.LockerOperator), started.ActiveDispatch.Id,
            new UpdateLockerDispatchEtaRequest(25, IdempotencyKey: "k-lock-delay-eta"));

        Assert.Equal(postLockEta.AddMinutes(25), replayed.EstimatedArrivalAt);
        Assert.Equal(actionsBefore, await db.IncidentActions.CountAsync(a => a.IncidentId == inc.Id && a.ActionType == "DispatchEtaUpdated"));
        Assert.Equal(notifsBefore, await db.Notifications.CountAsync(n => n.IncidentId == inc.Id && n.Type == "IncidentDispatchEtaUpdated"));
    }

    [Fact]
    public async Task DepartDispatch_RejectsOpenOnlyDispatchZeroSideEffects_WhileLateOpenResidentAndGuestSyncOnceUponAcknowledge()
    {
        await using var db = CreateDbContext();
        var clock = new MutableTimeProvider(BaseNow);
        var (admin, op1, _, locker, comp1, _, res1, res2, res3) = SeedScenario(db, clock.GetUtcNow());
        var service = new IncidentService(db, clock, new Sha256TokenHashService(), null, Options.Create(new IncidentSlaOptions()));

        // 1. Queued dispatch containing only an unacknowledged Open LockerMalfunction ticket cannot depart
        var incOpenOnly = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
            "Locker", "Tủ lỗi nguồn", "Mất nguồn", LockerId: locker.Id, Category: "LockerMalfunction"));
        Guid queuedDispatchId = (await service.GetIncidentAsync(op1.Id, nameof(UserRole.LockerOperator), incOpenOnly.Id)).ActiveDispatch!.Id;

        await Assert.ThrowsAsync<ConflictException>(() =>
            service.DepartDispatchAsync(op1.Id, nameof(UserRole.LockerOperator), queuedDispatchId,
                new DepartLockerDispatchRequest(15, IdempotencyKey: "open-only-depart")));

        var queuedCheck = await db.LockerDispatches.AsNoTracking().SingleAsync(d => d.Id == queuedDispatchId);
        Assert.Equal(LockerDispatchStatus.Queued, queuedCheck.Status);
        Assert.Null(queuedCheck.OperatorUserId);
        var openOnlyCheck = await db.Incidents.AsNoTracking().SingleAsync(i => i.Id == incOpenOnly.Id);
        Assert.Equal(IncidentStatus.Open, openOnlyCheck.Status);
        Assert.Null(openOnlyCheck.AcknowledgedAt);
        Assert.Equal(0, await db.Notifications.CountAsync(n => n.IncidentId == incOpenOnly.Id && n.Type == "IncidentOperatorEnRoute"));
        Assert.Equal(0, await db.AuditLogs.CountAsync(a => a.Action == "LockerDispatch.Departure"));

        // Playbook copy for CannotOpenCompartment reflects operator self-start instead of waiting for Admin assignment
        var compartmentRemote = await service.CreateResidentIncidentAsync(res3.Id, new CreateIncidentRequest(
            "Compartment", "Ngăn C01 kẹt", "Thử mở không được", LockerId: locker.Id, LockerCompartmentId: comp1.Id, Category: "CannotOpenCompartment"));
        var opPlaybook = (await service.GetIncidentAsync(op1.Id, nameof(UserRole.LockerOperator), compartmentRemote.Id)).Playbook!;
        Assert.DoesNotContain("Admin giao", opPlaybook.Summary);
        Assert.DoesNotContain(opPlaybook.Steps, s => s.Description.Contains("Admin giao", StringComparison.Ordinal));

        // 2. Acknowledge one ticket (incOpenOnly) and start dispatch -> EnRoute with ETA
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incOpenOnly.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
        clock.Advance(TimeSpan.FromMinutes(2));
        DateTimeOffset departAt = clock.GetUtcNow();
        await service.StartSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), incOpenOnly.Id,
            new DepartLockerDispatchRequest(20, IdempotencyKey: "k-enroute-base"));

        // 3. Resident & Guest report LockerMalfunction while op1 is EnRoute -> both stay Open, AcknowledgedAt null, hide ETA/actions/notify
        var lateRes = await service.CreateResidentIncidentAsync(res2.Id, new CreateIncidentRequest(
            "Locker", "Tủ mất đèn", "Đèn tủ tắt", LockerId: locker.Id, Category: "LockerMalfunction"));
        var lateGuest = await service.CreateGuestIncidentAsync(
            new CreateGuestIncidentRequest(locker.Code, "Locker", "Khách báo mất điện", "Màn hình tắt", Category: "LockerMalfunction"),
            null);

        Assert.Equal(IncidentStatus.Open, lateRes.Status);
        Assert.Null(lateRes.AcknowledgedAt);
        Assert.Null(lateRes.ActiveDispatch);
        Assert.DoesNotContain(lateRes.Actions, a => a.ActionType == "DispatchSyncedEnRoute");
        Assert.Equal(0, await db.Notifications.CountAsync(n => n.IncidentId == lateRes.Id && n.Type == "IncidentOperatorEnRoute"));

        var guestBeforeAccept = await service.GetGuestIncidentByReferenceAsync(lateGuest.ReferenceCode, locker.Code, lateGuest.LookupToken);
        Assert.Equal(IncidentStatus.Open, guestBeforeAccept.Status);
        Assert.Equal(IncidentWorkflowStage.QueuedForSiteVisit, guestBeforeAccept.WorkflowStage);
        Assert.Null(guestBeforeAccept.ActiveDispatch);
        Assert.DoesNotContain(guestBeforeAccept.Timeline, t => t.ActionType == "DispatchSyncedEnRoute");

        // 4. Operator acknowledges lateRes & lateGuest -> syncs once with current ETA, zero duplicates on retry
        clock.Advance(TimeSpan.FromMinutes(3));
        var syncedRes = await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), lateRes.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
        Assert.Equal(queuedDispatchId, syncedRes.ActiveDispatch!.Id);
        Assert.Equal(op1.Id, syncedRes.ActiveDispatch.OperatorUserId);
        Assert.Equal(departAt.AddMinutes(20), syncedRes.ActiveDispatch.EstimatedArrivalAt);
        Assert.Equal(1, await db.IncidentActions.CountAsync(a => a.IncidentId == lateRes.Id && a.ActionType == "DispatchSyncedEnRoute"));
        Assert.Equal(2, await db.Notifications.CountAsync(n => n.IncidentId == lateRes.Id && n.Type == "IncidentOperatorEnRoute")); // InApp + Push

        // Retry acknowledge -> idempotent, zero extra actions/notifications
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), lateRes.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
        Assert.Equal(1, await db.IncidentActions.CountAsync(a => a.IncidentId == lateRes.Id && a.ActionType == "DispatchSyncedEnRoute"));
        Assert.Equal(2, await db.Notifications.CountAsync(n => n.IncidentId == lateRes.Id && n.Type == "IncidentOperatorEnRoute"));

        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), lateGuest.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
        var guestAfterAccept = await service.GetGuestIncidentByReferenceAsync(lateGuest.ReferenceCode, locker.Code, lateGuest.LookupToken);
        Assert.Equal(IncidentWorkflowStage.OperatorEnRoute, guestAfterAccept.WorkflowStage);
        Assert.Equal(departAt.AddMinutes(20), guestAfterAccept.ActiveDispatch!.EstimatedArrivalAt);
        Assert.Contains(guestAfterAccept.Timeline, t => t.ActionType == "DispatchSyncedEnRoute");

        // 5. Same separation holds when a new report arrives while operator is already OnSite
        await service.ArriveDispatchAsync(op1.Id, nameof(UserRole.LockerOperator), queuedDispatchId, new ArriveLockerDispatchRequest());
        var lateResOnSite = await service.CreateResidentIncidentAsync(res3.Id, new CreateIncidentRequest(
            "Locker", "Tủ treo app", "Không phản hồi", LockerId: locker.Id, Category: "LockerMalfunction"));
        Assert.Equal(IncidentStatus.Open, lateResOnSite.Status);
        Assert.Null(lateResOnSite.AcknowledgedAt);
        Assert.Null(lateResOnSite.ActiveDispatch);
        Assert.Equal(0, await db.Notifications.CountAsync(n => n.IncidentId == lateResOnSite.Id && n.Type == "IncidentOperatorOnSite"));

        var syncedOnSite = await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), lateResOnSite.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
        Assert.Equal(IncidentWorkflowStage.OperatorOnSite, syncedOnSite.WorkflowStage);
        Assert.Equal(LockerDispatchStatus.OnSite, syncedOnSite.ActiveDispatch!.Status);
        Assert.Equal(1, await db.IncidentActions.CountAsync(a => a.IncidentId == lateResOnSite.Id && a.ActionType == "DispatchSyncedOnSite"));
        Assert.Equal(2, await db.Notifications.CountAsync(n => n.IncidentId == lateResOnSite.Id && n.Type == "IncidentOperatorOnSite"));
    }

    [Fact]
    public async Task AutoCompleteOnResolveOrEscalateWhileEnRoute_DetachesOpenSibling_SoLaterAcceptDoesNotInheritStaleEta()
    {
        await using var db = CreateDbContext();
        var clock = new MutableTimeProvider(BaseNow);
        var (_, op1, _, locker, comp1, _, res1, res2, _) = SeedScenario(db, clock.GetUtcNow());
        var service = new IncidentService(db, clock, new Sha256TokenHashService(), null, Options.Create(new IncidentSlaOptions()));

        // A is Investigating and departs EnRoute with 15m ETA
        var incA = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
            "Compartment", "Ngăn C01 kẹt", "Không mở", LockerId: locker.Id, LockerCompartmentId: comp1.Id, Category: "CannotOpenCompartment"));
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incA.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
        var started = await service.StartSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), incA.Id,
            new DepartLockerDispatchRequest(15, IdempotencyKey: "k-auto-a"));
        Guid tripId = started.ActiveDispatch!.Id;

        // Open sibling B arrives at same locker while A is EnRoute
        clock.Advance(TimeSpan.FromMinutes(3));
        var incB = await service.CreateResidentIncidentAsync(res2.Id, new CreateIncidentRequest(
            "Locker", "Tủ mất nguồn", "Mất nguồn", LockerId: locker.Id, Category: "LockerMalfunction"));
        Assert.Equal(IncidentStatus.Open, incB.Status);
        Assert.Null(incB.ActiveDispatch);

        // Trigger auto-complete by resolving A directly (WITHOUT calling CompleteDispatchAsync manually)
        clock.Advance(TimeSpan.FromMinutes(2));
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incA.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Resolved, ResolutionSummary: "Đã hỗ trợ từ xa."));

        var tripAfterResolve = await db.LockerDispatches.AsNoTracking().SingleAsync(d => d.Id == tripId);
        Assert.Equal(LockerDispatchStatus.Completed, tripAfterResolve.Status);
        var bAfterResolve = await db.Incidents.AsNoTracking().SingleAsync(i => i.Id == incB.Id);
        Assert.Equal(IncidentStatus.Open, bAfterResolve.Status);
        Assert.Null(bAfterResolve.AcknowledgedAt);
        Assert.Null(bAfterResolve.LockerDispatchId);

        // Later op1 accepts B -> starts fresh Queued dispatch without inheriting stale ETA from tripId
        clock.Advance(TimeSpan.FromMinutes(4));
        var bAccepted = await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incB.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
        Assert.NotNull(bAccepted.ActiveDispatch);
        Assert.NotEqual(tripId, bAccepted.ActiveDispatch!.Id);
        Assert.Equal(LockerDispatchStatus.Queued, bAccepted.ActiveDispatch.Status);
        Assert.Null(bAccepted.ActiveDispatch.EstimatedArrivalAt);
        Assert.Null(bAccepted.ActiveDispatch.EstimatedMinutes);
        Assert.Equal(IncidentWorkflowStage.QueuedForSiteVisit, bAccepted.WorkflowStage);
    }

    [Fact]
    public async Task PostMaintenanceTicket_WithCompletedDispatchOrOtherQueuedOwner_MatchesAllowedActionsAndScope()
    {
        await using var db = CreateDbContext();
        var clock = new MutableTimeProvider(BaseNow);
        var (admin, op1, op2, locker, comp1, comp2, res1, res2, _) = SeedScenario(db, clock.GetUtcNow());
        var op3 = new User
        {
            Id = Guid.NewGuid(),
            PhoneNumber = "0900000091",
            Email = "0900000091@test.local",
            PasswordHash = "h",
            Role = UserRole.LockerOperator,
            Status = UserStatus.Active,
            CreatedAt = BaseNow,
            UpdatedAt = BaseNow
        };
        db.Users.Add(op3);
        db.ResidentProfiles.Add(new ResidentProfile { Id = Guid.NewGuid(), UserId = op3.Id, FullName = "Nhân viên Minh", CreatedAt = BaseNow, UpdatedAt = BaseNow });
        db.OperatorAssignments.Add(new OperatorAssignment { Id = Guid.NewGuid(), LockerId = locker.Id, OperatorUserId = op3.Id, AssignedAt = BaseNow.AddDays(-1) });
        await db.SaveChangesAsync();

        var service = new IncidentService(db, clock, new Sha256TokenHashService(), null, Options.Create(new IncidentSlaOptions()));
        var maintenance = new MaintenanceService(db, clock);

        // A and B join disp1; B moves to WaitingMaintenance; A resolves -> disp1 completes
        var incA = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
            "Compartment", "Ngăn C01 kẹt", "Cửa kẹt", LockerId: locker.Id, LockerCompartmentId: comp1.Id, Category: "CannotOpenCompartment"));
        var incB = await service.CreateResidentIncidentAsync(res2.Id, new CreateIncidentRequest(
            "Compartment", "Ngăn C02 kẹt", "Kẹt chốt", LockerId: locker.Id, LockerCompartmentId: comp2.Id, Category: "CannotOpenCompartment"));
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incA.Id, new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incB.Id, new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
        await service.RequestSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), incA.Id, new RequestSiteVisitRequest("Đi tủ"));
        await service.RequestSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), incB.Id, new RequestSiteVisitRequest("Đi tủ B"));
        var maintB = await maintenance.CreateAsync(op1.Id, nameof(UserRole.LockerOperator),
            new CreateMaintenanceRequest(locker.Id, comp2.Id, incB.Id, MaintenancePriority.High, "Thay cảm biến"));
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incA.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Resolved, ResolutionSummary: "Đã xong A"));

        // Close maintenance for B -> B returns from maintenance cleanly, allows start_site_visit and starts new trip
        await maintenance.UpdateAsync(op1.Id, nameof(UserRole.LockerOperator), maintB.Id,
            new UpdateMaintenanceRequest(MaintenanceStatus.Closed, "Đóng bảo trì", "Cần operator kiểm tra lại"));
        var detailB = await service.GetIncidentAsync(op1.Id, nameof(UserRole.LockerOperator), incB.Id);
        Assert.Equal(IncidentStatus.Investigating, detailB.Status);
        Assert.Contains("start_site_visit", detailB.AllowedActions!);
        Assert.Null(detailB.ActiveDispatch);

        // If locker currently has a Queued dispatch assigned to op3, op1 cannot see start_site_visit or steal it; out-of-scope op2 gets NotFound
        var incOther = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
            "Locker", "Tủ lỗi thêm", "Mất đèn", LockerId: locker.Id, Category: "LockerMalfunction"));
        await service.UpdateStatusAsync(op3.Id, nameof(UserRole.LockerOperator), incOther.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
        Guid otherQueuedId = (await service.GetIncidentAsync(op3.Id, nameof(UserRole.LockerOperator), incOther.Id)).ActiveDispatch!.Id;
        await service.AssignDispatchAsync(admin.Id, otherQueuedId, new AssignLockerDispatchRequest(op3.Id));

        var detailBWithOtherQueued = await service.GetIncidentAsync(op1.Id, nameof(UserRole.LockerOperator), incB.Id);
        Assert.DoesNotContain("start_site_visit", detailBWithOtherQueued.AllowedActions!);
        Assert.Contains("Nhân viên Minh", detailBWithOtherQueued.NextActionLabel);
        await Assert.ThrowsAsync<ConflictException>(() =>
            service.StartSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), incB.Id, new DepartLockerDispatchRequest(15)));
        await Assert.ThrowsAsync<NotFoundException>(() =>
            service.StartSiteVisitAsync(op2.Id, nameof(UserRole.LockerOperator), incB.Id, new DepartLockerDispatchRequest(15)));
    }

    [Fact]
    public async Task ReopenedTicket_IsolatesNewDispatchDepartAndArriveMilestonesFromPriorTripActions_WhilePreservingHistory()
    {
        await using var db = CreateDbContext();
        var clock = new MutableTimeProvider(BaseNow);
        var (admin, op1, _, locker, comp1, _, res1, _, _) = SeedScenario(db, clock.GetUtcNow());
        var service = new IncidentService(db, clock, new Sha256TokenHashService(), null, Options.Create(new IncidentSlaOptions()));

        // Trip #1: EnRoute at t1, OnSite at t2, Escalated at t2+1 -> trip #1 completes
        var inc = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
            "Compartment", "Ngăn C01 kẹt", "Cửa kẹt", LockerId: locker.Id, LockerCompartmentId: comp1.Id, Category: "CannotOpenCompartment"));
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), inc.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
        DateTimeOffset t1Depart = clock.GetUtcNow();
        var trip1Started = await service.StartSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), inc.Id,
            new DepartLockerDispatchRequest(10, IdempotencyKey: "trip1-go"));
        clock.Advance(TimeSpan.FromMinutes(10));
        DateTimeOffset t2Arrive = clock.GetUtcNow();
        await service.ArriveDispatchAsync(op1.Id, nameof(UserRole.LockerOperator), trip1Started.ActiveDispatch!.Id, new ArriveLockerDispatchRequest());
        clock.Advance(TimeSpan.FromMinutes(2));
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), inc.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Escalated, Notes: "Chuyển Admin"));

        // Admin reopens -> new Queued trip #2
        clock.Advance(TimeSpan.FromMinutes(5));
        await service.UpdateStatusAsync(admin.Id, nameof(UserRole.Administrator), inc.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating, Notes: "Mở lại kiểm tra thêm"));
        var queued2 = await service.RequestSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), inc.Id,
            new RequestSiteVisitRequest("Đi kiểm tra lại"));
        var resQueued2 = await service.GetIncidentAsync(res1.Id, nameof(UserRole.Resident), inc.Id);
        Assert.Equal(LockerDispatchStatus.Queued, resQueued2.ActiveDispatch!.Status);
        Assert.Null(resQueued2.ActiveDispatch.DepartedAt);
        Assert.Null(resQueued2.ActiveDispatch.ArrivedAt);
        Assert.Contains(resQueued2.Actions, a => a.ActionType == "OperatorOnSite" && a.CreatedAt == t2Arrive);

        // Depart trip #2 at t3 -> Resident DepartedAt uses t3, NOT stale t1Depart
        clock.Advance(TimeSpan.FromMinutes(5));
        DateTimeOffset t3Depart = clock.GetUtcNow();
        await service.StartSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), inc.Id,
            new DepartLockerDispatchRequest(20, IdempotencyKey: "trip2-go"));
        var resEnRoute2 = await service.GetIncidentAsync(res1.Id, nameof(UserRole.Resident), inc.Id);
        Assert.Equal(LockerDispatchStatus.EnRoute, resEnRoute2.ActiveDispatch!.Status);
        Assert.Equal(t3Depart, resEnRoute2.ActiveDispatch.DepartedAt);
        Assert.NotEqual(t1Depart, resEnRoute2.ActiveDispatch.DepartedAt);
        Assert.Null(resEnRoute2.ActiveDispatch.ArrivedAt);

        // Arrive trip #2 at t4 -> Resident ArrivedAt uses t4, NOT stale t2Arrive, while preserving trip #1 history
        clock.Advance(TimeSpan.FromMinutes(15));
        DateTimeOffset t4Arrive = clock.GetUtcNow();
        await service.ArriveDispatchAsync(op1.Id, nameof(UserRole.LockerOperator), queued2.ActiveDispatch!.Id, new ArriveLockerDispatchRequest());
        var resOnSite2 = await service.GetIncidentAsync(res1.Id, nameof(UserRole.Resident), inc.Id);
        Assert.Equal(LockerDispatchStatus.OnSite, resOnSite2.ActiveDispatch!.Status);
        Assert.Equal(t3Depart, resOnSite2.ActiveDispatch.DepartedAt);
        Assert.Equal(t4Arrive, resOnSite2.ActiveDispatch.ArrivedAt);
        Assert.NotEqual(t2Arrive, resOnSite2.ActiveDispatch.ArrivedAt);
        Assert.Equal(2, resOnSite2.Actions.Count(a => a.ActionType == "OperatorOnSite"));
    }

    [Fact]
    public async Task MaintenanceClosed_WhileOnSiteOrEnRoute_SyncsUnderLockWithoutStaleArrivalAndIsIdempotentOnRetry()
    {
        // Scenario 1: A & B share OnSite dispatch (arrived T1). B enters WaitingMaintenance,
        // closes maintenance at T2 while dispatch is OnSite -> B (resident) & G (guest) sync
        // with their own post-maintenance OnSite arrival T2 (never T1) and no stale DepartedAt,
        // notified once, and retry is idempotent. Also verify a second open maintenance blocks early sync.
        await using (var db = CreateDbContext())
        {
            var clock = new MutableTimeProvider(BaseNow);
            var (_, op1, _, locker, comp1, comp2, res1, res2, _) = SeedScenario(db, clock.GetUtcNow());
            var service = new IncidentService(db, clock, new Sha256TokenHashService(), null, Options.Create(new IncidentSlaOptions()));
            var realtime = new RecordingRealtimeNotifier();
            var maintenanceService = new MaintenanceService(db, clock, realtime, new NoopPushNotificationService());

            var incA = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
                "Locker", "Tủ lỗi A", "Lỗi tổng A", LockerId: locker.Id, Category: "LockerMalfunction"));
            var incB = await service.CreateResidentIncidentAsync(res2.Id, new CreateIncidentRequest(
                "Compartment", "Ngăn C02 kẹt B", "Không mở ngăn B", LockerId: locker.Id, LockerCompartmentId: comp2.Id, Category: "CannotOpenCompartment"));
            var guestG = await service.CreateGuestIncidentAsync(
                new CreateGuestIncidentRequest(locker.Code, "Locker", "Khách báo tủ", "Màn hình đơ", Category: "LockerMalfunction"),
                null);

            await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incA.Id,
                new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
            await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incB.Id,
                new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
            await service.RequestSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), incB.Id,
                new RequestSiteVisitRequest("Cần kiểm tra trực tiếp ngăn B"));
            await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), guestG.Id,
                new UpdateIncidentStatusRequest(IncidentStatus.Investigating));

            var maintB1 = await maintenanceService.CreateAsync(op1.Id, nameof(UserRole.LockerOperator),
                new CreateMaintenanceRequest(locker.Id, comp2.Id, incB.Id, MaintenancePriority.Normal, "Thay chốt ngăn B lần 1"));
            var maintB2 = await maintenanceService.CreateAsync(op1.Id, nameof(UserRole.LockerOperator),
                new CreateMaintenanceRequest(locker.Id, comp2.Id, incB.Id, MaintenancePriority.Normal, "Kiểm tra dây ngăn B"));
            var maintG = await maintenanceService.CreateAsync(op1.Id, nameof(UserRole.LockerOperator),
                new CreateMaintenanceRequest(locker.Id, null, guestG.Id, MaintenancePriority.High, "Thay màn hình tủ"));

            clock.Advance(TimeSpan.FromMinutes(5));
            var departed = await service.StartSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), incA.Id,
                new DepartLockerDispatchRequest(20, IdempotencyKey: "k-maint-onsite-go"));
            Guid dispatchId = departed.ActiveDispatch!.Id;

            clock.Advance(TimeSpan.FromMinutes(15));
            DateTimeOffset t1Arrive = clock.GetUtcNow();
            await service.ArriveDispatchAsync(op1.Id, nameof(UserRole.LockerOperator), dispatchId, new ArriveLockerDispatchRequest());

            // Closing maintB1 while maintB2 is still Open must keep incB WaitingMaintenance with zero sync
            clock.Advance(TimeSpan.FromMinutes(5));
            await maintenanceService.UpdateAsync(op1.Id, nameof(UserRole.LockerOperator), maintB1.Id,
                new UpdateMaintenanceRequest(MaintenanceStatus.Closed, null, "Xong bước 1"));
            var stillMaintB = await service.GetIncidentAsync(res2.Id, nameof(UserRole.Resident), incB.Id);
            Assert.Equal(IncidentWorkflowStage.WaitingMaintenance, stillMaintB.WorkflowStage);
            Assert.Null(stillMaintB.ActiveDispatch);
            Assert.Equal(0, await db.IncidentActions.CountAsync(a => a.IncidentId == incB.Id && a.ActionType == "DispatchSyncedOnSite"));

            // Closing last maintenance (maintB2) at T2 while dispatch is OnSite syncs B to OnSite at T2 (not T1)
            clock.Advance(TimeSpan.FromMinutes(30));
            DateTimeOffset t2CloseB = clock.GetUtcNow();
            await maintenanceService.UpdateAsync(op1.Id, nameof(UserRole.LockerOperator), maintB2.Id,
                new UpdateMaintenanceRequest(MaintenanceStatus.Closed, null, "Đã thay khóa ngăn B"));

            // Retry closing same maintenance -> idempotent, zero extra actions or notifications
            clock.Advance(TimeSpan.FromMinutes(2));
            await maintenanceService.UpdateAsync(op1.Id, nameof(UserRole.LockerOperator), maintB2.Id,
                new UpdateMaintenanceRequest(MaintenanceStatus.Closed, null, "Đã thay khóa ngăn B"));

            var bDetail = await service.GetIncidentAsync(res2.Id, nameof(UserRole.Resident), incB.Id);
            Assert.Equal(dispatchId, bDetail.ActiveDispatch!.Id);
            Assert.Equal(LockerDispatchStatus.OnSite, bDetail.ActiveDispatch.Status);
            Assert.Null(bDetail.ActiveDispatch.DepartedAt);
            Assert.Equal(t2CloseB, bDetail.ActiveDispatch.ArrivedAt);
            Assert.NotEqual(t1Arrive, bDetail.ActiveDispatch.ArrivedAt);
            Assert.Equal(1, await db.IncidentActions.CountAsync(a => a.IncidentId == incB.Id && a.ActionType == "DispatchSyncedOnSite" && a.CreatedAt == t2CloseB));
            Assert.Equal(2, await db.Notifications.CountAsync(n => n.IncidentId == incB.Id && n.Type == "IncidentOperatorOnSite")); // 1 InApp + 1 Push

            var bList = await service.GetResidentIncidentsAsync(res2.Id);
            var bListItem = Assert.Single(bList, x => x.Id == incB.Id);
            Assert.Equal(LockerDispatchStatus.OnSite, bListItem.ActiveDispatch!.Status);
            Assert.Null(bListItem.ActiveDispatch.DepartedAt);
            Assert.Equal(t2CloseB, bListItem.ActiveDispatch.ArrivedAt);

            // Cancel guest maintenance at T3 while dispatch is OnSite -> guest lookup shows T3 (not T1) and DepartedAt = null
            clock.Advance(TimeSpan.FromMinutes(10));
            DateTimeOffset t3CancelG = clock.GetUtcNow();
            await maintenanceService.UpdateAsync(op1.Id, nameof(UserRole.LockerOperator), maintG.Id,
                new UpdateMaintenanceRequest(MaintenanceStatus.Cancelled, "Không cần thay màn hình", null));

            var gLookup = await service.GetGuestIncidentByReferenceAsync(guestG.ReferenceCode, locker.Code, guestG.LookupToken);
            Assert.Equal(IncidentWorkflowStage.OperatorOnSite, gLookup.WorkflowStage);
            Assert.Equal(LockerDispatchStatus.OnSite, gLookup.ActiveDispatch!.Status);
            Assert.Null(gLookup.ActiveDispatch.DepartedAt);
            Assert.Equal(t3CancelG, gLookup.ActiveDispatch.ArrivedAt);
            Assert.NotEqual(t1Arrive, gLookup.ActiveDispatch.ArrivedAt);
            Assert.Equal(1, await db.IncidentActions.CountAsync(a => a.IncidentId == guestG.Id && a.ActionType == "DispatchSyncedOnSite" && a.CreatedAt == t3CancelG));
            Assert.Contains(realtime.Events, e => e.Type == "IncidentUpdated" && e.EntityId == guestG.Id);
        }

        // Scenario 2: Dispatch is EnRoute (departed T1, ETA = T1 + 20m); closing B's last maintenance at T2
        // syncs B directly to EnRoute with DispatchSyncedEnRoute at T2, DepartedAt = T2, current ETA = T1 + 20m,
        // and sends EnRoute notification once.
        await using (var db = CreateDbContext())
        {
            var clock = new MutableTimeProvider(BaseNow);
            var (_, op1, _, locker, comp1, comp2, res1, res2, _) = SeedScenario(db, clock.GetUtcNow());
            var service = new IncidentService(db, clock, new Sha256TokenHashService(), null, Options.Create(new IncidentSlaOptions()));
            var maintenanceService = new MaintenanceService(db, clock, new RecordingRealtimeNotifier(), new NoopPushNotificationService());

            var incA = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
                "Locker", "Tủ lỗi A", "Lỗi tổng", LockerId: locker.Id, Category: "LockerMalfunction"));
            var incB = await service.CreateResidentIncidentAsync(res2.Id, new CreateIncidentRequest(
                "Compartment", "Ngăn C02 kẹt", "Cần bảo trì", LockerId: locker.Id, LockerCompartmentId: comp2.Id, Category: "CannotOpenCompartment"));

            await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incA.Id,
                new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
            await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incB.Id,
                new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
            await service.RequestSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), incB.Id,
                new RequestSiteVisitRequest("Cần xuống tủ kiểm tra ngăn C02"));
            var maintB = await maintenanceService.CreateAsync(op1.Id, nameof(UserRole.LockerOperator),
                new CreateMaintenanceRequest(locker.Id, comp2.Id, incB.Id, MaintenancePriority.Low, "Chỉnh bản lề ngăn C02"));

            clock.Advance(TimeSpan.FromMinutes(4));
            DateTimeOffset t1Depart = clock.GetUtcNow();
            var started = await service.StartSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), incA.Id,
                new DepartLockerDispatchRequest(20, IdempotencyKey: "k-maint-enroute-go"));
            Guid dispatchId = started.ActiveDispatch!.Id;

            clock.Advance(TimeSpan.FromMinutes(6));
            DateTimeOffset t2CloseB = clock.GetUtcNow();
            await maintenanceService.UpdateAsync(op1.Id, nameof(UserRole.LockerOperator), maintB.Id,
                new UpdateMaintenanceRequest(MaintenanceStatus.Closed, null, "Xong bản lề"));

            var bDetail = await service.GetIncidentAsync(res2.Id, nameof(UserRole.Resident), incB.Id);
            Assert.Equal(IncidentWorkflowStage.OperatorEnRoute, bDetail.WorkflowStage);
            Assert.Equal(dispatchId, bDetail.ActiveDispatch!.Id);
            Assert.Equal(LockerDispatchStatus.EnRoute, bDetail.ActiveDispatch.Status);
            Assert.Equal(t2CloseB, bDetail.ActiveDispatch.DepartedAt);
            Assert.Equal(t1Depart.AddMinutes(20), bDetail.ActiveDispatch.EstimatedArrivalAt);
            Assert.Null(bDetail.ActiveDispatch.ArrivedAt);
            Assert.Equal(1, await db.IncidentActions.CountAsync(a => a.IncidentId == incB.Id && a.ActionType == "DispatchSyncedEnRoute" && a.CreatedAt == t2CloseB));
            Assert.Equal(2, await db.Notifications.CountAsync(n => n.IncidentId == incB.Id && n.Type == "IncidentOperatorEnRoute"));
        }

        // Scenario 3: Ticket B completes trip #1 (OperatorEnRoute -> OperatorOnSite -> MaintenanceCreated),
        // closes maintenance ("Thay bo mach SECRET-99") while a new dispatch is OnSite -> syncs DispatchSyncedOnSite,
        // then is Resolved -> ActiveDispatch is null, reporter detail & guest timeline expose public
        // MaintenanceClosed/MaintenanceCancelled cycle boundary WITHOUT leaking internal notes, while preserving
        // trip #1 actions in full history and operator's internal notes intact.
        await using (var db = CreateDbContext())
        {
            var clock = new MutableTimeProvider(BaseNow);
            var (_, op1, _, locker, comp1, comp2, res1, res2, _) = SeedScenario(db, clock.GetUtcNow());
            var service = new IncidentService(db, clock, new Sha256TokenHashService(), null, Options.Create(new IncidentSlaOptions()));
            var maintenanceService = new MaintenanceService(db, clock, new RecordingRealtimeNotifier(), new NoopPushNotificationService());

            var incA = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
                "Locker", "Tủ lỗi A", "Lỗi nguồn", LockerId: locker.Id, Category: "LockerMalfunction"));
            var incB = await service.CreateResidentIncidentAsync(res2.Id, new CreateIncidentRequest(
                "Locker", "Tủ lỗi B", "Kẹt cửa", LockerId: locker.Id, Category: "LockerMalfunction"));
            var guestG = await service.CreateGuestIncidentAsync(
                new CreateGuestIncidentRequest(locker.Code, "Locker", "Khách báo tủ", "Tủ đứng", Category: "LockerMalfunction"),
                null);

            await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incB.Id,
                new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
            await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), guestG.Id,
                new UpdateIncidentStatusRequest(IncidentStatus.Investigating));

            // Trip #1: EnRoute -> OnSite -> Maintenance on B and G
            clock.Advance(TimeSpan.FromMinutes(7));
            DateTimeOffset trip1Depart = clock.GetUtcNow();
            var started1 = await service.StartSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), incB.Id,
                new DepartLockerDispatchRequest(15, IdempotencyKey: "k-r6-trip1"));
            clock.Advance(TimeSpan.FromMinutes(5));
            DateTimeOffset trip1Arrive = clock.GetUtcNow();
            await service.ArriveDispatchAsync(op1.Id, nameof(UserRole.LockerOperator), started1.ActiveDispatch!.Id,
                new ArriveLockerDispatchRequest());

            clock.Advance(TimeSpan.FromMinutes(3));
            var maintB = await maintenanceService.CreateAsync(op1.Id, nameof(UserRole.LockerOperator),
                new CreateMaintenanceRequest(locker.Id, null, incB.Id, MaintenancePriority.Normal, "Cần thay bo mạch"));
            var maintG = await maintenanceService.CreateAsync(op1.Id, nameof(UserRole.LockerOperator),
                new CreateMaintenanceRequest(locker.Id, null, guestG.Id, MaintenancePriority.Normal, "Kiểm tra nguồn khách"));

            // Trip #2: A starts and arrives OnSite at T2
            clock.Advance(TimeSpan.FromMinutes(20));
            await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incA.Id,
                new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
            var started2 = await service.StartSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), incA.Id,
                new DepartLockerDispatchRequest(10, IdempotencyKey: "k-r6-trip2"));
            clock.Advance(TimeSpan.FromMinutes(8));
            await service.ArriveDispatchAsync(op1.Id, nameof(UserRole.LockerOperator), started2.ActiveDispatch!.Id,
                new ArriveLockerDispatchRequest());

            // Close B maintenance with internal secret summary & cancel G maintenance with internal note while Trip #2 is OnSite
            clock.Advance(TimeSpan.FromMinutes(12));
            DateTimeOffset t2CloseB = clock.GetUtcNow();
            await maintenanceService.UpdateAsync(op1.Id, nameof(UserRole.LockerOperator), maintB.Id,
                new UpdateMaintenanceRequest(MaintenanceStatus.Closed, null, "Thay bo mạch nội bộ SECRET-99"));
            await maintenanceService.UpdateAsync(op1.Id, nameof(UserRole.LockerOperator), maintG.Id,
                new UpdateMaintenanceRequest(MaintenanceStatus.Cancelled, "Lý do nội bộ CANCEL-88", null));

            // Resolve B
            clock.Advance(TimeSpan.FromMinutes(5));
            await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incB.Id,
                new UpdateIncidentStatusRequest(IncidentStatus.Resolved, ResolutionSummary: "Đã kiểm tra ổn định"));

            var bResident = await service.GetIncidentAsync(res2.Id, nameof(UserRole.Resident), incB.Id);
            Assert.Null(bResident.ActiveDispatch);
            Assert.Equal(IncidentStatus.Resolved, bResident.Status);
            Assert.Equal(IncidentWorkflowStage.Resolved, bResident.WorkflowStage);
            Assert.Contains(bResident.Actions, a => a.ActionType == "OperatorEnRoute" && a.CreatedAt == trip1Depart);
            Assert.Contains(bResident.Actions, a => a.ActionType == "OperatorOnSite" && a.CreatedAt == trip1Arrive);
            var publicMaintClosed = Assert.Single(bResident.Actions, a => a.ActionType == "MaintenanceClosed");
            Assert.Equal(t2CloseB, publicMaintClosed.CreatedAt);
            Assert.DoesNotContain("SECRET-99", publicMaintClosed.Notes ?? string.Empty);
            Assert.Contains(bResident.Actions, a => a.ActionType == "DispatchSyncedOnSite" && a.CreatedAt == t2CloseB);

            var opView = await service.GetIncidentAsync(op1.Id, nameof(UserRole.LockerOperator), incB.Id);
            var opMaintClosed = Assert.Single(opView.Actions, a => a.ActionType == "MaintenanceClosed");
            Assert.Contains("SECRET-99", opMaintClosed.Notes ?? string.Empty);

            var gLookup = await service.GetGuestIncidentByReferenceAsync(guestG.ReferenceCode, locker.Code, guestG.LookupToken);
            var guestCancel = Assert.Single(gLookup.Timeline, t => t.ActionType == "MaintenanceCancelled");
            Assert.DoesNotContain("CANCEL-88", guestCancel.Notes ?? string.Empty);
        }
    }

    [Fact]
    public async Task CreatedAndSiteVisitPublicNotes_DistinguishSystemReceiptFromOperatorAck_AndFilterInternalNotes()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 30, 14, 40, 0, TimeSpan.Zero));
        await using var db = CreateDbContext();
        var (_, op1, _, locker, comp1, _, res1, _, _) = SeedScenario(db, clock.GetUtcNow());
        var service = new IncidentService(db, clock, new Sha256TokenHashService(), null, Options.Create(new IncidentSlaOptions()));

        var resCreated = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
            "Compartment", "Không mở được ngăn", "Ngăn kẹt", LockerId: locker.Id, LockerCompartmentId: comp1.Id, Category: "CannotOpenCompartment"));
        var guestCreated = await service.CreateGuestIncidentAsync(
            new CreateGuestIncidentRequest(locker.Code, "Other", "Khách báo tủ", "Mô tả sự cố tủ", Category: "Other"), null);

        var resBeforeAck = await service.GetIncidentAsync(res1.Id, nameof(UserRole.Resident), resCreated.Id);
        var guestBeforeAck = await service.GetGuestIncidentByReferenceAsync(guestCreated.ReferenceCode, locker.Code, guestCreated.LookupToken);
        Assert.Equal("Hệ thống đã nhận báo cáo.", Assert.Single(resBeforeAck.Actions, a => a.ActionType == "Created").Notes);
        Assert.Equal("Hệ thống đã nhận báo cáo.", Assert.Single(guestBeforeAck.Timeline, t => t.ActionType == "Created").Notes);

        clock.Advance(TimeSpan.FromMinutes(1));
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), resCreated.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating, Notes: "INTERNAL-ACK-SECRET"));

        clock.Advance(TimeSpan.FromMinutes(45));
        await service.RequestSiteVisitAsync(op1.Id, nameof(UserRole.LockerOperator), resCreated.Id,
            new RequestSiteVisitRequest("INTERNAL-SITE-SECRET"));

        var resAfterSchedule = await service.GetIncidentAsync(res1.Id, nameof(UserRole.Resident), resCreated.Id);
        var ackAction = Assert.Single(resAfterSchedule.Actions, a => a.ActionType == "StatusChanged" && a.ToStatus == IncidentStatus.Investigating);
        var siteAction = Assert.Single(resAfterSchedule.Actions, a => a.ActionType == "SiteVisitRequested");
        Assert.StartsWith("Nhân viên vận hành đã tiếp nhận", ackAction.Notes);
        Assert.DoesNotContain("INTERNAL-ACK-SECRET", ackAction.Notes);
        Assert.DoesNotContain("INTERNAL-SITE-SECRET", siteAction.Notes ?? string.Empty);
        Assert.True(siteAction.CreatedAt > ackAction.CreatedAt);
        Assert.True(ackAction.CreatedAt > resAfterSchedule.CreatedAt);
    }

    [Fact]
    public async Task EscalatedIncident_AllowsAdminAddNoteInAllowedActionsAndService_WhileBlockingOperator_AndClearsActionsWhenResolved()
    {
        await using var db = CreateDbContext();
        var clock = new MutableTimeProvider(BaseNow);
        var (admin, op1, _, locker, comp1, _, res1, _, _) = SeedScenario(db, clock.GetUtcNow());
        var service = new IncidentService(db, clock, new Sha256TokenHashService(), null, Options.Create(new IncidentSlaOptions()));

        var created = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
            "Parcel", "Giao nhầm kiện", "Cần đối soát log mở tủ.", LockerId: locker.Id, LockerCompartmentId: comp1.Id, Category: "ParcelIssue"));

        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), created.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating, Notes: "Đã nhận"));
        var escalated = await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), created.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Escalated, Notes: "Chuyển Admin đối soát camera."));

        var adminView = await service.GetIncidentAsync(admin.Id, nameof(UserRole.Administrator), escalated.Id);
        Assert.NotNull(adminView.AllowedActions);
        Assert.Contains("add_note", adminView.AllowedActions!);
        Assert.Contains("reopen", adminView.AllowedActions!);
        Assert.Contains("resolve", adminView.AllowedActions!);
        Assert.Contains("assign_ticket", adminView.AllowedActions!);

        var opView = await service.GetIncidentAsync(op1.Id, nameof(UserRole.LockerOperator), escalated.Id);
        Assert.NotNull(opView.AllowedActions);
        Assert.Empty(opView.AllowedActions!);
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            service.AddActionAsync(op1.Id, nameof(UserRole.LockerOperator), escalated.Id, new AddIncidentActionRequest("Ghi chú trái phép")));

        var afterAdminNote = await service.AddActionAsync(admin.Id, nameof(UserRole.Administrator), escalated.Id,
            new AddIncidentActionRequest("Admin đã kiểm tra log mở tủ."));
        Assert.Contains(afterAdminNote.Actions, a => a.ActionType == "NoteAdded" && a.Notes == "Admin đã kiểm tra log mở tủ.");
        Assert.Equal(IncidentStatus.Escalated, afterAdminNote.Status);

        var resolved = await service.UpdateStatusAsync(admin.Id, nameof(UserRole.Administrator), escalated.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Resolved, ResolutionSummary: "Đã xử lý hoàn tất."));
        Assert.NotNull(resolved.AllowedActions);
        Assert.Empty(resolved.AllowedActions!);
        var opResolved = await service.GetIncidentAsync(op1.Id, nameof(UserRole.LockerOperator), resolved.Id);
        Assert.NotNull(opResolved.AllowedActions);
        Assert.Empty(opResolved.AllowedActions!);
        await Assert.ThrowsAsync<ConflictException>(() =>
            service.AddActionAsync(admin.Id, nameof(UserRole.Administrator), resolved.Id, new AddIncidentActionRequest("Sau khi đóng")));
    }

    [Fact]
    public async Task GetOperationalIncidents_IncludeResolvedFalseExcludesResolved_WhileDefaultAndExplicitResolvedKeepCompatibility()
    {
        await using var db = CreateDbContext();
        var clock = new MutableTimeProvider(BaseNow);
        var (admin, op1, _, locker, comp1, _, res1, _, _) = SeedScenario(db, clock.GetUtcNow());
        var service = new IncidentService(db, clock, new Sha256TokenHashService(), null, Options.Create(new IncidentSlaOptions()));

        var incOpen = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
            "Other", "Mới", "Chưa nhận", LockerId: locker.Id, Category: "Other"));
        var incInvestigating = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
            "Other", "Đang xử lý", "Đang kiểm tra", LockerId: locker.Id, Category: "Other"));
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incInvestigating.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));

        var incEscalated = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
            "Other", "Chuyển cấp", "Cần Admin", LockerId: locker.Id, Category: "Other"));
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incEscalated.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Escalated, Notes: "Chuyển Admin"));

        var incResolved = await service.CreateResidentIncidentAsync(res1.Id, new CreateIncidentRequest(
            "Other", "Đã xong", "Hoàn tất", LockerId: locker.Id, LockerCompartmentId: comp1.Id, Category: "Other"));
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incResolved.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
        await service.UpdateStatusAsync(op1.Id, nameof(UserRole.LockerOperator), incResolved.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Resolved, ResolutionSummary: "Đã xử lý xong"));

        var openOnly = await service.GetOperationalIncidentsAsync(admin.Id, nameof(UserRole.Administrator), status: null, includeResolved: false);
        Assert.Equal(3, openOnly.Count);
        Assert.DoesNotContain(openOnly, item => item.Status == IncidentStatus.Resolved);
        Assert.Contains(openOnly, item => item.Id == incOpen.Id && item.Status == IncidentStatus.Open);
        Assert.Contains(openOnly, item => item.Id == incInvestigating.Id && item.Status == IncidentStatus.Investigating);
        Assert.Contains(openOnly, item => item.Id == incEscalated.Id && item.Status == IncidentStatus.Escalated);

        var defaultAll = await service.GetOperationalIncidentsAsync(admin.Id, nameof(UserRole.Administrator), status: null);
        Assert.Equal(4, defaultAll.Count);
        Assert.Contains(defaultAll, item => item.Id == incResolved.Id && item.Status == IncidentStatus.Resolved);

        var resolvedOnly = await service.GetOperationalIncidentsAsync(admin.Id, nameof(UserRole.Administrator), status: IncidentStatus.Resolved);
        var resolvedItem = Assert.Single(resolvedOnly);
        Assert.Equal(incResolved.Id, resolvedItem.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OperatorClaimsAutomaticEscalation_ThenOnlyTheOtherSlaMilestoneCanEscalate(bool requiresSiteVisit)
    {
        await using var db = CreateDbContext();
        var clock = new MutableTimeProvider(BaseNow);
        var (admin, op1, op2, locker, _, _, resident, _, _) = SeedScenario(db, BaseNow);
        var settings = Options.Create(new IncidentSlaOptions
        {
            Low = new SlaTargets { AcknowledgeMinutes = 10, ResolveMinutes = 20 },
            Critical = new SlaTargets { AcknowledgeMinutes = 10, ResolveMinutes = 20 }
        });
        var service = new IncidentService(db, clock, new Sha256TokenHashService(), null, settings);
        var sla = new IncidentSlaService(db, settings, clock);
        const string operatorRole = nameof(UserRole.LockerOperator);
        var incident = await service.CreateResidentIncidentAsync(resident.Id, new CreateIncidentRequest(
            requiresSiteVisit ? "Locker" : "Other", "Sự cố quá hạn", "Đang chờ hỗ trợ", LockerId: locker.Id,
            Category: requiresSiteVisit ? "LockerMalfunction" : "Other"));
        Guid? dispatchId = (await service.GetIncidentAsync(op1.Id, operatorRole, incident.Id)).ActiveDispatch?.Id;
        Assert.Equal(requiresSiteVisit, dispatchId.HasValue);

        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(1, (await sla.RunAsync()).Escalated);
        var queue = await service.GetOperationalIncidentsAsync(op1.Id, operatorRole, status: null, awaitingAcknowledgement: true);
        Assert.Equal(IncidentStatus.Escalated, Assert.Single(queue).Status);
        Assert.Equal(queue.Count, (await service.GetOperationalSummaryAsync(op1.Id, operatorRole)).AwaitingAcknowledgement);
        Assert.Empty(await service.GetOperationalIncidentsAsync(op2.Id, operatorRole, status: null, awaitingAcknowledgement: true));
        Assert.Single(db.Notifications.Where(n => n.UserId == admin.Id && n.Type == "IncidentEscalated"));
        if (dispatchId.HasValue)
        {
            Assert.Equal(LockerDispatchStatus.Queued, (await db.LockerDispatches.FindAsync(dispatchId.Value))!.Status);
        }

        var detail = await service.GetIncidentAsync(op1.Id, operatorRole, incident.Id);
        Assert.Equal(new[] { "acknowledge" }, detail.AllowedActions);
        Assert.NotNull(detail.SlaEscalationId);
        var firstClaim = new UpdateIncidentStatusRequest(IncidentStatus.Investigating, ExpectedSlaEscalationId: detail.SlaEscalationId);
        clock.Advance(TimeSpan.FromMinutes(1));
        var claimed = await service.UpdateStatusAsync(op1.Id, operatorRole, incident.Id, firstClaim);
        Assert.Equal(op1.Id, claimed.AssignedOperatorUserId);
        Assert.Equal(dispatchId, claimed.ActiveDispatch?.Id);
        Assert.NotNull(claimed.AcknowledgedAt);
        Assert.Null(claimed.SlaEscalationId);
        Assert.Contains(claimed.Actions, a => a.ActionType == "StatusChanged" && a.ToStatus == IncidentStatus.Escalated);
        Assert.Empty(await service.GetOperationalIncidentsAsync(op1.Id, operatorRole, status: null, awaitingAcknowledgement: true));
        Assert.Equal(IncidentStatus.Investigating,
            (await service.GetIncidentAsync(admin.Id, nameof(UserRole.Administrator), incident.Id)).Status);
        await Assert.ThrowsAsync<ConflictException>(() => service.UpdateStatusAsync(op1.Id, operatorRole, incident.Id, firstClaim));

        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(new IncidentSlaRunResult(1, 0), await sla.RunAsync());
        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(1, (await sla.RunAsync()).Escalated);
        detail = await service.GetIncidentAsync(op1.Id, operatorRole, incident.Id);
        Assert.NotNull(detail.SlaEscalationId);
        Assert.NotEqual(firstClaim.ExpectedSlaEscalationId, detail.SlaEscalationId);
        await Assert.ThrowsAsync<ConflictException>(() => service.UpdateStatusAsync(op1.Id, operatorRole, incident.Id, firstClaim));

        var resumed = await service.UpdateStatusAsync(op1.Id, operatorRole, incident.Id,
            firstClaim with { ExpectedSlaEscalationId = detail.SlaEscalationId });
        Assert.Equal(claimed.AcknowledgedAt, resumed.AcknowledgedAt);
        Assert.Equal(dispatchId, resumed.ActiveDispatch?.Id);
        Assert.Equal(new IncidentSlaRunResult(0, 0), await sla.RunAsync());
        Assert.Equal(2, await db.Notifications.CountAsync(n => n.UserId == admin.Id && n.Type == "IncidentEscalated"));
        await service.AddActionAsync(op1.Id, operatorRole, incident.Id, new AddIncidentActionRequest("Đã kiểm tra"));
        var resolved = await service.UpdateStatusAsync(op1.Id, operatorRole, incident.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Resolved, ResolutionSummary: "Đã xử lý xong"));
        Assert.Equal(IncidentStatus.Resolved, resolved.Status);
        if (dispatchId.HasValue)
        {
            Assert.Equal(LockerDispatchStatus.Cancelled, (await db.LockerDispatches.FindAsync(dispatchId.Value))!.Status);
        }
    }

    [Fact]
    public async Task LegacyAutomaticEscalationIsClaimable_ManualEscalationAndStalePermissionAreNot()
    {
        await using var db = CreateDbContext();
        var clock = new MutableTimeProvider(BaseNow);
        var (admin, op1, op2, locker, _, _, resident, _, _) = SeedScenario(db, BaseNow);
        var settings = Options.Create(new IncidentSlaOptions { Low = new SlaTargets { AcknowledgeMinutes = 10, ResolveMinutes = 20 } });
        var service = new IncidentService(db, clock, new Sha256TokenHashService(), null, settings);
        const string operatorRole = nameof(UserRole.LockerOperator);
        const string adminRole = nameof(UserRole.Administrator);
        var incident = await service.CreateResidentIncidentAsync(resident.Id,
            new CreateIncidentRequest("Other", "Đã quá hạn", "Đang chờ hỗ trợ", LockerId: locker.Id, Category: "Other"));
        db.OperatorAssignments.Add(new OperatorAssignment
        {
            Id = Guid.NewGuid(), LockerId = locker.Id, OperatorUserId = op2.Id, AssignedByUserId = admin.Id, AssignedAt = BaseNow
        });
        await db.SaveChangesAsync();
        await service.UpdateStatusAsync(op1.Id, operatorRole, incident.Id, new UpdateIncidentStatusRequest(IncidentStatus.Investigating));
        clock.Advance(TimeSpan.FromMinutes(21));
        var sla = new IncidentSlaService(db, settings, clock);
        Assert.Equal(1, (await sla.RunAsync()).Escalated);
        var historicalAction = await db.IncidentActions.SingleAsync(a => a.IncidentId == incident.Id && a.ToStatus == IncidentStatus.Escalated);
        historicalAction.ActionType = "StatusChanged";
        historicalAction.Notes = "Legacy text is intentionally unrelated";
        await db.SaveChangesAsync();

        var detail = await service.GetIncidentAsync(op1.Id, operatorRole, incident.Id);
        Assert.Equal(historicalAction.Id, detail.SlaEscalationId);
        var claim = new UpdateIncidentStatusRequest(IncidentStatus.Investigating, ExpectedSlaEscalationId: detail.SlaEscalationId);
        clock.Advance(TimeSpan.FromMinutes(1));
        await service.AssignOperatorAsync(admin.Id, incident.Id, new AssignIncidentOperatorRequest(op2.Id));
        Assert.Null((await service.GetIncidentAsync(op1.Id, operatorRole, incident.Id)).SlaEscalationId);
        await Assert.ThrowsAsync<ConflictException>(() => service.UpdateStatusAsync(op1.Id, operatorRole, incident.Id, claim));
        var assignment = await db.OperatorAssignments.SingleAsync(a => a.OperatorUserId == op1.Id);
        assignment.RevokedAt = clock.GetUtcNow();
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<NotFoundException>(() => service.UpdateStatusAsync(op1.Id, operatorRole, incident.Id, claim));

        var resumed = await service.UpdateStatusAsync(op2.Id, operatorRole, incident.Id, claim);
        Assert.Equal(BaseNow, resumed.AcknowledgedAt);
        Assert.Equal(new IncidentSlaRunResult(0, 0), await sla.RunAsync());
        clock.Advance(TimeSpan.FromMinutes(1));
        await service.UpdateStatusAsync(admin.Id, adminRole, incident.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Escalated, Notes: "Cần Admin kiểm tra"));
        Assert.Null((await service.GetIncidentAsync(op2.Id, operatorRole, incident.Id)).SlaEscalationId);
        Assert.Empty(await service.GetOperationalIncidentsAsync(op2.Id, operatorRole, status: null, awaitingAcknowledgement: true));
        await Assert.ThrowsAsync<ConflictException>(() => service.UpdateStatusAsync(op2.Id, operatorRole, incident.Id, claim));
        await Assert.ThrowsAsync<ForbiddenException>(() => service.UpdateStatusAsync(op2.Id, operatorRole, incident.Id,
            new UpdateIncidentStatusRequest(IncidentStatus.Resolved, ResolutionSummary: "Không có quyền")));
    }

    [Fact]
    public async Task OperatorSlaQueue_UsesWriteOrderWhenAssignmentsShareTheSlaClockTime()
    {
        await using var db = CreateDbContext();
        var clock = new MutableTimeProvider(BaseNow);
        var (admin, op1, op2, locker, _, _, resident, _, _) = SeedScenario(db, BaseNow);
        db.OperatorAssignments.Add(new OperatorAssignment
        {
            Id = Guid.NewGuid(), LockerId = locker.Id, OperatorUserId = op2.Id, AssignedByUserId = admin.Id, AssignedAt = BaseNow
        });
        await db.SaveChangesAsync();
        var settings = Options.Create(new IncidentSlaOptions());
        var service = new IncidentService(db, clock, new Sha256TokenHashService(), null, settings);
        const string opRole = nameof(UserRole.LockerOperator);
        var incident = await service.CreateResidentIncidentAsync(resident.Id,
            new CreateIncidentRequest("Other", "Trình tự phân công", "Kiểm tra SLA", LockerId: locker.Id, Category: "Other"));
        clock.Advance(TimeSpan.FromHours(9));
        await service.AssignOperatorAsync(admin.Id, incident.Id, new AssignIncidentOperatorRequest(op1.Id));
        Assert.Equal(1, (await new IncidentSlaService(db, settings, clock).RunAsync()).Escalated);

        var queue = await service.GetOperationalIncidentsAsync(op2.Id, opRole, status: null, awaitingAcknowledgement: true);
        Assert.Equal(incident.Id, Assert.Single(queue).Id);
        Assert.Equal(1, (await service.GetOperationalSummaryAsync(op2.Id, opRole)).AwaitingAcknowledgement);
        var detail = await service.GetIncidentAsync(op2.Id, opRole, incident.Id);
        Assert.NotNull(detail.SlaEscalationId);

        await service.AssignOperatorAsync(admin.Id, incident.Id, new AssignIncidentOperatorRequest(op1.Id));
        Assert.Empty(await service.GetOperationalIncidentsAsync(op2.Id, opRole, status: null, awaitingAcknowledgement: true));
        Assert.Equal(0, (await service.GetOperationalSummaryAsync(op2.Id, opRole)).AwaitingAcknowledgement);
        var staleClaim = new UpdateIncidentStatusRequest(IncidentStatus.Investigating,
            ExpectedSlaEscalationId: detail.SlaEscalationId);
        await Assert.ThrowsAsync<ConflictException>(() => service.UpdateStatusAsync(op2.Id, opRole, incident.Id, staleClaim));
    }

    [Fact]
    public async Task PostgreSqlConcurrentAdminAndOperatorAcceptance_RecordsOneTransition()
    {
        string? connection = Environment.GetEnvironmentVariable("BOXORA_TEST_PG_CONNECTION");
        if (string.IsNullOrWhiteSpace(connection))
        {
            return;
        }

        var dbOptions = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connection).Options;
        await using var setup = new ApplicationDbContext(dbOptions);
        await setup.Database.MigrateAsync();
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var (admin, op, _, locker, _, _, resident, _, _) = SeedScenario(setup, clock.GetUtcNow());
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

    private sealed class LockDelayTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        private int _calls;
        private int? _advanceAtCall;
        private TimeSpan _pendingDelta;

        public void ResetCallCounter()
        {
            _calls = 0;
            _advanceAtCall = null;
            _pendingDelta = TimeSpan.Zero;
        }

        public void AdvanceOnNthCall(int nthCall, TimeSpan delta)
        {
            _calls = 0;
            _advanceAtCall = nthCall;
            _pendingDelta = delta;
        }

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);

        public override DateTimeOffset GetUtcNow()
        {
            _calls++;
            if (_advanceAtCall.HasValue && _calls == _advanceAtCall.Value)
            {
                _now = _now.Add(_pendingDelta);
                _advanceAtCall = null;
            }
            return _now;
        }
    }

    private sealed class RecordingRealtimeNotifier : IOperationsRealtimeNotifier
    {
        public List<RealtimeEvent> Events { get; } = [];
        public Task PublishToUserAsync(Guid userId, RealtimeEvent message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishToLockerAsync(Guid lockerId, RealtimeEvent message, CancellationToken cancellationToken = default)
        {
            Events.Add(message);
            return Task.CompletedTask;
        }
    }

    private sealed class NoopPushNotificationService : IPushNotificationService
    {
        public Guid EnqueueDeliveryApprovalRequest(Guid residentUserId, Guid deliveryRequestId, string lockerCode) => Guid.NewGuid();
        public Guid EnqueueReturnNotification(Guid residentUserId, Guid returnRequestId, string type, string title, string message) => Guid.NewGuid();
        public Task TrySendAsync(Guid notificationId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<int> RetryPendingDeliveryApprovalNotificationsAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Guid EnqueueParcelTransferred(Guid residentUserId, Guid deliveryRequestId, Guid parcelId, string collectionAddress) => Guid.NewGuid();
        public Guid EnqueueParcelStored(Guid residentUserId, Guid deliveryRequestId, Guid parcelId, string lockerCode, string compartmentCode) => Guid.NewGuid();
        public Guid EnqueueParcelPickupReminder(Guid residentUserId, Guid deliveryRequestId, Guid parcelId, string lockerCode, int daysUntilTransfer, bool isOverdue) => Guid.NewGuid();
    }

    private sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class FailingLockerAccessService : ILockerAccessService
    {
        public Task<OpenLockerResponse> OpenAsync(OpenLockerRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpenLockerResponse(
                Guid.NewGuid(),
                request.LockerId,
                request.LockerCompartmentId,
                "DEV-01",
                1,
                LockerAccessResult.Failed,
                "Compartment stuck",
                BaseNow));
    }
}
