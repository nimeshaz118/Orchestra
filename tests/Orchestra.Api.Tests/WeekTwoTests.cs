using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Orchestra.Api.Data;
using Orchestra.Api.Models.Entities;
using Orchestra.Api.Modules.Auth;
using Orchestra.Api.Modules.Conversations;
using Xunit;

namespace Orchestra.Api.Tests;

public sealed class WeekTwoFactAttribute : FactAttribute
{
    public WeekTwoFactAttribute(bool live = false)
    {
        if (Environment.GetEnvironmentVariable("ORCHESTRA_WEEK2_URL") == null ||
            Environment.GetEnvironmentVariable("ORCHESTRA_RUN_POSTGRES_TESTS") != "true" ||
            (Environment.GetEnvironmentVariable("ORCHESTRA_WEEK2_LIVE") == "true") != live)
            Skip = "Run scripts/week2.py with the appropriate provider mode.";
    }
}

// Reuse Week 1's department and pricing fixtures. The public tests run through actual HTTP on both legs.
public sealed partial class WeekOneTests
{
    private static string UsagePath =>
        $"api/v1/usage/summary?from={DateTime.UtcNow.AddDays(-1):yyyy-MM-dd}&to={DateTime.UtcNow:yyyy-MM-dd}";

    private static string Setting(string name) => Environment.GetEnvironmentVariable(name)
        ?? throw new InvalidOperationException("Run scripts/week2.py.");
    private static async Task SignIn(HttpClient client, string email)
    {
        using var response = await client.PostAsJsonAsync("api/v1/auth/login",
            new { email, password = "temporary-fixture-passphrase" });
        response.EnsureSuccessStatusCode();
        var login = await response.Content.ReadFromJsonAsync<LoginResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.AccessToken);
    }

    private static Task PublicChat(Func<OrchestraDbContext, Data, HttpClient, HttpClient, Task> run,
        bool live = false) => PostgresAuthFlowTests.WithDatabaseAsync(async connection =>
    {
        var gateway = new Uri(Setting("ORCHESTRA_WEEK2_GATEWAY"));
        var ai = new Uri(Setting("ORCHESTRA_WEEK2_URL"));
        Assert.True(gateway.IsLoopback && ai.IsLoopback);
        using var factory = new PostgresAuthFlowTests.PostgresHost(connection);
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration(
            (_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AiService:BaseUrl"] = ai.AbsoluteUri, ["AiService:ServiceToken"] = Setting("ORCHESTRA_AI_SERVICE_TOKEN"),
                ["AiService:IntentMode"] = live ? "offline" : "nemotron",
                ["AiChat:CreditsPerUsd"] = "100", ["AiChat:MaxOutputTokens"] = live ? "128" : "500"
            })));
        host.UseKestrel(options => options.Listen(IPAddress.Loopback, gateway.Port));
        using var first = host.CreateClient();
        Assert.Equal(gateway.Port, first.BaseAddress!.Port);
        using var other = host.CreateClient();
        await using var db = Context(connection);
        var data = await Seed(db);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ai_orchestration.quota_policy
                (scope_type, department_id, period_type, credit_limit, is_active, effective_from)
            VALUES ('DEPARTMENT', {data.Alpha.Department}, 'DAILY', 2, true, now())
            """);
        var users = await db.AppUsers.Where(x => x.UserId == data.Alpha.User || x.UserId == data.Beta.User).ToListAsync();
        foreach (var user in users)
        {
            user.EmailVerifiedAt = DateTime.UtcNow;
            user.PasswordHash = new PasswordHasher<AppUser>().HashPassword(user, "temporary-fixture-passphrase");
        }
        await db.SaveChangesAsync();
        await SignIn(first, "alpha@example.test");
        await SignIn(other, "beta@example.test");
        await run(db, data, first, other);
    });

    private static Task<HttpResponseMessage> Submit(HttpClient client, Guid conversation, string prompt, string key,
        bool stream = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"api/v1/conversations/{conversation}/messages")
            { Content = JsonContent.Create(new { content = prompt }) };
        request.Headers.Add("Idempotency-Key", key);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(stream ? "text/event-stream" : "application/json"));
        return client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }

    private static async Task<List<(string Name, JsonElement Value)>> Events(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        var events = new List<(string, JsonElement)>();
        foreach (var frame in (await response.Content.ReadAsStringAsync()).Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var lines = frame.Split('\n');
            events.Add((lines[0][7..], JsonSerializer.Deserialize<JsonElement>(lines[1][6..])));
        }
        Assert.Single(events.Where(e => e.Item1 is "cancelled" or "error" or "completed"));
        return events;
    }

    [WeekTwoFact]
    public Task Week2_public_json_stream_status_history_and_credits() => PublicChat(async (db, data, client, other) =>
    {
        var id = data.Alpha.Conversation;
        using var foreign = await Submit(other, id, General, "foreign");
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.False(await db.AiRequests.AnyAsync());
        using var ordinary = await Submit(client, id, General, "general", stream: false);
        var full = await ordinary.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(ordinary.IsSuccessStatusCode, full.ToString());
        Assert.Equal("Answer", full.GetProperty("answer").GetString());
        Assert.Equal(data.GeneralId, full.GetProperty("model").GetProperty("modelId").GetGuid());
        using var coding = await Submit(client, id, Coding, "coding");
        var events = await Events(coding);
        Assert.Equal(new[] { "request", "model", "token", "usage", "completed" }, events.Select(e => e.Name));
        Assert.Equal(data.CodingId, events[1].Value.GetProperty("modelId").GetGuid());
        var request = events[0].Value.GetProperty("requestId").GetGuid();
        var link = $"api/v1/ai-requests/{request}";
        var status = await client.GetFromJsonAsync<JsonElement>(link);
        Assert.Equal("completed", status.GetProperty("state").GetString());
        Assert.Equal(events[^1].Value.GetProperty("assistantMessageId").GetGuid(),
            status.GetProperty("assistantMessageId").GetGuid());
        var history = await client.GetFromJsonAsync<JsonElement>($"api/v1/conversations/{id}/messages");
        Assert.Equal(4, history.GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(link)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync(link + "/cancel", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"api/v1/conversations/{id}/messages")).StatusCode);
        using var conflict = await Submit(client, id, "changed", "coding");
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using var replay = await Submit(client, id, Coding, "coding");
        Assert.Equal(request, (await Events(replay))[0].Value.GetProperty("requestId").GetGuid());
        using var late = await client.PostAsync(link + "/cancel", null);
        Assert.Equal("completed", (await late.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString());
        var totals = await client.GetFromJsonAsync<JsonElement>(UsagePath);
        Assert.Equal(0.018m, totals.GetProperty("confirmedCreditsConsumed").GetDecimal());
        var balance = await client.GetFromJsonAsync<JsonElement>("api/v1/credits/summary");
        Assert.Equal(1.982m, balance.GetProperty("remaining").GetDecimal());
        var ledger = await client.GetFromJsonAsync<JsonElement>("api/v1/credits/transactions");
        Assert.Equal(2, ledger.EnumerateArray().Count(l => l.GetProperty("entryType").GetString() == "CONSUME"));
        Assert.Equal(2, await db.UsageRecords.CountAsync());
        Assert.Equal(2, await db.ModelPerformanceMetrics.Select(m => m.TaskCategory).Distinct().CountAsync());
        Assert.Equal(2, await db.Database.SqlQuery<int>($"""
            SELECT count(*)::integer AS "Value" FROM ai_orchestration.chat_execution_grant WHERE claimed_at IS NOT NULL
            """).SingleAsync());
        output.WriteLine($"Public JSON and SSE, request {request}, 2 charges, 0.018 consumed, 1.982 available.");
    });

    [WeekTwoFact]
    public Task Week2_public_fallback_partial_and_unknown() => PublicChat(async (db, data, client, _) =>
    {
        await BackupAsync(db, data, 1002, 1.2m);
        var id = data.Alpha.Conversation;
        using var retry = await Submit(client, id, "Retry this code", "fallback");
        var events = await Events(retry);
        Assert.Equal("completed", events.Last().Name);
        Assert.Equal(Model(1002), events[1].Value.GetProperty("modelId").GetGuid());
        Assert.Equal(2, await db.RequestRoutingAttempts.CountAsync());
        Assert.Equal(0.0144m, (await db.UsageRecords.SingleAsync()).CreditsConsumed);
        foreach (var text in new[] { "Known partial", "Unknown cost" })
        {
            using var response = await Submit(client, id, text, text);
            var frames = await Events(response);
            Assert.Equal("error", frames.Last().Name);
            var request = frames[0].Value.GetProperty("requestId").GetGuid();
            var status = await client.GetFromJsonAsync<JsonElement>($"api/v1/ai-requests/{request}");
            Assert.Equal(text == "Known partial" ? "failed" : "outcome_uncertain", status.GetProperty("state").GetString());
            Assert.Equal(1, await db.RequestRoutingAttempts.CountAsync(a => a.RequestId == request));
            var message = await db.ConversationMessages.SingleAsync(m => m.RequestId == request && m.Role == "ASSISTANT");
            Assert.Equal("Answer", message.Content);
            Assert.Equal(message.MessageId, status.GetProperty("assistantMessageId").GetGuid());
        }
        var summary = await client.GetFromJsonAsync<JsonElement>(UsagePath);
        Assert.Equal(0.0264m, summary.GetProperty("confirmedCreditsConsumed").GetDecimal());
        Assert.True(summary.GetProperty("uncertainCredits").GetDecimal() > 0);
        Assert.Equal(2, await db.UsageRecords.CountAsync());
        Assert.Equal(2, await db.CreditLedgerEntries.CountAsync(l => l.EntryType == "CONSUME"));
        var audits = await db.AuditLogs.Where(a => a.TargetType == "AI_REQUEST").Select(a => a.NewValues).ToListAsync();
        Assert.NotEmpty(audits);
        Assert.All(audits, row =>
        {
            Assert.DoesNotContain("Known partial", row!);
            Assert.DoesNotContain(Setting("ORCHESTRA_AI_SERVICE_TOKEN"), row!);
            Assert.NotEqual(JsonValueKind.Null, JsonSerializer.Deserialize<JsonElement>(row!).GetProperty("attemptId").ValueKind);
        });
    });
    [WeekTwoFact]
    public Task Week2_cancel_in_progress_preserves_usage_and_partial_text() => PublicChat(async (db, data, client, other) =>
    {
        using var response = await Submit(client, data.Alpha.Conversation, "Cancel in progress", "cancel");
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        var lines = new List<string>();
        while (await reader.ReadLineAsync() is { } line)
        {
            lines.Add(line);
            if (line.StartsWith("data: ") && lines[^2] == "event: token") break;
        }
        var request = JsonSerializer.Deserialize<JsonElement>(lines[1].AsSpan(6)).GetProperty("requestId").GetGuid();
        var path = $"api/v1/ai-requests/{request}/cancel";
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync(path, null)).StatusCode);
        using var cancel = await client.PostAsync(path, null);
        cancel.EnsureSuccessStatusCode();
        var rest = await reader.ReadToEndAsync();
        Assert.Contains("event: cancelled", rest);
        Assert.DoesNotContain("event: completed", rest);
        using var repeated = await client.PostAsync(path, null);
        Assert.Equal("cancelled", (await repeated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString());
        var status = await client.GetFromJsonAsync<JsonElement>($"api/v1/ai-requests/{request}");
        Assert.Equal("cancelled", status.GetProperty("state").GetString());
        Assert.Equal(0.012m, (await db.UsageRecords.SingleAsync()).CreditsConsumed);
        Assert.Equal(1, await db.CreditLedgerEntries.CountAsync(l => l.EntryType == "CONSUME"));
        Assert.Equal(0m, (await db.CreditAccounts.SingleAsync(c => c.DepartmentId == data.Alpha.Department)).ReservedCredits);
        var partial = await db.ConversationMessages.SingleAsync(m => m.RequestId == request && m.Role == "ASSISTANT");
        Assert.Equal(partial.MessageId, status.GetProperty("assistantMessageId").GetGuid());
        Assert.Equal("CANCELLED", partial.Status);
    });
}
