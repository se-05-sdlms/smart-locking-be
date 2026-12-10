using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using smart_locking_be.Application.DTOs.Notifications;
using smart_locking_be.Application.Interfaces.Services;
using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure.Persistence;
using smart_locking_be.Infrastructure.Services;

namespace smart_locking_be.API.Controllers;

/// <summary>
/// API phục vụ giao diện mô phỏng đóng/mở tủ khi thuyết trình (dữ liệu thực trên PostgreSQL).
/// Chỉ hoạt động ở môi trường Development local.
/// </summary>
[ApiController]
[Route("api/demo/locker-simulator")]
[AllowAnonymous]
public sealed class DemoLockerSimulatorController(
    ApplicationDbContext dbContext,
    LockerConnectionMonitor connectionMonitor,
    IOperationsRealtimeNotifier realtimeNotifier,
    IHostEnvironment environment) : ControllerBase
{
    private static readonly Guid DemoLockerAId = Guid.Parse("d0000000-0000-0000-0000-000000000001");
    private static readonly Guid DemoLockerBId = Guid.Parse("d0000000-0000-0000-0000-000000000002");
    private static readonly Guid SeededParcel1Id = Guid.Parse("d5000000-0000-0000-0000-000000000001");
    private static readonly Guid SeededParcel2Id = Guid.Parse("d5000000-0000-0000-0000-000000000002");
    private static readonly Guid DemoResident1Id = Guid.Parse("d3000000-0000-0000-0000-000000000001");
    private static readonly Guid DemoResident2Id = Guid.Parse("d3000000-0000-0000-0000-000000000002");

    private static readonly int[] RelayGpios = [23, 22, 21, 19];
    private static readonly int[] SensorGpios = [32, 33, 25, 26];

    private IActionResult? GuardDevelopmentOnly() =>
        environment.IsDevelopment() ? null : NotFound();

    private static (int RelayGpio, int SensorGpio) GpioForChannel(int channel)
    {
        int idx = Math.Clamp(channel - 1, 0, RelayGpios.Length - 1);
        return (RelayGpios[idx], SensorGpios[idx]);
    }

    [HttpGet("lockers")]
    public async Task<IActionResult> GetLockers(CancellationToken cancellationToken)
    {
        if (GuardDevelopmentOnly() is { } denied) return denied;

        List<Locker> lockers = await dbContext.Lockers
            .AsNoTracking()
            .Include(l => l.Compartments)
            .Where(l => l.OperationalStatus != LockerOperationalStatus.Inactive)
            .OrderByDescending(l => l.Id == DemoLockerAId || l.Id == DemoLockerBId)
            .ThenBy(l => l.Code)
            .ToListAsync(cancellationToken);

        List<Guid> compartmentIds = lockers
            .SelectMany(l => l.Compartments.Select(c => c.Id))
            .ToList();

        var activeParcels = await dbContext.Parcels
            .AsNoTracking()
            .Include(p => p.DeliveryRequest)
                .ThenInclude(dr => dr.ResidentProfile)
            .Where(p =>
                (p.Status == ParcelStatus.Stored || p.Status == ParcelStatus.Overdue) &&
                p.DeliveryRequest.AllocatedCompartmentId.HasValue &&
                compartmentIds.Contains(p.DeliveryRequest.AllocatedCompartmentId.Value))
            .OrderByDescending(p => p.StoredAt)
            .ToListAsync(cancellationToken);

        var parcelByCompartment = activeParcels
            .GroupBy(p => p.DeliveryRequest.AllocatedCompartmentId!.Value)
            .ToDictionary(g => g.Key, g => g.First());

        var result = lockers.Select(locker => new DemoLockerDto(
            locker.Id,
            locker.Code,
            locker.DeviceIdentifier,
            locker.Address,
            locker.RecoveryAddress,
            locker.OperationalStatus.ToString(),
            locker.ConnectionStatus.ToString(),
            locker.LastSeenAt,
            locker.Id == DemoLockerAId || locker.Id == DemoLockerBId,
            locker.Compartments
                .OrderBy(c => c.HardwareChannel)
                .Select(comp =>
                {
                    parcelByCompartment.TryGetValue(comp.Id, out Parcel? parcel);
                    var (relayGpio, sensorGpio) = GpioForChannel(comp.HardwareChannel);
                    return new DemoCompartmentDto(
                        comp.Id,
                        comp.Code,
                        comp.HardwareCode,
                        comp.HardwareChannel,
                        relayGpio,
                        sensorGpio,
                        comp.OperationalStatus.ToString(),
                        comp.DoorStatus.ToString(),
                        comp.DoorStatusObservedAt,
                        parcel is not null,
                        parcel?.ParcelCode,
                        parcel?.DeliveryRequest.ResidentProfile?.FullName,
                        parcel?.DeliveryRequest.RecipientPhoneSnapshot,
                        comp.UpdatedAt);
                })
                .ToList()))
            .ToList();

        return Ok(result);
    }

    [HttpGet("lockers/{lockerId:guid}/events")]
    public async Task<IActionResult> GetEvents(
        Guid lockerId,
        [FromQuery] int limit = 40,
        CancellationToken cancellationToken = default)
    {
        if (GuardDevelopmentOnly() is { } denied) return denied;

        int take = Math.Clamp(limit, 1, 100);
        var events = await dbContext.LockerEvents
            .AsNoTracking()
            .Include(e => e.LockerCompartment)
            .Where(e => e.LockerId == lockerId)
            .OrderByDescending(e => e.OccurredAt)
            .Take(take)
            .Select(e => new DemoLockerEventDto(
                e.Id,
                e.LockerId,
                e.LockerCompartmentId,
                e.LockerCompartment != null ? e.LockerCompartment.Code : null,
                e.EventType.ToString(),
                e.Severity.ToString(),
                e.PreviousValue,
                e.NewValue,
                e.Reason,
                e.Details,
                e.OccurredAt,
                e.ReceivedAt))
            .ToListAsync(cancellationToken);

        return Ok(events);
    }

    [HttpPost("lockers/{lockerId:guid}/compartments/{compartmentId:guid}/unlock")]
    public async Task<IActionResult> UnlockCompartment(
        Guid lockerId,
        Guid compartmentId,
        [FromBody] DemoUnlockRequest? request,
        CancellationToken cancellationToken)
    {
        if (GuardDevelopmentOnly() is { } denied) return denied;

        Locker? locker = await dbContext.Lockers
            .Include(l => l.Compartments)
            .FirstOrDefaultAsync(l => l.Id == lockerId, cancellationToken);
        if (locker is null) return NotFound(new { message = "Không tìm thấy tủ locker trong PostgreSQL." });

        LockerCompartment? compartment = locker.Compartments.FirstOrDefault(c => c.Id == compartmentId);
        if (compartment is null) return NotFound(new { message = "Không tìm thấy ngăn tủ." });

        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (locker.ConnectionStatus != LockerConnectionStatus.Online)
        {
            dbContext.LockerEvents.Add(new LockerEvent
            {
                Id = Guid.NewGuid(),
                LockerId = locker.Id,
                LockerCompartmentId = compartment.Id,
                EventType = LockerEventType.DeviceAlert,
                Severity = LockerEventSeverity.Warning,
                Reason = $"Từ chối mở ngăn {compartment.Code}: Tủ đang Offline (HTTP 409)",
                Details = $"POST /api/demo/locker-simulator/.../unlock -> 409 locker/offline ({locker.DeviceIdentifier})",
                OccurredAt = now,
                ReceivedAt = now
            });
            await dbContext.SaveChangesAsync(cancellationToken);

            return Conflict(new
            {
                errorCode = "locker/offline",
                message = $"Tủ {locker.Code} ({locker.DeviceIdentifier}) đang mất kết nối. Mọi lệnh mở từ xa bị chặn (HTTP 409)."
            });
        }

        string scenario = (request?.Scenario ?? "hardware").Trim().ToLowerInvariant();
        Parcel? activeParcel = await dbContext.Parcels
            .Include(p => p.DeliveryRequest)
            .FirstOrDefaultAsync(p =>
                (p.Status == ParcelStatus.Stored || p.Status == ParcelStatus.Overdue) &&
                p.DeliveryRequest.AllocatedCompartmentId == compartment.Id, cancellationToken);

        if (scenario == "dropoff" && activeParcel is not null)
        {
            return Conflict(new
            {
                errorCode = "compartment/occupied",
                message = $"Ngăn {compartment.Code} đang có kiện {activeParcel.ParcelCode}, hãy chọn ngăn trống."
            });
        }

        if (scenario == "pickup" && activeParcel is null)
        {
            return Conflict(new
            {
                errorCode = "compartment/empty",
                message = $"Ngăn {compartment.Code} đang trống, không có kiện hàng để lấy."
            });
        }

        var (relayGpio, sensorGpio) = GpioForChannel(compartment.HardwareChannel);
        string scenarioLabel = scenario switch
        {
            "dropoff" => "Shipper gửi hàng",
            "pickup" => $"Cư dân lấy kiện {activeParcel?.ParcelCode}",
            _ => "Test kích relay trực tiếp"
        };

        locker.LastSeenAt = now;
        locker.UpdatedAt = now;
        dbContext.LockerEvents.Add(new LockerEvent
        {
            Id = Guid.NewGuid(),
            LockerId = locker.Id,
            LockerCompartmentId = compartment.Id,
            EventType = LockerEventType.OperationalStatusChanged,
            PreviousValue = compartment.DoorStatus.ToString(),
            NewValue = "UNLOCK_COMMAND_SENT",
            Severity = LockerEventSeverity.Info,
            Reason = $"{scenarioLabel} · Kích Relay GPIO {relayGpio} (2.0s esp_timer)",
            Details = $"lockers/{locker.DeviceIdentifier}/doors/{compartment.HardwareChannel} -> OPEN",
            OccurredAt = now,
            ReceivedAt = now
        });

        await dbContext.SaveChangesAsync(cancellationToken);

        return Ok(new DemoUnlockResponse(
            locker.Id,
            compartment.Id,
            compartment.Code,
            compartment.HardwareChannel,
            relayGpio,
            sensorGpio,
            2000,
            $"lockers/{locker.DeviceIdentifier}/doors/{compartment.HardwareChannel}",
            "OPEN",
            now));
    }

    [HttpPost("lockers/{lockerId:guid}/compartments/{compartmentId:guid}/door-sensor")]
    public async Task<IActionResult> UpdateDoorSensor(
        Guid lockerId,
        Guid compartmentId,
        [FromBody] DemoDoorSensorRequest request,
        CancellationToken cancellationToken)
    {
        if (GuardDevelopmentOnly() is { } denied) return denied;

        if (!Enum.TryParse<DoorStatus>(request.DoorStatus, ignoreCase: true, out DoorStatus targetDoor) ||
            targetDoor == DoorStatus.Unknown)
        {
            return BadRequest(new { message = "doorStatus phải là 'Open' hoặc 'Closed'." });
        }

        Locker? locker = await dbContext.Lockers
            .Include(l => l.Compartments)
            .FirstOrDefaultAsync(l => l.Id == lockerId, cancellationToken);
        if (locker is null) return NotFound(new { message = "Không tìm thấy tủ locker." });

        LockerCompartment? compartment = locker.Compartments.FirstOrDefault(c => c.Id == compartmentId);
        if (compartment is null) return NotFound(new { message = "Không tìm thấy ngăn tủ." });

        DateTimeOffset now = DateTimeOffset.UtcNow;
        DoorStatus previous = compartment.DoorStatus;
        var (_, sensorGpio) = GpioForChannel(compartment.HardwareChannel);
        string mqttPayload = targetDoor == DoorStatus.Open ? "OPEN" : "CLOSED";

        compartment.DoorStatus = targetDoor;
        compartment.DoorStatusObservedAt = now;
        compartment.UpdatedAt = now;

        if (locker.ConnectionStatus == LockerConnectionStatus.Online)
        {
            locker.LastSeenAt = now;
            locker.UpdatedAt = now;
        }

        string? flowSummary = null;
        string? affectedParcelCode = null;
        string scenario = (request.Scenario ?? "hardware").Trim().ToLowerInvariant();

        if (previous == DoorStatus.Open && targetDoor == DoorStatus.Closed)
        {
            if (scenario == "dropoff")
            {
                bool alreadyOccupied = await dbContext.Parcels.AnyAsync(p =>
                    (p.Status == ParcelStatus.Stored || p.Status == ParcelStatus.Overdue) &&
                    p.DeliveryRequest.AllocatedCompartmentId == compartment.Id, cancellationToken);

                if (!alreadyOccupied)
                {
                    Guid? policyId = await dbContext.SystemPolicies
                        .OrderByDescending(p => p.IsActive)
                        .ThenByDescending(p => p.CreatedAt)
                        .Select(p => (Guid?)p.Id)
                        .FirstOrDefaultAsync(cancellationToken);

                    if (policyId.HasValue)
                    {
                        Guid residentProfileId = await dbContext.ResidentProfiles
                            .OrderByDescending(r => r.Id == DemoResident1Id || r.Id == DemoResident2Id)
                            .Select(r => r.Id)
                            .FirstOrDefaultAsync(cancellationToken);

                        string parcelCode = $"BOX-DEMO-{Random.Shared.Next(1000, 9999)}";
                        var delivery = new DeliveryRequest
                        {
                            Id = Guid.NewGuid(),
                            ResidentProfileId = residentProfileId == Guid.Empty ? null : residentProfileId,
                            LockerId = locker.Id,
                            SystemPolicyId = policyId.Value,
                            AllocatedCompartmentId = compartment.Id,
                            GuestSessionTokenHash = $"demo_{Guid.NewGuid():N}",
                            RecipientPhoneSnapshot = "0909888001",
                            ApprovalModeSnapshot = DeliveryApprovalMode.Auto,
                            Status = DeliveryRequestStatus.Deposited,
                            LastActivityAt = now,
                            SessionExpiresAt = now.AddMinutes(30),
                            AllocatedAt = now.AddSeconds(-4),
                            CreatedAt = now.AddSeconds(-5),
                            UpdatedAt = now
                        };

                        var parcel = new Parcel
                        {
                            Id = Guid.NewGuid(),
                            DeliveryRequestId = delivery.Id,
                            ParcelCode = parcelCode,
                            Status = ParcelStatus.Stored,
                            StoredAt = now,
                            PickupDueAt = now.AddHours(24),
                            MaxStorageUntil = now.AddHours(48),
                            CreatedAt = now,
                            UpdatedAt = now
                        };

                        dbContext.DeliveryRequests.Add(delivery);
                        dbContext.Parcels.Add(parcel);
                        affectedParcelCode = parcelCode;
                        flowSummary = $"Hoàn tất gửi kiện {parcelCode} vào PostgreSQL · Ngăn {compartment.Code}";
                    }
                }
            }
            else if (scenario == "pickup")
            {
                Parcel? stored = await dbContext.Parcels
                    .Include(p => p.DeliveryRequest)
                    .FirstOrDefaultAsync(p =>
                        (p.Status == ParcelStatus.Stored || p.Status == ParcelStatus.Overdue) &&
                        p.DeliveryRequest.AllocatedCompartmentId == compartment.Id, cancellationToken);

                if (stored is not null)
                {
                    stored.Status = ParcelStatus.Retrieved;
                    stored.RetrievedAt = now;
                    stored.UpdatedAt = now;
                    affectedParcelCode = stored.ParcelCode;
                    flowSummary = $"Hoàn tất lấy kiện {stored.ParcelCode} trên PostgreSQL · Giải phóng ngăn {compartment.Code}";
                }
            }
        }

        string reason = flowSummary ?? request.Reason ??
            (targetDoor == DoorStatus.Open
                ? $"Cảm biến cửa {compartment.Code} (GPIO {sensorGpio}) chuyển HIGH (OPEN)"
                : $"Cảm biến cửa {compartment.Code} (GPIO {sensorGpio}) chuyển LOW (CLOSED)");

        dbContext.LockerEvents.Add(new LockerEvent
        {
            Id = Guid.NewGuid(),
            LockerId = locker.Id,
            LockerCompartmentId = compartment.Id,
            EventType = LockerEventType.DoorChanged,
            PreviousValue = previous.ToString(),
            NewValue = targetDoor.ToString(),
            Severity = LockerEventSeverity.Info,
            Reason = reason,
            Details = $"lockers/{locker.DeviceIdentifier}/doors/{compartment.HardwareChannel}/status -> {mqttPayload} (debounce 50ms)",
            OccurredAt = now,
            ReceivedAt = now
        });

        await dbContext.SaveChangesAsync(cancellationToken);

        await realtimeNotifier.PublishToLockerAsync(
            locker.Id,
            new RealtimeEvent("LockerDoorChanged", compartment.Id, locker.Id, targetDoor.ToString(), compartment.Code, now),
            cancellationToken);

        return Ok(new DemoDoorSensorResponse(
            locker.Id,
            compartment.Id,
            compartment.Code,
            previous.ToString(),
            targetDoor.ToString(),
            affectedParcelCode,
            flowSummary,
            now));
    }

    [HttpPost("lockers/{lockerId:guid}/connection")]
    public async Task<IActionResult> UpdateConnection(
        Guid lockerId,
        [FromBody] DemoConnectionRequest request,
        CancellationToken cancellationToken)
    {
        if (GuardDevelopmentOnly() is { } denied) return denied;

        if (!Enum.TryParse<LockerConnectionStatus>(request.Status, ignoreCase: true, out LockerConnectionStatus status) ||
            status == LockerConnectionStatus.Unknown)
        {
            return BadRequest(new { message = "status phải là 'Online' hoặc 'Offline'." });
        }

        Locker? locker = await dbContext.Lockers.FirstOrDefaultAsync(l => l.Id == lockerId, cancellationToken);
        if (locker is null) return NotFound(new { message = "Không tìm thấy tủ locker." });

        await connectionMonitor.RecordSignalAsync(locker.DeviceIdentifier, status, cancellationToken);
        return Ok(new { lockerId = locker.Id, deviceIdentifier = locker.DeviceIdentifier, connectionStatus = status.ToString(), updatedAt = DateTimeOffset.UtcNow });
    }

    [HttpPost("lockers/{lockerId:guid}/heartbeat")]
    public async Task<IActionResult> SendHeartbeat(Guid lockerId, CancellationToken cancellationToken)
    {
        if (GuardDevelopmentOnly() is { } denied) return denied;

        Locker? locker = await dbContext.Lockers.FirstOrDefaultAsync(l => l.Id == lockerId, cancellationToken);
        if (locker is null) return NotFound(new { message = "Không tìm thấy tủ locker." });

        if (locker.ConnectionStatus == LockerConnectionStatus.Offline)
        {
            return Ok(new { lockerId = locker.Id, connectionStatus = "Offline", skipped = true });
        }

        await connectionMonitor.RecordSignalAsync(locker.DeviceIdentifier, LockerConnectionStatus.Online, cancellationToken);
        return Ok(new { lockerId = locker.Id, connectionStatus = "Online", lastSeenAt = DateTimeOffset.UtcNow });
    }

    [HttpPost("lockers/{lockerId:guid}/alert")]
    public async Task<IActionResult> RaiseAlert(
        Guid lockerId,
        [FromBody] DemoAlertRequest request,
        CancellationToken cancellationToken)
    {
        if (GuardDevelopmentOnly() is { } denied) return denied;

        Locker? locker = await dbContext.Lockers.FirstOrDefaultAsync(l => l.Id == lockerId, cancellationToken);
        if (locker is null) return NotFound(new { message = "Không tìm thấy tủ locker." });

        DateTimeOffset now = DateTimeOffset.UtcNow;
        string msg = string.IsNullOrWhiteSpace(request.Message) ? "Cảnh báo cửa mở quá lâu" : request.Message.Trim();

        dbContext.LockerEvents.Add(new LockerEvent
        {
            Id = Guid.NewGuid(),
            LockerId = locker.Id,
            LockerCompartmentId = request.CompartmentId,
            EventType = LockerEventType.DeviceAlert,
            Severity = LockerEventSeverity.Warning,
            Reason = msg,
            Details = $"lockers/{locker.DeviceIdentifier}/alerts -> {msg}",
            OccurredAt = now,
            ReceivedAt = now
        });
        await dbContext.SaveChangesAsync(cancellationToken);

        await realtimeNotifier.PublishToLockerAsync(
            locker.Id,
            new RealtimeEvent("LockerDeviceAlert", request.CompartmentId ?? locker.Id, locker.Id, "Warning", msg, now),
            cancellationToken);

        return Ok(new { ok = true, occurredAt = now });
    }

    [HttpPost("lockers/{lockerId:guid}/reset")]
    public async Task<IActionResult> ResetLocker(Guid lockerId, CancellationToken cancellationToken)
    {
        if (GuardDevelopmentOnly() is { } denied) return denied;

        Locker? locker = await dbContext.Lockers
            .Include(l => l.Compartments)
            .FirstOrDefaultAsync(l => l.Id == lockerId, cancellationToken);
        if (locker is null) return NotFound(new { message = "Không tìm thấy tủ locker." });

        DateTimeOffset now = DateTimeOffset.UtcNow;
        locker.ConnectionStatus = LockerConnectionStatus.Online;
        locker.LastSeenAt = now;
        locker.UpdatedAt = now;

        foreach (LockerCompartment comp in locker.Compartments)
        {
            comp.DoorStatus = DoorStatus.Closed;
            comp.DoorStatusObservedAt = now;
            comp.UpdatedAt = now;
        }

        // Khôi phục dữ liệu kiện hàng demo gốc trong PostgreSQL nếu đang reset DEMO-A hoặc DEMO-B
        if (locker.Id == DemoLockerAId || locker.Id == DemoLockerBId)
        {
            List<Guid> compIds = locker.Compartments.Select(c => c.Id).ToList();
            List<Parcel> demoParcels = await dbContext.Parcels
                .Include(p => p.DeliveryRequest)
                .Where(p => p.DeliveryRequest.AllocatedCompartmentId.HasValue &&
                            compIds.Contains(p.DeliveryRequest.AllocatedCompartmentId.Value))
                .ToListAsync(cancellationToken);

            foreach (Parcel parcel in demoParcels)
            {
                if (parcel.Id == SeededParcel1Id || parcel.Id == SeededParcel2Id)
                {
                    parcel.Status = ParcelStatus.Stored;
                    parcel.RetrievedAt = null;
                    parcel.RemovedAt = null;
                    parcel.UpdatedAt = now;
                }
                else if (parcel.ParcelCode.StartsWith("BOX-DEMO-", StringComparison.OrdinalIgnoreCase))
                {
                    parcel.Status = ParcelStatus.Removed;
                    parcel.RemovedAt = now;
                    parcel.RemovalReason = "Demo reset";
                    parcel.UpdatedAt = now;
                }
            }
        }

        dbContext.LockerEvents.Add(new LockerEvent
        {
            Id = Guid.NewGuid(),
            LockerId = locker.Id,
            EventType = LockerEventType.OperationalStatusChanged,
            NewValue = "RESET_OK",
            Severity = LockerEventSeverity.Info,
            Reason = "Đặt lại toàn bộ trạng thái cửa & dữ liệu demo về mặc định trên PostgreSQL",
            Details = $"lockers/{locker.DeviceIdentifier}/status -> online (all doors CLOSED)",
            OccurredAt = now,
            ReceivedAt = now
        });

        await dbContext.SaveChangesAsync(cancellationToken);

        await realtimeNotifier.PublishToLockerAsync(
            locker.Id,
            new RealtimeEvent("LockerConnectionChanged", locker.Id, locker.Id, "Online", locker.Code, now),
            cancellationToken);

        return Ok(new { ok = true, lockerId = locker.Id, resetAt = now });
    }
}

public sealed record DemoLockerDto(
    Guid Id,
    string Code,
    string DeviceIdentifier,
    string Address,
    string RecoveryAddress,
    string OperationalStatus,
    string ConnectionStatus,
    DateTimeOffset? LastSeenAt,
    bool IsDemoSeeded,
    List<DemoCompartmentDto> Compartments);

public sealed record DemoCompartmentDto(
    Guid Id,
    string Code,
    string HardwareCode,
    int HardwareChannel,
    int RelayGpio,
    int SensorGpio,
    string OperationalStatus,
    string DoorStatus,
    DateTimeOffset? DoorStatusObservedAt,
    bool IsOccupied,
    string? ParcelCode,
    string? ResidentName,
    string? RecipientPhone,
    DateTimeOffset UpdatedAt);

public sealed record DemoLockerEventDto(
    Guid Id,
    Guid LockerId,
    Guid? LockerCompartmentId,
    string? CompartmentCode,
    string EventType,
    string Severity,
    string? PreviousValue,
    string? NewValue,
    string? Reason,
    string? Details,
    DateTimeOffset OccurredAt,
    DateTimeOffset ReceivedAt);

public sealed record DemoUnlockRequest(string? Scenario);

public sealed record DemoUnlockResponse(
    Guid LockerId,
    Guid CompartmentId,
    string CompartmentCode,
    int HardwareChannel,
    int RelayGpio,
    int SensorGpio,
    int RelayPulseMs,
    string MqttTopic,
    string MqttPayload,
    DateTimeOffset OccurredAt);

public sealed record DemoDoorSensorRequest(string DoorStatus, string? Scenario, string? Reason);

public sealed record DemoDoorSensorResponse(
    Guid LockerId,
    Guid CompartmentId,
    string CompartmentCode,
    string PreviousDoorStatus,
    string NewDoorStatus,
    string? AffectedParcelCode,
    string? FlowSummary,
    DateTimeOffset OccurredAt);

public sealed record DemoConnectionRequest(string Status);

public sealed record DemoAlertRequest(Guid? CompartmentId, string Message);
