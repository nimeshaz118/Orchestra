using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Orchestra.Api.Common;
using Orchestra.Api.Data;
using Orchestra.Api.Models.Entities;

namespace Orchestra.Api.Modules.Conversations;

public sealed partial class ChatCredits(OrchestraDbContext db)
{
    public static decimal Cost(int input, int output, ModelPricing price) =>
        (input * price.InputCostPerMillionTokens +
         output * price.OutputCostPerMillionTokens) / 1_000_000m;

    public static decimal Credits(decimal usd, decimal creditsPerUsd) =>
        decimal.Ceiling(usd * creditsPerUsd * 100_000_000m) / 100_000_000m;

    internal static IQueryable<CreditAccount> AccountQuery(OrchestraDbContext db, Guid? departmentId) =>
        db.CreditAccounts.Where(x =>
            x.ScopeType == "ORGANIZATION" ||
            (departmentId.HasValue && x.ScopeType == "DEPARTMENT" &&
             x.DepartmentId == departmentId))
            .OrderByDescending(x => x.ScopeType == "DEPARTMENT");

    public async Task LockAccountAsync(Guid id, CancellationToken ct)
    {
        // Call inside a transaction. Serializes all balance changes to this account.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM ai_orchestration.credit_account WHERE credit_account_id = {id} FOR UPDATE", ct);
    }

    private void AddLedger(CreditAccount account, AiRequest request, Guid userId,
        string type, decimal amount, decimal availableDelta, decimal reservedDelta,
        RequestRoutingAttempt? attempt = null)
    {
        if (amount <= 0) return; // credit_ledger_entry.amount has CHECK (amount > 0).
        var reservation = attempt is { AttemptNumber: > 1 } ? attempt.RoutingAttemptId : request.RequestId;
        db.CreditLedgerEntries.Add(new CreditLedgerEntry
        {
            LedgerEntryId = Guid.NewGuid(), CreditAccountId = account.CreditAccountId,
            RequestId = request.RequestId, ReservationId = reservation,
            EntryType = type, Amount = amount, AvailableDelta = availableDelta,
            ReservedDelta = reservedDelta,
            AvailableBalanceAfter = account.AvailableCredits,
            ReservedBalanceAfter = account.ReservedCredits,
            IdempotencyKey = reservation + ":" + type.ToLowerInvariant(),
            CorrelationId = request.CorrelationId, PerformedByUserId = userId,
            CreatedAt = DateTime.UtcNow
        });
    }

    public void Reserve(CreditAccount account, AiRequest request, decimal amount, Guid userId,
        RequestRoutingAttempt? attempt = null)
    {
        if (amount < 0) throw new ArgumentOutOfRangeException(nameof(amount));
        if (account.AvailableCredits < amount)
            throw new ApiException(422, "INSUFFICIENT_CREDITS", "Insufficient available credits.");
        account.AvailableCredits -= amount;
        account.ReservedCredits += amount;
        account.Version++;
        AddLedger(account, request, userId, "RESERVE", amount, -amount, amount, attempt);
        Audit(request, "CHAT_RESERVED", amount, 0);
    }

    private void Audit(AiRequest request, string action, decimal amount, decimal released)
    {
        var attempt = db.RequestRoutingAttempts.Local.Where(a => a.RequestId == request.RequestId)
            .OrderByDescending(a => a.AttemptNumber).FirstOrDefault();
        db.AuditLogs.Add(new AuditLog
        {
            AuditLogId = Guid.NewGuid(), ActorRoleCode = "SYSTEM", Action = action, TargetType = "AI_REQUEST",
            TargetId = request.RequestId, CorrelationId = request.CorrelationId, Outcome = "SUCCESS",
            OccurredAt = DateTime.UtcNow, NewValues = JsonSerializer.Serialize(new
            {
                request.Intent, request.SelectedModelId, request.ChatPricingId, request.Status, amount, released,
                attemptId = attempt?.RoutingAttemptId, attemptNumber = attempt?.AttemptNumber,
                attemptStatus = attempt?.Status, pricingVersion = attempt?.PricingVersion, reason = attempt?.ErrorCode
            }, JsonSerializerOptions.Web)
        });
    }

    private async Task<RequestRoutingAttempt?> AttemptAsync(Guid requestId, CancellationToken ct) =>
        await db.RequestRoutingAttempts.Where(a => a.RequestId == requestId)
            .OrderByDescending(a => a.AttemptNumber).FirstOrDefaultAsync(ct);

    private static void CompleteAttempt(RequestRoutingAttempt? attempt, string status, string? code)
    {
        if (attempt == null) return; // Pre-migration requests have no attempt.
        attempt.Status = status;
        attempt.CompletedAt = DateTime.UtcNow;
        attempt.ErrorCode = code;
    }

    public async Task<decimal> CancelBeforeProviderAsync(Guid requestId,
        bool confirmedNoProvider, CancellationToken ct) =>
        (await FinishBeforeProviderAsync(requestId, confirmedNoProvider, null, ct)).Released;

    public Task<(decimal Released, bool Cancelled)> FailBeforeProviderAsync(
        Guid requestId, string failureCode, CancellationToken ct) =>
        FinishBeforeProviderAsync(requestId, confirmedNoProvider: true, failureCode, ct);

    private async Task<(decimal Released, bool Cancelled)> FinishBeforeProviderAsync(Guid requestId,
        bool confirmedNoProvider, string? failureCode, CancellationToken ct, Guid? expiredAttempt = null)
    {
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM ai_orchestration.ai_request WHERE request_id = {requestId} FOR UPDATE", ct);
        var request = await db.AiRequests.SingleAsync(x => x.RequestId == requestId, ct);
        if (request.Status == "CANCELLED")
            return (0, true);
        if (request.Status is not ("QUEUED" or "PROCESSING"))
            return (0, false);
        if (request.Status == "PROCESSING" && !confirmedNoProvider)
            return (0, false);

        var attempt = await AttemptAsync(requestId, ct);
        if (expiredAttempt is Guid expected && (attempt?.RoutingAttemptId != expected ||
            !await db.Database.SqlQuery<int>($"""
                SELECT 1 AS "Value" FROM ai_orchestration.chat_execution_grant
                WHERE routing_attempt_id = {expected} AND claimed_at IS NULL AND expires_at <= statement_timestamp()
                """).AnyAsync(ct))) return (0, false);
        var released = request.ChatReservedCredits;
        if (released > 0)
        {
            if (request.ChatCreditAccountId is not Guid accountId)
                throw new InvalidOperationException("The reservation has no credit account.");
            await LockAccountAsync(accountId, ct);
            var account = await db.CreditAccounts.SingleAsync(x => x.CreditAccountId == accountId, ct);
            account.ReservedCredits -= released;
            account.AvailableCredits += released;
            account.Version++;
            var owner = await db.Conversations.AsNoTracking()
                .Where(x => x.ConversationId == request.ConversationId)
                .Select(x => x.UserId).SingleAsync(ct);
            AddLedger(account, request, owner, "RELEASE", released, released, -released, attempt);
        }
        var now = DateTime.UtcNow;
        var cancelled = failureCode is null || request.CancellationRequestedAt is not null;
        if (cancelled)
            request.CancellationRequestedAt ??= now;
        request.Status = cancelled ? "CANCELLED" : "FAILED";
        request.FailureCode = cancelled ? null : failureCode;
        request.CompletedAt = now;
        request.UpdatedAt = now;
        CompleteAttempt(attempt, "FAILED", failureCode ?? "CANCELLED_BEFORE_PROVIDER");
        Audit(request, "CHAT_RELEASED", 0, released);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (released, cancelled);
    }

    public async Task<(Guid? MessageId, decimal Charged, decimal Released, bool Cancelled, bool EmptyResponse)> SettleAsync(Guid requestId,
        int input, int output, string text, bool providerCancelled, bool providerFailed, CancellationToken ct, int? latencyMs = null)
    {
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM ai_orchestration.ai_request WHERE request_id = {requestId} FOR UPDATE", ct);
        var request = await db.AiRequests.SingleAsync(x => x.RequestId == requestId, ct);
        if (request.Status != "PROCESSING" || input < 0 || output < 0 ||
            request.SelectedModelId is null ||
            request.ChatCreditAccountId is not Guid accountId ||
            request.ChatPricingId is not Guid priceId)
            throw new InvalidOperationException("Request cannot be settled.");

        await LockAccountAsync(accountId, ct);
        var account = await db.CreditAccounts.SingleAsync(x => x.CreditAccountId == accountId, ct);
        var attempt = await AttemptAsync(requestId, ct);
        if (attempt?.PricingId != null &&
            (attempt.PricingId != priceId || attempt.ModelId != request.SelectedModelId))
            throw new InvalidOperationException("Usage does not match the reserved attempt.");
        var price = attempt?.PricingId != null
            ? new ModelPricing { InputCostPerMillionTokens = attempt.InputUsdPerMillion!.Value,
                OutputCostPerMillionTokens = attempt.OutputUsdPerMillion!.Value }
            : await db.ModelPricings.AsNoTracking()
            .SingleAsync(x => x.PricingId == priceId && x.ModelId == request.SelectedModelId, ct);
        var userId = await db.Conversations.AsNoTracking()
            .Where(x => x.ConversationId == request.ConversationId)
            .Select(x => x.UserId).SingleAsync(ct);
        var usd = Cost(input, output, price);
        var charged = Credits(usd, request.ChatCreditsPerUsd);
        var reserved = request.ChatReservedCredits;
        if (charged > reserved)
            throw new InvalidOperationException("Usage exceeds reservation.");

        var now = DateTime.UtcNow;
        if (charged > 0)
        {
            account.ReservedCredits -= charged;
            AddLedger(account, request, userId, "CONSUME", charged, 0, -charged, attempt);
        }
        var refund = reserved - charged;
        if (refund > 0)
        {
            account.ReservedCredits -= refund;
            account.AvailableCredits += refund;
            AddLedger(account, request, userId, "RELEASE", refund, refund, -refund, attempt);
        }
        account.Version++;
        var cancelled = providerCancelled || request.CancellationRequestedAt is not null;
        var emptyResponse = !cancelled && !providerFailed && string.IsNullOrWhiteSpace(text);
        request.Status = cancelled ? "CANCELLED" : emptyResponse || providerFailed ? "FAILED" : "COMPLETED";
        if (!cancelled && providerFailed)
        {
            request.FailureCode = "PROVIDER_STREAM_FAILED";
            request.FailureMessage = "The model stopped before completing the answer.";
        }
        else if (emptyResponse)
        {
            request.FailureCode = "EMPTY_MODEL_RESPONSE";
            request.FailureMessage = "The model finished without returning an answer. Try again with a new message key.";
        }
        request.CompletedAt = now;
        CompleteAttempt(attempt, request.Status == "COMPLETED" ? "SUCCEEDED" : "FAILED",
            cancelled ? "CANCELLED" : request.FailureCode);
        if (latencyMs is >= 0 && attempt != null && request.Intent is "CODING" or "GENERAL_PURPOSE")
        {
            // One measured window per finalized attempt. No guessed cost for unknown outcomes.
            var success = request.Status == "COMPLETED" ? 1 : 0;
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE ai_orchestration.chat_execution_grant SET latency_ms = {latencyMs.Value}
                    WHERE routing_attempt_id = {attempt.RoutingAttemptId};
                INSERT INTO ai_orchestration.model_performance_metrics
                    (model_id, task_category, total_requests, successful_requests, failed_requests,
                     success_rate, average_response_time_ms, total_provider_cost, average_cost_per_request,
                     currency, measurement_window_start, measurement_window_end)
                VALUES ({attempt.ModelId}, {request.Intent}, 1, {success}, {1-success}, {100*success},
                    {latencyMs.Value}, {usd}, {usd}, 'USD', {attempt.StartedAt},
                    greatest(clock_timestamp(), {attempt.StartedAt} + interval '1 microsecond'))
                """, ct);
        }
        Audit(request, "CHAT_SETTLED", charged, refund);
        Guid? messageId = null;
        if (text.Length > 0 && !emptyResponse)
        {
            messageId = Guid.NewGuid();
            db.ConversationMessages.Add(new ConversationMessage
            {
                MessageId = messageId.Value, ConversationId = request.ConversationId,
                RequestId = requestId, ModelId = request.SelectedModelId,
                Role = "ASSISTANT", Content = text,
                Status = request.Status, CreatedAt = now
            });
        }
        db.AiResponses.Add(new AiResponse
        {
            ResponseId = Guid.NewGuid(), RequestId = requestId,
            ResponseText = text,
            FinishReason = cancelled ? "cancelled" : emptyResponse ? "empty" : providerFailed ? "error" : "stop",
            CreatedAt = now
        });
        db.UsageRecords.Add(new UsageRecord
        {
            UsageId = Guid.NewGuid(), RequestId = requestId, PricingId = priceId,
            InputTokens = input, OutputTokens = output,
            MonetaryCost = decimal.Round(usd, 10, MidpointRounding.AwayFromZero),
            CreditsConsumed = charged, IsEstimated = false,
            SettlementStatus = "SETTLED", RecordedAt = now, SettledAt = now
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (messageId, charged, refund, cancelled, emptyResponse);
    }

    public async Task<bool> MarkForReconciliationAsync(Guid requestId, string partial,
        CancellationToken ct, Guid? abandonedAttempt = null)
    {
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM ai_orchestration.ai_request WHERE request_id = {requestId} FOR UPDATE", ct);
        var request = await db.AiRequests.SingleOrDefaultAsync(x => x.RequestId == requestId, ct);
        if (request is null || request.Status != "PROCESSING")
            return false;
        if (abandonedAttempt is Guid expected && (await AttemptAsync(requestId, ct))?.RoutingAttemptId != expected)
            return false;
        request.Status = "RECONCILIATION_REQUIRED";
        request.FailureCode = "PROVIDER_USAGE_UNKNOWN";
        request.FailureMessage = "Confirm provider usage before releasing the reservation.";
        request.CompletedAt = DateTime.UtcNow;
        CompleteAttempt(await AttemptAsync(requestId, ct), "UNKNOWN", request.FailureCode);
        Audit(request, "CHAT_RECONCILIATION_REQUIRED", request.ChatReservedCredits, 0);
        if (partial.Length > 0)
        {
            db.AiResponses.Add(new AiResponse
            {
                ResponseId = Guid.NewGuid(), RequestId = requestId, ResponseText = partial,
                FinishReason = "error", CreatedAt = DateTime.UtcNow
            });
            db.ConversationMessages.Add(new ConversationMessage
            {
                MessageId = Guid.NewGuid(), ConversationId = request.ConversationId,
                RequestId = requestId, ModelId = request.SelectedModelId,
                Role = "ASSISTANT", Content = partial,
                Status = request.CancellationRequestedAt is null ? "FAILED" : "CANCELLED",
                CreatedAt = DateTime.UtcNow
            });
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return partial.Length > 0;
    }
}
