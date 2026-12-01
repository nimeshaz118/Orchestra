using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orchestra.Api.Modules.Users;

namespace Orchestra.Api.Modules.CreditRequests;

[ApiController]
[Route("api/v1/credit-requests")]
[Authorize(Roles = "USER")]
public sealed class CreditRequestsController(CreditRequestsService creditRequests) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Create(
        CreateCreditRequestRequest request, CancellationToken ct)
    {
        var result = await creditRequests.CreateAsync(User.GetUserId(), request, ct);
        return StatusCode(StatusCodes.Status201Created, result);
    }
}
