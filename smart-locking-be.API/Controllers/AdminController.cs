using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using smart_locking_be.API.Authorization;
using smart_locking_be.Application.DTOs.Dashboards;
using smart_locking_be.Application.Interfaces.Services;

namespace smart_locking_be.API.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize(Policy = ApiPolicies.Administrator)]
public class AdminController(
    IAdminService adminService,
    IAdminForecastService adminForecastService) : ControllerBase
{
    [HttpGet("dashboard")]
    public async Task<IActionResult> GetDashboard(
        [FromQuery] GetDashboardOverviewRequest? request,
        CancellationToken cancellationToken)
    {
        return Ok(await adminService.GetDashboardOverviewAsync(request, cancellationToken));
    }

    [HttpGet("statistics")]
    public async Task<IActionResult> GetStatistics(
        [FromQuery] GetSystemStatisticsRequest? request,
        CancellationToken cancellationToken)
    {
        return Ok(await adminService.GetSystemStatisticsAsync(request, cancellationToken));
    }

    [HttpGet("forecast")]
    public async Task<IActionResult> GetForecast(
        [FromQuery] int? horizonDays,
        CancellationToken cancellationToken)
    {
        return Ok(await adminForecastService.GetForecastAsync(horizonDays ?? 7, cancellationToken));
    }

    [HttpGet("forecast/lockers/{lockerId:guid}/early-pickup-candidates")]
    public async Task<IActionResult> GetEarlyPickupCandidates(
        Guid lockerId,
        CancellationToken cancellationToken)
    {
        return Ok(await adminForecastService.GetEarlyPickupCandidatesAsync(lockerId, cancellationToken));
    }

    [HttpPost("forecast/lockers/{lockerId:guid}/early-pickup-reminders")]
    public async Task<IActionResult> SendEarlyPickupReminders(
        Guid lockerId,
        [FromBody] SendEarlyPickupRemindersRequest request,
        CancellationToken cancellationToken)
    {
        return Ok(await adminForecastService.SendEarlyPickupRemindersAsync(
            User.GetRequiredUserId(),
            lockerId,
            request,
            cancellationToken));
    }

    [HttpPost("forecast/lockers/{lockerId:guid}/notify-operator")]
    public async Task<IActionResult> NotifyOperatorForCapacity(
        Guid lockerId,
        [FromBody] NotifyForecastOperatorRequest request,
        CancellationToken cancellationToken)
    {
        return Ok(await adminForecastService.NotifyOperatorForCapacityAsync(
            User.GetRequiredUserId(),
            lockerId,
            request,
            cancellationToken));
    }
}
