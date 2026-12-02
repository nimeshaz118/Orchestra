using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Orchestra.Api.Modules.AiRequests;

[ApiController]
[Authorize]
[Route("api/v1/ai-requests")]
public sealed class AiRequestsController(AiRequestsService requests) : ControllerBase
{
    private Guid UserId() => Guid.Parse(User.FindFirstValue(JwtRegisteredClaimNames.Sub)!);

    [HttpGet("{requestId:guid}")]
    public async Task<IActionResult> Get(Guid requestId, CancellationToken ct) =>
        Ok(await requests.GetAsync(UserId(), requestId, ct));

    [HttpPost("{requestId:guid}/cancel")]
    public async Task<IActionResult> Cancel(Guid requestId, CancellationToken ct) =>
        Ok(await requests.CancelAsync(UserId(), requestId, ct));
}
