using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Orchestra.Api.Common;
using Orchestra.Api.Data;
using Orchestra.Api.Models.Entities;

namespace Orchestra.Api.Modules.Conversations;

public sealed class ChatPreparationService(OrchestraDbContext db, ChatCredits credits, IConfiguration config)
{
    private int MaxOutput => config.GetValue<int?>("AiChat:MaxOutputTokens") ?? 2048;
    private decimal Rate => config.GetValue<decimal?>("AiChat:CreditsPerUsd") ?? 1000m;

    public async Task<PreparedChat> PrepareAsync(Guid userId, Guid conversationId,
        string? content, string? clientKey, CancellationToken ct)
    {
        var prompt = content?.Trim();
        if (prompt is null || prompt.Length is < 1 or > 20_000)
            throw new ApiException(400, "VALIDATION_ERROR", "Content must contain 1–20,000 characters.");
        if (string.IsNullOrWhiteSpace(clientKey) || clientKey.Length > 150)
            throw new ApiException(400, "VALIDATION_ERROR", "Supply an Idempotency-Key (up to 150 characters).");
        if (MaxOutput is < 1 or > 4096 || Rate <= 0 ||
            string.IsNullOrWhiteSpace(config["AiService:BaseUrl"]) ||
            string.IsNullOrWhiteSpace(config["AiService:ServiceToken"]))
            throw new ApiException(503, "AI_SERVICE_UNAVAILABLE", "The private AI service is not configured.");

        var dbKey = ConversationsService.Hash(userId + ":" + conversationId + ":" + clientKey);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({dbKey}, 0))", ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM ai_orchestration.conversation WHERE conversation_id = {conversationId} FOR UPDATE", ct);
        var conversation = await db.Conversations.AsNoTracking().SingleOrDefaultAsync(x =>
            x.ConversationId == conversationId && x.UserId == userId && x.DeletedAt == null, ct)
            ?? throw new ApiException(404, "CONVERSATION_NOT_FOUND", "Conversation not found.");

        var previous = await db.AiRequests.AsNoTracking()
            .SingleOrDefaultAsync(x => x.IdempotencyKey == dbKey, ct);
        if (previous is not null)
        {
            if (previous.PromptHash != ConversationsService.Hash(prompt))
                throw new ApiException(409, "IDEMPOTENCY_CONFLICT", "This key was used for a different prompt.");
            var name = await db.AiModels.AsNoTracking().Where(x =>
                x.ModelId == previous.SelectedModelId).Select(x => x.DisplayName).FirstOrDefaultAsync(ct);
            await tx.CommitAsync(ct);
            return new PreparedChat(previous.RequestId, conversationId, true, previous.Status,
                previous.SelectedModelId is Guid modelId
                    ? new SelectedProvider(modelId, name ?? "AI model", "", "", null, 0)
                    : null, null, MaxOutput);
        }

        if (conversation.IsArchived)
            throw new ApiException(409, "CONVERSATION_ARCHIVED", "Restore this conversation before sending.");
        if (await db.AiRequests.AnyAsync(x => x.ConversationId == conversationId &&
            (x.Status == "QUEUED" || x.Status == "PROCESSING"), ct))
            throw new ApiException(409, "REQUEST_IN_PROGRESS",
                "Wait for this conversation's current request to finish.");
        if (conversation.DepartmentId is Guid departmentId &&
            !await db.Departments.AsNoTracking().AnyAsync(x =>
                x.DepartmentId == departmentId && x.Status == "ACTIVE", ct))
            throw new ApiException(422, "SERVICE_DISABLED", "Chat is unavailable for this department.");

        var now = DateTime.UtcNow;
        var candidate = await (
            from policy in db.RoutingPolicies.AsNoTracking()
            join model in db.AiModels.AsNoTracking() on policy.ModelId equals model.ModelId
            join provider in db.AiProviders.AsNoTracking() on model.ProviderId equals provider.ProviderId
            join pricing in db.ModelPricings.AsNoTracking() on model.ModelId equals pricing.ModelId
            where policy.IsActive && policy.IsEnabled &&
                  policy.TaskCategory == "GENERAL_PURPOSE" &&
                  (policy.DepartmentId == null || policy.DepartmentId == conversation.DepartmentId) &&
                  model.ModelType == "CHAT" && model.Status == "ACTIVE" &&
                  provider.Status == "ACTIVE" &&
                  pricing.EffectiveFrom <= now &&
                  (pricing.EffectiveTo == null || pricing.EffectiveTo > now) &&
                  pricing.CurrencyCode.Trim() == "USD" &&
                  (conversation.DepartmentId == null || db.DepartmentModels.Any(enabled =>
                       enabled.DepartmentId == conversation.DepartmentId &&
                       enabled.ModelId == model.ModelId && enabled.IsEnabled))
            orderby policy.DepartmentId == conversation.DepartmentId descending, policy.Priority
            select new { model, provider, pricing }
        ).FirstOrDefaultAsync(ct);
        if (candidate is null)
            throw new ApiException(503, "NO_ELIGIBLE_MODEL", "No active, priced chat model is available.");

        var maxInput = Math.Min(32_000, (candidate.model.ContextWindowTokens ?? 8192) - MaxOutput - 128);
        if (maxInput < 1 || Encoding.UTF8.GetByteCount(prompt) + 128 > maxInput)
            throw new ApiException(400, "VALIDATION_ERROR", "The prompt exceeds the selected model's input limit.");
        var history = await db.ConversationMessages.AsNoTracking().Where(x =>
            x.ConversationId == conversationId && x.DeletedAt == null && x.Status == "COMPLETED" &&
            (x.Role == "USER" || x.Role == "ASSISTANT"))
            .OrderByDescending(x => x.SequenceId).Take(12)
            .Select(x => new ChatInputMessage(x.Role == "USER" ? "user" : "assistant", x.Content))
            .ToListAsync(ct);
        history.Reverse();
        history.Add(new ChatInputMessage("user", prompt));
        while (history.Count > 1 &&
               history.Sum(x => Encoding.UTF8.GetByteCount(x.Content) + 32) + 128 > maxInput)
            history.RemoveAt(0);

        var account = await credits.FindAccountAsync(conversation.DepartmentId, ct)
            ?? throw new ApiException(422, "INSUFFICIENT_CREDITS", "No credit account is available.");
        await credits.LockAccountAsync(account.CreditAccountId, ct);
        await db.Entry(account).ReloadAsync(ct);
        var reserved = ChatCredits.Credits(
            ChatCredits.Cost(maxInput, MaxOutput, candidate.pricing), Rate);
        var request = new AiRequest
        {
            RequestId = Guid.NewGuid(), ConversationId = conversationId,
            IdempotencyKey = dbKey, CorrelationId = Guid.NewGuid(),
            PromptText = prompt, PromptHash = ConversationsService.Hash(prompt),
            SelectedModelId = candidate.model.ModelId, ChatCreditAccountId = account.CreditAccountId,
            ChatPricingId = candidate.pricing.PricingId, ChatReservedCredits = reserved,
            ChatCreditsPerUsd = Rate, Status = "PROCESSING", RequestedAt = now,
            StartedAt = now, UpdatedAt = now
        };
        db.AiRequests.Add(request);
        await db.SaveChangesAsync(ct);
        db.ConversationMessages.Add(new ConversationMessage
        {
            MessageId = Guid.NewGuid(), ConversationId = conversationId, RequestId = request.RequestId,
            Role = "USER", Content = prompt, Status = "COMPLETED", CreatedAt = now
        });
        credits.Reserve(account, request, reserved, userId);
        await db.SaveChangesAsync(ct);
        await db.Conversations.Where(x => x.ConversationId == conversationId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.UpdatedAt, now), ct);
        await tx.CommitAsync(ct);
        return new PreparedChat(request.RequestId, conversationId, false, "PROCESSING",
            new SelectedProvider(candidate.model.ModelId, candidate.model.DisplayName,
                candidate.model.ProviderModelKey, candidate.provider.BaseUrl,
                candidate.provider.CredentialReference, candidate.provider.TimeoutSeconds),
            history, MaxOutput);
    }
}
