using Microsoft.EntityFrameworkCore;
using Orchestra.Api.Common;
using Orchestra.Api.Models.Entities;

namespace Orchestra.Api.Modules.Conversations;

public sealed partial class ChatCredits
{
    private const int MaxAttempts = 3;
    internal const decimal MaxCostRatio = 1.25m;

    // Called only after an explicit rejection with no output, usage or possible side effect.
    // A timeout, EOF, generic 5xx or failed stream must never arrive here.
    internal async Task<(ChatDispatch? Next, decimal Released, bool Cancelled)> ResolveRejectionAsync(
        Guid requestId, ChatDispatch dispatch, string reason, ChatPlanningService planner, CancellationToken disconnected)
    {
        if (reason is not ("RATE_LIMIT" or "AUTH_REJECTED" or "MODEL_UNAVAILABLE" or
            "CONNECT_FAILED" or "PROVIDER_CONFIGURATION"))
            throw new InvalidOperationException("Unconfirmed rejection.");
        var route = dispatch.Route ?? throw new InvalidOperationException("Missing routing decision.");
        var original = route.Original;
        var prior = dispatch.Candidates.Single();
        var ct = CancellationToken.None; // Finish releasing a confirmed rejection even on disconnect.
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM ai_orchestration.ai_request WHERE request_id = {requestId} FOR UPDATE", ct);
        var request = await db.AiRequests.SingleAsync(x => x.RequestId == requestId, ct);
        var current = await AttemptAsync(requestId, ct);
        if (request.Status != "PROCESSING" || current == null || current.AttemptNumber != route.AttemptNumber ||
            current.Status is not ("SELECTED" or "SENT") || current.ModelId != prior.ModelId ||
            (current.AttemptNumber == 1 ? requestId : current.RoutingAttemptId) != route.ExecutionId ||
            original.Snapshot.RequestId != requestId || request.ChatCreditAccountId != original.Snapshot.AccountId ||
            request.SelectedModelId != current.ModelId || request.ChatPricingId != current.PricingId ||
            request.Intent != original.Decision.Profile.TaskCategory)
            throw new InvalidOperationException("Rejection does not identify the active reservation.");

        var id = original.Snapshot.AccountId;
        await LockAccountAsync(id, ct);
        var account = await db.CreditAccounts.SingleAsync(x => x.CreditAccountId == id, ct);
        var released = request.ChatReservedCredits;
        account.AvailableCredits += released;
        account.ReservedCredits -= released;
        account.Version++;
        CompleteAttempt(current, "FAILED", reason);
        AddLedger(account, request, dispatch.UserId, "RELEASE", released, released, -released, current);
        Audit(request, "CHAT_RELEASED", 0, released);
        request.ChatReservedCredits = 0;
        // The quota query must see this release. The transaction still owns both row locks.
        await db.SaveChangesAsync(ct);

        var blocked = route.BlockedProviders.ToHashSet();
        if (reason is "AUTH_REJECTED" or "CONNECT_FAILED" or "PROVIDER_CONFIGURATION")
            blocked.Add(prior.ProviderId);
        var cancelled = request.CancellationRequestedAt != null || disconnected.IsCancellationRequested;
        var ranked = original.Decision.Ranked;
        if (!cancelled && original.Decision.Profile.Retryable && route.AttemptNumber < MaxAttempts &&
            route.RankIndex + 1 < ranked.Length && DateTime.UtcNow < original.Snapshot.ExpiresAt)
        {
            PlanSnapshot? fresh;
            try
            {
                fresh = await planner.SnapshotAsync(dispatch.UserId, dispatch.ConversationId,
                    dispatch.Prompt, ct, excludeRequestId: requestId);
            }
            catch (ApiException)
            {
                // The original scope, account or conversation is no longer usable.
                fresh = null;
            }
            if (fresh != null && fresh.AccountId == id && fresh.DepartmentId == dispatch.DepartmentId &&
                fresh.Role == original.Snapshot.Role && fresh.CreditsPerUsd == request.ChatCreditsPerUsd &&
                fresh.MaxOutputTokens == dispatch.MaxOutputTokens && fresh.RecentHistory.SequenceEqual(dispatch.History))
            {
                var ceiling = ranked[0].EstimatedCredits * MaxCostRatio;
                for (var index = route.RankIndex + 1; index < ranked.Length; index++)
                {
                    var choice = ranked[index];
                    if (blocked.Contains(choice.ProviderId) || choice.EstimatedCredits > ceiling ||
                        !original.Decision.FallbackModelIds.Contains(choice.ModelId)) continue;
                    var now = DateTime.UtcNow;
                    if (disconnected.IsCancellationRequested || now >= original.Snapshot.ExpiresAt) break;
                    var candidate = ChatPlanningService.MatchChoice(fresh, original.Decision.Profile, choice, now);
                    if (candidate == null) continue;
                    var saved = original.Snapshot.Candidates.Single(c => c.ModelId == choice.ModelId &&
                        c.TaskCategory == request.Intent && c.PolicyId == choice.PolicyId);
                    if (candidate.Priority != saved.Priority || candidate.Binding != saved.Binding ||
                        candidate.InputUsdPerMillion != saved.InputUsdPerMillion ||
                        candidate.OutputUsdPerMillion != saved.OutputUsdPerMillion) continue;

                    var next = new RequestRoutingAttempt
                    {
                        RoutingAttemptId = Guid.NewGuid(), RequestId = requestId, AttemptNumber = current.AttemptNumber + 1,
                        ModelId = candidate.ModelId, Status = "SELECTED", StartedAt = now,
                        PolicyVersion = fresh.PolicyVersion, PricingId = candidate.PricingId,
                        PricingVersion = candidate.PricingVersion, InputUsdPerMillion = candidate.InputUsdPerMillion,
                        OutputUsdPerMillion = candidate.OutputUsdPerMillion,
                        RoutingReason = $"FALLBACK:{reason}:{candidate.PolicyId}"
                    };
                    request.SelectedModelId = candidate.ModelId;
                    request.ChatPricingId = candidate.PricingId;
                    request.ChatReservedCredits = choice.EstimatedCredits;
                    request.UpdatedAt = now;
                    db.RequestRoutingAttempts.Add(next);
                    Reserve(account, request, choice.EstimatedCredits, dispatch.UserId, next);
                    await db.SaveChangesAsync(ct);
                    var selected = new ChatModelCandidate(candidate.ModelId, candidate.ProviderId, candidate.DisplayName,
                        candidate.PricingId, candidate.ContextLimit);
                    var replacement = dispatch with { Candidates = [selected], Route = new ChatRoute(original, index,
                        next.AttemptNumber, next.RoutingAttemptId, blocked) };
                    replacement = await planner.ApproveAsync(replacement, next, fresh, candidate,
                        dispatch.Envelope!.Stream, ct);
                    await tx.CommitAsync(ct);
                    return (replacement, released, false);
                }
            }
        }

        cancelled |= disconnected.IsCancellationRequested;
        request.CompletedAt = request.UpdatedAt = DateTime.UtcNow;
        request.Status = cancelled ? "CANCELLED" : "FAILED";
        if (cancelled) request.CancellationRequestedAt ??= DateTime.UtcNow;
        else request.FailureCode = reason;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (null, released, cancelled);
    }
}
