using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orchestra.Api.Modules.Users;

namespace Orchestra.Api.Modules.Usage;

[ApiController]
public sealed class UsageController(UsageSummaryService usage) : ControllerBase
{
    [Authorize(Roles = "USER"), HttpGet("api/v1/usage/summary")]
    [ProducesResponseType(typeof(UsageSummaryDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Summary(
        [FromQuery] DateOnly? from,
        [FromQuery] DateOnly? to,
        CancellationToken ct)
        => Ok(await usage.GetSummaryAsync(User.GetUserId(), from, to, ct));
}
