using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Orchestra.Api.Modules.Notifications;

[ApiController]
[Authorize]
[Route("api/v1/notifications")]
public sealed class NotificationsController(NotificationsService notifications) : ControllerBase
{
    private Guid UserId() => Guid.Parse(User.FindFirstValue(JwtRegisteredClaimNames.Sub)!);

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct) =>
        Ok(await notifications.ListAsync(UserId(), ct));

    [HttpGet("unread-count")]
    public async Task<IActionResult> UnreadCount(CancellationToken ct) =>
        Ok(await notifications.UnreadCountAsync(UserId(), ct));

    [HttpPatch("{notificationId:guid}/read")]
    public async Task<IActionResult> Read(Guid notificationId, CancellationToken ct) =>
        Ok(await notifications.ReadAsync(UserId(), notificationId, ct));

    [HttpPost("read-all")]
    public async Task<IActionResult> ReadAll(CancellationToken ct) =>
        Ok(await notifications.ReadAllAsync(UserId(), ct));

    [HttpDelete("{notificationId:guid}")]
    public async Task<IActionResult> Dismiss(Guid notificationId, CancellationToken ct)
    {
        await notifications.DismissAsync(UserId(), notificationId, ct);
        return NoContent();
    }
}
