using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Orchestra.Api.Common;
using Orchestra.Api.Data;
using Orchestra.Api.Models.Entities;
using Orchestra.Api.Modules.Conversations;

namespace Orchestra.Api.Modules.AiRequests;

public sealed record AiRequestDto(Guid RequestId, Guid ConversationId, string State,
    DateTime? StartedAt, DateTime? CompletedAt, Guid? AssistantMessageId, string? SafeErrorCode);

public sealed record CancelAiRequestDto(Guid RequestId, string State, bool PartialOutputSaved,
    decimal CreditsReleased, decimal CreditsSettled);

public sealed record InternalCancelDto(string State, bool? ProviderStarted);

public sealed class AiRequestsService(OrchestraDbContext db, ChatCredits credits,
    IHttpClientFactory clients, IConfiguration configuration)
{
    private async Task<AiRequest> OwnedAsync(Guid userId, Guid requestId, CancellationToken ct) =>
        await (from request in db.AiRequests.AsNoTracking()
               join conversation in db.Conversations.AsNoTracking()
                   on request.ConversationId equals conversation.ConversationId
               where conversation.UserId == userId && request.RequestId == requestId
               select request).SingleOrDefaultAsync(ct)
        ?? throw new ApiException(404, "AI_REQUEST_NOT_FOUND", "AI request not found.");

    public async Task<AiRequestDto> GetAsync(Guid userId, Guid requestId, CancellationToken ct)
    {
        var request = await OwnedAsync(userId, requestId, ct);
        var messageId = await db.ConversationMessages.AsNoTracking()
            .Where(x => x.RequestId == requestId && x.Role == "ASSISTANT" && x.DeletedAt == null)
            .Select(x => (Guid?)x.MessageId).SingleOrDefaultAsync(ct);
        var state = request.Status switch
        {
            "QUEUED" => "queued",
            "PROCESSING" => "running",
            "COMPLETED" => "completed",
            "CANCELLED" => "cancelled",
            "FAILED" => "failed",
            _ => "outcome_uncertain"
        };
        // Never expose failure_message; it can contain internal provider details.
        var safeError = request.FailureCode switch
        {
            "PROVIDER_USAGE_UNKNOWN" => "PROVIDER_USAGE_UNKNOWN",
            "INSUFFICIENT_CREDITS" => "INSUFFICIENT_CREDITS",
            null => null,
            _ => "AI_REQUEST_FAILED"
        };
        return new AiRequestDto(requestId, request.ConversationId, state,
            request.StartedAt, request.CompletedAt, messageId, safeError);
    }

    public async Task<CancelAiRequestDto> CancelAsync(Guid userId, Guid requestId, CancellationToken ct)
    {
        var request = await OwnedAsync(userId, requestId, ct);
        if (request.Status is "COMPLETED" or "CANCELLED")
            return await ResultAsync(requestId, request.Status, ct);
        if (request.Status is "FAILED" or "TIMED_OUT" or "RECONCILIATION_REQUIRED")
            throw new ApiException(409, "REQUEST_NOT_CANCELLABLE",
                "This request has finished; check its status before retrying.");

        if (request.Status == "QUEUED")
        {
            await credits.CancelBeforeProviderAsync(requestId,
                confirmedNoProvider: false, ct: CancellationToken.None);
            request = await OwnedAsync(userId, requestId, ct);
            if (request.Status == "CANCELLED")
                return await ResultAsync(requestId, "CANCELLED", ct);
        }

        // This flag is durable and checked by the stream's final settlement.
        // A completed request wins the race and must not be billed twice.
        var now = DateTime.UtcNow;
        await db.AiRequests.Where(x => x.RequestId == requestId && x.Status == "PROCESSING" &&
                x.CancellationRequestedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.CancellationRequestedAt, now), ct);
        request = await OwnedAsync(userId, requestId, ct);
        if (request.Status is "COMPLETED" or "CANCELLED")
            return await ResultAsync(requestId, request.Status, ct);
        if (request.Status != "PROCESSING")
            throw new ApiException(409, "REQUEST_NOT_CANCELLABLE", "Check the current request status.");

        var token = configuration["AiChat:ServiceToken"];
        if (string.IsNullOrWhiteSpace(token))
            throw new ApiException(503, "AI_SERVICE_UNAVAILABLE",
                "Cancellation was recorded, but the private AI service is not configured.", retryable: true);

        try
        {
            using var client = clients.CreateClient("private-ai");
            using var message = new HttpRequestMessage(HttpMethod.Post,
                $"internal/v1/requests/{requestId}/cancel");
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            message.Headers.Add("X-Correlation-Id", request.CorrelationId.ToString());
            message.Content = JsonContent.Create(new { reason = "user_cancelled" });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var response = await client.SendAsync(message, timeout.Token);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException("The private cancellation endpoint is unavailable.");
            var internalResult = await response.Content.ReadFromJsonAsync<InternalCancelDto>(
                cancellationToken: timeout.Token);
            if (internalResult is null)
                throw new HttpRequestException("The private cancellation response is invalid.");

            // Only the definitive 'provider never started' response can release
            // a reservation immediately. The running stream handles known usage.
            if (internalResult is { State: "cancelled", ProviderStarted: false })
                await credits.CancelBeforeProviderAsync(requestId,
                    confirmedNoProvider: true, ct: CancellationToken.None);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            // The cancellation flag is committed. The client can retry this POST.
            throw new ApiException(503, "AI_SERVICE_UNAVAILABLE",
                "Cancellation was recorded; retry while the AI service is available.", retryable: true);
        }

        request = await OwnedAsync(userId, requestId, ct);
        return await ResultAsync(requestId, request.Status, ct);
    }

    private async Task<CancelAiRequestDto> ResultAsync(Guid requestId, string status, CancellationToken ct)
    {
        var totals = await db.CreditLedgerEntries.AsNoTracking()
            .Where(x => x.RequestId == requestId &&
                        (x.EntryType == "CONSUME" || x.EntryType == "RELEASE"))
            .Select(x => new { x.EntryType, x.Amount }).ToListAsync(ct);
        var partial = await db.ConversationMessages.AsNoTracking().AnyAsync(x =>
            x.RequestId == requestId && x.Role == "ASSISTANT" && x.Content != "", ct);
        var state = status switch
        {
            "COMPLETED" => "completed",
            "CANCELLED" => "cancelled",
            _ => "cancellation_requested"
        };
        return new CancelAiRequestDto(requestId, state, partial,
            totals.Where(x => x.EntryType == "RELEASE").Sum(x => x.Amount),
            totals.Where(x => x.EntryType == "CONSUME").Sum(x => x.Amount));
    }
}
