using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Orchestra.Api.Modules.Conversations;

public sealed class ChatExecutionService(ChatCredits credits, ChatRequestStateService states,
    HttpClient client, IConfiguration config, ILogger<ChatExecutionService> logger)
{
    public async Task StreamAsync(PreparedChat chat,
        Func<string, object, CancellationToken, Task> emit, CancellationToken disconnected)
    {
        var answer = new StringBuilder();
        int? input = null, output = null;
        try
        {
            await emit("request", new { requestId = chat.RequestId }, disconnected);
            if (chat.Provider is not null)
                await emit("model",
                    new { modelId = chat.Provider.ModelId, displayName = chat.Provider.DisplayName }, disconnected);
            if (chat.Replay)
            {
                await ReplayAsync(chat, emit, disconnected);
                return;
            }
            if (await states.IsCancellationRequestedAsync(chat.RequestId, CancellationToken.None))
            {
                var released = await credits.CancelBeforeProviderAsync(chat.RequestId,
                    confirmedNoProvider: true, ct: CancellationToken.None);
                await emit("cancelled", new
                {
                    usage = new { inputTokens = 0, outputTokens = 0 },
                    creditsSettled = 0,
                    creditsReleased = released
                }, disconnected);
                return;
            }
            using var message = new HttpRequestMessage(HttpMethod.Post, "internal/v1/chat/stream");
            message.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer", config["AiService:ServiceToken"]);
            message.Content = JsonContent.Create(new
            {
                requestId = chat.RequestId, messages = chat.Messages,
                candidate = chat.Provider, maxOutputTokens = chat.MaxOutputTokens
            });
            using var upstream = await client.SendAsync(message,
                HttpCompletionOption.ResponseHeadersRead, disconnected);
            if (!upstream.IsSuccessStatusCode)
                throw new InvalidOperationException("The private service rejected the request.");
            await using var stream = await upstream.Content.ReadAsStreamAsync(disconnected);
            using var reader = new StreamReader(stream);
            string? eventName = null;
            var completed = false;
            var cancelledByProvider = false;
            var providerNeverStarted = false;
            while (!reader.EndOfStream)
            {
                var line = await reader.ReadLineAsync(disconnected);
                if (line is null) break;
                if (line.StartsWith("event: ", StringComparison.Ordinal))
                {
                    eventName = line[7..];
                    continue;
                }
                if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
                using var json = JsonDocument.Parse(line[6..]);
                var data = json.RootElement;
                switch (eventName)
                {
                    case "token":
                        var text = data.GetProperty("text").GetString() ?? "";
                        if (answer.Length + text.Length > 200_000)
                            throw new InvalidOperationException("Provider reply exceeds storage limit.");
                        answer.Append(text);
                        await emit("token", new { text }, disconnected);
                        break;
                    case "usage":
                        input = data.GetProperty("inputTokens").GetInt32();
                        output = data.GetProperty("outputTokens").GetInt32();
                        break;
                    case "completed":
                        completed = true;
                        break;
                    case "cancelled":
                        cancelledByProvider = true;
                        completed = true;
                        providerNeverStarted = data.TryGetProperty("providerStarted", out var started) &&
                            started.ValueKind == JsonValueKind.False;
                        if (data.TryGetProperty("usage", out var reported) &&
                            reported.ValueKind == JsonValueKind.Object)
                        {
                            input = reported.GetProperty("inputTokens").GetInt32();
                            output = reported.GetProperty("outputTokens").GetInt32();
                        }
                        break;
                    case "error":
                        throw new InvalidOperationException("Provider streaming error.");
                }
                if (completed) break;
            }
            if (cancelledByProvider && providerNeverStarted)
            {
                var released = await credits.CancelBeforeProviderAsync(chat.RequestId,
                    confirmedNoProvider: true, ct: CancellationToken.None);
                await emit("cancelled", new
                {
                    usage = new { inputTokens = 0, outputTokens = 0 },
                    creditsSettled = 0,
                    creditsReleased = released
                }, disconnected);
                return;
            }
            if (!completed || input is null || output is null || input < 0 || output < 0)
                throw new InvalidOperationException("Provider usage is unknown.");
            var settled = await credits.SettleAsync(chat.RequestId, input.Value,
                output.Value, answer.ToString(), CancellationToken.None);
            if (settled.EmptyResponse)
            {
                logger.LogWarning("Model returned no answer for chat request {RequestId}", chat.RequestId);
                await emit("error", new
                {
                    code = "EMPTY_MODEL_RESPONSE",
                    message = "The model finished without returning an answer. Try again with a new message key.",
                    usage = new { inputTokens = input, outputTokens = output },
                    creditsSettled = settled.Charged,
                    creditsReleased = settled.Released
                }, disconnected);
                return;
            }
            await emit(cancelledByProvider || settled.Cancelled ? "cancelled" : "completed", new
            {
                assistantMessageId = settled.MessageId,
                usage = new { inputTokens = input, outputTokens = output },
                creditsSettled = settled.Charged,
                creditsReleased = settled.Released
            }, disconnected);
        }
        catch (Exception error)
        {
            if (chat.Replay)
            {
                logger.LogWarning(error, "Could not replay chat request {RequestId}", chat.RequestId);
                return;
            }
            logger.LogWarning(error, "Chat request {RequestId} needs reconciliation", chat.RequestId);
            bool saved;
            try
            {
                saved = await credits.MarkForReconciliationAsync(
                    chat.RequestId, answer.ToString(), CancellationToken.None);
            }
            catch (Exception reconciliationError)
            {
                logger.LogError(reconciliationError,
                    "Could not mark chat request {RequestId} for reconciliation", chat.RequestId);
                return;
            }
            if (!disconnected.IsCancellationRequested)
            {
                var state = await states.StatusAsync(chat.RequestId, CancellationToken.None);
                if (state == "CANCELLED")
                {
                    await emit("cancelled", new
                    {
                        usage = new { inputTokens = 0, outputTokens = 0 },
                        creditsSettled = 0,
                        partialOutputSaved = false
                    }, CancellationToken.None);
                    return;
                }
                await emit("error", new
                {
                    code = "PROVIDER_USAGE_UNKNOWN",
                    message = "The request needs usage reconciliation.",
                    partialOutputSaved = saved
                }, CancellationToken.None);
            }
        }
    }

    private async Task ReplayAsync(PreparedChat chat,
        Func<string, object, CancellationToken, Task> emit, CancellationToken ct)
    {
        var saved = await states.GetReplayAsync(chat.RequestId, ct);
        if (saved.Status == "CANCELLED")
        {
            if (saved.AssistantText is not null)
                await emit("token", new { text = saved.AssistantText }, ct);
            await emit("cancelled", new
            {
                assistantMessageId = saved.AssistantMessageId,
                usage = new { inputTokens = saved.InputTokens, outputTokens = saved.OutputTokens },
                creditsSettled = saved.CreditsSettled
            }, ct);
            return;
        }
        if (saved.Status != "COMPLETED")
        {
            await emit("error", new
            {
                code = saved.FailureCode ?? "REQUEST_IN_PROGRESS",
                message = saved.Status == "PROCESSING"
                    ? "The original request is still running."
                    : saved.FailureCode == "EMPTY_MODEL_RESPONSE"
                        ? "The model finished without returning an answer. Try again with a new message key."
                        : "Inspect the saved request status.",
                partialOutputSaved = false
            }, ct);
            return;
        }
        await emit("token", new { text = saved.AssistantText }, ct);
        await emit("completed", new
        {
            assistantMessageId = saved.AssistantMessageId,
            usage = new { inputTokens = saved.InputTokens, outputTokens = saved.OutputTokens },
            creditsSettled = saved.CreditsSettled
        }, ct);
    }
}
