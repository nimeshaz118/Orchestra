using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Orchestra.Api.Common;
using Orchestra.Api.Data;
using Orchestra.Api.Models.Entities;
using Orchestra.Api.Modules.Credits;

namespace Orchestra.Api.Modules.Conversations;

public sealed record ChatPlan(PlanSnapshot Snapshot, PlanDecision Decision, PlanCandidate Selected);

public sealed partial class ChatPlanningService(OrchestraDbContext db, IChatPlanClient client, IConfiguration config)
{
    private const int MaxInput = 32_000;

    public async Task<ChatPlan> PreviewAsync(Guid userId, Guid conversationId, string prompt, CancellationToken ct)
    {
        var snapshot = await SnapshotAsync(userId, conversationId, prompt, ct);
        var decision = await client.PlanAsync(snapshot, ct);
        return new ChatPlan(snapshot, decision, Validate(snapshot, decision, DateTime.UtcNow));
    }

    // Real submissions require the agent unless an operator explicitly selects the offline demo.
    internal async Task<ChatPlan> ForDispatchAsync(Guid userId, Guid conversationId, string prompt, CancellationToken ct)
    {
        var mode = config["AiService:IntentMode"]?.ToLowerInvariant() ?? "nemotron";
        if (mode == "offline") return await PreviewAsync(userId, conversationId, prompt, ct);
        if (mode != "nemotron")
            throw new ApiException(503, "INTENT_CONFIGURATION", "Invalid routing configuration.");
        var snapshot = await SnapshotAsync(userId, conversationId, prompt, ct);
        // Reject impossible requests before sending any text to a classifier.
        if (!snapshot.Candidates.Any(c => c.Healthy && c.ContextLimit >= snapshot.InputBound + snapshot.MaxOutputTokens &&
            c.Bound(snapshot.InputBound, snapshot.MaxOutputTokens, snapshot.CreditsPerUsd) <= snapshot.AvailableCredits))
            throw new ApiException(422, "NO_ELIGIBLE_MODEL", "No permitted model fits this request.");
        snapshot = snapshot with { IntentMode = mode };
        var decision = await client.PlanAsync(snapshot, ct);
        return new ChatPlan(snapshot, decision, Validate(snapshot, decision, DateTime.UtcNow));
    }

    internal async Task<PlanSnapshot> SnapshotAsync(Guid userId, Guid conversationId, string prompt,
        CancellationToken ct, Guid? excludeRequestId = null, decimal currentHold = 0)
    {
        var output = config.GetValue<int?>("AiChat:MaxOutputTokens") ?? 2048;
        var rate = config.GetValue<decimal?>("AiChat:CreditsPerUsd") ?? 1000m;
        if (output is < 1 or > 4096 || rate is <= 0 or > 999999999999m || decimal.Round(rate, 8) != rate)
            throw new ApiException(503, "AI_SERVICE_UNAVAILABLE", "Invalid planning configuration.");
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > 20_000)
            throw new ApiException(400, "VALIDATION_ERROR", "Supply a message containing 1–20,000 characters.");
        var owner = await (from c in db.Conversations.AsNoTracking()
            join u in db.AppUsers.AsNoTracking() on c.UserId equals u.UserId
            where c.ConversationId == conversationId && c.UserId == userId && c.DeletedAt == null &&
                u.Status == "ACTIVE" && u.DeletedAt == null && c.DepartmentId == u.DepartmentId
            select new { c.IsArchived, c.DepartmentId, u.RoleCode }).SingleOrDefaultAsync(ct)
            ?? throw new ApiException(404, "CONVERSATION_NOT_FOUND", "Conversation not found.");
        if (owner.IsArchived)
            throw new ApiException(409, "CONVERSATION_ARCHIVED", "Restore this conversation before sending.");
        var department = owner.DepartmentId;
        if (department != null && !await db.Departments.AnyAsync(d =>
                d.DepartmentId == department && d.Status == "ACTIVE", ct))
            throw new ApiException(422, "SERVICE_DISABLED", "Chat is unavailable for this department.");

        var account = await ChatCredits.AccountQuery(db, department).AsNoTracking().FirstOrDefaultAsync(ct)
            ?? throw new ApiException(422, "INSUFFICIENT_CREDITS", "No credit account is available.");
        var history = await db.ConversationMessages.AsNoTracking().Where(x =>
                x.ConversationId == conversationId && x.DeletedAt == null && x.Status == "COMPLETED" &&
                (excludeRequestId == null || x.RequestId != excludeRequestId) &&
                (x.Role == "USER" || x.Role == "ASSISTANT") && x.Content.Length > 0 && x.Content.Length <= 20_000)
            .OrderByDescending(x => x.SequenceId).Take(12)
            .Select(x => new ChatInputMessage(x.Role == "USER" ? "user" : "assistant", x.Content))
            .ToListAsync(ct);
        var size = Encoding.UTF8.GetByteCount(prompt) + 24;
        if (size > MaxInput)
            throw new ApiException(400, "VALIDATION_ERROR", "Message exceeds the input limit.");
        var kept = history.TakeWhile(t => (size += Encoding.UTF8.GetByteCount(t.Content) + 8) <= MaxInput)
            .Reverse().ToList().AsReadOnly();

        var now = DateTime.UtcNow;
        // Price the current request against its own hold plus remaining headroom.
        // AccountQuery is untracked. No balance is modified by this calculation.
        if (currentHold < 0 || currentHold > account.ReservedCredits) throw Stale();
        account.ReservedCredits -= currentHold;
        account.AvailableCredits += currentHold;
        var budget = await BudgetAsync(account, department, now, ct);
        var (candidates, revisions) = await CatalogAsync(department, now, ct);
        var version = ConversationsService.Hash(JsonSerializer.Serialize(new
        {
            userId, conversationId, owner, account.CreditAccountId, account.AvailableCredits, budget,
            candidates, revisions, output, rate, prompt, kept
        })).ToLowerInvariant();
        return new("v1", Guid.NewGuid(), Guid.NewGuid(), userId, conversationId, department, owner.RoleCode,
            version, now, now.AddSeconds(60), prompt, kept, MaxInput, output, budget,
            rate, candidates, account.CreditAccountId);
    }

    // Use the same scope precedence, UTC periods and net spend as the credit summary.
    // SnapshotAsync runs again under the account lock so simultaneous holds cannot exceed the cap.
    private async Task<decimal> BudgetAsync(CreditAccount account, Guid? department, DateTime now, CancellationToken ct)
    {
        var quota = await db.QuotaPolicies.AsNoTracking().Where(q => q.IsActive && q.EffectiveFrom <= now &&
                (q.EffectiveTo == null || q.EffectiveTo > now) &&
                (q.DepartmentId == null || q.DepartmentId == department))
            .OrderByDescending(q => q.DepartmentId != null).FirstOrDefaultAsync(ct);
        if (quota == null) return account.AvailableCredits;
        var (start, end) = CreditsService.GetPeriod(quota.PeriodType, now);
        var net = await db.CreditLedgerEntries.Where(l => l.CreditAccountId == account.CreditAccountId &&
                l.CreatedAt >= start && l.CreatedAt < end && (l.EntryType == "CONSUME" || l.EntryType == "REFUND"))
            .SumAsync(l => l.EntryType == "CONSUME" ? l.Amount : -l.Amount, ct);
        var remaining = quota.CreditLimit - Math.Max(0m, net) - account.ReservedCredits;
        return Math.Clamp(remaining, 0m, account.AvailableCredits);
    }

    private async Task<(IReadOnlyList<PlanCandidate>, string)> CatalogAsync(
        Guid? department, DateTime now, CancellationToken ct)
    {
        // An explicit denial in either applicable scope vetoes a grant for the same model and category.
        var applicable = db.RoutingPolicies.AsNoTracking().Where(p => p.IsActive &&
            (p.DepartmentId == null || p.DepartmentId == department) &&
            (p.TaskCategory == "GENERAL_PURPOSE" || p.TaskCategory == "CODING"));
        var rows = await (from policy in applicable
            join model in db.AiModels.AsNoTracking() on policy.ModelId equals model.ModelId
            join provider in db.AiProviders.AsNoTracking() on model.ProviderId equals provider.ProviderId
            join price in db.ModelPricings.AsNoTracking() on model.ModelId equals price.ModelId
            where policy.IsEnabled && !applicable.Any(denied => !denied.IsEnabled &&
                    denied.ModelId == model.ModelId && denied.TaskCategory == policy.TaskCategory) &&
                model.ModelType == "CHAT" && model.Status == "ACTIVE" && model.ContextWindowTokens > 0 &&
                provider.Status == "ACTIVE" && price.EffectiveFrom <= now &&
                (price.EffectiveTo == null || price.EffectiveTo > now) && price.CurrencyCode.Trim() == "USD" &&
                (department == null || db.DepartmentModels.Any(d => d.DepartmentId == department &&
                    d.ModelId == model.ModelId && d.IsEnabled))
            orderby policy.Priority, policy.PolicyId
            select new { policy, model, price, provider.UpdatedAt }).ToListAsync(ct);
        var ids = rows.Select(r => r.model.ModelId).Distinct().ToArray();
        if (ids.Length > 32)
            throw new ApiException(503, "CATALOG_LIMIT", "The permitted catalog exceeds the v1 planning limit.");
        var since = now.AddHours(-24);
        var metrics = await db.ModelPerformanceMetrics.AsNoTracking()
            .Where(m => ids.Contains(m.ModelId) && m.TotalRequests > 0 &&
                m.MeasurementWindowEnd >= since && m.MeasurementWindowEnd <= now)
            .GroupBy(m => new { m.ModelId, m.TaskCategory })
            .Select(g => g.OrderByDescending(m => m.MeasurementWindowEnd).ThenBy(m => m.MetricId).First())
            .ToListAsync(ct);
        // Read stored diagnostics only. A plan must never initiate a provider health check.
        var healthy = await db.Database.SqlQuery<string>($"""
            SELECT id AS "Value" FROM (
              SELECT DISTINCT ON (metadata->>'providerId') metadata->>'providerId' AS id,
                     metadata->>'providerSucceeded' AS success
              FROM ai_orchestration.system_log
              WHERE event_code = 'PROVIDER_HEALTH_CHECK' AND occurred_at BETWEEN {since} AND {now}
              ORDER BY metadata->>'providerId', occurred_at DESC, system_log_id DESC
            ) AS latest WHERE success = 'true'
            """).ToListAsync(ct);

        var result = new List<PlanCandidate>();
        foreach (var group in rows.GroupBy(r => (r.model.ModelId, r.policy.TaskCategory)))
        {
            if (group.Select(r => r.price.PricingId).Distinct().Count() != 1) continue;
            var row = group.First();
            var policy = row.policy;
            var model = row.model;
            var price = row.price;
            var metric = metrics.FirstOrDefault(m => m.ModelId == model.ModelId && m.TaskCategory == policy.TaskCategory);
            using var features = JsonDocument.Parse(model.Capabilities);
            if (features.RootElement.TryGetProperty("chat", out var chat) && chat.ValueKind != JsonValueKind.True)
                continue;
            var capabilities = new List<string> { "chat" };
            if (features.RootElement.TryGetProperty("coding", out var coding) && coding.ValueKind == JsonValueKind.True)
                capabilities.Add("coding");
            result.Add(new(model.ModelId, model.ProviderId, policy.PolicyId, policy.TaskCategory, policy.Priority,
                true, true, healthy.Contains(model.ProviderId.ToString()), capabilities.AsReadOnly(),
                model.ContextWindowTokens!.Value, price.PricingId, price.VersionNumber, price.EffectiveFrom,
                price.EffectiveTo, price.InputCostPerMillionTokens, price.OutputCostPerMillionTokens,
                model.QualityTier / 5m, metric?.AverageResponseTimeMs, metric?.MeasurementWindowEnd, model.DisplayName)
            {
                Binding = ConversationsService.Hash(JsonSerializer.Serialize(new
                    { model.ProviderModelKey, ModelUpdated = model.UpdatedAt, ProviderUpdated = row.UpdatedAt, PolicyUpdated = policy.UpdatedAt }))
            });
        }
        var revisions = ConversationsService.Hash(JsonSerializer.Serialize(rows.Select(r =>
            new { r.policy.PolicyId, Policy = r.policy.UpdatedAt, Model = r.model.UpdatedAt, Provider = r.UpdatedAt })));
        return (result.AsReadOnly(), revisions);
    }

    public static PlanCandidate Validate(PlanSnapshot snapshot, PlanDecision result, DateTime now)
    {
        if (result.SchemaVersion != "v1" || result.RulesVersion != "routing-v1" ||
            result.RequestId != snapshot.RequestId || result.CorrelationId != snapshot.CorrelationId ||
            result.PolicyVersion != snapshot.PolicyVersion || result.EstimatedInputTokens != snapshot.InputBound ||
            result.MaxOutputTokens != snapshot.MaxOutputTokens || result.Profile is null || result.FallbackModelIds is null ||
            result.Profile.TaskCategory is not ("GENERAL_PURPOSE" or "CODING") || result.Ranked is null ||
            result.Exclusions is null || result.Profile.Complexity is not ("low" or "high"))
            throw ChatPlanClient.Invalid();
        string[] capabilities = result.Profile.TaskCategory == "CODING" ? ["chat", "coding"] : ["chat"];
        if (result.Profile.RequiredCapabilities is null || !result.Profile.RequiredCapabilities.SequenceEqual(capabilities))
            throw ChatPlanClient.Invalid();
        if (now >= snapshot.ExpiresAt || result.Error == "STALE_POLICY") throw Stale();
        if (snapshot.IntentMode == "nemotron")
        {
            if (result.Error == "NEEDS_CLARIFICATION" && result.Ranked.Length == 0 &&
                result.Profile.Reason == "NEMOTRON_CLARIFY")
                throw new ApiException(422, "NEEDS_CLARIFICATION", "Please give more detail about the task.");
            if (result.Profile.Reason != "NEMOTRON") throw ChatPlanClient.Invalid();
        }
        if (result.Error == "NO_ELIGIBLE_MODEL" && result.Ranked.Length == 0)
            throw new ApiException(422, "NO_ELIGIBLE_MODEL", "No permitted model fits this request.");
        if (result.Error != null || result.Ranked.Length == 0 || snapshot.InputBound > snapshot.MaxInputTokens)
            throw ChatPlanClient.Invalid();
        var seen = new HashSet<Guid>();
        PlanCandidate? first = null;
        var previousPriority = 0;
        PlanChoice? previous = null;
        foreach (var choice in result.Ranked)
        {
            if (choice is null || !seen.Add(choice.ModelId) || choice.Score is < 0 or > 1 ||
                choice.Reason is not ("BALANCED_SCORE" or "NO_SPEED_BONUS")) throw ChatPlanClient.Invalid();
            var candidate = MatchChoice(snapshot, result.Profile, choice, now);
            if (candidate == null || candidate.Priority < previousPriority) throw ChatPlanClient.Invalid();
            if (previous != null && previousPriority == candidate.Priority &&
                (previous.Score < choice.Score ||
                 previous.Score == choice.Score && (previous.EstimatedCredits > choice.EstimatedCredits ||
                 previous.EstimatedCredits == choice.EstimatedCredits && previous.ModelId.CompareTo(choice.ModelId) > 0)))
                throw ChatPlanClient.Invalid();
            previous = choice;
            previousPriority = candidate.Priority;
            first ??= candidate;
        }
        if (result.FallbackModelIds.Length > 0)
        {
            var allowed = result.FallbackModelIds.ToHashSet();
            var expected = result.Ranked.Skip(1).Where(c => allowed.Contains(c.ModelId) &&
                c.EstimatedCredits <= result.Ranked[0].EstimatedCredits * ChatCredits.MaxCostRatio);
            if (snapshot.IntentMode != "nemotron" || !result.Profile.Retryable ||
                !result.FallbackModelIds.SequenceEqual(expected.Select(c => c.ModelId)))
                throw ChatPlanClient.Invalid();
        }
        return first!;
    }

    // A backup is checked against both the signed ranking and a freshly loaded snapshot.
    internal static PlanCandidate? MatchChoice(PlanSnapshot snapshot, PlanProfile profile, PlanChoice choice, DateTime now)
    {
        var candidate = snapshot.Candidates.SingleOrDefault(c => c.ModelId == choice.ModelId &&
            c.ProviderId == choice.ProviderId && c.PolicyId == choice.PolicyId &&
            c.TaskCategory == profile.TaskCategory && c.PricingId == choice.PricingId &&
            c.PricingVersion == choice.PricingVersion);
        if (candidate == null || !candidate.Enabled || !candidate.DepartmentAllowed || !candidate.Healthy ||
            !profile.RequiredCapabilities.All(candidate.Capabilities.Contains) ||
            candidate.EffectiveFrom > snapshot.SnapshotAt || candidate.EffectiveTo <= now ||
            candidate.ContextLimit < snapshot.InputBound + snapshot.MaxOutputTokens ||
            choice.EstimatedCredits > snapshot.AvailableCredits ||
            choice.EstimatedCredits != candidate.Bound(snapshot.InputBound, snapshot.MaxOutputTokens, snapshot.CreditsPerUsd))
            return null;
        return candidate;
    }

    internal static ApiException Stale() => new(409, "STALE_POLICY", "The planning snapshot changed. Plan again.");
}
