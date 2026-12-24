using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Orchestra.Api.Common;
using Orchestra.Api.Models.Entities;
using Orchestra.Api.Modules.Catalog;

namespace Orchestra.Api.Modules.Conversations;

public sealed record ExecutionClaim(Guid RequestId, Guid ExecutionId, Guid AttemptId, string Digest);
public sealed record ExecutionEnvelope(byte[] Bytes, bool Stream)
{
    public string Signature(string token, Guid correlationId)
    {
        using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(token));
        mac.AppendData(Encoding.UTF8.GetBytes($"orchestra.execute.v1/{correlationId}\n"));
        mac.AppendData(Bytes);
        return Convert.ToHexStringLower(mac.GetHashAndReset());
    }
}

public sealed partial class ChatPlanningService
{
    private static string Scope(PlanSnapshot plan, PlanCandidate model) =>
        ConversationsService.Hash(JsonSerializer.Serialize(new
        {
            plan.UserId, plan.ConversationId, plan.DepartmentId, plan.Role, plan.AccountId,
            plan.Message, plan.RecentHistory, plan.MaxOutputTokens, plan.CreditsPerUsd,
            model.ModelId, model.ProviderId, model.Binding, model.TaskCategory, model.Capabilities,
            model.Priority, model.PolicyId, model.PricingId, model.PricingVersion, model.ContextLimit,
            model.InputUsdPerMillion, model.OutputUsdPerMillion, model.EffectiveFrom, model.EffectiveTo
        }));

    // The digest, attempt and corresponding credit hold commit in the same transaction.
    internal async Task<ChatDispatch> ApproveAsync(ChatDispatch dispatch, RequestRoutingAttempt attempt,
        PlanSnapshot plan, PlanCandidate model, bool stream, CancellationToken ct)
    {
        var route = dispatch.Route!;
        var expires = route.Original.Snapshot.ExpiresAt;
        var executionId = route.ExecutionId;
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = "v1", requestId = executionId, publicRequestId = attempt.RequestId,
            attemptId = attempt.RoutingAttemptId, attempt.AttemptNumber, attempt.PricingId, attempt.PricingVersion,
            dispatch.CorrelationId, expiresAt = expires, stream, dispatch.UserId, dispatch.ConversationId,
            message = dispatch.Prompt, recentHistory = dispatch.History,
            permittedModelCandidates = new[] { new { model.ModelId, model.ProviderId, model.ContextLimit } },
            routingPolicy = new { allowFallback = false, model.PolicyId, attempt.PolicyVersion },
            serviceRestrictions = new { dispatch.DepartmentId, dispatch.MaxInputTokens }, dispatch.MaxOutputTokens
        }, JsonSerializerOptions.Web);
        var digest = Convert.ToHexStringLower(SHA256.HashData(body));
        var scope = Scope(plan, model);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ai_orchestration.chat_execution_grant
                (routing_attempt_id, execution_id, body_digest, scope_digest, expires_at)
            VALUES ({attempt.RoutingAttemptId}, {executionId}, {digest}, {scope}, {expires})
            """, ct);
        return dispatch with { Envelope = new ExecutionEnvelope(body, stream) };
    }

    // Redeem exactly once, including across workers, restarts and overlapping HTTP retries.
    public async Task<List<ChatCatalogModel>> RedeemAsync(ExecutionClaim claim, Guid correlationId,
        ReadinessCatalog catalog, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM ai_orchestration.ai_request WHERE request_id = {claim.RequestId} FOR UPDATE", ct);
        if (await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM ai_orchestration.chat_execution_grant
            WHERE execution_id = {claim.ExecutionId} AND claimed_at IS NOT NULL
            """).AnyAsync(ct))
            throw new ApiException(409, "EXECUTION_REPLAY", "Execution already claimed.");
        var request = await db.AiRequests.AsNoTracking().SingleOrDefaultAsync(r => r.RequestId == claim.RequestId &&
            r.Status == "PROCESSING" && r.CorrelationId == correlationId && r.CancellationRequestedAt == null, ct);
        if (request?.ChatCreditAccountId is not Guid accountId || request.SelectedModelId == null)
            throw Stale();
        var attempt = await db.RequestRoutingAttempts.AsNoTracking().Where(x => x.RequestId == claim.RequestId)
            .OrderByDescending(x => x.AttemptNumber).FirstOrDefaultAsync(ct);
        if (attempt == null || attempt.Status != "SELECTED" || attempt.RoutingAttemptId != claim.AttemptId ||
            request.SelectedModelId != attempt.ModelId || request.ChatPricingId != attempt.PricingId ||
            claim.ExecutionId != (attempt.AttemptNumber == 1 ? claim.RequestId : attempt.RoutingAttemptId))
            throw Stale();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM ai_orchestration.credit_account WHERE credit_account_id = {accountId} FOR UPDATE", ct);
        var user = await db.Conversations.Where(x => x.ConversationId == request.ConversationId)
            .Select(x => x.UserId).SingleAsync(ct);
        var current = await SnapshotAsync(user, request.ConversationId, request.PromptText, ct,
            request.RequestId, request.ChatReservedCredits);
        var model = current.Candidates.SingleOrDefault(x => x.ModelId == attempt.ModelId &&
            x.TaskCategory == request.Intent && x.PricingId == attempt.PricingId &&
            x.PricingVersion == attempt.PricingVersion && x.Healthy && x.Enabled && x.DepartmentAllowed);
        if (model == null || accountId != current.AccountId || current.AvailableCredits < request.ChatReservedCredits ||
            current.CreditsPerUsd != request.ChatCreditsPerUsd ||
            model.Bound(current.InputBound, current.MaxOutputTokens, current.CreditsPerUsd) != request.ChatReservedCredits)
            throw Stale();

        var binding = await catalog.ListChatModelsAsync([model.ModelId], current.DepartmentId, ct);
        if (binding.Count != 1 || binding[0].ProviderId != model.ProviderId) throw Stale();
        var scope = Scope(current, model);
        var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ai_orchestration.chat_execution_grant SET claimed_at = statement_timestamp()
            WHERE routing_attempt_id = {claim.AttemptId} AND execution_id = {claim.ExecutionId}
              AND claimed_at IS NULL AND expires_at > statement_timestamp()
              AND body_digest = {claim.Digest} AND scope_digest = {scope}
            """, ct);
        if (changed != 1) throw Stale();
        await tx.CommitAsync(ct);
        return binding;
    }
}
