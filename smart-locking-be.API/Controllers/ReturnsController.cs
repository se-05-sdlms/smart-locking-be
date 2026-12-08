using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using smart_locking_be.Application.DTOs.Returns;
using smart_locking_be.Application.Interfaces.Services;

namespace smart_locking_be.API.Controllers;

[ApiController, Route("api/returns"), Authorize]
public sealed class ReturnsController(IReturnRequestService service) : ControllerBase
{
    [HttpPost, Authorize(Roles = "Resident")] public Task<IActionResult> Create(CreateReturnRequest request, CancellationToken ct) => Execute(user => service.CreateAsync(user, request, ct), StatusCodes.Status201Created);
    [HttpPost("resolve-recipient"), Authorize(Roles = "Resident")] public Task<IActionResult> ResolveRecipient(ResolveReturnRecipientRequest request, CancellationToken ct) => Execute(_ => service.ResolveRecipientAsync(request.Phone, ct));
    [HttpGet, Authorize(Roles = "Resident")] public Task<IActionResult> Mine([FromQuery] int pageNumber = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default) => Execute(user => service.GetMineAsync(user, ct, pageNumber, pageSize));
    [HttpGet("incoming")] public Task<IActionResult> Incoming([FromQuery] string? lockerCode = null, CancellationToken ct = default) => Execute(user => service.GetIncomingAsync(user, lockerCode, ct));
    [HttpGet("{id:guid}"), Authorize(Roles = "Resident")] public Task<IActionResult> Get(Guid id, CancellationToken ct) => Execute(user => service.GetAsync(user, id, ct));
    [HttpPost("{id:guid}:openCompartment"), Authorize(Roles = "Resident")] public Task<IActionResult> OpenCompartment(Guid id, [FromBody] OpenCompartmentRequest? request = null, CancellationToken ct = default) => Execute(user => service.OpenCompartmentAsync(user, id, request?.ScannedLockerCode, ct));
    [HttpPost("{id:guid}:recipientOpenCompartment")] public Task<IActionResult> RecipientOpenCompartment(Guid id, [FromBody] OpenCompartmentRequest request, CancellationToken ct = default) => Execute(user => service.RecipientOpenCompartmentAsync(user, id, request.ScannedLockerCode ?? string.Empty, ct));

    [HttpPost("{id:guid}:cancel"), Authorize(Roles = "Resident")] public Task<IActionResult> Cancel(Guid id, CancellationToken ct) => Execute(user => service.CancelAsync(user, id, ct));

    private async Task<IActionResult> Execute<T>(Func<Guid, Task<T>> action, int statusCode = StatusCodes.Status200OK)
    {
        Guid userId = User.GetRequiredUserId();
        return StatusCode(statusCode, await action(userId));
    }
}
