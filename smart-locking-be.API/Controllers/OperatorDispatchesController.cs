using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using smart_locking_be.Application.DTOs.Incidents;
using smart_locking_be.Application.Interfaces.Services;

namespace smart_locking_be.API.Controllers;

[ApiController]
[Route("api/operator/dispatches")]
[Authorize(Roles = "LockerOperator,Administrator")]
public sealed class OperatorDispatchesController(IIncidentService incidentService) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] bool includeCompleted = false,
        [FromQuery] Guid? lockerId = null,
        [FromQuery] bool assignedToMe = false,
        CancellationToken cancellationToken = default)
    {
        var (userId, role) = User.GetRequiredIdentity();
        return Ok(await incidentService.GetDispatchQueueAsync(userId, role, includeCompleted, lockerId, assignedToMe, cancellationToken));
    }

    [HttpGet("candidates")]
    [Authorize(Roles = "Administrator")]
    public async Task<IActionResult> Candidates(
        [FromQuery] Guid lockerId,
        CancellationToken cancellationToken = default)
    {
        Guid adminUserId = User.GetRequiredUserId();
        return Ok(await incidentService.GetDispatchCandidatesAsync(adminUserId, lockerId, cancellationToken));
    }

    [HttpPatch("{id:guid}/assign")]
    [Authorize(Roles = "Administrator")]
    public async Task<IActionResult> Assign(
        Guid id,
        [FromBody] AssignLockerDispatchRequest request,
        CancellationToken cancellationToken = default)
    {
        Guid adminUserId = User.GetRequiredUserId();
        return Ok(await incidentService.AssignDispatchAsync(adminUserId, id, request, cancellationToken));
    }

    [HttpPost("{id:guid}/cancel")]
    [Authorize(Roles = "Administrator")]
    public async Task<IActionResult> Cancel(
        Guid id,
        [FromBody] CancelLockerDispatchRequest request,
        CancellationToken cancellationToken = default)
    {
        Guid adminUserId = User.GetRequiredUserId();
        return Ok(await incidentService.CancelDispatchAsync(adminUserId, id, request, cancellationToken));
    }

    [HttpPost("{id:guid}/depart")]
    [Authorize(Roles = "LockerOperator")]
    public async Task<IActionResult> Depart(
        Guid id,
        [FromBody] DepartLockerDispatchRequest? request,
        CancellationToken cancellationToken = default)
    {
        var (userId, role) = User.GetRequiredIdentity();
        return Ok(await incidentService.DepartDispatchAsync(userId, role, id, request ?? new DepartLockerDispatchRequest(), cancellationToken));
    }

    [HttpPatch("{id:guid}/eta")]
    [Authorize(Roles = "LockerOperator")]
    public async Task<IActionResult> UpdateEta(
        Guid id,
        [FromBody] UpdateLockerDispatchEtaRequest? request,
        CancellationToken cancellationToken = default)
    {
        var (userId, role) = User.GetRequiredIdentity();
        return Ok(await incidentService.UpdateDispatchEtaAsync(userId, role, id, request ?? new UpdateLockerDispatchEtaRequest(), cancellationToken));
    }

    [HttpPost("{id:guid}/arrive")]
    [Authorize(Roles = "LockerOperator")]
    public async Task<IActionResult> Arrive(
        Guid id,
        [FromBody] ArriveLockerDispatchRequest? request,
        CancellationToken cancellationToken = default)
    {
        var (userId, role) = User.GetRequiredIdentity();
        return Ok(await incidentService.ArriveDispatchAsync(userId, role, id, request ?? new ArriveLockerDispatchRequest(), cancellationToken));
    }

    [HttpPost("{id:guid}/complete")]
    public async Task<IActionResult> Complete(
        Guid id,
        [FromBody] CompleteLockerDispatchRequest? request,
        CancellationToken cancellationToken = default)
    {
        var (userId, role) = User.GetRequiredIdentity();
        return Ok(await incidentService.CompleteDispatchAsync(userId, role, id, request ?? new CompleteLockerDispatchRequest(), cancellationToken));
    }
}
