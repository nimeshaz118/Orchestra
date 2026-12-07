using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orchestra.Api.Modules.Users;

namespace Orchestra.Api.Modules.Credits;

[ApiController]
public sealed class CreditsController(CreditsService credits) : ControllerBase
{
    [Authorize(Roles = "USER"), HttpGet("api/v1/credits/transactions")]
    public async Task<IActionResult> GetTransactions(CancellationToken ct)
        => Ok(await credits.GetTransactionsAsync(User.GetUserId(), ct));

    [Authorize(Roles = "USER"), HttpGet("api/v1/credits/summary")]
    public async Task<IActionResult> GetSummary(CancellationToken ct)
        => Ok(await credits.GetSummaryAsync(User.GetUserId(), ct));
}
