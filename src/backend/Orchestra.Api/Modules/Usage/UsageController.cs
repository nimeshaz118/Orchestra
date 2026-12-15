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

    [Authorize(Roles = "USER"), HttpGet("api/v1/usage/timeseries")]
    [ProducesResponseType(typeof(UsageTimeSeriesDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> TimeSeries(
        [FromQuery] DateOnly? from,
        [FromQuery] DateOnly? to,
        [FromQuery] string? interval,
        CancellationToken ct)
        => Ok(await usage.GetTimeSeriesAsync(User.GetUserId(), from, to, interval, ct));

    [Authorize(Roles = "USER"), HttpGet("api/v1/usage/by-model")]
    [ProducesResponseType(typeof(UsageByModelDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ByModel(
        [FromQuery] DateOnly? from,
        [FromQuery] DateOnly? to,
        CancellationToken ct)
        => Ok(await usage.GetByModelAsync(User.GetUserId(), from, to, ct));
}
