using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orchestra.Api.Modules.Users;

namespace Orchestra.Api.Modules.CreditRequests;

[ApiController]
[Route("api/v1/credit-requests")]
[Authorize(Roles = "USER")]
public sealed class CreditRequestsController(CreditRequestsService creditRequests) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<CreditRequestPageDto>> List(
        [FromQuery] ListCreditRequestsQuery query, CancellationToken ct)
        => Ok(await creditRequests.ListAsync(User.GetUserId(), query, ct));

    [HttpGet("{requestId:guid}")]
    public async Task<ActionResult<CreditRequestDto>> Get(Guid requestId, CancellationToken ct)
        => Ok(await creditRequests.GetAsync(User.GetUserId(), requestId, ct));

    [HttpPatch("{requestId:guid}")]
    public async Task<ActionResult<CreditRequestDto>> UpdateDraft(
        Guid requestId, UpdateCreditRequestDraftRequest request, CancellationToken ct)
        => Ok(await creditRequests.UpdateDraftAsync(User.GetUserId(), requestId, request, ct));

    [HttpPost]
    public async Task<IActionResult> Create(
        CreateCreditRequestRequest request, CancellationToken ct)
    {
        var result = await creditRequests.CreateAsync(User.GetUserId(), request, ct);
        return StatusCode(StatusCodes.Status201Created, result);
    }
}
