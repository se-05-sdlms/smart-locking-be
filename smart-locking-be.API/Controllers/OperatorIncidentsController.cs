using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using smart_locking_be.Application.DTOs.Incidents;
using smart_locking_be.Application.Interfaces.Services;
using smart_locking_be.Domain.Enums;

namespace smart_locking_be.API.Controllers;

[ApiController]
[Route("api/operator/incidents")]
[Authorize(Roles = "LockerOperator,Administrator")]
public sealed class OperatorIncidentsController(IIncidentService incidentService) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> GetAll(
        [FromQuery] IncidentStatus? status,
        [FromQuery] Guid? lockerId,
        [FromQuery] string? type,
        [FromQuery] Guid? assignedOperatorUserId,
        [FromQuery] bool? requiresSiteVisit,
        [FromQuery] bool includeResolved = true,
        [FromQuery] bool awaitingAcknowledgement = false,
        CancellationToken cancellationToken = default)
    {
        var (userId, role) = User.GetRequiredIdentity();
        return Ok(await incidentService.GetOperationalIncidentsAsync(
            userId, role, status, lockerId, type, assignedOperatorUserId, requiresSiteVisit,
            includeResolved, cancellationToken, awaitingAcknowledgement));
    }

    [HttpGet("summary")]
    public async Task<IActionResult> GetSummary(CancellationToken cancellationToken)
    {
        var (userId, role) = User.GetRequiredIdentity();
        return Ok(await incidentService.GetOperationalSummaryAsync(userId, role, cancellationToken));
    }

    [HttpPost("{id:guid}/actions")]
    public async Task<IActionResult> AddAction(
        Guid id,
        [FromBody] AddIncidentActionRequest request,
        CancellationToken cancellationToken)
    {
        var (userId, role) = User.GetRequiredIdentity();
        return Ok(await incidentService.AddActionAsync(userId, role, id, request, cancellationToken));
    }

    [HttpPatch("{id:guid}/status")]
    public async Task<IActionResult> UpdateStatus(
        Guid id,
        [FromBody] UpdateIncidentStatusRequest request,
        CancellationToken cancellationToken)
    {
        var (userId, role) = User.GetRequiredIdentity();
        return Ok(await incidentService.UpdateStatusAsync(userId, role, id, request, cancellationToken));
    }

    [HttpPost("{id:guid}/request-site-visit")]
    public async Task<IActionResult> RequestSiteVisit(
        Guid id,
        [FromBody] RequestSiteVisitRequest? request,
        CancellationToken cancellationToken)
    {
        var (userId, role) = User.GetRequiredIdentity();
        return Ok(await incidentService.RequestSiteVisitAsync(userId, role, id, request ?? new RequestSiteVisitRequest(), cancellationToken));
    }

    [HttpPost("{id:guid}/start-site-visit")]
    [Authorize(Roles = "LockerOperator")]
    public async Task<IActionResult> StartSiteVisit(
        Guid id,
        [FromBody] DepartLockerDispatchRequest? request,
        CancellationToken cancellationToken)
    {
        var (userId, role) = User.GetRequiredIdentity();
        return Ok(await incidentService.StartSiteVisitAsync(userId, role, id, request ?? new DepartLockerDispatchRequest(), cancellationToken));
    }

    [HttpPatch("{id:guid}/assign")]
    [Authorize(Roles = "Administrator")]
    public async Task<IActionResult> AssignOperator(
        Guid id,
        [FromBody] AssignIncidentOperatorRequest request,
        CancellationToken cancellationToken)
    {
        Guid adminUserId = User.GetRequiredUserId();
        return Ok(await incidentService.AssignOperatorAsync(adminUserId, id, request, cancellationToken));
    }
}
