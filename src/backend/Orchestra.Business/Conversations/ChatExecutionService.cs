using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Orchestra.Api.Modules.Conversations;

public sealed class ChatExecutionService(ChatCredits credits, ChatRequestStateService states,
    HttpClient client, IConfiguration config, ILogger<ChatExecutionService> logger, ChatPlanningService planner)
{
    public async Task StreamAsync(PreparedChat chat,
        Func<string, object, CancellationToken, Task> emit, CancellationToken disconnected)
    {
        // One public request, one immutable ranking. Each private send needs a committed hold.
        var dispatch = chat.Dispatch;
        do
        {
            dispatch = await RunAttemptAsync(chat with { Dispatch = dispatch }, emit, disconnected);
        } while (dispatch != null);
    }

    private async Task<ChatDispatch?> RunAttemptAsync(PreparedChat chat,
        Func<string, object, CancellationToken, Task> emit, CancellationToken disconnected)
    {
        var answer = new StringBuilder();
        int? input = null, output = null;
        var dispatch = chat.Dispatch;
        var submitted = false;
        try
        {
            if (dispatch?.Route is not { AttemptNumber: > 1 })
                await emit("request", new { requestId = chat.RequestId }, disconnected);
            if (dispatch is null)
            {
                if (chat.ReplayedModel is not null)
                    await emit("model", chat.ReplayedModel, disconnected);
                await ReplayAsync(chat, emit, disconnected);
                return null;
            }
            if (disconnected.IsCancellationRequested || await states.IsCancellationRequestedAsync(chat.RequestId, CancellationToken.None))
            {
                var released = await credits.CancelBeforeProviderAsync(chat.RequestId,
                    confirmedNoProvider: true, ct: CancellationToken.None);
                await EmitCancelledBeforeProviderAsync(released, emit, disconnected);
                return null;
            }
            using var message = new HttpRequestMessage(HttpMethod.Post, "internal/chat/stream");
            message.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer", config["AiService:ServiceToken"]);
            message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            message.Headers.Add("X-Correlation-Id", dispatch.CorrelationId.ToString());
            message.Content = JsonContent.Create(new
            {
                requestId = dispatch.Route?.ExecutionId ?? chat.RequestId,
                dispatch.UserId,
                dispatch.ConversationId,
                message = dispatch.Prompt,
                recentHistory = dispatch.History,
                permittedModelCandidates = dispatch.Candidates.Select(candidate =>
                    new { candidate.ModelId, candidate.ProviderId, candidate.ContextLimit }),
                routingPolicy = new { allowFallback = false },
                serviceRestrictions = new { dispatch.DepartmentId, dispatch.MaxInputTokens },
                dispatch.MaxOutputTokens
            });
            submitted = true;
            using var upstream = await client.SendAsync(message,
                HttpCompletionOption.ResponseHeadersRead, disconnected);
            if (!upstream.IsSuccessStatusCode)
            {
                if (!upstream.Headers.TryGetValues("X-Orchestra-Provider-Started", out var startedValues) ||
                    !startedValues.SequenceEqual(["false"]))
                    throw new InvalidOperationException("The private service rejected the request.");

                if (upstream.Headers.TryGetValues("X-Orchestra-Rejection", out var reasons) &&
                    reasons.SequenceEqual(["PROVIDER_CONFIGURATION"]))
                    return await RejectAsync(chat.RequestId, dispatch, "PROVIDER_CONFIGURATION", emit, disconnected);
                var code = upstream.StatusCode == HttpStatusCode.UnprocessableEntity
                    ? "NO_ELIGIBLE_MODEL" : "AI_SERVICE_UNAVAILABLE";
                var outcome = await credits.FailBeforeProviderAsync(chat.RequestId, code, CancellationToken.None);
                if (outcome.Cancelled)
                    await EmitCancelledBeforeProviderAsync(outcome.Released, emit, disconnected);
                else
                    await emit("error", new
                    {
                        code,
                        message = "The private service could not start chat generation.",
                        partialOutputSaved = false,
                        creditsSettled = 0,
                        creditsReleased = outcome.Released
                    }, disconnected);
                return null;
            }
            await using var stream = await upstream.Content.ReadAsStreamAsync(disconnected);
            using var reader = new StreamReader(stream);
            string? eventName = null;
            var terminal = false;
            var providerFailed = false;
            var cancelledByProvider = false;
            var providerNeverStarted = false;
            ChatModelCandidate? selected = null;
            var modelPublished = false;
            async Task PublishModelAsync()
            {
                if (selected == null || modelPublished) return;
                await emit("model", new { modelId = selected.ModelId, displayName = selected.DisplayName }, disconnected);
                modelPublished = true;
            }
            while (await reader.ReadLineAsync(disconnected) is { } line)
            {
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
                    case "model":
                        if (selected is not null)
                            throw new InvalidOperationException("The private service selected more than one model.");
                        var modelId = data.GetProperty("modelId").GetGuid();
                        var providerId = data.GetProperty("providerId").GetGuid();
                        selected = dispatch.Candidates.SingleOrDefault(x => x.ModelId == modelId && x.ProviderId == providerId)
                            ?? throw new InvalidOperationException("The private service selected an unapproved model.");
                        await states.RecordSelectionAsync(chat.RequestId, selected, CancellationToken.None);
                        // A rejected attempt must not leak a spurious model event to the UI.
                        break;
                    case "token":
                        if (selected is null || input.HasValue)
                            throw new InvalidOperationException("The private service sent output out of order.");
                        var text = data.GetProperty("text").GetString() ?? "";
                        if (answer.Length + text.Length > 200_000)
                            throw new InvalidOperationException("Provider reply exceeds storage limit.");
                        answer.Append(text);
                        await PublishModelAsync();
                        await emit("token", new { text }, disconnected);
                        break;
                    case "usage":
                        if (selected is null || input.HasValue)
                            throw new InvalidOperationException("Unexpected provider usage.");
                        input = data.GetProperty("inputTokens").GetInt32();
                        output = data.GetProperty("outputTokens").GetInt32();
                        break;
                    case "completed":
                        terminal = true;
                        break;
                    case "cancelled":
                        cancelledByProvider = true;
                        terminal = true;
                        providerNeverStarted = data.TryGetProperty("providerStarted", out var started) &&
                            started.ValueKind == JsonValueKind.False;
                        if (data.TryGetProperty("usage", out var reported) &&
                            reported.ValueKind == JsonValueKind.Object)
                        {
                            var finalInput = reported.GetProperty("inputTokens").GetInt32();
                            var finalOutput = reported.GetProperty("outputTokens").GetInt32();
                            if (input.HasValue && (input != finalInput || output != finalOutput))
                                throw new InvalidOperationException("Conflicting provider usage.");
                            input = finalInput;
                            output = finalOutput;
                        }
                        break;
                    case "rejected":
                        if (selected == null || answer.Length != 0 || modelPublished || input.HasValue ||
                            data.GetProperty("executionId").GetGuid() != (dispatch.Route?.ExecutionId ?? chat.RequestId) ||
                            data.GetProperty("modelId").GetGuid() != selected.ModelId ||
                            data.GetProperty("generationStarted").ValueKind != JsonValueKind.False)
                            throw new InvalidOperationException("Inconsistent rejection evidence.");
                        return await RejectAsync(chat.RequestId, dispatch, data.GetProperty("reason").GetString()!,
                            emit, disconnected);
                    case "error":
                        providerFailed = true;
                        terminal = true;
                        break;
                }
                if (terminal) break;
            }
            if (cancelledByProvider && providerNeverStarted)
            {
                var released = await credits.CancelBeforeProviderAsync(chat.RequestId,
                    confirmedNoProvider: true, ct: CancellationToken.None);
                await EmitCancelledBeforeProviderAsync(released, emit, disconnected);
                return null;
            }
            if (!terminal || selected is null || input is null || output is null || input < 0 || output < 0)
                throw new InvalidOperationException("Provider usage is unknown.");
            await PublishModelAsync();
            var settled = await credits.SettleAsync(chat.RequestId, input.Value,
                output.Value, answer.ToString(), cancelledByProvider, providerFailed, CancellationToken.None);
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
                return null;
            }
            if (providerFailed && !settled.Cancelled)
            {
                await emit("error", new
                {
                    code = "PROVIDER_STREAM_FAILED",
                    message = "The model stopped before completing the answer.",
                    partialOutputSaved = settled.MessageId is not null,
                    usage = new { inputTokens = input, outputTokens = output },
                    creditsSettled = settled.Charged,
                    creditsReleased = settled.Released
                }, disconnected);
                return null;
            }
            await emit(settled.Cancelled ? "cancelled" : "completed", new
            {
                assistantMessageId = settled.MessageId,
                usage = new { inputTokens = input, outputTokens = output },
                creditsSettled = settled.Charged,
                creditsReleased = settled.Released
            }, disconnected);
        }
        catch (Exception error)
        {
            if (dispatch is null)
            {
                logger.LogWarning(error, "Could not replay chat request {RequestId}", chat.RequestId);
                return null;
            }
            if (!submitted)
            {
                await credits.CancelBeforeProviderAsync(chat.RequestId, confirmedNoProvider: true, CancellationToken.None);
                return null;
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
                return null;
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
                    return null;
                }
                await emit("error", new
                {
                    code = "PROVIDER_USAGE_UNKNOWN",
                    message = "The request needs usage reconciliation.",
                    partialOutputSaved = saved
                }, CancellationToken.None);
            }
        }
        return null;
    }

    private async Task<ChatDispatch?> RejectAsync(Guid requestId, ChatDispatch dispatch, string reason,
        Func<string, object, CancellationToken, Task> emit, CancellationToken disconnected)
    {
        var result = await credits.ResolveRejectionAsync(requestId, dispatch, reason, planner, disconnected);
        if (result.Next != null || disconnected.IsCancellationRequested) return result.Next;
        if (result.Cancelled) await EmitCancelledBeforeProviderAsync(result.Released, emit, disconnected);
        else await emit("error", new
        {
            code = "PROVIDER_REJECTED", message = "The provider rejected this request. No safe fallback remains.",
            partialOutputSaved = false, creditsSettled = 0, creditsReleased = result.Released
        }, disconnected);
        return null;
    }

    private static Task EmitCancelledBeforeProviderAsync(decimal released,
        Func<string, object, CancellationToken, Task> emit, CancellationToken ct) =>
        emit("cancelled", new
        {
            usage = new { inputTokens = 0, outputTokens = 0 },
            creditsSettled = 0,
            creditsReleased = released
        }, ct);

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
