using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orchestra.Api.Modules.Users;

namespace Orchestra.Api.Modules.Conversations;

[ApiController]
[Authorize(Roles = "ADMIN,SUPER_ADMIN")]
[Route("api/v1/admin/ai-requests")]
public sealed class ChatReconciliationController(ChatCredits credits) : ControllerBase
{
    [HttpPost("{requestId:guid}/reconcile-usage")]
    public async Task<ActionResult<ChatUsageReconciliationResult>> ReconcileUsage(
        Guid requestId, ReconcileChatUsageRequest request, CancellationToken ct) =>
        Ok(await credits.ReconcileUnknownUsageAsync(requestId, User.GetUserId(), request, ct));
}
