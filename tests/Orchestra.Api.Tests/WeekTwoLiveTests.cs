using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Orchestra.Api.Tests;

public sealed partial class WeekOneTests
{
    [WeekTwoFact(true)]
    public Task Week2_live_Nvidia() => LiveSample("NVIDIA", "https://integrate.api.nvidia.com/v1", false);

    [WeekTwoFact(true)]
    public Task Week2_live_OpenRouter() => LiveSample("OPENROUTER", "https://openrouter.ai/api/v1", true);

    // Isolated accounts and test rates. Each exercise permits exactly one model and one generation.
    private Task LiveSample(string provider, string endpoint, bool coding) => PublicChat(async (db, data, client, _) =>
    {
        var modelId = coding ? data.CodingId : data.GeneralId;
        var modelKey = Setting($"ORCHESTRA_{provider}_TEST_MODEL");
        var providerId = await db.AiModels.Where(m => m.ModelId == modelId).Select(m => m.ProviderId).SingleAsync();
        var credential = provider + "_API_KEY";
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ai_orchestration.ai_provider SET base_url = {endpoint}, credential_reference = {credential},
                timeout_seconds = 60 WHERE provider_id = {providerId};
            UPDATE ai_orchestration.ai_model SET provider_model_key = {modelKey} WHERE model_id = {modelId};
            UPDATE ai_orchestration.department_model SET is_enabled = false
                WHERE department_id = {data.Alpha.Department} AND model_id <> {modelId};
            """);
        var prompt = coding ? "Write a Python function returning 1. Answer with only the function." : "Reply with OK only.";
        using var response = await Submit(client, data.Alpha.Conversation, prompt, "bounded-live", stream: false);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        var request = await db.AiRequests.AsNoTracking().SingleOrDefaultAsync();
        var usage = await db.UsageRecords.AsNoTracking().SingleOrDefaultAsync();
        var attempts = await db.RequestRoutingAttempts.AsNoTracking().ToListAsync();
        var consumed = await db.CreditLedgerEntries.Where(x => x.EntryType == "CONSUME").SumAsync(x => x.Amount);
        var summary = await client.GetFromJsonAsync<JsonElement>(UsagePath);
        var measured = summary.GetProperty("confirmedCreditsConsumed").GetDecimal();
        var expected = usage == null ? (decimal?)null : decimal.Ceiling(
            ((decimal)usage.InputTokens + 4m * usage.OutputTokens) * (coding ? 2m : 1m) * 10000m) / 100000000m;
        var ok = response.IsSuccessStatusCode && request?.Status == "COMPLETED" && request.SelectedModelId == modelId &&
            attempts.Count == 1 && attempts[0].Status == "SUCCEEDED" && usage != null &&
            result.GetProperty("model").GetProperty("modelId").GetGuid() == modelId &&
            !string.IsNullOrWhiteSpace(result.GetProperty("answer").GetString()) &&
            consumed == expected && usage.CreditsConsumed == expected && measured == expected;
        var record = new
        {
            source = "live", utc = DateTime.UtcNow, provider, modelKey, modelId, providerId,
            requestId = request?.RequestId, attempts = attempts.Count, status = request?.Status ?? "NO_DISPATCH",
            inputTokens = usage?.InputTokens, outputTokens = usage?.OutputTokens, usageKnown = usage != null,
            testCredits = consumed, summaryTestCredits = measured, passed = ok
        };
        var trace = JsonSerializer.Serialize(record);
        await File.AppendAllTextAsync(Setting("ORCHESTRA_WEEK2_EVIDENCE"), trace + "\n");
        output.WriteLine(trace);
        Assert.True(ok, $"Check the redacted {provider} trace. No automatic repeat.");
    }, live: true);
}
