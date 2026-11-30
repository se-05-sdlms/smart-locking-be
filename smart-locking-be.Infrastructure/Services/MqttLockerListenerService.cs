using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Protocol;
using System.Collections.Concurrent;
using System.Text.Json;
using smart_locking_be.Application.DTOs.Notifications;
using smart_locking_be.Application.Interfaces.Services;
using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure.Persistence;

namespace smart_locking_be.Infrastructure.Services;

public sealed class MqttLockerListenerService(
    IConfiguration configuration,
    IServiceScopeFactory serviceScopeFactory,
    ILogger<MqttLockerListenerService> logger) : BackgroundService, ILockerDoorStatusHandler
{
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> InMemoryLockerGates = new();
    private IMqttClient? _mqttClient;

    public Task HandleDoorStatusAsync(
        string deviceIdentifier,
        int hardwareChannel,
        string status,
        CancellationToken cancellationToken = default) =>
        HandleMessageAsync($"lockers/{deviceIdentifier}/doors/{hardwareChannel}/status", status, cancellationToken);

    public async Task<SimulatedCloseResult> SimulateDeliveryCloseAsync(
        Guid deliveryRequestId,
        string guestSessionTokenHash,
        string allowedLockerCode,
        CancellationToken cancellationToken = default)
    {
        Guid lockerId;
        using (var readScope = serviceScopeFactory.CreateScope())
        {
            var readDb = readScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            DeliveryRequest preCheck = await readDb.DeliveryRequests
                .AsNoTracking()
                .Include(item => item.Locker)
                .Include(item => item.AllocatedCompartment)
                .SingleOrDefaultAsync(item => item.Id == deliveryRequestId, cancellationToken)
                ?? throw new NotFoundException(DeliveryErrorCodes.NotFound, "Delivery request not found.");

            ValidateSimulationTarget(preCheck, guestSessionTokenHash, allowedLockerCode);

            if (preCheck.Status == DeliveryRequestStatus.Deposited)
            {
                return await BuildDepositedReadOnlyResultAsync(readDb, preCheck, cancellationToken);
            }

            lockerId = preCheck.LockerId;
        }

        using var scope = serviceScopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        SemaphoreSlim? inMemoryGate = dbContext.Database.IsRelational()
            ? null
            : InMemoryLockerGates.GetOrAdd(lockerId, _ => new SemaphoreSlim(1, 1));
        if (inMemoryGate is not null)
        {
            await inMemoryGate.WaitAsync(cancellationToken);
        }

        try
        {
            await using var tx = dbContext.Database.IsRelational() && dbContext.Database.CurrentTransaction is null
                ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
                : null;
            if (dbContext.Database.IsRelational())
            {
                await LockerAvailability.LockScopeAsync(dbContext, lockerId, cancellationToken);
            }

            DeliveryRequest deliveryRequest = await dbContext.DeliveryRequests
                .Include(item => item.Locker)
                .Include(item => item.SystemPolicy)
                .Include(item => item.AllocatedCompartment)
                .SingleOrDefaultAsync(item => item.Id == deliveryRequestId, cancellationToken)
                ?? throw new NotFoundException(DeliveryErrorCodes.NotFound, "Delivery request not found.");

            ValidateSimulationTarget(deliveryRequest, guestSessionTokenHash, allowedLockerCode);

            if (deliveryRequest.Status == DeliveryRequestStatus.Deposited)
            {
                if (tx is not null) await tx.CommitAsync(cancellationToken);
                return await BuildDepositedReadOnlyResultAsync(dbContext, deliveryRequest, cancellationToken);
            }

            if (deliveryRequest.Status != DeliveryRequestStatus.Allocated || !deliveryRequest.AllocatedCompartmentId.HasValue)
            {
                throw new ConflictException(
                    DeliveryErrorCodes.InvalidState,
                    $"Delivery request cannot simulate door close in state {deliveryRequest.Status}.");
            }

            LockerCompartment compartment = await dbContext.LockerCompartments
                .SingleOrDefaultAsync(
                    item => item.Id == deliveryRequest.AllocatedCompartmentId.Value &&
                            item.LockerId == deliveryRequest.LockerId,
                    cancellationToken)
                ?? throw new ConflictException(
                    DeliveryErrorCodes.InvalidState,
                    "Allocated compartment was not found for this locker.");

            LockerAccessEvent? sessionUnlock = await dbContext.LockerAccessEvents
                .AsNoTracking()
                .Where(item => item.DeliveryRequestId == deliveryRequest.Id &&
                               item.LockerCompartmentId == compartment.Id &&
                               item.AccessType == LockerAccessType.ShipperDropOff &&
                               item.Result == LockerAccessResult.Succeeded)
                .OrderByDescending(item => item.OccurredAt)
                .ThenByDescending(item => item.Id)
                .FirstOrDefaultAsync(cancellationToken);

            if (sessionUnlock is null)
            {
                throw new ConflictException(
                    DeliveryErrorCodes.InvalidState,
                    "Delivery request has no active unlocked drop-off session for this compartment.");
            }

            bool supersededByOtherAccess = await dbContext.LockerAccessEvents
                .AsNoTracking()
                .AnyAsync(
                    item => item.LockerCompartmentId == compartment.Id &&
                            item.Result == LockerAccessResult.Succeeded &&
                            item.Id != sessionUnlock.Id &&
                            (item.DeliveryRequestId != deliveryRequest.Id ||
                             item.AccessType != LockerAccessType.ShipperDropOff) &&
                            item.OccurredAt >= sessionUnlock.OccurredAt,
                    cancellationToken);

            if (supersededByOtherAccess)
            {
                throw new ConflictException(
                    DeliveryErrorCodes.InvalidState,
                    "Compartment unlock session is no longer active for this delivery request.");
            }

            await scope.ServiceProvider.GetRequiredService<LockerConnectionMonitor>()
                .RecordSignalAsync(deliveryRequest.Locker.DeviceIdentifier, LockerConnectionStatus.Online, cancellationToken);

            DateTimeOffset now = DateTimeOffset.UtcNow;
            bool doorChanged = false;
            if (compartment.DoorStatus == DoorStatus.Closed)
            {
                doorChanged |= RecordDoorChangedTransition(
                    dbContext, deliveryRequest.Locker.Id, compartment, DoorStatus.Open, now, now);
            }

            List<Func<CancellationToken, Task>> postCommitActions = [];
            List<Incident> resolvedAlerts = [];
            DoorStatus previousDoorStatus = compartment.DoorStatus;
            doorChanged |= RecordDoorChangedTransition(
                dbContext, deliveryRequest.Locker.Id, compartment, DoorStatus.Closed, now, now);

            if (previousDoorStatus == DoorStatus.Open)
            {
                await scope.ServiceProvider.GetRequiredService<IDeliveryRequestService>()
                    .FinalizeDropOffAsync(deliveryRequest.Id, now, cancellationToken, postCommitActions);
                resolvedAlerts = await ResolveDoorOpenAlertsUnderLockAsync(
                    dbContext, compartment.Id, compartment.Code, now, cancellationToken);
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            if (tx is not null) await tx.CommitAsync(cancellationToken);

            foreach (Func<CancellationToken, Task> postCommit in postCommitActions)
            {
                await postCommit(cancellationToken);
            }

            await PublishDoorAndAlertNotificationsAsync(
                scope.ServiceProvider,
                deliveryRequest.Locker.Id,
                compartment,
                doorChanged,
                resolvedAlerts,
                now,
                cancellationToken);

            logger.LogInformation(
                "[DEV MQTT SIM] Locker '{DeviceId}' - compartment {Channel} simulated CLOSED for DeliveryRequest {DeliveryRequestId} -> {Status}",
                deliveryRequest.Locker.DeviceIdentifier,
                compartment.HardwareChannel,
                deliveryRequest.Id,
                deliveryRequest.Status);

            if (deliveryRequest.Status == DeliveryRequestStatus.Expired &&
                deliveryRequest.FailureCode == DeliveryRequestFailureCode.ReservationExpired)
            {
                throw new GoneException(
                    DeliveryErrorCodes.SessionExpired,
                    "Compartment reservation has expired.");
            }

            Guid? parcelId = await dbContext.Parcels
                .AsNoTracking()
                .Where(item => item.DeliveryRequestId == deliveryRequest.Id)
                .Select(item => (Guid?)item.Id)
                .SingleOrDefaultAsync(cancellationToken);

            return new SimulatedCloseResult(
                deliveryRequest.Id,
                deliveryRequest.Locker.Code,
                compartment.Code,
                deliveryRequest.Status.ToString(),
                parcelId,
                deliveryRequest.DepositedAt,
                AlreadyDeposited: false);
        }
        finally
        {
            inMemoryGate?.Release();
        }
    }

    private static void ValidateSimulationTarget(
        DeliveryRequest deliveryRequest,
        string guestSessionTokenHash,
        string allowedLockerCode)
    {
        if (!string.Equals(deliveryRequest.GuestSessionTokenHash, guestSessionTokenHash, StringComparison.Ordinal))
        {
            throw new UnauthorizedException(
                AuthErrorCodes.InvalidGuestSession,
                "Guest session token is invalid.");
        }

        if (!string.Equals(deliveryRequest.Locker.Code, allowedLockerCode, StringComparison.OrdinalIgnoreCase))
        {
            throw new ForbiddenException(
                "dev_simulator/locker_not_allowed",
                $"Dev door-close simulation is restricted to locker {allowedLockerCode}.");
        }

        if (string.IsNullOrWhiteSpace(deliveryRequest.Locker.DeviceIdentifier))
        {
            throw new ConflictException(
                LockerErrorCodes.NotOperational,
                "Locker device identifier is not configured.");
        }
    }

    private static async Task<SimulatedCloseResult> BuildDepositedReadOnlyResultAsync(
        ApplicationDbContext dbContext,
        DeliveryRequest deliveryRequest,
        CancellationToken cancellationToken)
    {
        Guid? existingParcelId = await dbContext.Parcels
            .AsNoTracking()
            .Where(item => item.DeliveryRequestId == deliveryRequest.Id)
            .Select(item => (Guid?)item.Id)
            .SingleOrDefaultAsync(cancellationToken);

        return new SimulatedCloseResult(
            deliveryRequest.Id,
            deliveryRequest.Locker.Code,
            deliveryRequest.AllocatedCompartment?.Code,
            DeliveryRequestStatus.Deposited.ToString(),
            existingParcelId,
            deliveryRequest.DepositedAt,
            AlreadyDeposited: true);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (bool.TryParse(configuration["Mqtt:Simulate"], out bool simulate) && simulate)
        {
            logger.LogInformation("[MQTT LISTENER] 'Mqtt:Simulate' is enabled. MQTT broker connection is disabled.");
            return;
        }
        string host = configuration["Mqtt:Host"]?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(host))
        {
            logger.LogWarning("[MQTT LISTENER] 'Mqtt:Host' is not configured. MQTT listener will not start.");
            return;
        }

        int port = int.TryParse(configuration["Mqtt:Port"], out int p) ? p : 8883;
        string? username = configuration["Mqtt:Username"];
        string? password = configuration["Mqtt:Password"];
        bool useTls = !bool.TryParse(configuration["Mqtt:UseTls"], out bool configuredTls) || configuredTls;

        var factory = new MqttClientFactory();
        _mqttClient = factory.CreateMqttClient();

        var optionsBuilder = new MqttClientOptionsBuilder()
            .WithClientId($"boxora-listener-{Guid.NewGuid():N}"[..22])
            .WithTcpServer(host, port);

        if (!string.IsNullOrWhiteSpace(username))
        {
            optionsBuilder.WithCredentials(username, password);
        }

        if (useTls)
        {
            optionsBuilder.WithTlsOptions(options =>
            {
                options.UseTls();
            });
        }

        var options = optionsBuilder.Build();

        _mqttClient.ApplicationMessageReceivedAsync += async e =>
        {
            try
            {
                string topic = e.ApplicationMessage.Topic;
                string payload = e.ApplicationMessage.ConvertPayloadToString();
                await HandleMessageAsync(topic, payload, stoppingToken, e.ApplicationMessage.Retain);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[MQTT LISTENER] Failed to process message from topic '{Topic}': {Message}",
                    e.ApplicationMessage.Topic, ex.Message);
            }
        };

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!_mqttClient.IsConnected)
                {
                    logger.LogInformation("[MQTT LISTENER] Connecting to EMQX broker ({Host}:{Port})...", host, port);
                    await _mqttClient.ConnectAsync(options, stoppingToken);
                    logger.LogInformation("[MQTT LISTENER] Connected. Subscribing to 'lockers/+/doors/+/status'...");

                    await _mqttClient.SubscribeAsync("lockers/+/doors/+/status", MqttQualityOfServiceLevel.AtLeastOnce, stoppingToken);
                    await _mqttClient.SubscribeAsync("lockers/+/alerts", MqttQualityOfServiceLevel.AtLeastOnce, stoppingToken);
                    await _mqttClient.SubscribeAsync("lockers/+/heartbeat", MqttQualityOfServiceLevel.AtLeastOnce, stoppingToken);
                    await _mqttClient.SubscribeAsync("lockers/+/status", MqttQualityOfServiceLevel.AtLeastOnce, stoppingToken);
                    logger.LogInformation("[MQTT LISTENER] Subscribed to door, alert, heartbeat and connection status topics.");
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("[MQTT LISTENER] EMQX connection failed: {Message}. Retrying in 5 seconds...", ex.Message);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    internal async Task HandleMessageAsync(string topic, string payload, CancellationToken cancellationToken, bool isRetained = false)
    {
        // Topic pattern: lockers/{deviceId}/doors/{channel}/status
        var parts = topic.Split('/');
        if (parts.Length == 3 && parts[0] == "lockers" && parts[2] == "alerts")
        {
            await RecordDeviceAlertAsync(parts[1], payload, cancellationToken);
            return;
        }
        if (parts.Length == 3 && parts[0] == "lockers" && !string.IsNullOrWhiteSpace(parts[1]))
        {
            LockerConnectionStatus? connection = parts[2] switch
            {
                "heartbeat" => LockerConnectionStatus.Online,
                "status" when payload.Trim().Equals("online", StringComparison.OrdinalIgnoreCase) => LockerConnectionStatus.Online,
                "status" when payload.Trim().Equals("offline", StringComparison.OrdinalIgnoreCase) => LockerConnectionStatus.Offline,
                _ => null
            };
            if (connection.HasValue)
            {
                using var signalScope = serviceScopeFactory.CreateScope();
                await signalScope.ServiceProvider.GetRequiredService<LockerConnectionMonitor>()
                    .RecordSignalAsync(parts[1], connection.Value, cancellationToken);
            }
            return;
        }

        if (parts.Length != 5 || parts[0] != "lockers" || parts[2] != "doors" || parts[4] != "status")
        {
            return;
        }
        if (isRetained) return;

        string deviceIdentifier = parts[1];
        if (!int.TryParse(parts[3], out int channel))
        {
            return;
        }

        string statusStr = payload.Trim().ToUpperInvariant();
        DateTimeOffset? deviceTime = null;
        if (payload.TrimStart().StartsWith('{'))
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(payload);
                statusStr = document.RootElement.GetProperty("status").GetString()?.Trim().ToUpperInvariant() ?? string.Empty;
                if (document.RootElement.TryGetProperty("occurredAt", out JsonElement timestamp) &&
                    timestamp.TryGetDateTimeOffset(out DateTimeOffset parsed)) deviceTime = parsed;
            }
            catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                logger.LogWarning("[MQTT LISTENER] Ignoring invalid door payload on {Topic}.", topic);
                return;
            }
        }
        if (statusStr is not ("OPEN" or "CLOSED"))
        {
            logger.LogWarning("[MQTT LISTENER] Ignoring invalid door status: '{Payload}'.", payload);
            return;
        }
        DoorStatus doorStatus = statusStr == "CLOSED" ? DoorStatus.Closed : DoorStatus.Open;

        using var scope = serviceScopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var locker = await dbContext.Lockers
            .Include(l => l.Compartments)
            .FirstOrDefaultAsync(l => l.DeviceIdentifier == deviceIdentifier, cancellationToken);

        if (locker is null)
        {
            logger.LogDebug("[MQTT LISTENER] Received a message from unregistered device '{DeviceId}'.", deviceIdentifier);
            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset occurredAt = deviceTime ?? now;
        if (occurredAt > now.AddMinutes(5)) return;
        var compartment = locker.Compartments.FirstOrDefault(c => c.HardwareChannel == channel);
        if (compartment is null) return;
        if (deviceTime.HasValue && compartment.DoorStatusObservedAt >= occurredAt) return;

        await scope.ServiceProvider.GetRequiredService<LockerConnectionMonitor>()
            .RecordSignalAsync(deviceIdentifier, LockerConnectionStatus.Online, cancellationToken);

        await using var tx = dbContext.Database.IsRelational() && dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        if (dbContext.Database.IsRelational())
        {
            await LockerAvailability.LockScopeAsync(dbContext, locker.Id, cancellationToken);
            await dbContext.Entry(compartment).ReloadAsync(cancellationToken);
        }
        if (deviceTime.HasValue && compartment.DoorStatusObservedAt >= occurredAt)
        {
            if (tx is not null) await tx.CommitAsync(cancellationToken);
            return;
        }

        DoorStatus previousDoorStatus = compartment.DoorStatus;
        bool doorChanged = RecordDoorChangedTransition(
            dbContext, locker.Id, compartment, doorStatus, occurredAt, now);

        List<Incident> resolvedAlerts = [];
        List<Func<CancellationToken, Task>> postCommitActions = [];
        if (previousDoorStatus == DoorStatus.Open && doorStatus == DoorStatus.Closed)
        {
            await FinalizeActiveAccessAsync(scope.ServiceProvider, dbContext, compartment.Id, now, postCommitActions, cancellationToken);
            resolvedAlerts = await ResolveDoorOpenAlertsUnderLockAsync(dbContext, compartment.Id, compartment.Code, now, cancellationToken);
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        if (tx is not null) await tx.CommitAsync(cancellationToken);

        foreach (Func<CancellationToken, Task> postCommit in postCommitActions)
        {
            await postCommit(cancellationToken);
        }

        await PublishDoorAndAlertNotificationsAsync(
            scope.ServiceProvider,
            locker.Id,
            compartment,
            doorChanged,
            resolvedAlerts,
            now,
            cancellationToken);

        logger.LogInformation("[MQTT IN] Locker '{DeviceId}' - compartment {Channel} -> door: {Status} (online)",
            deviceIdentifier, channel, doorStatus);
    }

    private static bool RecordDoorChangedTransition(
        ApplicationDbContext dbContext,
        Guid lockerId,
        LockerCompartment compartment,
        DoorStatus doorStatus,
        DateTimeOffset occurredAt,
        DateTimeOffset now)
    {
        DoorStatus previousDoorStatus = compartment.DoorStatus;
        compartment.DoorStatusObservedAt = occurredAt;
        if (previousDoorStatus == doorStatus)
        {
            return false;
        }

        compartment.DoorStatus = doorStatus;
        compartment.UpdatedAt = now;
        dbContext.LockerEvents.Add(new LockerEvent
        {
            Id = Guid.NewGuid(),
            LockerId = lockerId,
            LockerCompartmentId = compartment.Id,
            EventType = LockerEventType.DoorChanged,
            PreviousValue = previousDoorStatus.ToString(),
            NewValue = doorStatus.ToString(),
            Severity = LockerEventSeverity.Info,
            OccurredAt = occurredAt,
            ReceivedAt = now
        });
        return true;
    }

    private static async Task PublishDoorAndAlertNotificationsAsync(
        IServiceProvider services,
        Guid lockerId,
        LockerCompartment compartment,
        bool doorChanged,
        IReadOnlyList<Incident> resolvedAlerts,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!doorChanged && resolvedAlerts.Count == 0)
        {
            return;
        }

        var notifier = services.GetRequiredService<IOperationsRealtimeNotifier>();
        foreach (Incident alert in resolvedAlerts)
        {
            RealtimeEvent statusEvent = new("IncidentUpdated", alert.Id, lockerId,
                IncidentStatus.Resolved.ToString(), alert.Title, now);
            await notifier.PublishToLockerAsync(lockerId, statusEvent, cancellationToken);
            if (alert.AssignedOperatorUserId.HasValue)
            {
                await notifier.PublishToUserAsync(alert.AssignedOperatorUserId.Value, statusEvent, cancellationToken);
            }
        }
        if (doorChanged)
        {
            await notifier.PublishToLockerAsync(lockerId, new RealtimeEvent("LockerDoorChanged", compartment.Id,
                lockerId, compartment.DoorStatus.ToString(), compartment.Code, now), cancellationToken);
        }
    }

    private async Task RecordDeviceAlertAsync(string deviceIdentifier, string payload, CancellationToken cancellationToken)
    {
        string alert = payload.Trim();
        if (alert.Length is < 1 or > 500) return;
        using var scope = serviceScopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Locker? locker = await dbContext.Lockers.SingleOrDefaultAsync(item => item.DeviceIdentifier == deviceIdentifier, cancellationToken);
        if (locker is null) return;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        // ponytail: suppress repeated MQTT alerts for 10 seconds; use device event IDs if firmware supplies them.
        if (await dbContext.LockerEvents.AnyAsync(item => item.LockerId == locker.Id &&
            item.EventType == LockerEventType.DeviceAlert && item.Reason == alert &&
            item.ReceivedAt >= now.AddSeconds(-10), cancellationToken)) return;
        dbContext.LockerEvents.Add(new LockerEvent
        {
            Id = Guid.NewGuid(),
            LockerId = locker.Id,
            EventType = LockerEventType.DeviceAlert,
            Severity = LockerEventSeverity.Warning,
            Reason = alert,
            OccurredAt = now,
            ReceivedAt = now
        });
        await dbContext.SaveChangesAsync(cancellationToken);
        await scope.ServiceProvider.GetRequiredService<IOperationsRealtimeNotifier>()
            .PublishToLockerAsync(locker.Id, new RealtimeEvent("LockerDeviceAlert", locker.Id,
                locker.Id, "Warning", alert, now), cancellationToken);
    }

    private static async Task FinalizeActiveAccessAsync(
        IServiceProvider services,
        ApplicationDbContext dbContext,
        Guid compartmentId,
        DateTimeOffset completedAt,
        ICollection<Func<CancellationToken, Task>> postCommitActions,
        CancellationToken cancellationToken)
    {
        LockerAccessEvent? access = await dbContext.LockerAccessEvents
            .AsNoTracking()
            .Where(item => item.LockerCompartmentId == compartmentId && item.Result == LockerAccessResult.Succeeded)
            .OrderByDescending(item => item.OccurredAt)
            .FirstOrDefaultAsync(cancellationToken);

        if (access is null) return;

        switch (access.AccessType)
        {
            case LockerAccessType.ShipperDropOff when access.DeliveryRequestId.HasValue:
                await services.GetRequiredService<IDeliveryRequestService>()
                    .FinalizeDropOffAsync(access.DeliveryRequestId.Value, completedAt, cancellationToken, postCommitActions);
                break;
            case LockerAccessType.ResidentPickup when access.ParcelId.HasValue:
                await services.GetRequiredService<IParcelService>()
                    .FinalizeRetrievalAsync(access.ParcelId.Value, access.UserId, completedAt, cancellationToken, postCommitActions);
                break;
            case LockerAccessType.ResidentReturnDropOff when access.ReturnRequestId.HasValue:
                await services.GetRequiredService<IReturnRequestService>()
                    .FinalizeDepositAsync(access.ReturnRequestId.Value, completedAt, cancellationToken, postCommitActions);
                break;
            case LockerAccessType.ShipperReturnPickup when access.ReturnRequestId.HasValue:
                await services.GetRequiredService<IReturnPickupSessionService>()
                    .FinalizePickupAsync(access.ReturnRequestId.Value, completedAt, cancellationToken, postCommitActions);
                break;
        }
    }

    private static async Task<List<Incident>> ResolveDoorOpenAlertsUnderLockAsync(
        ApplicationDbContext dbContext,
        Guid compartmentId,
        string compartmentCode,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        List<Incident> openAlerts = await dbContext.Incidents
            .Where(item => item.LockerCompartmentId == compartmentId &&
                           item.Type == "DoorOpenTooLong" &&
                           item.Source == IncidentSource.System &&
                           item.Status != IncidentStatus.Resolved &&
                           item.Status != IncidentStatus.Escalated &&
                           item.WorkflowStage != IncidentWorkflowStage.WaitingMaintenance)
            .ToListAsync(cancellationToken);

        if (openAlerts.Count == 0)
        {
            return openAlerts;
        }

        string summary = $"Cửa ngăn {compartmentCode} đã được đóng lại an toàn.";
        HashSet<Guid> affectedDispatchIds = [];

        foreach (Incident alert in openAlerts)
        {
            IncidentStatus prevStatus = alert.Status;
            alert.Status = IncidentStatus.Resolved;
            alert.WorkflowStage = IncidentWorkflowStage.Resolved;
            alert.AcknowledgedAt ??= now;
            alert.ResolvedAt = now;
            alert.ResolutionSummary = summary;
            alert.UpdatedAt = now;
            if (alert.LockerDispatchId.HasValue)
            {
                affectedDispatchIds.Add(alert.LockerDispatchId.Value);
            }

            dbContext.IncidentActions.Add(new IncidentAction
            {
                Id = Guid.NewGuid(),
                IncidentId = alert.Id,
                ActionByUserId = null,
                ActionType = "AutoResolved",
                FromStatus = prevStatus,
                ToStatus = IncidentStatus.Resolved,
                Notes = summary,
                CreatedAt = now,
                IsPublic = true
            });
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        foreach (Guid dispatchId in affectedDispatchIds)
        {
            await IncidentService.CompleteDispatchIfFinishedAsync(dbContext, dispatchId, now, cancellationToken);
        }
        return openAlerts;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_mqttClient is not null && _mqttClient.IsConnected)
        {
            await _mqttClient.DisconnectAsync(cancellationToken: cancellationToken);
        }
        await base.StopAsync(cancellationToken);
    }
}
