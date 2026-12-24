using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orchestra.Api.Modules.Maintenance;

namespace Orchestra.Api.Modules.Conversations;

[ApiController]
[Authorize]
[Route("api/v1/conversations")]
public sealed class ConversationsController(ConversationsService conversations,
    ChatPreparationService preparation, ChatStreamService chat) : ControllerBase
{
    private Guid UserId() => Guid.Parse(User.FindFirstValue(JwtRegisteredClaimNames.Sub)!);

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateConversationRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? key, CancellationToken ct)
    {
        var result = await conversations.CreateAsync(UserId(), request, key, ct);
        return CreatedAtAction(nameof(Get), new { conversationId = result.ConversationId }, result);
    }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? q,
        [FromQuery] bool archived = false, [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20, [FromQuery] string? sort = null,
        CancellationToken ct = default) =>
        Ok(await conversations.ListAsync(UserId(), q, archived, page, pageSize, sort, ct));

    [HttpGet("{conversationId:guid}")]
    public async Task<IActionResult> Get(Guid conversationId, CancellationToken ct) =>
        Ok(await conversations.GetAsync(UserId(), conversationId, ct));

    [HttpPatch("{conversationId:guid}")]
    public async Task<IActionResult> Patch(Guid conversationId,
        [FromBody] PatchConversationRequest request, CancellationToken ct) =>
        Ok(await conversations.PatchAsync(UserId(), conversationId, request, ct));

    [HttpDelete("{conversationId:guid}")]
    public async Task<IActionResult> Delete(Guid conversationId, CancellationToken ct)
    {
        await conversations.DeleteAsync(UserId(), conversationId, ct);
        return NoContent();
    }

    [HttpGet("{conversationId:guid}/messages")]
    public async Task<IActionResult> Messages(Guid conversationId,
        [FromQuery] string? before, [FromQuery] int limit = 30,
        CancellationToken ct = default) =>
        Ok(await conversations.MessagesAsync(UserId(), conversationId, before, limit, ct));

    [HttpPost("{conversationId:guid}/messages")]
    [MaintenanceAiWork]
    public async Task SendMessage(Guid conversationId, [FromBody] SendMessageRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? key, CancellationToken ct)
    {
        var json = Request.GetTypedHeaders().Accept?.Any(x => x.MediaType == "application/json" && x.Quality != 0) == true;
        var prepared = await preparation.PrepareAsync(UserId(), conversationId, request.Content, key, ct, stream: !json);
        if (json)
        {
            await chat.JsonAsync(prepared, Response, HttpContext.RequestAborted);
            return;
        }
        await chat.StreamAsync(prepared, Response, HttpContext.RequestAborted);
    }
}
