using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Orchestra.Api.Common;

namespace Orchestra.Api.Modules.Conversations;

public sealed record PlanCandidate(Guid ModelId, Guid ProviderId, Guid PolicyId, string TaskCategory,
    int Priority, bool Enabled, bool DepartmentAllowed, bool Healthy, IReadOnlyList<string> Capabilities,
    int ContextLimit, Guid PricingId, int PricingVersion, DateTime EffectiveFrom, DateTime? EffectiveTo,
    decimal InputUsdPerMillion, decimal OutputUsdPerMillion, decimal Quality, decimal? LatencyMs,
    DateTime? MeasuredAt, [property: JsonIgnore] string DisplayName)
{
    [JsonIgnore] public string? Binding { get; init; }

    public decimal Bound(int input, int output, decimal rate) =>
        ChatCredits.Credits((input * InputUsdPerMillion + output * OutputUsdPerMillion) / 1_000_000m, rate);
}

public sealed record PlanSnapshot(string SchemaVersion, Guid RequestId, Guid CorrelationId, Guid UserId,
    Guid ConversationId, Guid? DepartmentId, string Role, string PolicyVersion, DateTime SnapshotAt,
    DateTime ExpiresAt, string Message, IReadOnlyList<ChatInputMessage> RecentHistory, int MaxInputTokens,
    int MaxOutputTokens, decimal AvailableCredits, decimal CreditsPerUsd, IReadOnlyList<PlanCandidate> Candidates,
    [property: JsonIgnore] Guid AccountId)
{
    public string IntentMode { get; init; } = "offline";

    [JsonIgnore]
    public int InputBound => Encoding.UTF8.GetByteCount(Message) + 24 +
        RecentHistory.Sum(turn => Encoding.UTF8.GetByteCount(turn.Content) + 8);
}

public sealed record PlanProfile(string TaskCategory, string[] RequiredCapabilities, string Complexity, string Reason,
    bool Retryable = false);
public sealed record PlanChoice(Guid ModelId, Guid ProviderId, Guid PolicyId, Guid PricingId, int PricingVersion,
    decimal EstimatedCredits, decimal Score, string Reason);
public sealed record PlanExclusion(Guid ModelId, Guid PolicyId, string Reason);
public sealed record PlanDecision(string SchemaVersion, string RulesVersion, Guid RequestId, Guid CorrelationId,
    string PolicyVersion, PlanProfile Profile, int EstimatedInputTokens, int MaxOutputTokens,
    PlanChoice[] Ranked, PlanExclusion[] Exclusions, string? Error)
{
    public Guid[] FallbackModelIds { get; init; } = [];
}

public interface IChatPlanClient
{
    Task<PlanDecision> PlanAsync(PlanSnapshot snapshot, CancellationToken ct);
}

public sealed class ChatPlanClient(HttpClient client, IConfiguration config) : IChatPlanClient
{
    private static readonly JsonSerializerOptions DecisionJson = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    private static string Signature(string token, string direction, Guid id, byte[] bytes)
    {
        using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(token));
        mac.AppendData(Encoding.UTF8.GetBytes($"orchestra.plan.v1/{direction}/{id}\n"));
        mac.AppendData(bytes);
        return Convert.ToHexStringLower(mac.GetHashAndReset());
    }

    public async Task<PlanDecision> PlanAsync(PlanSnapshot snapshot, CancellationToken ct)
    {
        var token = config["AiService:ServiceToken"];
        if (string.IsNullOrWhiteSpace(token)) throw Unavailable();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(snapshot.IntentMode == "nemotron" ? 25 : 5));
        var raw = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonSerializerOptions.Web);
        using var request = new HttpRequestMessage(HttpMethod.Post, "internal/v1/plan");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-Correlation-Id", snapshot.CorrelationId.ToString());
        request.Headers.Add("X-Plan-Signature", Signature(token, "request", snapshot.CorrelationId, raw));
        request.Content = new ByteArrayContent(raw);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        try
        {
            using var reply = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (reply.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity))
                throw Unavailable();
            await reply.Content.LoadIntoBufferAsync(128 * 1024, deadline.Token);
            var data = await reply.Content.ReadAsByteArrayAsync(deadline.Token);
            var expected = Signature(token, "decision", snapshot.CorrelationId, data);
            if (!reply.Headers.TryGetValues("X-Plan-Signature", out var signatures) ||
                signatures.ToArray() is not [var signature] ||
                !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(signature), Encoding.ASCII.GetBytes(expected)))
                throw Invalid();
            var decision = JsonSerializer.Deserialize<PlanDecision>(data, DecisionJson) ?? throw Invalid();
            if ((reply.StatusCode, decision.Error) is not ((HttpStatusCode.OK, null) or
                    (HttpStatusCode.Conflict, "STALE_POLICY") or (HttpStatusCode.UnprocessableEntity, "NO_ELIGIBLE_MODEL" or "NEEDS_CLARIFICATION")))
                throw Invalid();
            return decision;
        }
        catch (JsonException) { throw Invalid(); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw Unavailable(); }
        catch (HttpRequestException) { throw Unavailable(); }
    }

    internal static ApiException Invalid() => new(502, "INVALID_PLAN", "The planner returned an invalid decision.");
    private static ApiException Unavailable() => new(503, "PLANNER_UNAVAILABLE", "Planning is unavailable.");
}
