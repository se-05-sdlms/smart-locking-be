using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using smart_locking_be.API;
using smart_locking_be.API.Controllers;
using smart_locking_be.API.Extensions;
using smart_locking_be.API.Middleware;
using smart_locking_be.Application.DTOs.DeliveryRequests;
using smart_locking_be.Application.DTOs.Notifications;
using smart_locking_be.Application.DTOs.Subscriptions;
using smart_locking_be.Application.Exceptions;
using smart_locking_be.Application.Interfaces.Services;
using smart_locking_be.Domain.Entities;
using smart_locking_be.Domain.Enums;
using smart_locking_be.Infrastructure;
using smart_locking_be.Infrastructure.Auth;
using smart_locking_be.Infrastructure.Options;
using smart_locking_be.Infrastructure.Persistence;
using smart_locking_be.Infrastructure.Services;

namespace smart_locking_be.Tests.API;

public sealed class DevDeliverySimulatorTests
{
    private const string FakeParcelPhone = "0911000003";
    private static readonly byte[] FakeJpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01];

    [Fact]
    public async Task FullDeliveryToDeposited_AndReadOnlyDepositedReplay_WorksOnLocalhostDevSimulateForLkTest02_WithZeroCloudCalls()
    {
        var ocrHttp = new CountingHttpMessageHandler();
        var smsHttp = new CountingHttpMessageHandler();
        await using var host = await StartTestServerAsync(
            environmentName: Environments.Development,
            mqttSimulate: "true",
            ocrHttp: ocrHttp,
            smsHttp: smsHttp);

        (Guid locker2Id, Guid comp2Id, _, _) = await SeedLockersAndResidentAsync(host.Services);

        using var client = new HttpClient { BaseAddress = new Uri(host.Urls.Single()) };

        // 1. Initiate guest delivery on LK-TEST-02
        using var createRes = await client.PostAsJsonAsync("/api/delivery-requests", new { lockerCode = "LK-TEST-02" });
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        using var createJson = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync());
        Guid requestId = createJson.RootElement.GetProperty("id").GetGuid();
        string guestToken = createJson.RootElement.GetProperty("guestSessionToken").GetString()!;

        // 2. Upload fake JPEG image -> local storage + DeepSeek Disabled => 0 OCR cloud calls
        using (var ocrReq = new HttpRequestMessage(HttpMethod.Post, $"/api/delivery-requests/{requestId}:waybill-ocr"))
        {
            ocrReq.Headers.Add("X-Guest-Session-Token", guestToken);
            using var form = new MultipartFormDataContent();
            using var file = new ByteArrayContent(FakeJpegBytes);
            file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            form.Add(file, "file", "fake-waybill.jpg");
            ocrReq.Content = form;

            using var ocrRes = await client.SendAsync(ocrReq);
            Assert.Equal(HttpStatusCode.OK, ocrRes.StatusCode);
            using var ocrJson = JsonDocument.Parse(await ocrRes.Content.ReadAsStringAsync());
            Assert.Equal("Failed", ocrJson.RootElement.GetProperty("status").GetString());
        }
        Assert.Equal(0, ocrHttp.CallCount);

        // 3. Resolve fake resident phone manually
        using (var resolveReq = new HttpRequestMessage(HttpMethod.Post, $"/api/delivery-requests/{requestId}:resolve-recipient"))
        {
            resolveReq.Headers.Add("X-Guest-Session-Token", guestToken);
            resolveReq.Content = JsonContent.Create(new { phone = FakeParcelPhone });
            using var resolveRes = await client.SendAsync(resolveReq);
            Assert.Equal(HttpStatusCode.OK, resolveRes.StatusCode);
        }

        // 4. Submit -> Auto-approved
        using (var submitReq = new HttpRequestMessage(HttpMethod.Post, $"/api/delivery-requests/{requestId}:submit"))
        {
            submitReq.Headers.Add("X-Guest-Session-Token", guestToken);
            submitReq.Content = JsonContent.Create(new { recipientPhone = FakeParcelPhone });
            using var submitRes = await client.SendAsync(submitReq);
            Assert.Equal(HttpStatusCode.OK, submitRes.StatusCode);
            using var submitJson = JsonDocument.Parse(await submitRes.Content.ReadAsStringAsync());
            Assert.Equal((int)DeliveryRequestStatus.Approved, submitJson.RootElement.GetProperty("status").GetInt32());
        }

        // 5. Simulate-close MUST fail with 409 before :openCompartment runs
        using (var earlyCloseReq = new HttpRequestMessage(HttpMethod.Post, $"/api/dev/delivery-requests/{requestId}:simulate-close"))
        {
            earlyCloseReq.Headers.Add("X-Guest-Session-Token", guestToken);
            using var earlyCloseRes = await client.SendAsync(earlyCloseReq);
            Assert.Equal(HttpStatusCode.Conflict, earlyCloseRes.StatusCode);
        }

        // 6. Open compartment -> Allocated (Mqtt:Simulate=true skips EMQX)
        using (var openReq = new HttpRequestMessage(HttpMethod.Post, $"/api/delivery-requests/{requestId}:openCompartment"))
        {
            openReq.Headers.Add("X-Guest-Session-Token", guestToken);
            using var openRes = await client.SendAsync(openReq);
            Assert.Equal(HttpStatusCode.OK, openRes.StatusCode);
        }

        // 7. Simulate close -> reuses MqttLockerListenerService logic under single lock -> Deposited
        Guid parcelId;
        string depositedAtFirst;
        using (var closeReq = new HttpRequestMessage(HttpMethod.Post, $"/api/dev/delivery-requests/{requestId}:simulate-close"))
        {
            closeReq.Headers.Add("X-Guest-Session-Token", guestToken);
            using var closeRes = await client.SendAsync(closeReq);
            Assert.Equal(HttpStatusCode.OK, closeRes.StatusCode);
            using var closeJson = JsonDocument.Parse(await closeRes.Content.ReadAsStringAsync());
            Assert.Equal("LK-TEST-02", closeJson.RootElement.GetProperty("lockerCode").GetString());
            Assert.Equal("Deposited", closeJson.RootElement.GetProperty("status").GetString());
            Assert.False(closeJson.RootElement.GetProperty("alreadyDeposited").GetBoolean());
            parcelId = closeJson.RootElement.GetProperty("parcelId").GetGuid();
            depositedAtFirst = closeJson.RootElement.GetProperty("depositedAt").GetString()!;
        }

        // 8. Guest polling confirms Deposited + parcelId
        using (var statusReq = new HttpRequestMessage(HttpMethod.Get, $"/api/delivery-requests/{requestId}"))
        {
            statusReq.Headers.Add("X-Guest-Session-Token", guestToken);
            using var statusRes = await client.SendAsync(statusReq);
            Assert.Equal(HttpStatusCode.OK, statusRes.StatusCode);
            using var statusJson = JsonDocument.Parse(await statusRes.Content.ReadAsStringAsync());
            Assert.Equal("Deposited", statusJson.RootElement.GetProperty("status").GetString());
            Assert.Equal(parcelId, statusJson.RootElement.GetProperty("parcelId").GetGuid());
        }

        // Snapshot DB state before replay to prove strict read-only invariance (no events, no LastSeenAt/UpdatedAt changes)
        DateTimeOffset? seenBeforeReplay;
        DateTimeOffset compUpdatedBeforeReplay;
        int lockerEventsBeforeReplay;
        int notificationsBeforeReplay;
        int auditsBeforeReplay;
        await using (var snapScope = host.Services.CreateAsyncScope())
        {
            var snapDb = snapScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            seenBeforeReplay = (await snapDb.Lockers.AsNoTracking().SingleAsync(l => l.Id == locker2Id)).LastSeenAt;
            compUpdatedBeforeReplay = (await snapDb.LockerCompartments.AsNoTracking().SingleAsync(c => c.Id == comp2Id)).UpdatedAt;
            lockerEventsBeforeReplay = await snapDb.LockerEvents.CountAsync();
            notificationsBeforeReplay = await snapDb.Notifications.CountAsync();
            auditsBeforeReplay = await snapDb.AuditLogs.CountAsync();
        }

        // 9. Duplicate close replay -> read-only 200 AlreadyDeposited=true, ZERO DB mutations or door events
        for (int replay = 0; replay < 2; replay++)
        {
            using var dupReq = new HttpRequestMessage(HttpMethod.Post, $"/api/dev/delivery-requests/{requestId}:simulate-close");
            dupReq.Headers.Add("X-Guest-Session-Token", guestToken);
            using var dupRes = await client.SendAsync(dupReq);
            Assert.Equal(HttpStatusCode.OK, dupRes.StatusCode);
            using var dupJson = JsonDocument.Parse(await dupRes.Content.ReadAsStringAsync());
            Assert.True(dupJson.RootElement.GetProperty("alreadyDeposited").GetBoolean());
            Assert.Equal("Deposited", dupJson.RootElement.GetProperty("status").GetString());
            Assert.Equal(parcelId, dupJson.RootElement.GetProperty("parcelId").GetGuid());
            Assert.Equal(depositedAtFirst, dupJson.RootElement.GetProperty("depositedAt").GetString());
        }

        await using var verifyScope = host.Services.CreateAsyncScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(1, await db.Parcels.CountAsync(p => p.DeliveryRequestId == requestId));
        Assert.Equal(1, await db.AuditLogs.CountAsync(a => a.EntityId == requestId && a.Action == "DeliveryRequest.Deposited"));
        Assert.Equal(seenBeforeReplay, (await db.Lockers.AsNoTracking().SingleAsync(l => l.Id == locker2Id)).LastSeenAt);
        Assert.Equal(compUpdatedBeforeReplay, (await db.LockerCompartments.AsNoTracking().SingleAsync(c => c.Id == comp2Id)).UpdatedAt);
        Assert.Equal(lockerEventsBeforeReplay, await db.LockerEvents.CountAsync());
        Assert.Equal(notificationsBeforeReplay, await db.Notifications.CountAsync());
        Assert.Equal(auditsBeforeReplay, await db.AuditLogs.CountAsync());
        var doorEvents = await db.LockerEvents
            .Where(e => e.LockerId == locker2Id && e.EventType == LockerEventType.DoorChanged)
            .OrderBy(e => e.OccurredAt)
            .ToListAsync();
        Assert.Equal(2, doorEvents.Count);
        Assert.Equal("Closed", doorEvents[0].PreviousValue);
        Assert.Equal("Open", doorEvents[0].NewValue);
        Assert.Equal("Open", doorEvents[1].PreviousValue);
        Assert.Equal("Closed", doorEvents[1].NewValue);
        Assert.Equal(0, smsHttp.CallCount);
    }

    [Fact]
    public async Task SimulateClose_IsInvariantAgainstResidentPickupUnlocks_AndRejectsMismatchedRequestOrAccessEvents()
    {
        await using var host = await StartTestServerAsync(Environments.Development, "true");
        (Guid locker2Id, Guid comp2Id, _, Guid residentProfileId) = await SeedLockersAndResidentAsync(host.Services);

        Guid residentReqId = Guid.NewGuid();
        Guid residentParcelId = Guid.NewGuid();
        Guid mismatchReqId = Guid.NewGuid();
        Guid wrongCompReqId = Guid.NewGuid();
        Guid residentSupersededReqId = Guid.NewGuid();
        string mismatchTok = "tok-no-unlock";
        string wrongCompTok = "tok-wrong-comp";
        string supersededTok = "tok-superseded";

        await using (var seedScope = host.Services.CreateAsyncScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var tokens = seedScope.ServiceProvider.GetRequiredService<ITokenHashService>();
            var policy = await db.SystemPolicies.FirstAsync();
            var residentUserId = await db.ResidentProfiles.Where(r => r.Id == residentProfileId).Select(r => r.UserId).SingleAsync();
            var now = DateTimeOffset.UtcNow;

            var compOther = new LockerCompartment
            {
                Id = Guid.NewGuid(),
                LockerId = locker2Id,
                Code = "C02",
                HardwareCode = "CH-02",
                HardwareChannel = 2,
                OperationalStatus = LockerCompartmentOperationalStatus.Operational,
                DoorStatus = DoorStatus.Open,
                DoorStatusObservedAt = now
            };
            db.LockerCompartments.Add(compOther);

            // Resident parcel currently Stored in comp2, with ResidentPickup Succeeded access (open door for resident pickup)
            var residentDelivery = new DeliveryRequest
            {
                Id = residentReqId,
                LockerId = locker2Id,
                SystemPolicyId = policy.Id,
                ResidentProfileId = residentProfileId,
                AllocatedCompartmentId = comp2Id,
                GuestSessionTokenHash = tokens.HashToken("tok-resident-delivery"),
                Status = DeliveryRequestStatus.Deposited,
                DepositedAt = now.AddMinutes(-10),
                LastActivityAt = now.AddMinutes(-10),
                SessionExpiresAt = now.AddMinutes(30),
                CreatedAt = now.AddMinutes(-15),
                UpdatedAt = now.AddMinutes(-10)
            };
            var residentParcel = new Parcel
            {
                Id = residentParcelId,
                DeliveryRequestId = residentReqId,
                ParcelCode = "P-RESIDENT1",
                Status = ParcelStatus.Stored,
                StoredAt = now.AddMinutes(-10),
                PickupDueAt = now.AddHours(48),
                MaxStorageUntil = now.AddHours(240),
                CreatedAt = now.AddMinutes(-10),
                UpdatedAt = now.AddMinutes(-10)
            };
            var residentPickupAccess = new LockerAccessEvent
            {
                Id = Guid.NewGuid(),
                LockerId = locker2Id,
                LockerCompartmentId = comp2Id,
                UserId = residentUserId,
                ParcelId = residentParcelId,
                AccessType = LockerAccessType.ResidentPickup,
                AccessMethod = LockerAccessMethod.RemoteApp,
                Result = LockerAccessResult.Succeeded,
                OccurredAt = now
            };

            // 1. Delivery request in Allocated with NO unlock event (or only Failed)
            var noUnlockReq = new DeliveryRequest
            {
                Id = mismatchReqId,
                LockerId = locker2Id,
                SystemPolicyId = policy.Id,
                AllocatedCompartmentId = compOther.Id,
                GuestSessionTokenHash = tokens.HashToken(mismatchTok),
                Status = DeliveryRequestStatus.Allocated,
                AllocatedAt = now,
                ReservationExpiresAt = now.AddMinutes(10),
                LastActivityAt = now,
                SessionExpiresAt = now.AddMinutes(30),
                CreatedAt = now,
                UpdatedAt = now
            };
            var failedAccess = new LockerAccessEvent
            {
                Id = Guid.NewGuid(),
                LockerId = locker2Id,
                LockerCompartmentId = compOther.Id,
                DeliveryRequestId = mismatchReqId,
                AccessType = LockerAccessType.ShipperDropOff,
                AccessMethod = LockerAccessMethod.GuestSession,
                Result = LockerAccessResult.Failed,
                OccurredAt = now
            };

            // 2. Delivery request Allocated on compOther, but its ShipperDropOff event was for comp2Id (mismatched compartment)
            var wrongCompReq = new DeliveryRequest
            {
                Id = wrongCompReqId,
                LockerId = locker2Id,
                SystemPolicyId = policy.Id,
                AllocatedCompartmentId = compOther.Id,
                GuestSessionTokenHash = tokens.HashToken(wrongCompTok),
                Status = DeliveryRequestStatus.Allocated,
                AllocatedAt = now,
                ReservationExpiresAt = now.AddMinutes(10),
                LastActivityAt = now,
                SessionExpiresAt = now.AddMinutes(30),
                CreatedAt = now,
                UpdatedAt = now
            };
            var wrongCompAccess = new LockerAccessEvent
            {
                Id = Guid.NewGuid(),
                LockerId = locker2Id,
                LockerCompartmentId = comp2Id,
                DeliveryRequestId = wrongCompReqId,
                AccessType = LockerAccessType.ShipperDropOff,
                AccessMethod = LockerAccessMethod.GuestSession,
                Result = LockerAccessResult.Succeeded,
                OccurredAt = now.AddSeconds(-30)
            };

            // 3. Delivery request Allocated on comp2Id whose earlier ShipperDropOff unlock was superseded by ResidentPickup
            var supersededReq = new DeliveryRequest
            {
                Id = residentSupersededReqId,
                LockerId = locker2Id,
                SystemPolicyId = policy.Id,
                ResidentProfileId = residentProfileId,
                AllocatedCompartmentId = comp2Id,
                GuestSessionTokenHash = tokens.HashToken(supersededTok),
                Status = DeliveryRequestStatus.Allocated,
                AllocatedAt = now.AddMinutes(-1),
                ReservationExpiresAt = now.AddMinutes(10),
                LastActivityAt = now,
                SessionExpiresAt = now.AddMinutes(30),
                CreatedAt = now.AddMinutes(-1),
                UpdatedAt = now
            };
            var supersededDropOffAccess = new LockerAccessEvent
            {
                Id = Guid.NewGuid(),
                LockerId = locker2Id,
                LockerCompartmentId = comp2Id,
                DeliveryRequestId = residentSupersededReqId,
                AccessType = LockerAccessType.ShipperDropOff,
                AccessMethod = LockerAccessMethod.GuestSession,
                Result = LockerAccessResult.Succeeded,
                OccurredAt = now.AddSeconds(-10)
            };

            db.AddRange(
                residentDelivery,
                residentParcel,
                residentPickupAccess,
                noUnlockReq,
                failedAccess,
                wrongCompReq,
                wrongCompAccess,
                supersededReq,
                supersededDropOffAccess);
            await db.SaveChangesAsync();
        }

        using var client = new HttpClient { BaseAddress = new Uri(host.Urls.Single()) };

        // Case A: Failed/missing ShipperDropOff unlock -> 409
        using (var r1 = new HttpRequestMessage(HttpMethod.Post, $"/api/dev/delivery-requests/{mismatchReqId}:simulate-close"))
        {
            r1.Headers.Add("X-Guest-Session-Token", mismatchTok);
            using var res1 = await client.SendAsync(r1);
            Assert.Equal(HttpStatusCode.Conflict, res1.StatusCode);
        }

        // Case B: Unlock belongs to different compartment -> 409
        using (var r2 = new HttpRequestMessage(HttpMethod.Post, $"/api/dev/delivery-requests/{wrongCompReqId}:simulate-close"))
        {
            r2.Headers.Add("X-Guest-Session-Token", wrongCompTok);
            using var res2 = await client.SendAsync(r2);
            Assert.Equal(HttpStatusCode.Conflict, res2.StatusCode);
        }

        // Case C: Compartment unlock superseded by ResidentPickup -> 409 (MUST NOT finalize resident pickup or deposit)
        using (var r3 = new HttpRequestMessage(HttpMethod.Post, $"/api/dev/delivery-requests/{residentSupersededReqId}:simulate-close"))
        {
            r3.Headers.Add("X-Guest-Session-Token", supersededTok);
            using var res3 = await client.SendAsync(r3);
            Assert.Equal(HttpStatusCode.Conflict, res3.StatusCode);
        }

        // Case D: Replay on Deposited resident parcel session with ResidentPickup unlock present -> read-only Deposited, resident parcel stays Stored
        using (var r4 = new HttpRequestMessage(HttpMethod.Post, $"/api/dev/delivery-requests/{residentReqId}:simulate-close"))
        {
            r4.Headers.Add("X-Guest-Session-Token", "tok-resident-delivery");
            using var res4 = await client.SendAsync(r4);
            Assert.Equal(HttpStatusCode.OK, res4.StatusCode);
            using var j4 = JsonDocument.Parse(await res4.Content.ReadAsStringAsync());
            Assert.True(j4.RootElement.GetProperty("alreadyDeposited").GetBoolean());
            Assert.Equal(residentParcelId, j4.RootElement.GetProperty("parcelId").GetGuid());
        }

        await using var checkScope = host.Services.CreateAsyncScope();
        var checkDb = checkScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var parcelAfter = await checkDb.Parcels.AsNoTracking().SingleAsync(p => p.Id == residentParcelId);
        Assert.Equal(ParcelStatus.Stored, parcelAfter.Status);
        Assert.Null(parcelAfter.RetrievedAt);
        Assert.Equal(0, await checkDb.LockerEvents.CountAsync(e => e.EventType == LockerEventType.DoorChanged));
        Assert.Equal(DeliveryRequestStatus.Allocated, (await checkDb.DeliveryRequests.AsNoTracking().SingleAsync(r => r.Id == residentSupersededReqId)).Status);
    }

    [Fact]
    public async Task SimulateClose_ConcurrentCallsOnSameAllocatedSession_CommitOnceAndSecondIsReadOnlyReplay()
    {
        await using var host = await StartTestServerAsync(Environments.Development, "true");
        (Guid locker2Id, _, _, Guid residentProfileId) = await SeedLockersAndResidentAsync(host.Services);
        (Guid reqId, string token) = await CreateAllocatedSessionAsync(host.Services, "LK-TEST-02", residentProfileId);

        using var client1 = new HttpClient { BaseAddress = new Uri(host.Urls.Single()) };
        using var client2 = new HttpClient { BaseAddress = new Uri(host.Urls.Single()) };

        async Task<(HttpStatusCode Status, bool AlreadyDeposited, Guid ParcelId)> SendCloseAsync(HttpClient c)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/dev/delivery-requests/{reqId}:simulate-close");
            req.Headers.Add("X-Guest-Session-Token", token);
            using var res = await c.SendAsync(req);
            using var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            return (
                res.StatusCode,
                json.RootElement.GetProperty("alreadyDeposited").GetBoolean(),
                json.RootElement.GetProperty("parcelId").GetGuid());
        }

        var results = await Task.WhenAll(SendCloseAsync(client1), SendCloseAsync(client2));
        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.Status));
        Assert.Equal(results[0].ParcelId, results[1].ParcelId);
        Assert.Equal(1, results.Count(r => !r.AlreadyDeposited));
        Assert.Equal(1, results.Count(r => r.AlreadyDeposited));

        await using var verifyScope = host.Services.CreateAsyncScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(1, await db.Parcels.CountAsync(p => p.DeliveryRequestId == reqId));
        Assert.Equal(1, await db.AuditLogs.CountAsync(a => a.EntityId == reqId && a.Action == "DeliveryRequest.Deposited"));
        Assert.Equal(2, await db.LockerEvents.CountAsync(e => e.LockerId == locker2Id && e.EventType == LockerEventType.DoorChanged));
    }

    [Theory]
    [InlineData("Production", "true", HttpStatusCode.NotFound)]
    [InlineData("Staging", "true", HttpStatusCode.NotFound)]
    [InlineData("Development", "false", HttpStatusCode.NotFound)]
    [InlineData("Development", "", HttpStatusCode.NotFound)]
    public async Task SimulateClose_IsLockedInOtherEnvironmentsOrWhenMqttSimulateDisabled(
        string environmentName,
        string mqttSimulate,
        HttpStatusCode expectedStatus)
    {
        await using var host = await StartTestServerAsync(environmentName, mqttSimulate);
        await SeedLockersAndResidentAsync(host.Services);
        (Guid reqId, string token) = await CreateAllocatedSessionAsync(host.Services, "LK-TEST-02");

        using var client = new HttpClient { BaseAddress = new Uri(host.Urls.Single()) };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/dev/delivery-requests/{reqId}:simulate-close");
        req.Headers.Add("X-Guest-Session-Token", token);

        using var res = await client.SendAsync(req);
        Assert.Equal(expectedStatus, res.StatusCode);

        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var unchanged = await db.DeliveryRequests.SingleAsync(r => r.Id == reqId);
        Assert.Equal(DeliveryRequestStatus.Allocated, unchanged.Status);
    }

    [Fact]
    public async Task SimulateClose_RejectsNonLocalhostForwardedRequests_InvalidTokens_AndOtherLockers()
    {
        await using var host = await StartTestServerAsync(Environments.Development, "true");
        await SeedLockersAndResidentAsync(host.Services);
        (Guid lk2ReqId, string lk2Token) = await CreateAllocatedSessionAsync(host.Services, "LK-TEST-02");
        (Guid lk1ReqId, string lk1Token) = await CreateAllocatedSessionAsync(host.Services, "LK-TEST-01");

        using var client = new HttpClient { BaseAddress = new Uri(host.Urls.Single()) };

        // 1. Proxied / forwarded header rejected (403)
        using (var fwdReq = new HttpRequestMessage(HttpMethod.Post, $"/api/dev/delivery-requests/{lk2ReqId}:simulate-close"))
        {
            fwdReq.Headers.Add("X-Guest-Session-Token", lk2Token);
            fwdReq.Headers.Add("X-Forwarded-For", "203.0.113.10");
            using var fwdRes = await client.SendAsync(fwdReq);
            Assert.Equal(HttpStatusCode.Forbidden, fwdRes.StatusCode);
        }

        // 2. Non-localhost Host header rejected (403)
        using (var hostReq = new HttpRequestMessage(HttpMethod.Post, $"/api/dev/delivery-requests/{lk2ReqId}:simulate-close"))
        {
            hostReq.Headers.Add("X-Guest-Session-Token", lk2Token);
            hostReq.Headers.Host = "prod.boxora.example";
            using var hostRes = await client.SendAsync(hostReq);
            Assert.Equal(HttpStatusCode.Forbidden, hostRes.StatusCode);
        }

        // 3. Missing / wrong guest session token rejected (401)
        using (var badTokReq = new HttpRequestMessage(HttpMethod.Post, $"/api/dev/delivery-requests/{lk2ReqId}:simulate-close"))
        {
            badTokReq.Headers.Add("X-Guest-Session-Token", "wrong-token");
            using var badTokRes = await client.SendAsync(badTokReq);
            Assert.Equal(HttpStatusCode.Unauthorized, badTokRes.StatusCode);
        }

        // 4. Another locker (LK-TEST-01) rejected (403)
        using (var lk1Req = new HttpRequestMessage(HttpMethod.Post, $"/api/dev/delivery-requests/{lk1ReqId}:simulate-close"))
        {
            lk1Req.Headers.Add("X-Guest-Session-Token", lk1Token);
            using var lk1Res = await client.SendAsync(lk1Req);
            Assert.Equal(HttpStatusCode.Forbidden, lk1Res.StatusCode);
        }

        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(DeliveryRequestStatus.Allocated, (await db.DeliveryRequests.SingleAsync(r => r.Id == lk2ReqId)).Status);
        Assert.Equal(DeliveryRequestStatus.Allocated, (await db.DeliveryRequests.SingleAsync(r => r.Id == lk1ReqId)).Status);
    }

    [Fact]
    public async Task MqttListenerAndSmsAndOcr_DoNotMakeCloudCallsWhenDisabledOrSimulated()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Mqtt:Host"] = "unreachable-broker.invalid",
                ["Mqtt:Port"] = "8883",
                ["Mqtt:Simulate"] = "true",
                ["Sms:Mode"] = "Disabled",
                ["Sms:SpeedSmsEndpoint"] = "https://unreachable.sms.invalid/send",
                ["DeepSeek:Enabled"] = "false",
                ["DeepSeek:ApiKey"] = "sk-configured-but-disabled",
                ["DeepSeek:BaseUrl"] = "https://unreachable.deepseek.invalid"
            })
            .Build();

        using var emptyServices = new ServiceCollection().BuildServiceProvider();
        var listener = new MqttLockerListenerService(
            config,
            emptyServices.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<MqttLockerListenerService>.Instance);

        await listener.StartAsync(CancellationToken.None);
        await Task.Delay(50);
        await listener.StopAsync(CancellationToken.None);

        var ocrHandler = new CountingHttpMessageHandler();
        var ocr = new DeepSeekWaybillOcrService(
            new HttpClient(ocrHandler),
            Options.Create(new DeepSeekOptions
            {
                Enabled = false,
                ApiKey = "sk-configured-but-disabled",
                BaseUrl = "https://unreachable.deepseek.invalid"
            }),
            NullLogger<DeepSeekWaybillOcrService>.Instance);
        var ocrResult = await ocr.ExtractRecipientPhonesAsync(FakeJpegBytes, "image/jpeg");
        Assert.False(ocrResult.Succeeded);
        Assert.Equal(0, ocrHandler.CallCount);

        var smsHandler = new CountingHttpMessageHandler();
        var sms = new ConfiguredSmsSender(
            new HttpClient(smsHandler),
            config,
            new StubHostEnvironment { EnvironmentName = Environments.Development },
            NullLogger<ConfiguredSmsSender>.Instance);
        await Assert.ThrowsAsync<ServiceUnavailableException>(() =>
            sms.SendOtpAsync(FakeParcelPhone, "123456", "login", Guid.NewGuid(), CancellationToken.None));
        Assert.Equal(0, smsHandler.CallCount);
    }

    [Fact]
    public async Task SimulateClose_RealInfrastructureDI_BlocksExpoOutboundWithActiveDeviceInstallation_WhilePreservingInAppAndRealtime()
    {
        var expoHttp = new CountingHttpMessageHandler();
        var ocrHttp = new CountingHttpMessageHandler();
        var realtimeSpy = new RecordingRealtimeNotifier();
        await using var host = await StartRealDiTestServerAsync(
            environmentName: Environments.Development,
            mqttSimulate: "true",
            expoHttp: expoHttp,
            ocrHttp: ocrHttp,
            realtimeNotifier: realtimeSpy);

        (Guid locker2Id, _, _, Guid residentProfileId) = await SeedLockersAndResidentAsync(host.Services);
        Guid residentUserId;
        Guid deviceId = Guid.NewGuid();
        await using (var seedScope = host.Services.CreateAsyncScope())
        {
            Assert.IsType<ExpoPushNotificationService>(
                seedScope.ServiceProvider.GetRequiredService<IPushNotificationService>());

            var db = seedScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            residentUserId = await db.ResidentProfiles
                .Where(r => r.Id == residentProfileId)
                .Select(r => r.UserId)
                .SingleAsync();
            var now = DateTimeOffset.UtcNow;
            db.DeviceInstallations.Add(new DeviceInstallation
            {
                Id = deviceId,
                UserId = residentUserId,
                InstallationId = "qa-active-android-install",
                ExpoPushToken = "ExponentPushToken[qa-active-test-token]",
                Platform = "Android",
                IsActive = true,
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        using var client = new HttpClient { BaseAddress = new Uri(host.Urls.Single()) };

        using var createRes = await client.PostAsJsonAsync("/api/delivery-requests", new { lockerCode = "LK-TEST-02" });
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        using var createJson = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync());
        Guid requestId = createJson.RootElement.GetProperty("id").GetGuid();
        string guestToken = createJson.RootElement.GetProperty("guestSessionToken").GetString()!;

        using (var submitReq = new HttpRequestMessage(HttpMethod.Post, $"/api/delivery-requests/{requestId}:submit"))
        {
            submitReq.Headers.Add("X-Guest-Session-Token", guestToken);
            submitReq.Content = JsonContent.Create(new
            {
                recipientPhone = FakeParcelPhone,
                parcelImageUrl = "http://localhost:5005/uploads/images/fake-qa.jpg"
            });
            using var submitRes = await client.SendAsync(submitReq);
            Assert.Equal(HttpStatusCode.OK, submitRes.StatusCode);
        }

        using (var openReq = new HttpRequestMessage(HttpMethod.Post, $"/api/delivery-requests/{requestId}:openCompartment"))
        {
            openReq.Headers.Add("X-Guest-Session-Token", guestToken);
            using var openRes = await client.SendAsync(openReq);
            Assert.Equal(HttpStatusCode.OK, openRes.StatusCode);
        }

        using (var closeReq = new HttpRequestMessage(HttpMethod.Post, $"/api/dev/delivery-requests/{requestId}:simulate-close"))
        {
            closeReq.Headers.Add("X-Guest-Session-Token", guestToken);
            using var closeRes = await client.SendAsync(closeReq);
            Assert.Equal(HttpStatusCode.OK, closeRes.StatusCode);
            using var closeJson = JsonDocument.Parse(await closeRes.Content.ReadAsStringAsync());
            Assert.Equal("Deposited", closeJson.RootElement.GetProperty("status").GetString());
        }

        // Zero Expo outbound calls even with active DeviceInstallation!
        Assert.Equal(0, expoHttp.CallCount);
        Assert.Equal(0, ocrHttp.CallCount);

        await using var verifyScope = host.Services.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var inApp = await verifyDb.Notifications.SingleAsync(n =>
            n.DeliveryRequestId == requestId && n.Channel == NotificationChannel.InApp);
        Assert.Equal("ParcelStored", inApp.Type);
        Assert.Equal(NotificationDeliveryStatus.Sent, inApp.DeliveryStatus);

        var push = await verifyDb.Notifications.SingleAsync(n =>
            n.DeliveryRequestId == requestId && n.Channel == NotificationChannel.Push);
        Assert.Equal("ParcelStored", push.Type);
        Assert.Equal(NotificationDeliveryStatus.Pending, push.DeliveryStatus);

        var device = await verifyDb.DeviceInstallations.SingleAsync(d => d.Id == deviceId);
        Assert.True(device.IsActive);

        Assert.Contains(realtimeSpy.UserEvents, e => e.UserId == residentUserId && e.Message.Type == "ParcelStored");
        Assert.Contains(realtimeSpy.LockerEvents, e => e.LockerId == locker2Id && e.Message.Type == "ParcelStored");
        Assert.Contains(realtimeSpy.LockerEvents, e => e.LockerId == locker2Id && e.Message.Type == "LockerDoorChanged");
    }

    [Theory]
    [InlineData("Production", "true")]
    [InlineData("Development", "false")]
    public async Task ExpoPushNotificationService_RealDI_PreservesExpoOutboundWhenNotInDevelopmentSimulateMode(
        string environmentName,
        string mqttSimulate)
    {
        var expoHandler = new StubExpoHttpMessageHandler();
        await using var host = await StartRealDiTestServerAsync(
            environmentName: environmentName,
            mqttSimulate: mqttSimulate,
            expoHttp: expoHandler);

        (_, _, _, Guid residentProfileId) = await SeedLockersAndResidentAsync(host.Services);
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var pushService = Assert.IsType<ExpoPushNotificationService>(
            scope.ServiceProvider.GetRequiredService<IPushNotificationService>());
        var residentUserId = await db.ResidentProfiles
            .Where(r => r.Id == residentProfileId)
            .Select(r => r.UserId)
            .SingleAsync();
        var now = DateTimeOffset.UtcNow;
        db.DeviceInstallations.Add(new DeviceInstallation
        {
            Id = Guid.NewGuid(),
            UserId = residentUserId,
            InstallationId = $"real-mode-{environmentName}",
            ExpoPushToken = "ExponentPushToken[real-send-test]",
            Platform = "Android",
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now
        });
        Guid notificationId = pushService.EnqueueParcelStored(
            residentUserId, Guid.NewGuid(), Guid.NewGuid(), "LK-TEST-02", "C01");
        await db.SaveChangesAsync();

        await pushService.TrySendAsync(notificationId);

        Assert.Equal(1, expoHandler.CallCount);
        Assert.Equal("https://exp.host/--/api/v2/push/send", expoHandler.LastRequestUri);
        var updatedPush = await db.Notifications.AsNoTracking().SingleAsync(n => n.Id == notificationId);
        Assert.Equal(NotificationDeliveryStatus.Sent, updatedPush.DeliveryStatus);
    }

    [Fact]
    public async Task RetryPendingDeliveryApproval_RealDI_SkipsReplayAndExpoWhenBlocked_AndRetriesNormallyWhenOutboundEnabled()
    {
        // 1. Blocked mode (Development + Mqtt:Simulate=true):
        // Initial manual-approval submit sends InApp + 1 realtime DeliveryApprovalRequested with 0 Expo HTTP calls;
        // Worker retry returns 0, emits NO duplicate SignalR DeliveryApprovalRequested, keeps Push Pending.
        var blockedExpoHttp = new CountingHttpMessageHandler();
        var blockedRealtime = new RecordingRealtimeNotifier();
        await using (var host = await StartRealDiTestServerAsync(
            environmentName: Environments.Development,
            mqttSimulate: "true",
            expoHttp: blockedExpoHttp,
            realtimeNotifier: blockedRealtime))
        {
            (_, _, _, Guid residentProfileId) = await SeedLockersAndResidentAsync(host.Services);
            Guid residentUserId;
            await using (var setupScope = host.Services.CreateAsyncScope())
            {
                var db = setupScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var resident = await db.ResidentProfiles.SingleAsync(r => r.Id == residentProfileId);
                resident.DeliveryApprovalMode = DeliveryApprovalMode.Manual;
                residentUserId = resident.UserId;
                var now = DateTimeOffset.UtcNow;
                db.DeviceInstallations.Add(new DeviceInstallation
                {
                    Id = Guid.NewGuid(),
                    UserId = residentUserId,
                    InstallationId = "manual-retry-blocked-device",
                    ExpoPushToken = "ExponentPushToken[manual-blocked]",
                    Platform = "Android",
                    IsActive = true,
                    CreatedAt = now,
                    UpdatedAt = now
                });
                await db.SaveChangesAsync();
            }

            using var client = new HttpClient { BaseAddress = new Uri(host.Urls.Single()) };
            using var createRes = await client.PostAsJsonAsync("/api/delivery-requests", new { lockerCode = "LK-TEST-02" });
            Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
            using var createJson = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync());
            Guid requestId = createJson.RootElement.GetProperty("id").GetGuid();
            string guestToken = createJson.RootElement.GetProperty("guestSessionToken").GetString()!;

            using (var submitReq = new HttpRequestMessage(HttpMethod.Post, $"/api/delivery-requests/{requestId}:submit"))
            {
                submitReq.Headers.Add("X-Guest-Session-Token", guestToken);
                submitReq.Content = JsonContent.Create(new
                {
                    recipientPhone = FakeParcelPhone,
                    parcelImageUrl = "http://localhost:5005/uploads/images/manual-qa.jpg"
                });
                using var submitRes = await client.SendAsync(submitReq);
                Assert.Equal(HttpStatusCode.OK, submitRes.StatusCode);
            }

            Assert.Equal(0, blockedExpoHttp.CallCount);
            Assert.Equal(1, blockedRealtime.UserEvents.Count(e => e.UserId == residentUserId && e.Message.Type == "DeliveryApprovalRequested"));

            await using var retryScope = host.Services.CreateAsyncScope();
            var pushSvc = Assert.IsType<ExpoPushNotificationService>(
                retryScope.ServiceProvider.GetRequiredService<IPushNotificationService>());
            int retried = await pushSvc.RetryPendingDeliveryApprovalNotificationsAsync();
            Assert.Equal(0, retried);
            Assert.Equal(0, blockedExpoHttp.CallCount);
            Assert.Equal(1, blockedRealtime.UserEvents.Count(e => e.UserId == residentUserId && e.Message.Type == "DeliveryApprovalRequested"));

            var verifyDb = retryScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var pushRow = await verifyDb.Notifications.AsNoTracking().SingleAsync(n =>
                n.DeliveryRequestId == requestId && n.Channel == NotificationChannel.Push);
            Assert.Equal(NotificationDeliveryStatus.Pending, pushRow.DeliveryStatus);
            var inAppRow = await verifyDb.Notifications.AsNoTracking().SingleAsync(n =>
                n.DeliveryRequestId == requestId && n.Channel == NotificationChannel.InApp);
            Assert.Equal(NotificationDeliveryStatus.Sent, inAppRow.DeliveryStatus);
        }

        // 2. Outbound-enabled mode (Development + Mqtt:Simulate=false):
        // Worker retry DOES retry pending DeliveryApprovalRequested notification, calls Expo via fake HTTP, and marks Sent.
        var enabledExpoHttp = new StubExpoHttpMessageHandler();
        var enabledRealtime = new RecordingRealtimeNotifier();
        await using (var host = await StartRealDiTestServerAsync(
            environmentName: Environments.Development,
            mqttSimulate: "false",
            expoHttp: enabledExpoHttp,
            realtimeNotifier: enabledRealtime))
        {
            (Guid locker2Id, _, _, Guid residentProfileId) = await SeedLockersAndResidentAsync(host.Services);
            Guid residentUserId;
            Guid requestId = Guid.NewGuid();
            await using (var seedScope = host.Services.CreateAsyncScope())
            {
                var db = seedScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var resident = await db.ResidentProfiles.SingleAsync(r => r.Id == residentProfileId);
                residentUserId = resident.UserId;
                var policy = await db.SystemPolicies.FirstAsync();
                var now = DateTimeOffset.UtcNow;
                db.DeviceInstallations.Add(new DeviceInstallation
                {
                    Id = Guid.NewGuid(),
                    UserId = residentUserId,
                    InstallationId = "manual-retry-enabled-device",
                    ExpoPushToken = "ExponentPushToken[manual-enabled]",
                    Platform = "Android",
                    IsActive = true,
                    CreatedAt = now,
                    UpdatedAt = now
                });
                db.DeliveryRequests.Add(new DeliveryRequest
                {
                    Id = requestId,
                    LockerId = locker2Id,
                    SystemPolicyId = policy.Id,
                    ResidentProfileId = residentProfileId,
                    GuestSessionTokenHash = "unused-hash",
                    Status = DeliveryRequestStatus.PendingApproval,
                    ApprovalModeSnapshot = DeliveryApprovalMode.Manual,
                    ApprovalExpiresAt = now.AddMinutes(15),
                    LastActivityAt = now,
                    SessionExpiresAt = now.AddMinutes(30),
                    CreatedAt = now,
                    UpdatedAt = now
                });
                var pushSvcSeed = Assert.IsType<ExpoPushNotificationService>(
                    seedScope.ServiceProvider.GetRequiredService<IPushNotificationService>());
                pushSvcSeed.EnqueueDeliveryApprovalRequest(residentUserId, requestId, "LK-TEST-02");
                await db.SaveChangesAsync();
            }

            await using var retryScope = host.Services.CreateAsyncScope();
            var pushSvc = Assert.IsType<ExpoPushNotificationService>(
                retryScope.ServiceProvider.GetRequiredService<IPushNotificationService>());
            int retried = await pushSvc.RetryPendingDeliveryApprovalNotificationsAsync();
            Assert.Equal(1, retried);
            Assert.Equal(1, enabledExpoHttp.CallCount);
            Assert.Equal("https://exp.host/--/api/v2/push/send", enabledExpoHttp.LastRequestUri);
            Assert.Equal(1, enabledRealtime.UserEvents.Count(e => e.UserId == residentUserId && e.Message.Type == "DeliveryApprovalRequested"));

            var verifyDb = retryScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var pushRow = await verifyDb.Notifications.AsNoTracking().SingleAsync(n =>
                n.DeliveryRequestId == requestId && n.Channel == NotificationChannel.Push);
            Assert.Equal(NotificationDeliveryStatus.Sent, pushRow.DeliveryStatus);
        }
    }

    private static async Task<WebApplication> StartRealDiTestServerAsync(
        string environmentName,
        string mqttSimulate,
        HttpMessageHandler expoHttp,
        CountingHttpMessageHandler? ocrHttp = null,
        RecordingRealtimeNotifier? realtimeNotifier = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environmentName });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Port=5432;Database=unused_inmemory_test;Username=postgres;Password=postgres",
            ["Jwt:Key"] = "integration-test-jwt-signing-key-32bytes!",
            ["Jwt:Issuer"] = "smart-locking-be",
            ["Jwt:Audience"] = "smart-locking-clients",
            ["Mqtt:Host"] = mqttSimulate == "true" ? "unreachable-broker.invalid" : string.Empty,
            ["Mqtt:Simulate"] = mqttSimulate,
            ["DeepSeek:Enabled"] = "false",
            ["DeepSeek:ApiKey"] = "sk-configured-but-disabled",
            ["Sms:Mode"] = "Disabled",
            ["IncidentSla:Enabled"] = "false",
            ["LockerMonitoring:Enabled"] = "false",
            ["ResidentSubscription:EnforceParcelLimits"] = "false"
        });

        builder.Services
            .AddApiServices(builder.Configuration, builder.Environment)
            .AddInfrastructure(builder.Configuration);
        builder.Services.AddControllers().AddApplicationPart(typeof(DeliveryRequestsController).Assembly);

        // Keep MqttLockerListenerService and all real Infrastructure contracts intact;
        // swap only unrelated background polling loops, DB provider, storage, quota, notifier, and HTTP transports.
        builder.Services.RemoveAll<IHostedService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<MqttLockerListenerService>());

        string dbName = $"real-di-sim-{Guid.NewGuid()}";
        builder.Services.RemoveAll<DbContextOptions<ApplicationDbContext>>();
        builder.Services.RemoveAll<ApplicationDbContext>();
        builder.Services.AddScoped(_ => new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(dbName).Options));

        builder.Services.RemoveAll<HttpClient>();
        builder.Services.AddSingleton(new HttpClient(expoHttp) { Timeout = TimeSpan.FromSeconds(10) });

        builder.Services.RemoveAll<IOperationsRealtimeNotifier>();
        builder.Services.AddSingleton<IOperationsRealtimeNotifier>(realtimeNotifier ?? new RecordingRealtimeNotifier());

        builder.Services.RemoveAll<IImageStorageService>();
        builder.Services.AddScoped<IImageStorageService, FakeImageStorageService>();

        builder.Services.RemoveAll<IParcelQuotaService>();
        builder.Services.AddScoped<IParcelQuotaService, AllowAllQuotaService>();

        if (ocrHttp is not null)
        {
            builder.Services.RemoveAll<IWaybillOcrService>();
            var ocrClient = new HttpClient(ocrHttp);
            builder.Services.AddScoped<IWaybillOcrService>(_ => new DeepSeekWaybillOcrService(
                ocrClient,
                Options.Create(new DeepSeekOptions { Enabled = false, ApiKey = "sk-configured-but-disabled" }),
                NullLogger<DeepSeekWaybillOcrService>.Instance));
        }

        var app = builder.Build();
        app.UseExceptionHandler();
        app.UseRouting();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    private static async Task<WebApplication> StartTestServerAsync(
        string environmentName,
        string mqttSimulate,
        CountingHttpMessageHandler? ocrHttp = null,
        CountingHttpMessageHandler? smsHttp = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environmentName });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Mqtt:Host"] = mqttSimulate == "true" ? "unreachable-broker.invalid" : string.Empty,
            ["Mqtt:Simulate"] = mqttSimulate,
            ["DeepSeek:Enabled"] = "false",
            ["DeepSeek:ApiKey"] = "sk-configured-but-disabled",
            ["Sms:Mode"] = "Disabled",
            ["ResidentSubscription:EnforceParcelLimits"] = "false"
        });

        string dbName = $"dev-sim-{Guid.NewGuid()}";
        builder.Services.AddScoped(_ => new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(dbName).Options));
        builder.Services.AddSingleton<ITokenHashService, Sha256TokenHashService>();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(new HttpClient(new CountingHttpMessageHandler()) { Timeout = TimeSpan.FromSeconds(10) });
        builder.Services.AddScoped<IOperationsRealtimeNotifier, NoopRealtimeNotifier>();
        builder.Services.AddScoped<IPushNotificationService, ExpoPushNotificationService>();
        builder.Services.AddScoped<IImageStorageService, FakeImageStorageService>();
        builder.Services.AddScoped<IParcelQuotaService, AllowAllQuotaService>();
        builder.Services.AddScoped<ICompartmentAllocationService, CompartmentAllocationService>();
        builder.Services.AddScoped<ILockerCommandDispatcher, MqttLockerCommandDispatcher>();
        builder.Services.AddScoped<ILockerAccessService, LockerAccessService>();
        builder.Services.AddScoped<IDeliveryRequestService, DeliveryRequestService>();
        builder.Services.AddScoped<LockerConnectionMonitor>();
        builder.Services.AddSingleton<MqttLockerListenerService>();
        builder.Services.AddSingleton<ILockerDoorStatusHandler>(sp => sp.GetRequiredService<MqttLockerListenerService>());

        var ocrClient = new HttpClient(ocrHttp ?? new CountingHttpMessageHandler());
        builder.Services.AddScoped<IWaybillOcrService>(_ => new DeepSeekWaybillOcrService(
            ocrClient,
            Options.Create(new DeepSeekOptions { Enabled = false, ApiKey = "sk-configured-but-disabled" }),
            NullLogger<DeepSeekWaybillOcrService>.Instance));

        var smsClient = new HttpClient(smsHttp ?? new CountingHttpMessageHandler());
        builder.Services.AddScoped<ISmsSender>(sp => new ConfiguredSmsSender(
            smsClient,
            sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<IHostEnvironment>(),
            NullLogger<ConfiguredSmsSender>.Instance));

        builder.Services.AddControllers()
            .AddApplicationPart(typeof(DeliveryRequestsController).Assembly);
        builder.Services.AddAuthorization();
        builder.Services.AddProblemDetails();
        builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
        builder.Services.AddFileUploadLimits(builder.Configuration);
        builder.Services.AddApiRateLimiting(builder.Configuration);
        builder.Services.AddApiRequestTimeouts(builder.Configuration);

        var app = builder.Build();
        app.UseExceptionHandler();
        app.UseRouting();
        app.UseRateLimiter();
        app.UseApiRequestTimeouts();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    private static async Task<(Guid locker2Id, Guid comp2Id, Guid locker1Id, Guid residentProfileId)> SeedLockersAndResidentAsync(
        IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var now = DateTimeOffset.UtcNow;

        var policy = new SystemPolicy
        {
            Id = Guid.NewGuid(),
            Version = 1,
            IsActive = true,
            EffectiveFrom = now.AddDays(-1),
            DefaultApprovalMode = DeliveryApprovalMode.Auto,
            GuestSessionTimeoutMinutes = 30,
            ManualApprovalTimeoutMinutes = 15,
            CompartmentReservationMinutes = 10,
            OverdueStartAfterHours = 48,
            MaxStorageHours = 240
        };

        var locker2 = new Locker
        {
            Id = Guid.NewGuid(),
            Code = "LK-TEST-02",
            DeviceIdentifier = "SIM-DEV-02",
            Address = "Test 02",
            OperationalStatus = LockerOperationalStatus.Operational,
            ConnectionStatus = LockerConnectionStatus.Online,
            LastSeenAt = now
        };
        var comp2 = new LockerCompartment
        {
            Id = Guid.NewGuid(),
            LockerId = locker2.Id,
            Code = "C01",
            HardwareCode = "CH-01",
            HardwareChannel = 1,
            OperationalStatus = LockerCompartmentOperationalStatus.Operational,
            DoorStatus = DoorStatus.Closed,
            DoorStatusObservedAt = now
        };

        var locker1 = new Locker
        {
            Id = Guid.NewGuid(),
            Code = "LK-TEST-01",
            DeviceIdentifier = "SIM-DEV-01",
            Address = "Test 01",
            OperationalStatus = LockerOperationalStatus.Operational,
            ConnectionStatus = LockerConnectionStatus.Online,
            LastSeenAt = now
        };
        var comp1 = new LockerCompartment
        {
            Id = Guid.NewGuid(),
            LockerId = locker1.Id,
            Code = "C01",
            HardwareCode = "CH-01",
            HardwareChannel = 1,
            OperationalStatus = LockerCompartmentOperationalStatus.Operational,
            DoorStatus = DoorStatus.Closed,
            DoorStatusObservedAt = now
        };

        var residentUser = new User
        {
            Id = Guid.NewGuid(),
            Email = "resident3@boxora.local",
            PhoneNumber = FakeParcelPhone,
            Role = UserRole.Resident,
            Status = UserStatus.Active,
            CreatedAt = now,
            UpdatedAt = now
        };
        var residentProfile = new ResidentProfile
        {
            Id = Guid.NewGuid(),
            UserId = residentUser.Id,
            FullName = "Vũ Quốc Bảo",
            RegisteredLockerId = locker2.Id,
            DeliveryApprovalMode = DeliveryApprovalMode.Auto
        };

        db.AddRange(policy, locker2, comp2, locker1, comp1, residentUser, residentProfile);
        await db.SaveChangesAsync();
        return (locker2.Id, comp2.Id, locker1.Id, residentProfile.Id);
    }

    private static async Task<(Guid requestId, string token)> CreateAllocatedSessionAsync(
        IServiceProvider services,
        string lockerCode,
        Guid? residentProfileId = null)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var tokens = scope.ServiceProvider.GetRequiredService<ITokenHashService>();
        var locker = await db.Lockers.Include(l => l.Compartments).SingleAsync(l => l.Code == lockerCode);
        var comp = locker.Compartments.First();
        var policy = await db.SystemPolicies.FirstAsync();
        var now = DateTimeOffset.UtcNow;
        string rawToken = $"tok-{Guid.NewGuid():N}";
        var req = new DeliveryRequest
        {
            Id = Guid.NewGuid(),
            LockerId = locker.Id,
            SystemPolicyId = policy.Id,
            ResidentProfileId = residentProfileId,
            AllocatedCompartmentId = comp.Id,
            GuestSessionTokenHash = tokens.HashToken(rawToken),
            Status = DeliveryRequestStatus.Allocated,
            LastActivityAt = now,
            SessionExpiresAt = now.AddMinutes(30),
            AllocatedAt = now,
            ReservationExpiresAt = now.AddMinutes(10),
            CreatedAt = now,
            UpdatedAt = now
        };
        var access = new LockerAccessEvent
        {
            Id = Guid.NewGuid(),
            LockerId = locker.Id,
            LockerCompartmentId = comp.Id,
            DeliveryRequestId = req.Id,
            AccessType = LockerAccessType.ShipperDropOff,
            AccessMethod = LockerAccessMethod.GuestSession,
            Result = LockerAccessResult.Succeeded,
            OccurredAt = now
        };
        db.AddRange(req, access);
        await db.SaveChangesAsync();
        return (req.Id, rawToken);
    }

    private sealed class CountingHttpMessageHandler : HttpMessageHandler
    {
        public int CallCount { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            throw new InvalidOperationException($"Unexpected outbound HTTP call to {request.RequestUri}");
        }
    }

    private sealed class StubExpoHttpMessageHandler : HttpMessageHandler
    {
        public int CallCount { get; private set; }
        public string? LastRequestUri { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            LastRequestUri = request.RequestUri?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { data = new[] { new { status = "ok" } } })
            });
        }
    }

    private sealed class RecordingRealtimeNotifier : IOperationsRealtimeNotifier
    {
        public List<(Guid UserId, RealtimeEvent Message)> UserEvents { get; } = [];
        public List<(Guid LockerId, RealtimeEvent Message)> LockerEvents { get; } = [];

        public Task PublishToUserAsync(Guid userId, RealtimeEvent message, CancellationToken cancellationToken = default)
        {
            UserEvents.Add((userId, message));
            return Task.CompletedTask;
        }

        public Task PublishToLockerAsync(Guid lockerId, RealtimeEvent message, CancellationToken cancellationToken = default)
        {
            LockerEvents.Add((lockerId, message));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeImageStorageService : IImageStorageService
    {
        public Task<string> UploadAsync(Stream image, string fileName, string contentType, CancellationToken cancellationToken = default) =>
            Task.FromResult($"/uploads/images/{Guid.NewGuid():N}.jpg");
    }

    private sealed class AllowAllQuotaService : IParcelQuotaService
    {
        public Task<ParcelQuotaResult> CheckAsync(Guid residentProfileId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ParcelQuotaResult(ParcelQuotaDecision.Allowed, 0, null));
    }

    private sealed class NoopRealtimeNotifier : IOperationsRealtimeNotifier
    {
        public Task PublishToUserAsync(Guid userId, RealtimeEvent message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishToLockerAsync(Guid lockerId, RealtimeEvent message, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "smart-locking-be.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
