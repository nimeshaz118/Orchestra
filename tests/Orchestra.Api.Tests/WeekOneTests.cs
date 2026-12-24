using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Orchestra.Api.Common;
using Orchestra.Api.Data;
using Orchestra.Api.Modules.Conversations;
using Xunit;
using Xunit.Abstractions;

namespace Orchestra.Api.Tests;

public sealed class WeekOneFactAttribute : FactAttribute
{
    public WeekOneFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("ORCHESTRA_RUN_POSTGRES_TESTS") != "true" ||
            Environment.GetEnvironmentVariable("ORCHESTRA_WEEK1_URL") == null)
            Skip = "Use scripts/week1.py to run the isolated FastAPI/PostgreSQL checks.";
    }
}

public sealed partial class WeekOneTests(ITestOutputHelper output)
{
    private const string General = "Summarize our Python training meeting.";
    private const string Coding = "Write a Python function that sorts a list.";

    [Theory]
    [InlineData("departmentId")]
    [InlineData("modelId")]
    [InlineData("providerId")]
    [InlineData("availableCredits")]
    public void Public_message_rejects_override_fields(string key)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, string> { ["content"] = "hello", [key] = "override" });
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SendMessageRequest>(body, JsonSerializerOptions.Web));
    }

    private sealed record Scope(Guid User, Guid Department, Guid Conversation);
    private sealed record Data(Scope Alpha, Scope Beta, Guid GeneralId, Guid CodingId);

    private static async Task<Data> Seed(OrchestraDbContext db)
    {
        var a = new Scope(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var b = new Scope(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var general = Guid.NewGuid();
        var coding = Guid.NewGuid();
        var provider = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ai_orchestration.department(department_id, department_name)
                VALUES ({a.Department}, 'Alpha'), ({b.Department}, 'Beta');
            INSERT INTO ai_orchestration.app_user(user_id, email, password_hash, role_code, department_id,
                first_name, last_name, status)
                VALUES ({a.User}, 'alpha@example.test', 'unused', 'USER', {a.Department}, 'A', 'One', 'ACTIVE'),
                       ({b.User}, 'beta@example.test', 'unused', 'USER', {b.Department}, 'B', 'Two', 'ACTIVE');
            INSERT INTO ai_orchestration.conversation(conversation_id, user_id, department_id)
                VALUES ({a.Conversation}, {a.User}, {a.Department}), ({b.Conversation}, {b.User}, {b.Department});
            INSERT INTO ai_orchestration.credit_account(scope_type, department_id, available_credits)
                VALUES ('DEPARTMENT', {a.Department}, 2), ('DEPARTMENT', {b.Department}, 2);
            INSERT INTO ai_orchestration.ai_provider(provider_id, provider_name, base_url)
                VALUES ({provider}, 'Fixture', 'https://fixture.invalid/v1');
            CALL ai_orchestration.api_record_provider_health_check({provider}, now(), true, 100::bigint, NULL);
            INSERT INTO ai_orchestration.ai_model(model_id, provider_id, provider_model_key, display_name,
                context_window_tokens, quality_tier, capabilities)
                VALUES ({general}, {provider}, 'b', 'General B', 4096, 3, jsonb_build_object('coding', false)),
                       ({coding}, {provider}, 'a', 'Coding A', 4096, 5, jsonb_build_object('coding', true));
            INSERT INTO ai_orchestration.department_model(department_id, model_id, is_enabled)
                VALUES ({a.Department}, {general}, true), ({a.Department}, {coding}, true),
                       ({b.Department}, {general}, true), ({b.Department}, {coding}, false);
            INSERT INTO ai_orchestration.routing_policy(policy_name, model_id, task_category, scope_type, priority, created_by)
                VALUES ('General', {general}, 'GENERAL_PURPOSE', 'GLOBAL', 1, {a.User}),
                       ('Coding', {coding}, 'CODING', 'GLOBAL', 1, {a.User});
            INSERT INTO ai_orchestration.model_pricing(model_id, version_number, input_cost_per_million_tokens,
                output_cost_per_million_tokens, effective_from)
                VALUES ({general}, 1, 1, 4, now()), ({coding}, 7, 2, 8, now());
            """);
        return new(a, b, general, coding);
    }

    private static Task RunAsync(Func<OrchestraDbContext, Data, IConfiguration, IChatPlanClient, Task> run) =>
        PostgresAuthFlowTests.WithDatabaseAsync(async connection =>
        {
            await using var db = new OrchestraDbContext(new DbContextOptionsBuilder<OrchestraDbContext>()
                .UseNpgsql(connection).Options);
            using var config = new ConfigurationManager();
            config["AiService:ServiceToken"] = Environment.GetEnvironmentVariable("ORCHESTRA_AI_SERVICE_TOKEN");
            config["AiChat:CreditsPerUsd"] = "100";
            config["AiChat:MaxOutputTokens"] = "500";
            config["AiService:IntentMode"] = "offline";
            var origin = new Uri(Environment.GetEnvironmentVariable("ORCHESTRA_WEEK1_URL")!);
            Assert.True(origin.IsLoopback);
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = origin };
            await run(db, await Seed(db), config, new ChatPlanClient(http, config));
        });

    [WeekOneFact]
    public Task Dry_runs_enforce_department_and_leave_both_accounts_unchanged() => RunAsync(async (db, data, config, client) =>
    {
        var planner = new ChatPlanningService(db, client, config);
        var a = data.Alpha;
        var b = data.Beta;
        async Task<string> Evidence()
        {
            var accounts = await db.CreditAccounts.AsNoTracking().Where(x => x.DepartmentId != null)
                .OrderBy(x => x.DepartmentId).Select(x => new { x.AvailableCredits, x.ReservedCredits, x.Version }).ToListAsync();
            return JsonSerializer.Serialize(new { accounts, requests = await db.AiRequests.CountAsync(),
                attempts = await db.RequestRoutingAttempts.CountAsync(), ledger = await db.CreditLedgerEntries.CountAsync(),
                usage = await db.UsageRecords.CountAsync(), messages = await db.ConversationMessages.CountAsync(),
                audits = await db.AuditLogs.CountAsync() });
        }
        var before = await Evidence();
        output.WriteLine("Before " + before);
        var coding = await planner.PreviewAsync(a.User, a.Conversation, Coding, default);
        Assert.Equal(data.CodingId, coding.Selected.ModelId);
        Assert.Equal(7, coding.Selected.PricingVersion);
        var general = await planner.PreviewAsync(a.User, a.Conversation, General, default);
        Assert.Equal(data.GeneralId, general.Selected.ModelId);
        Assert.Equal(data.GeneralId, (await planner.PreviewAsync(b.User, b.Conversation, General, default)).Selected.ModelId);
        var denied = await Assert.ThrowsAsync<ApiException>(() => planner.PreviewAsync(b.User, b.Conversation, Coding, default));
        Assert.Equal("NO_ELIGIBLE_MODEL", denied.Code);
        var forbidden = await Assert.ThrowsAsync<ApiException>(() => planner.PreviewAsync(a.User, b.Conversation, Coding, default));
        Assert.Equal("CONVERSATION_NOT_FOUND", forbidden.Code);
        var choice = coding.Decision.Ranked[0];
        foreach (var changed in new[] { choice with { ModelId = Guid.NewGuid() }, choice with { ModelId = data.GeneralId },
            choice with { Score = 2 }, choice with { ProviderId = Guid.NewGuid() }, choice with { PricingVersion = 6 },
            choice with { EstimatedCredits = 0 }, choice with { PolicyId = Guid.NewGuid() } })
            Assert.Equal("INVALID_PLAN", Assert.Throws<ApiException>(() => ChatPlanningService.Validate(coding.Snapshot,
                coding.Decision with { Ranked = [changed] }, DateTime.UtcNow)).Code);
        Assert.Equal("INVALID_PLAN", Assert.Throws<ApiException>(() => ChatPlanningService.Validate(coding.Snapshot,
            coding.Decision with { PolicyVersion = new string('b', 64) }, DateTime.UtcNow)).Code);
        var stale = await client.PlanAsync(coding.Snapshot with { SnapshotAt = DateTime.UtcNow.AddMinutes(-1),
            ExpiresAt = DateTime.UtcNow.AddSeconds(-1) }, default);
        Assert.Equal("STALE_POLICY", stale.Error);
        output.WriteLine("Alpha selects Coding A and General B. Beta selects General B and rejects coding. Stale policy rejected.");
        var after = await Evidence();
        output.WriteLine("After  " + after);
        Assert.Equal(before, after);
    });

    [WeekOneFact]
    public Task Concurrent_duplicate_reserves_once_and_actual_usage_debits_once() => RunAsync(async (db, data, config, client) =>
    {
        var a = data.Alpha;
        async Task<PreparedChat> Submit()
        {
            await using var isolated = new OrchestraDbContext(new DbContextOptionsBuilder<OrchestraDbContext>()
                .UseNpgsql(db.Database.GetConnectionString()).Options);
            return await new ChatPreparationService(isolated, new ChatCredits(isolated),
                new ChatPlanningService(isolated, client, config)).PrepareAsync(a.User, a.Conversation, Coding, "same", default);
        }
        var both = await Task.WhenAll(Submit(), Submit());
        Assert.Equal(both[0].RequestId, both[1].RequestId);
        Assert.Single(both, r => r.Dispatch != null);
        var request = await db.AiRequests.AsNoTracking().SingleAsync();
        Assert.Equal("CODING", request.Intent);
        Assert.Equal("SELECTED", (await db.RequestRoutingAttempts.AsNoTracking().SingleAsync()).Status);
        Assert.Equal("RESERVE", (await db.CreditLedgerEntries.AsNoTracking().SingleAsync()).EntryType);
        var credits = new ChatCredits(db);
        var id = request.RequestId;
        var candidate = both.Single(r => r.Dispatch != null).Dispatch!.Candidates.Single();
        await new ChatRequestStateService(db).RecordSelectionAsync(id, candidate, default);
        // A later price edit must not change the reserved attempt.
        await db.ModelPricings.Where(p => p.ModelId == data.CodingId)
            .ExecuteUpdateAsync(set => set.SetProperty(p => p.OutputCostPerMillionTokens, 1000m));
        var settled = await credits.SettleAsync(id, 20, 10, "OK", false, false, default);
        Assert.Equal(0.012m, settled.Charged);
        Assert.Equal(request.ChatReservedCredits - 0.012m, settled.Released);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            credits.SettleAsync(id, 20, 10, "OK", false, false, default));
        Assert.Null((await Submit()).Dispatch);
        Assert.Equal(1, await db.UsageRecords.CountAsync());
        Assert.Equal(3, await db.CreditLedgerEntries.CountAsync());
        var account = await db.CreditAccounts.AsNoTracking().SingleAsync(c => c.DepartmentId == a.Department);
        Assert.Equal(1.988m, account.AvailableCredits);
        Assert.Equal(0, account.ReservedCredits);
        Assert.Equal("SUCCEEDED", (await db.RequestRoutingAttempts.AsNoTracking().SingleAsync()).Status);
        var audits = await db.AuditLogs.Where(l => l.CorrelationId == request.CorrelationId).ToListAsync();
        Assert.Equal(2, audits.Count);
        Assert.All(audits, l => Assert.DoesNotContain(Coding, l.NewValues!));
        output.WriteLine($"Two submissions, one hold {request.ChatReservedCredits}, charged {settled.Charged}, released {settled.Released}, balance {account.AvailableCredits}.");
    });

    [WeekOneFact]
    public Task Unknown_usage_retains_hold_and_partial_text_across_replay() => RunAsync(async (db, data, config, client) =>
    {
        var credits = new ChatCredits(db);
        var service = new ChatPreparationService(db, credits, new ChatPlanningService(db, client, config));
        var a = data.Alpha;
        var request = await service.PrepareAsync(a.User, a.Conversation, General, "unknown", default);
        Assert.True(await credits.MarkForReconciliationAsync(request.RequestId, "Partial", default));
        Assert.False(await credits.MarkForReconciliationAsync(request.RequestId, "Partial", default));
        Assert.Equal(0, await credits.CancelBeforeProviderAsync(request.RequestId, true, default));
        Assert.Null((await service.PrepareAsync(a.User, a.Conversation, General, "unknown", default)).Dispatch);
        Assert.Equal("UNKNOWN", (await db.RequestRoutingAttempts.AsNoTracking().SingleAsync()).Status);
        Assert.Equal("RECONCILIATION_REQUIRED", (await db.AiRequests.AsNoTracking().SingleAsync()).Status);
        Assert.Equal("Partial", (await db.AiResponses.AsNoTracking().SingleAsync()).ResponseText);
        Assert.Equal("RESERVE", (await db.CreditLedgerEntries.AsNoTracking().SingleAsync()).EntryType);
        var account = await db.CreditAccounts.AsNoTracking().SingleAsync(c => c.DepartmentId == a.Department);
        Assert.True(account.ReservedCredits > 0);
        Assert.Equal(2m, account.ReservedCredits + account.AvailableCredits);
        Assert.False(await db.UsageRecords.AnyAsync());
        output.WriteLine($"RECONCILIATION_REQUIRED holds {account.ReservedCredits}. No consume or release.");
    });

    [PostgresFact]
    public Task Attempt_migration_preserves_existing_history() => PostgresAuthFlowTests.WithDatabaseAsync(
        async connection =>
        {
            await using var db = Context(connection);
            var attempt = await db.RequestRoutingAttempts.AsNoTracking().SingleAsync();
            Assert.Equal("SUCCEEDED", attempt.Status);
            Assert.Null(attempt.PolicyVersion);
            Assert.Null(attempt.PricingId);
            Assert.Null(attempt.InputUsdPerMillion);
            Assert.Null(attempt.OutputUsdPerMillion);
            Assert.Null(attempt.PricingVersion);
            Assert.Equal(4m, await db.CreditAccounts.SumAsync(a => a.AvailableCredits));
        },
        async connection =>
        {
            await using var db = Context(connection);
            var data = await Seed(db);
            var id = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO ai_orchestration.ai_request(request_id, conversation_id, idempotency_key, prompt_text, status)
                    VALUES ({id}, {data.Alpha.Conversation}, 'legacy', 'hello', 'COMPLETED');
                INSERT INTO ai_orchestration.request_routing_attempt(request_id, attempt_number, model_id, status)
                    VALUES ({id}, 1, {data.GeneralId}, 'SUCCEEDED');
                """);
        });

    private static OrchestraDbContext Context(string connection) =>
        new(new DbContextOptionsBuilder<OrchestraDbContext>().UseNpgsql(connection).Options);

    [WeekOneFact]
    public Task Global_denial_quota_price_and_health_each_prevent_reservation() => RunAsync(async (db, data, config, client) =>
    {
        var a = data.Alpha;
        var planning = new ChatPlanningService(db, client, config);
        var service = new ChatPreparationService(db, new ChatCredits(db), planning);
        async Task Denied()
        {
            var error = await Assert.ThrowsAsync<ApiException>(() =>
                service.PrepareAsync(a.User, a.Conversation, Coding, "deny", default));
            Assert.Equal("NO_ELIGIBLE_MODEL", error.Code);
            Assert.False(await db.AiRequests.AnyAsync());
            Assert.False(await db.RequestRoutingAttempts.AnyAsync());
            Assert.False(await db.CreditLedgerEntries.AnyAsync());
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ai_orchestration.routing_policy(policy_name, model_id, task_category, scope_type,
                department_id, priority, created_by)
                VALUES ('Alpha allow', {data.CodingId}, 'CODING', 'DEPARTMENT', {a.Department}, 2, {a.User});
            INSERT INTO ai_orchestration.conversation_message(conversation_id, role, content)
                SELECT {a.Conversation}, 'USER', i::text FROM generate_series(1, 14) AS i;
            INSERT INTO ai_orchestration.model_performance_metrics(model_id, task_category, total_requests,
                success_rate, average_response_time_ms, currency, measurement_window_start, measurement_window_end)
                VALUES ({data.CodingId}, 'CODING', 3, 100, 320, 'USD', now() - interval '1 hour', now());
            """);
        var snapshot = (await planning.PreviewAsync(a.User, a.Conversation, Coding, default)).Snapshot;
        Assert.Equal("3", snapshot.RecentHistory.First().Content);
        Assert.Equal("14", snapshot.RecentHistory.Last().Content);
        Assert.Equal(12, snapshot.RecentHistory.Count);
        Assert.Equal(320m, snapshot.Candidates.Single(c => c.ModelId == data.CodingId).LatencyMs);
        Assert.Equal(1, snapshot.Candidates.Single(c => c.ModelId == data.CodingId).Priority);

        var global = db.RoutingPolicies.Where(x => x.ModelId == data.CodingId && x.DepartmentId == null);
        await global.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsEnabled, false));
        await Denied();
        await global.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsEnabled, true));
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ai_orchestration.quota_policy(scope_type, department_id, credit_limit)
            VALUES ('DEPARTMENT', {a.Department}, 0.10);
            """);
        await Denied();
        await db.QuotaPolicies.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false));
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ai_orchestration.model_pricing SET effective_to = clock_timestamp() WHERE model_id = {data.CodingId};
            """);
        await Denied();
        await db.ModelPricings.Where(p => p.ModelId == data.CodingId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.EffectiveTo, (DateTime?)null));
        await planning.PreviewAsync(a.User, a.Conversation, Coding, default);
        var provider = snapshot.Candidates.First().ProviderId;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            CALL ai_orchestration.api_record_provider_health_check({provider}, now(), false, 1::bigint, NULL)
            """);
        await Denied();
        output.WriteLine("Global veto, quota, expired price and failed health each blocked dispatch and left zero holds.");
    });

    private sealed class AfterPlan(IChatPlanClient client, Func<Task> change) : IChatPlanClient
    {
        public async Task<PlanDecision> PlanAsync(PlanSnapshot snapshot, CancellationToken ct)
        {
            var decision = await client.PlanAsync(snapshot, ct);
            await change();
            return decision;
        }
    }

    [WeekOneFact]
    public Task Policy_change_after_planning_aborts_before_hold() => RunAsync(async (db, data, config, client) =>
    {
        var switched = new AfterPlan(client, async () =>
        {
            Assert.Null(db.Database.CurrentTransaction);
            await db.DepartmentModels.Where(m => m.ModelId == data.CodingId && m.DepartmentId == data.Alpha.Department)
                .ExecuteUpdateAsync(set => set.SetProperty(m => m.IsEnabled, false));
        });
        var service = new ChatPreparationService(db, new ChatCredits(db), new ChatPlanningService(db, switched, config));
        var stale = await Assert.ThrowsAsync<ApiException>(() =>
            service.PrepareAsync(data.Alpha.User, data.Alpha.Conversation, Coding, "stale", default));
        Assert.Equal("STALE_POLICY", stale.Code);
        Assert.False(await db.AiRequests.AnyAsync());
        Assert.False(await db.CreditLedgerEntries.AnyAsync());
        Assert.False(await db.RequestRoutingAttempts.AnyAsync());
    });

    [WeekOneFact]
    public Task Two_conversations_compete_for_one_hold_and_release_once() => RunAsync(async (db, data, config, client) =>
    {
        var a = data.Alpha;
        var other = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ai_orchestration.conversation(conversation_id, user_id, department_id)
                VALUES ({other}, {a.User}, {a.Department});
            UPDATE ai_orchestration.credit_account SET available_credits = 0.50 WHERE department_id = {a.Department};
            """);
        // Both callers receive an affordable decision before either may acquire the account lock.
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        var racing = new AfterPlan(client, async () =>
        {
            if (Interlocked.Increment(ref count) == 2) ready.SetResult();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        });
        var connection = db.Database.GetConnectionString()!;
        async Task<PreparedChat?> Submit(Guid conversation)
        {
            await using var session = Context(connection);
            var service = new ChatPreparationService(session, new ChatCredits(session),
                new ChatPlanningService(session, racing, config));
            try { return await service.PrepareAsync(a.User, conversation, Coding, "race", default); }
            catch (ApiException error) when (error.Code == "STALE_POLICY") { return null; }
        }
        var submissions = await Task.WhenAll(Submit(a.Conversation), Submit(other));
        var winner = Assert.Single(submissions, s => s != null)!;
        var hold = await db.CreditLedgerEntries.AsNoTracking().SingleAsync();
        Assert.Equal("RESERVE", hold.EntryType);
        Assert.InRange(hold.Amount, 0.4m, 0.5m);
        var credits = new ChatCredits(db);
        Assert.Equal(hold.Amount, await credits.CancelBeforeProviderAsync(winner.RequestId, true, default));
        Assert.Equal(0m, await credits.CancelBeforeProviderAsync(winner.RequestId, true, default));
        var account = await db.CreditAccounts.AsNoTracking().SingleAsync(c => c.DepartmentId == a.Department);
        Assert.Equal(0.50m, account.AvailableCredits);
        Assert.Equal(0m, account.ReservedCredits);
        Assert.Equal(2, await db.CreditLedgerEntries.CountAsync());
        Assert.Equal(1, await db.RequestRoutingAttempts.CountAsync());
        output.WriteLine("Two plans shared 0.50 credits. One hold succeeded. Two cancellations restored 0.50 exactly once.");
    });
}
