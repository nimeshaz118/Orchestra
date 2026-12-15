using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orchestra.Api.Modules.Users;

namespace Orchestra.Api.Modules.CreditRequests;

[ApiController]
[Route("api/v1/credit-requests")]
public sealed class CreditRequestsController(CreditRequestsService creditRequests) : ControllerBase
{
    [Authorize(Roles = "USER,ADMIN,SUPER_ADMIN")]
    [HttpGet]
    public async Task<ActionResult<CreditRequestPageDto>> List(
        [FromQuery] ListCreditRequestsQuery query, CancellationToken ct)
        => Ok(await creditRequests.ListAsync(
            User.GetUserId(), query, CanViewAllRequests(), ct));

    [Authorize(Roles = "USER,ADMIN,SUPER_ADMIN")]
    [HttpGet("{requestId:guid}")]
    public async Task<ActionResult<CreditRequestDto>> Get(Guid requestId, CancellationToken ct)
        => Ok(await creditRequests.GetAsync(User.GetUserId(), requestId, CanViewAllRequests(), ct));

    [Authorize(Roles = "USER")]
    [HttpDelete("{requestId:guid}")]
    public async Task<IActionResult> DeletePending(Guid requestId, CancellationToken ct)
    {
        await creditRequests.DeletePendingAsync(User.GetUserId(), requestId, ct);
        return NoContent();
    }

    [Authorize(Roles = "USER")]
    [HttpPatch("{requestId:guid}")]
    public async Task<ActionResult<CreditRequestDto>> UpdatePending(
        Guid requestId, UpdateCreditRequestRequest request, CancellationToken ct)
        => Ok(await creditRequests.UpdatePendingAsync(User.GetUserId(), requestId, request, ct));

    [Authorize(Roles = "USER")]
    [HttpPost]
    public async Task<IActionResult> Create(
        CreateCreditRequestRequest request, CancellationToken ct)
    {
        var result = await creditRequests.CreateAsync(User.GetUserId(), request, ct);
        return StatusCode(StatusCodes.Status201Created, result);
    }

    [Authorize(Roles = "ADMIN,SUPER_ADMIN")]
    [HttpPost("{requestId:guid}/approve")]
    public async Task<ActionResult<CreditRequestDecisionDto>> Approve(
        Guid requestId, ReviewCreditRequestRequest request, CancellationToken ct)
        => Ok(await creditRequests.ApproveAsync(requestId, User.GetUserId(), request, ct));

    [Authorize(Roles = "ADMIN,SUPER_ADMIN")]
    [HttpPost("{requestId:guid}/reject")]
    public async Task<ActionResult<CreditRequestDto>> Reject(
        Guid requestId, ReviewCreditRequestRequest request, CancellationToken ct)
        => Ok(await creditRequests.RejectAsync(requestId, User.GetUserId(), request, ct));

    private bool CanViewAllRequests() =>
        User.IsInRole("ADMIN") || User.IsInRole("SUPER_ADMIN");
}
