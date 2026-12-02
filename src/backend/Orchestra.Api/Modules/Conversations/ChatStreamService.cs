using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Orchestra.Api.Common;
using Orchestra.Api.Data;
using Orchestra.Api.Models.Entities;

namespace Orchestra.Api.Modules.Conversations;

public sealed class ChatStreamService(OrchestraDbContext db, ChatCredits credits,
    IHttpClientFactory clients, IConfiguration config, ILogger<ChatStreamService> logger)
{
    private int MaxOutput => config.GetValue<int?>("AiChat:MaxOutputTokens") ?? 512;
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
            string.IsNullOrWhiteSpace(config["AiChat:BaseUrl"]) ||
            string.IsNullOrWhiteSpace(config["AiChat:ServiceToken"]))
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

    public async Task StreamAsync(PreparedChat chat, HttpResponse response, CancellationToken disconnected)
    {
        response.StatusCode = 200;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no";
        var answer = new StringBuilder();
        int? input = null, output = null;
        try
        {
            await EventAsync(response, "request", new { requestId = chat.RequestId }, disconnected);
            if (chat.Provider is not null)
                await EventAsync(response, "model",
                    new { modelId = chat.Provider.ModelId, displayName = chat.Provider.DisplayName }, disconnected);
            if (chat.Replay)
            {
                await ReplayAsync(chat, response, disconnected);
                return;
            }
            if (await db.AiRequests.AsNoTracking().AnyAsync(x =>
                    x.RequestId == chat.RequestId && x.CancellationRequestedAt != null,
                    CancellationToken.None))
            {
                var released = await credits.CancelBeforeProviderAsync(chat.RequestId,
                    confirmedNoProvider: true, ct: CancellationToken.None);
                await EventAsync(response, "cancelled", new
                {
                    usage = new { inputTokens = 0, outputTokens = 0 },
                    creditsSettled = 0,
                    creditsReleased = released
                }, disconnected);
                return;
            }
            using var client = clients.CreateClient("private-ai");
            using var message = new HttpRequestMessage(HttpMethod.Post, "internal/v1/chat/stream");
            message.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer", config["AiChat:ServiceToken"]);
            message.Content = JsonContent.Create(new
            {
                requestId = chat.RequestId, messages = chat.Messages,
                candidate = chat.Provider, maxOutputTokens = chat.MaxOutputTokens
            });
            using var upstream = await client.SendAsync(message,
                HttpCompletionOption.ResponseHeadersRead, disconnected);
            if (!upstream.IsSuccessStatusCode)
                throw new InvalidOperationException("The private service rejected the request.");
            await using var stream = await upstream.Content.ReadAsStreamAsync(disconnected);
            using var reader = new StreamReader(stream);
            string? eventName = null;
            var completed = false;
            var cancelledByProvider = false;
            var providerNeverStarted = false;
            while (!reader.EndOfStream)
            {
                var line = await reader.ReadLineAsync(disconnected);
                if (line is null) break;
                if (line.StartsWith("event: ", StringComparison.Ordinal))
                {
                    eventName = line[7..];
                    continue;
                }
                if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
                using var json = JsonDocument.Parse(line[6..]);
                var data = json.RootElement;
                switch (eventName)
                {
                    case "token":
                        var text = data.GetProperty("text").GetString() ?? "";
                        if (answer.Length + text.Length > 200_000)
                            throw new InvalidOperationException("Provider reply exceeds storage limit.");
                        answer.Append(text);
                        await EventAsync(response, "token", new { text }, disconnected);
                        break;
                    case "usage":
                        input = data.GetProperty("inputTokens").GetInt32();
                        output = data.GetProperty("outputTokens").GetInt32();
                        break;
                    case "completed":
                        completed = true;
                        break;
                    case "cancelled":
                        cancelledByProvider = true;
                        completed = true;
                        providerNeverStarted = data.TryGetProperty("providerStarted", out var started) &&
                            started.ValueKind == JsonValueKind.False;
                        if (data.TryGetProperty("usage", out var reported) &&
                            reported.ValueKind == JsonValueKind.Object)
                        {
                            input = reported.GetProperty("inputTokens").GetInt32();
                            output = reported.GetProperty("outputTokens").GetInt32();
                        }
                        break;
                    case "error":
                        throw new InvalidOperationException("Provider streaming error.");
                }
                if (completed) break;
            }
            if (cancelledByProvider && providerNeverStarted)
            {
                var released = await credits.CancelBeforeProviderAsync(chat.RequestId,
                    confirmedNoProvider: true, ct: CancellationToken.None);
                await EventAsync(response, "cancelled", new
                {
                    usage = new { inputTokens = 0, outputTokens = 0 },
                    creditsSettled = 0,
                    creditsReleased = released
                }, disconnected);
                return;
            }
            if (!completed || input is null || output is null || input < 0 || output < 0)
                throw new InvalidOperationException("Provider usage is unknown.");
            var settled = await credits.SettleAsync(chat.RequestId, input.Value,
                output.Value, answer.ToString(), CancellationToken.None);
            await EventAsync(response, cancelledByProvider || settled.Cancelled ? "cancelled" : "completed", new
            {
                assistantMessageId = settled.MessageId,
                usage = new { inputTokens = input, outputTokens = output },
                creditsSettled = settled.Charged,
                creditsReleased = settled.Released
            }, disconnected);
        }
        catch (Exception error)
        {
            if (chat.Replay)
            {
                logger.LogWarning(error, "Could not replay chat request {RequestId}", chat.RequestId);
                return;
            }
            logger.LogWarning(error, "Chat request {RequestId} needs reconciliation", chat.RequestId);
            bool saved;
            try
            {
                saved = await credits.MarkForReconciliationAsync(
                    chat.RequestId, answer.ToString(), CancellationToken.None);
            }
            catch (Exception reconciliationError)
            {
                logger.LogError(reconciliationError,
                    "Could not mark chat request {RequestId} for reconciliation", chat.RequestId);
                return;
            }
            if (!disconnected.IsCancellationRequested)
            {
                var state = await db.AiRequests.AsNoTracking().Where(x => x.RequestId == chat.RequestId)
                    .Select(x => x.Status).SingleAsync(CancellationToken.None);
                if (state == "CANCELLED")
                {
                    await EventAsync(response, "cancelled", new
                    {
                        usage = new { inputTokens = 0, outputTokens = 0 },
                        creditsSettled = 0,
                        partialOutputSaved = false
                    }, CancellationToken.None);
                    return;
                }
                await EventAsync(response, "error", new
                {
                    code = "PROVIDER_USAGE_UNKNOWN",
                    message = "The request needs usage reconciliation.",
                    partialOutputSaved = saved
                }, CancellationToken.None);
            }
        }
    }

    private async Task ReplayAsync(PreparedChat chat, HttpResponse response, CancellationToken ct)
    {
        var request = await db.AiRequests.AsNoTracking()
            .SingleAsync(x => x.RequestId == chat.RequestId, ct);
        if (request.Status == "CANCELLED")
        {
            var saved = await db.ConversationMessages.AsNoTracking().Where(x =>
                    x.RequestId == chat.RequestId && x.Role == "ASSISTANT")
                .Select(x => new { x.MessageId, x.Content }).SingleOrDefaultAsync(ct);
            if (saved is not null)
                await EventAsync(response, "token", new { text = saved.Content }, ct);
            var usage = await db.UsageRecords.AsNoTracking().Where(x => x.RequestId == chat.RequestId)
                .Select(x => new { x.InputTokens, x.OutputTokens, x.CreditsConsumed })
                .SingleOrDefaultAsync(ct);
            await EventAsync(response, "cancelled", new
            {
                assistantMessageId = saved?.MessageId,
                usage = new { inputTokens = usage?.InputTokens ?? 0, outputTokens = usage?.OutputTokens ?? 0 },
                creditsSettled = usage?.CreditsConsumed ?? 0
            }, ct);
            return;
        }
        if (request.Status != "COMPLETED")
        {
            await EventAsync(response, "error", new
            {
                code = request.FailureCode ?? "REQUEST_IN_PROGRESS",
                message = request.Status == "PROCESSING"
                    ? "The original request is still running." : "Inspect the saved request status.",
                partialOutputSaved = false
            }, ct);
            return;
        }
        var saved = await db.ConversationMessages.AsNoTracking().SingleAsync(x =>
            x.RequestId == chat.RequestId && x.Role == "ASSISTANT", ct);
        var usage = await db.UsageRecords.AsNoTracking().SingleAsync(x =>
            x.RequestId == chat.RequestId, ct);
        await EventAsync(response, "token", new { text = saved.Content }, ct);
        await EventAsync(response, "completed", new
        {
            assistantMessageId = saved.MessageId,
            usage = new { inputTokens = usage.InputTokens, outputTokens = usage.OutputTokens },
            creditsSettled = usage.CreditsConsumed
        }, ct);
    }

    private static async Task EventAsync(HttpResponse response, string name,
        object value, CancellationToken ct)
    {
        await response.WriteAsync($"event: {name}\ndata: " +
            JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)) +
            "\n\n", ct);
        await response.Body.FlushAsync(ct);
    }
}
