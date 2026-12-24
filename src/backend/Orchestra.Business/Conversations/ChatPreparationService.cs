using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Orchestra.Api.Common;
using Orchestra.Api.Data;
using Orchestra.Api.Models.Entities;

namespace Orchestra.Api.Modules.Conversations;

public sealed class ChatPreparationService(OrchestraDbContext db, ChatCredits credits, ChatPlanningService planner)
{
    // Coalesce in-flight submissions on this gateway before spending a classifier call.
    // PostgreSQL remains authoritative for reservations and replay across instances.
    private static readonly ConcurrentDictionary<string, TaskCompletionSource> Pending = new();

    public async Task<PreparedChat> PrepareAsync(Guid userId, Guid conversationId,
        string? content, string? clientKey, CancellationToken ct, bool stream = true)
    {
        var prompt = content?.Trim();
        if (prompt is null || prompt.Length is < 1 or > 20_000)
            throw new ApiException(400, "VALIDATION_ERROR", "Content must contain 1–20,000 characters.");
        if (string.IsNullOrWhiteSpace(clientKey) || clientKey.Length > 150)
            throw new ApiException(400, "VALIDATION_ERROR", "Supply an Idempotency-Key (up to 150 characters).");

        var key = ConversationsService.Hash(userId + ":" + conversationId + ":" + clientKey);
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        while (true)
        {
            var owner = Pending.GetOrAdd(key, signal);
            if (owner == signal) break;
            await owner.Task.WaitAsync(ct);
        }
        try { return await PrepareOnceAsync(userId, conversationId, prompt, key, stream, ct); }
        finally
        {
            Pending.TryRemove(key, out _);
            signal.SetResult();
        }
    }

    private async Task<PreparedChat> PrepareOnceAsync(Guid userId, Guid conversationId, string prompt,
        string key, bool stream, CancellationToken ct)
    {
        var replay = await ReplayAsync(userId, conversationId, key, prompt, ct);
        if (replay != null) return replay;
        if (await db.AiRequests.AsNoTracking().AnyAsync(x => x.ConversationId == conversationId &&
            x.Conversation.UserId == userId && x.IdempotencyKey != key && (x.Status == "QUEUED" || x.Status == "PROCESSING"), ct))
            throw new ApiException(409, "REQUEST_IN_PROGRESS",
                "Wait for this conversation's current request to finish.");
        var plan = await planner.ForDispatchAsync(userId, conversationId, prompt, ct);
        var snapshot = plan.Snapshot;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM ai_orchestration.conversation WHERE conversation_id = {conversationId} FOR UPDATE", ct);
        replay = await ReplayAsync(userId, conversationId, key, prompt, ct);
        if (replay != null) return replay;
        if (await db.AiRequests.AnyAsync(x => x.ConversationId == conversationId &&
            (x.Status == "QUEUED" || x.Status == "PROCESSING"), ct))
            throw new ApiException(409, "REQUEST_IN_PROGRESS",
                "Wait for this conversation's current request to finish.");

        await credits.LockAccountAsync(snapshot.AccountId, ct);
        var current = await planner.SnapshotAsync(userId, conversationId, prompt, ct);
        if (current.PolicyVersion != snapshot.PolicyVersion || current.AccountId != snapshot.AccountId)
            throw ChatPlanningService.Stale();
        var now = DateTime.UtcNow;
        var selected = ChatPlanningService.Validate(snapshot, plan.Decision, now);
        var account = await db.CreditAccounts.SingleAsync(a => a.CreditAccountId == snapshot.AccountId, ct);
        await db.Entry(account).ReloadAsync(ct);
        var reserved = selected.Bound(snapshot.InputBound, snapshot.MaxOutputTokens, snapshot.CreditsPerUsd);
        var request = new AiRequest
        {
            RequestId = snapshot.RequestId, ConversationId = conversationId, IdempotencyKey = key,
            CorrelationId = snapshot.CorrelationId, PromptText = prompt, PromptHash = ConversationsService.Hash(prompt),
            Intent = selected.TaskCategory, SelectedModelId = selected.ModelId, ChatPricingId = selected.PricingId,
            ChatCreditAccountId = account.CreditAccountId, ChatReservedCredits = reserved,
            ChatCreditsPerUsd = snapshot.CreditsPerUsd, Status = "PROCESSING", RequestedAt = now,
            StartedAt = now, UpdatedAt = now
        };
        db.AiRequests.Add(request);
        var attempt = new RequestRoutingAttempt
        {
            RoutingAttemptId = Guid.NewGuid(), RequestId = request.RequestId, AttemptNumber = 1,
            ModelId = selected.ModelId, Status = "SELECTED", StartedAt = now,
            PolicyVersion = snapshot.PolicyVersion, PricingId = selected.PricingId,
            PricingVersion = selected.PricingVersion, InputUsdPerMillion = selected.InputUsdPerMillion,
            OutputUsdPerMillion = selected.OutputUsdPerMillion, RoutingReason = selected.PolicyId.ToString()
        };
        db.RequestRoutingAttempts.Add(attempt);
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
        var candidate = new ChatModelCandidate(selected.ModelId, selected.ProviderId, selected.DisplayName,
            selected.PricingId, selected.ContextLimit);
        var dispatch = new ChatDispatch(userId, conversationId, request.CorrelationId,
            snapshot.DepartmentId, prompt, snapshot.RecentHistory, [candidate], snapshot.InputBound, snapshot.MaxOutputTokens,
            new ChatRoute(plan, 0, 1, request.RequestId, new HashSet<Guid>()));
        dispatch = await planner.ApproveAsync(dispatch, attempt, snapshot, selected, stream, ct);
        await tx.CommitAsync(ct);
        return new PreparedChat(request.RequestId, dispatch);
    }

    private async Task<PreparedChat?> ReplayAsync(Guid userId, Guid conversationId, string key, string prompt,
        CancellationToken ct)
    {
        var previous = await db.AiRequests.AsNoTracking().SingleOrDefaultAsync(x => x.IdempotencyKey == key &&
            x.ConversationId == conversationId && x.Conversation.UserId == userId && x.Conversation.DeletedAt == null, ct);
        if (previous == null) return null;
        if (previous.PromptHash != ConversationsService.Hash(prompt))
            throw new ApiException(409, "IDEMPOTENCY_CONFLICT", "This key was used for a different prompt.");
        var name = await db.AiModels.AsNoTracking().Where(x =>
            x.ModelId == previous.SelectedModelId).Select(x => x.DisplayName).FirstOrDefaultAsync(ct);
        return new PreparedChat(previous.RequestId, null, previous.SelectedModelId is Guid id
            ? new MessageModelDto(id, name ?? "AI model") : null);
    }
}
