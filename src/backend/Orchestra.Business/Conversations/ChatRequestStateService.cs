using Microsoft.EntityFrameworkCore;
using Orchestra.Api.Data;

namespace Orchestra.Api.Modules.Conversations;

public sealed record ChatReplayState(string Status, string? FailureCode,
    Guid? AssistantMessageId, string? AssistantText, int InputTokens,
    int OutputTokens, decimal CreditsSettled);

public sealed class ChatRequestStateService(OrchestraDbContext db)
{
    public Task<bool> IsCancellationRequestedAsync(Guid requestId, CancellationToken ct) =>
        db.AiRequests.AsNoTracking().AnyAsync(x =>
            x.RequestId == requestId && x.CancellationRequestedAt != null, ct);

    public Task<string> StatusAsync(Guid requestId, CancellationToken ct) =>
        db.AiRequests.AsNoTracking().Where(x => x.RequestId == requestId)
            .Select(x => x.Status).SingleAsync(ct);

    public async Task RecordSelectionAsync(Guid requestId, ChatModelCandidate candidate, CancellationToken ct)
    {
        var saved = await db.AiRequests.Where(x => x.RequestId == requestId &&
                x.Status == "PROCESSING" && x.SelectedModelId == null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.SelectedModelId, candidate.ModelId)
                .SetProperty(x => x.ChatPricingId, candidate.PricingId)
                .SetProperty(x => x.UpdatedAt, DateTime.UtcNow), ct);
        if (saved != 1)
            throw new InvalidOperationException("The selected chat model could not be recorded.");
    }

    public async Task<ChatReplayState> GetReplayAsync(Guid requestId, CancellationToken ct)
    {
        var request = await db.AiRequests.AsNoTracking()
            .SingleAsync(x => x.RequestId == requestId, ct);
        if (request.Status is not ("COMPLETED" or "CANCELLED"))
            return new ChatReplayState(request.Status, request.FailureCode,
                null, null, 0, 0, 0);

        var message = await db.ConversationMessages.AsNoTracking()
            .Where(x => x.RequestId == requestId && x.Role == "ASSISTANT")
            .Select(x => new { x.MessageId, x.Content })
            .SingleOrDefaultAsync(ct);
        var usage = await db.UsageRecords.AsNoTracking()
            .Where(x => x.RequestId == requestId)
            .Select(x => new { x.InputTokens, x.OutputTokens, x.CreditsConsumed })
            .SingleOrDefaultAsync(ct);

        if (request.Status == "COMPLETED" && (message is null || usage is null))
            throw new InvalidOperationException("Completed chat has no saved response or usage.");
        return new ChatReplayState(request.Status, request.FailureCode,
            message?.MessageId, message?.Content, usage?.InputTokens ?? 0,
            usage?.OutputTokens ?? 0, usage?.CreditsConsumed ?? 0);
    }
}
