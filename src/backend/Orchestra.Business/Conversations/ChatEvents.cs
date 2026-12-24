using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Orchestra.Api.Modules.Conversations;

// Both private representations are normalized here, before any public output or accounting.
internal static class ChatEvents
{
    private static InvalidDataException Invalid() => new("Invalid private generation response.");

    internal static async IAsyncEnumerable<(string Name, JsonElement Data)> ReadAsync(
        HttpContent content, ExecutionEnvelope envelope, Guid executionId, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!envelope.Stream)
        {
            await content.LoadIntoBufferAsync(3_000_000, ct);
            var body = JsonSerializer.Deserialize<JsonElement>(await content.ReadAsByteArrayAsync(ct));
            if (body.GetProperty("requestId").GetGuid() != executionId) throw Invalid();
            var state = body.GetProperty("completionStatus").GetString();
            var started = body.GetProperty("providerStarted").GetBoolean();
            var text = body.GetProperty("answer").GetString();
            if (!started && state == "cancelled" && string.IsNullOrEmpty(text) &&
                body.GetProperty("usage").ValueKind == JsonValueKind.Null)
            {
                yield return ("cancelled", body);
                yield break;
            }
            yield return ("model", JsonSerializer.SerializeToElement(new
            {
                modelId = body.GetProperty("selectedModelId"), providerId = body.GetProperty("selectedProviderId")
            }));
            if (!string.IsNullOrEmpty(text))
                yield return ("token", JsonSerializer.SerializeToElement(new { text }));
            if (body.GetProperty("usage") is { ValueKind: JsonValueKind.Object } usage)
                yield return ("usage", usage);
            yield return (state switch
            {
                "completed" or "partial" => "completed", "cancelled" => "cancelled",
                "outcome_uncertain" => "error", _ => throw Invalid()
            }, body);
            yield break;
        }

        if (content.Headers.ContentType?.MediaType != "text/event-stream") throw Invalid();
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        string? name = null;
        var remaining = 8_000_000;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            remaining -= line.Length + 1;
            if (remaining < 0 || line.Length > 2_000_000) throw Invalid();
            if (line.Length == 0 || line.StartsWith(':')) continue;
            if (line.StartsWith("event: ", StringComparison.Ordinal) && name == null)
            {
                name = line[7..];
                continue;
            }
            if (name == null || !line.StartsWith("data: ", StringComparison.Ordinal)) throw Invalid();
            yield return (name, JsonSerializer.Deserialize<JsonElement>(line.AsSpan(6)));
            name = null;
        }
    }
}
