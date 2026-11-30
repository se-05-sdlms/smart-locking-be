using System.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using smart_locking_be.API.Constants;
using smart_locking_be.Application.Interfaces.Services;

namespace smart_locking_be.API.Controllers;

[ApiController]
[Route("api/dev/delivery-requests")]
[AllowAnonymous]
[EnableRateLimiting(RateLimitPolicyNames.DeviceCommand)]
[ApiExplorerSettings(IgnoreApi = true)]
public sealed class DevDeliverySimulatorController(
    IHostEnvironment hostEnvironment,
    IConfiguration configuration,
    ITokenHashService tokenHashService,
    ILockerDoorStatusHandler doorStatusHandler) : ControllerBase
{
    private const string GuestSessionHeaderName = "X-Guest-Session-Token";
    private const string AllowedSimulationLockerCode = "LK-TEST-02";

    [HttpPost("{id:guid}:simulate-close")]
    public async Task<IActionResult> SimulateClose(Guid id, CancellationToken cancellationToken)
    {
        if (!hostEnvironment.IsDevelopment() ||
            !bool.TryParse(configuration["Mqtt:Simulate"], out bool simulate) ||
            !simulate)
        {
            return NotFound();
        }

        if (!IsDirectLocalhostRequest(HttpContext))
        {
            throw new ForbiddenException(
                "dev_simulator/localhost_only",
                "Dev door-close simulation is only allowed from direct localhost requests.");
        }

        string token = Request.Headers[GuestSessionHeaderName].FirstOrDefault()?.Trim() ?? string.Empty;
        if (token.Length == 0)
        {
            throw new UnauthorizedException(
                AuthErrorCodes.MissingGuestSession,
                $"{GuestSessionHeaderName} is required.");
        }

        SimulatedCloseResult result = await doorStatusHandler.SimulateDeliveryCloseAsync(
            id,
            tokenHashService.HashToken(token),
            AllowedSimulationLockerCode,
            cancellationToken);

        return Ok(result);
    }

    private static bool IsDirectLocalhostRequest(HttpContext context)
    {
        if (context.Request.Headers.ContainsKey("X-Forwarded-For") ||
            context.Request.Headers.ContainsKey("X-Forwarded-Host") ||
            context.Request.Headers.ContainsKey("X-Forwarded-Proto") ||
            context.Request.Headers.ContainsKey("Forwarded") ||
            context.Request.Headers.ContainsKey("X-Real-IP"))
        {
            return false;
        }

        string host = context.Request.Host.Host;
        bool isLocalHost = string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(host, "127.0.0.1", StringComparison.Ordinal) ||
                           string.Equals(host, "::1", StringComparison.Ordinal) ||
                           string.Equals(host, "[::1]", StringComparison.Ordinal);
        if (!isLocalHost)
        {
            return false;
        }

        IPAddress? remoteIp = context.Connection.RemoteIpAddress;
        if (remoteIp is null)
        {
            return false;
        }

        return IPAddress.IsLoopback(remoteIp) ||
               (remoteIp.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(remoteIp.MapToIPv4()));
    }
}
