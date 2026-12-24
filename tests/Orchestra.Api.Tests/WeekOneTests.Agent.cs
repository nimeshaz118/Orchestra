using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Orchestra.Api.Data;
using Orchestra.Api.Modules.Conversations;
using Xunit;

namespace Orchestra.Api.Tests;

// scripts/week1.py runs the signed API and real stream reader against an isolated mock HTTPS transport.
public sealed partial class WeekOneTests
{
    private static Guid Model(int index) => Guid.Parse($"00000000-0000-0000-0000-{index:x12}");

    private static async Task BackupAsync(OrchestraDbContext db, Data data, int index, decimal multiplier)
    {
        var provider = await db.AiModels.Where(m => m.ModelId == data.CodingId).Select(m => m.ProviderId).SingleAsync();
        if (index == 1004)
        {
            provider = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO ai_orchestration.ai_provider(provider_id, provider_name, base_url)
                    VALUES ({provider}, 'Other provider', 'https://other.invalid');
                CALL ai_orchestration.api_record_provider_health_check({provider}, now(), true, 100::bigint, NULL);
                """);
        }
        var id = Model(index);
        var name = $"Model {index}";
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ai_orchestration.ai_model(model_id, provider_id, provider_model_key, display_name,
                context_window_tokens, quality_tier, capabilities)
                VALUES ({id}, {provider}, {name}, {name}, 4096, 4, jsonb_build_object('coding', true));
            INSERT INTO ai_orchestration.department_model(department_id, model_id, is_enabled)
                VALUES ({data.Alpha.Department}, {id}, true);
            INSERT INTO ai_orchestration.routing_policy(policy_name, model_id, task_category, scope_type, priority, created_by)
                VALUES ({name}, {id}, 'CODING', 'GLOBAL', {index}, {data.Alpha.User});
            INSERT INTO ai_orchestration.model_pricing(model_id, version_number, input_cost_per_million_tokens,
                output_cost_per_million_tokens, effective_from)
                VALUES ({id}, 1, {2m * multiplier}, {8m * multiplier}, now());
            """);
    }

    private Task AgentScenario(string prompt, string expectedStatus, int[] backups, decimal[] multipliers,
        int expectedAttempts, int? winner = null, string? change = null) =>
        RunAsync(async (db, data, config, client) =>
        {
            config["AiService:IntentMode"] = "nemotron";
            for (var i = 0; i < backups.Length; i++) await BackupAsync(db, data, backups[i], multipliers[i]);
            var a = data.Alpha;
            if (change == "history")
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO ai_orchestration.conversation_message(conversation_id, role, content) VALUES
                      ({a.Conversation}, 'USER', '0'), ({a.Conversation}, 'ASSISTANT', '1'),
                      ({a.Conversation}, 'USER', '2'), ({a.Conversation}, 'ASSISTANT', '3'),
                      ({a.Conversation}, 'SYSTEM', 'hidden')
                    """);
            var planner = new ChatPlanningService(db, client, config);
            var credits = new ChatCredits(db);
            var preparation = new ChatPreparationService(db, credits, planner);
            var chat = await preparation.PrepareAsync(a.User, a.Conversation, prompt, "agent", default);
            var plan = chat.Dispatch!.Route!.Original;
            Assert.Equal("NEMOTRON", plan.Decision.Profile.Reason);
            Assert.Equal(data.CodingId, plan.Selected.ModelId);
            Assert.Equal("CODING", plan.Decision.Profile.TaskCategory);
            if (change == "revoke")
                await db.DepartmentModels.Where(x => x.DepartmentId == a.Department && x.ModelId == Model(1002))
                    .ExecuteUpdateAsync(x => x.SetProperty(m => m.IsEnabled, false));
            if (change == "cancel")
                await db.AiRequests.Where(x => x.RequestId == chat.RequestId)
                    .ExecuteUpdateAsync(x => x.SetProperty(m => m.CancellationRequestedAt, DateTime.UtcNow));
            if (change == "quota")
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO ai_orchestration.quota_policy
                    (scope_type, department_id, period_type, credit_limit, is_active, effective_from)
                    VALUES ('DEPARTMENT', {a.Department}, 'DAILY', 0.01, true, now())
                    """);

            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
                { BaseAddress = new Uri(Environment.GetEnvironmentVariable("ORCHESTRA_WEEK1_URL")!) };
            var execution = new ChatExecutionService(credits, new ChatRequestStateService(db), http,
                config, NullLogger<ChatExecutionService>.Instance, planner);
            var events = new List<string>();
            await execution.StreamAsync(chat, (name, _, _) => { events.Add(name); return Task.CompletedTask; }, default);
            var attempts = await db.RequestRoutingAttempts.AsNoTracking().OrderBy(r => r.AttemptNumber).ToListAsync();
            var result = await db.AiRequests.AsNoTracking().SingleAsync();
            var ledger = await db.CreditLedgerEntries.AsNoTracking().ToListAsync();
            var account = await db.CreditAccounts.AsNoTracking().SingleAsync(c => c.DepartmentId == a.Department);
            output.WriteLine($"Nemotron fixture, ranked {plan.Decision.Ranked.Length}, attempts {attempts.Count}, " +
                $"result {result.Status}, available {account.AvailableCredits}, held {account.ReservedCredits}");
            Assert.Equal(expectedStatus, result.Status);
            Assert.Equal(expectedAttempts, attempts.Count);
            Assert.Equal(expectedAttempts, ledger.Where(l => l.EntryType == "RESERVE")
                .Select(l => l.ReservationId).Distinct().Count());
            Assert.Single(events.Where(e => e == "request"));
            Assert.Single(events.Where(e => e is "completed" or "error" or "cancelled"));
            Assert.Equal(1, await db.ConversationMessages.CountAsync(m => m.Role == "USER" && m.RequestId == result.RequestId));

            if (winner is int model)
            {
                var expectedModel = model == 0 ? data.CodingId : Model(model);
                Assert.Equal(expectedModel, result.SelectedModelId);
                Assert.Equal(new[] { "request", "model", "token", "usage", "completed" }, events);
                Assert.All(attempts.SkipLast(1), a => Assert.Equal("FAILED", a.Status));
                Assert.Equal("SUCCEEDED", attempts.Last().Status);
                var usage = await db.UsageRecords.AsNoTracking().SingleAsync();
                Assert.Equal(0.012m * (model == 0 ? 1m : multipliers[Array.IndexOf(backups, model)]), usage.CreditsConsumed);
                Assert.Equal(2m - usage.CreditsConsumed, account.AvailableCredits);
                Assert.Equal(0m, account.ReservedCredits);
                Assert.Single(ledger.Where(l => l.EntryType == "CONSUME"));
                Assert.Equal(expectedAttempts, ledger.Count(l => l.EntryType == "RELEASE"));
                var replay = await preparation.PrepareAsync(a.User, a.Conversation, prompt, "agent", default);
                Assert.Null(replay.Dispatch);
                Assert.Equal(expectedModel, replay.ReplayedModel!.ModelId);
            }
            else
            {
                Assert.False(await db.UsageRecords.AnyAsync());
                Assert.Equal(2m, account.AvailableCredits + account.ReservedCredits);
                if (expectedStatus == "RECONCILIATION_REQUIRED")
                {
                    Assert.True(account.ReservedCredits > 0);
                    if (prompt.Contains("partial")) Assert.Equal("Partial", (await db.AiResponses.SingleAsync()).ResponseText);
                }
                else Assert.Equal(0m, account.ReservedCredits);
            }
        });

    private sealed class CountingPlanner(IChatPlanClient client) : IChatPlanClient
    {
        public int Calls;

        public Task<PlanDecision> PlanAsync(PlanSnapshot snapshot, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return client.PlanAsync(snapshot, ct);
        }
    }

    [WeekOneFact]
    public Task Agent_concurrent_duplicate_submissions_plan_once() => RunAsync(async (db, data, config, client) =>
    {
        config["AiService:IntentMode"] = "nemotron";
        var counted = new CountingPlanner(client);
        async Task<PreparedChat> Submit()
        {
            await using var isolated = new OrchestraDbContext(new DbContextOptionsBuilder<OrchestraDbContext>()
                .UseNpgsql(db.Database.GetConnectionString()).Options);
            return await new ChatPreparationService(isolated, new ChatCredits(isolated),
                new ChatPlanningService(isolated, counted, config)).PrepareAsync(
                    data.Alpha.User, data.Alpha.Conversation, "First choice", "one", default);
        }

        var chats = await Task.WhenAll(Submit(), Submit(), Submit());
        Assert.Equal(1, counted.Calls);
        Assert.Single(chats.Select(chat => chat.RequestId).Distinct());
        Assert.Single(chats.Where(chat => chat.Dispatch != null));
    });

    [WeekOneFact]
    public Task Agent_primary_success_never_dispatches_backup() =>
        AgentScenario("First choice", "COMPLETED", [1002], [1m], 1, 0);

    [WeekOneFact]
    public Task Agent_limits_intent_history_and_preserves_answer_context() =>
        AgentScenario("Follow up", "COMPLETED", [1002], [1.2m], 2, 1002, "history");

    [WeekOneFact]
    public Task Agent_accepts_25_percent_and_settles_once() =>
        AgentScenario("My login screen crashes", "COMPLETED", [1002], [1.25m], 2, 1002);

    [WeekOneFact]
    public Task Agent_skips_price_above_original_cap() =>
        AgentScenario("Login issue", "COMPLETED", [1002, 1003], [1.26m, 0.90m], 2, 1003);

    [WeekOneFact]
    public Task Agent_cap_never_compounds() =>
        AgentScenario("Broken layout", "COMPLETED", [1001, 1002, 1003], [1.2m, 1.4m, 1.1m], 3, 1003);

    [WeekOneFact]
    public Task Agent_rechecks_permissions() =>
        AgentScenario("My program stopped", "COMPLETED", [1002, 1003], [1m, 1m], 2, 1003, "revoke");

    [WeekOneFact]
    public Task Agent_rechecks_quota() =>
        AgentScenario("Quota", "FAILED", [1002], [1m], 1, change: "quota");

    [WeekOneFact]
    public Task Agent_limits_execution_to_three_attempts() =>
        AgentScenario("Exhaust", "FAILED", [999, 1001, 1002], [1m, 1m, 1m], 3);

    [WeekOneFact]
    public Task Agent_switches_to_another_provider_after_auth_rejection() =>
        AgentScenario("provider outage", "COMPLETED", [1002, 1004], [1m, 1m], 2, 1004);

    [WeekOneFact]
    public Task Agent_skips_failed_provider() =>
        AgentScenario("outage", "FAILED", [1002], [1m], 1);

    [WeekOneFact]
    public Task Agent_never_retries_nonrepeatable_action() =>
        AgentScenario("no retry", "FAILED", [1002], [1m], 1);

    [WeekOneFact]
    public Task Agent_honours_cancellation() =>
        AgentScenario("Stop", "CANCELLED", [1002], [1m], 1, change: "cancel");

    [WeekOneFact]
    public Task Agent_holds_uncertain_charge() =>
        AgentScenario("uncertain", "RECONCILIATION_REQUIRED", [1002], [1m], 1);

    [WeekOneFact]
    public Task Agent_preserves_partial_answer() =>
        AgentScenario("partial", "RECONCILIATION_REQUIRED", [1002], [1m], 1);
}
