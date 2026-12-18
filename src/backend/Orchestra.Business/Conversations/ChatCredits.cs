using Microsoft.EntityFrameworkCore;
using Orchestra.Api.Common;
using Orchestra.Api.Data;
using Orchestra.Api.Models.Entities;

namespace Orchestra.Api.Modules.Conversations;

public sealed class ChatCredits(OrchestraDbContext db)
{
    public static decimal Cost(int input, int output, ModelPricing price) =>
        Cost(input, output, price.InputCostPerMillionTokens, price.OutputCostPerMillionTokens);

    public static decimal Cost(int input, int output, decimal inputCostPerMillionTokens,
        decimal outputCostPerMillionTokens) =>
        (input * inputCostPerMillionTokens + output * outputCostPerMillionTokens) / 1_000_000m;

    public static decimal Credits(decimal usd, decimal creditsPerUsd) =>
        decimal.Ceiling(usd * creditsPerUsd * 100_000_000m) / 100_000_000m;

    public async Task<CreditAccount?> FindAccountAsync(Guid? departmentId, CancellationToken ct) =>
        await db.CreditAccounts.Where(x =>
            x.ScopeType == "ORGANIZATION" ||
            (departmentId.HasValue && x.ScopeType == "DEPARTMENT" &&
             x.DepartmentId == departmentId))
            .OrderByDescending(x => x.ScopeType == "DEPARTMENT")
            .FirstOrDefaultAsync(ct);

    public async Task LockAccountAsync(Guid id, CancellationToken ct)
    {
        // Call inside a transaction. Serializes all balance changes to this account.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM ai_orchestration.credit_account WHERE credit_account_id = {id} FOR UPDATE", ct);
    }

    private void AddLedger(CreditAccount account, AiRequest request, Guid userId,
        string type, decimal amount, decimal availableDelta, decimal reservedDelta,
        Guid? routingAttemptId = null)
    {
        if (amount <= 0) return; // credit_ledger_entry.amount has CHECK (amount > 0).
        db.CreditLedgerEntries.Add(new CreditLedgerEntry
        {
            LedgerEntryId = Guid.NewGuid(), CreditAccountId = account.CreditAccountId,
            RequestId = request.RequestId, ReservationId = request.RequestId,
            RoutingAttemptId = routingAttemptId,
            EntryType = type, Amount = amount, AvailableDelta = availableDelta,
            ReservedDelta = reservedDelta,
            AvailableBalanceAfter = account.AvailableCredits,
            ReservedBalanceAfter = account.ReservedCredits,
            IdempotencyKey = routingAttemptId is Guid attemptId
                ? $"{request.RequestId}:{attemptId}:{type.ToLowerInvariant()}"
                : $"{request.RequestId}:{type.ToLowerInvariant()}",
            CorrelationId = request.CorrelationId, PerformedByUserId = userId,
            CreatedAt = DateTime.UtcNow
        });
    }

    public void Reserve(CreditAccount account, AiRequest request, decimal amount, Guid userId)
    {
        if (account.AvailableCredits < amount)
            throw new ApiException(422, "INSUFFICIENT_CREDITS", "Insufficient available credits.");
        account.AvailableCredits -= amount;
        account.ReservedCredits += amount;
        account.Version++;
        AddLedger(account, request, userId, "RESERVE", amount, -amount, amount);
    }

    public async Task<decimal> CancelBeforeProviderAsync(Guid requestId,
        bool confirmedNoProvider, CancellationToken ct) =>
        (await FinishBeforeProviderAsync(requestId, confirmedNoProvider, null, ct)).Released;

    public Task<(decimal Released, bool Cancelled)> FailBeforeProviderAsync(
        Guid requestId, string failureCode, CancellationToken ct) =>
        FinishBeforeProviderAsync(requestId, confirmedNoProvider: true, failureCode, ct);

    private async Task<(decimal Released, bool Cancelled)> FinishBeforeProviderAsync(Guid requestId,
        bool confirmedNoProvider, string? failureCode, CancellationToken ct)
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

        var attempt = await db.RequestRoutingAttempts.SingleOrDefaultAsync(
            x => x.RequestId == requestId && (x.Status == "SELECTED" || x.Status == "SENT"), ct);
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
            AddLedger(account, request, owner, "RELEASE", released, released, -released,
                attempt?.RoutingAttemptId);
        }
        var now = DateTime.UtcNow;
        if (attempt is not null)
        {
            attempt.Status = "NOT_STARTED";
            attempt.ErrorCode = failureCode;
            attempt.CompletedAt = now;
        }
        var cancelled = failureCode is null || request.CancellationRequestedAt is not null;
        if (cancelled)
            request.CancellationRequestedAt ??= now;
        request.Status = cancelled ? "CANCELLED" : "FAILED";
        request.FailureCode = cancelled ? null : failureCode;
        request.CompletedAt = now;
        request.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (released, cancelled);
    }

    public async Task<(Guid? MessageId, decimal Charged, decimal Released, bool Cancelled, bool EmptyResponse)> SettleAsync(Guid requestId,
        int input, int output, string? providerRequestId, string text,
        bool providerCancelled, bool providerFailed, CancellationToken ct)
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
        var attempt = await db.RequestRoutingAttempts.SingleAsync(
            x => x.RequestId == requestId && x.Status == "SENT", ct);
        if (attempt.PricingId != priceId ||
            attempt.InputCostPerMillionTokens is not decimal inputRate ||
            attempt.OutputCostPerMillionTokens is not decimal outputRate)
            throw new InvalidOperationException("Request pricing snapshot is unavailable.");

        await LockAccountAsync(accountId, ct);
        var account = await db.CreditAccounts.SingleAsync(x => x.CreditAccountId == accountId, ct);
        var userId = await db.Conversations.AsNoTracking()
            .Where(x => x.ConversationId == request.ConversationId)
            .Select(x => x.UserId).SingleAsync(ct);
        var usd = Cost(input, output, inputRate, outputRate);
        var charged = Credits(usd, request.ChatCreditsPerUsd);
        var reserved = request.ChatReservedCredits;
        if (charged > reserved)
            throw new InvalidOperationException("Usage exceeds reservation.");

        var now = DateTime.UtcNow;
        if (charged > 0)
        {
            account.ReservedCredits -= charged;
            AddLedger(account, request, userId, "CONSUME", charged, 0, -charged,
                attempt.RoutingAttemptId);
        }
        var refund = reserved - charged;
        if (refund > 0)
        {
            account.ReservedCredits -= refund;
            account.AvailableCredits += refund;
            AddLedger(account, request, userId, "RELEASE", refund, refund, -refund,
                attempt.RoutingAttemptId);
        }
        account.Version++;
        var cancelled = providerCancelled || request.CancellationRequestedAt is not null;
        var emptyResponse = !cancelled && !providerFailed && string.IsNullOrWhiteSpace(text);
        request.Status = cancelled ? "CANCELLED" : emptyResponse || providerFailed ? "FAILED" : "COMPLETED";
        request.ProviderRequestId = providerRequestId;
        attempt.ProviderRequestId = providerRequestId;
        attempt.InputTokens = input;
        attempt.OutputTokens = output;
        attempt.MonetaryCost = decimal.Round(usd, 10, MidpointRounding.AwayFromZero);
        attempt.ReservedCredits = reserved;
        attempt.CreditsConsumed = charged;
        attempt.Status = cancelled ? "CANCELLED" : providerFailed || emptyResponse ? "FAILED" : "SUCCEEDED";
        attempt.ErrorCode = providerFailed ? "PROVIDER_STREAM_FAILED" :
            emptyResponse ? "EMPTY_MODEL_RESPONSE" : null;
        attempt.CompletedAt = now;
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
            MonetaryCost = attempt.MonetaryCost.Value,
            CreditsConsumed = charged, IsEstimated = false,
            SettlementStatus = "SETTLED", RecordedAt = now, SettledAt = now
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (messageId, charged, refund, cancelled, emptyResponse);
    }

    public async Task<ChatUsageReconciliationResult> ReconcileUnknownUsageAsync(Guid requestId,
        Guid reconciledByUserId, ReconcileChatUsageRequest resolution, CancellationToken ct)
    {
        var note = resolution.Note?.Trim();
        if (string.IsNullOrEmpty(note) || note.Length > 2000 ||
            resolution.ProviderRequestId?.Length > 255)
            throw new ApiException(400, "VALIDATION_ERROR", "Supply a reconciliation note and a valid provider request ID.");
        if (resolution.ConfirmedNoCharge)
        {
            if ((resolution.InputTokens.HasValue && resolution.InputTokens.Value != 0) ||
                (resolution.OutputTokens.HasValue && resolution.OutputTokens.Value != 0))
                throw new ApiException(400, "VALIDATION_ERROR",
                    "A no-charge resolution cannot include nonzero token usage.");
        }
        else if (resolution.InputTokens is null or < 0 ||
                 resolution.OutputTokens is null or < 0)
        {
            throw new ApiException(400, "VALIDATION_ERROR",
                "Confirmed usage must include nonnegative input and output token counts.");
        }

        var inputTokens = resolution.ConfirmedNoCharge ? 0 : resolution.InputTokens!.Value;
        var outputTokens = resolution.ConfirmedNoCharge ? 0 : resolution.OutputTokens!.Value;
        var providerRequestId = resolution.ProviderRequestId?.Trim();
        if (string.IsNullOrEmpty(providerRequestId))
            providerRequestId = null;

        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM ai_orchestration.ai_request WHERE request_id = {requestId} FOR UPDATE", ct);
        var request = await db.AiRequests.SingleOrDefaultAsync(x => x.RequestId == requestId, ct)
            ?? throw new ApiException(404, "AI_REQUEST_NOT_FOUND", "AI request not found.");
        var attempt = await db.RequestRoutingAttempts.SingleOrDefaultAsync(
            x => x.RequestId == requestId && x.Status == "UNKNOWN", ct)
            ?? await db.RequestRoutingAttempts.SingleOrDefaultAsync(
                x => x.RequestId == requestId && x.ReconciledAt != null, ct)
            ?? throw new ApiException(409, "RECONCILIATION_NOT_REQUIRED",
                "This request has no provider attempt awaiting usage reconciliation.");

        if (attempt.ReconciledAt is not null)
        {
            if (attempt.ReconciliationConfirmedNoCharge != resolution.ConfirmedNoCharge ||
                attempt.InputTokens != inputTokens || attempt.OutputTokens != outputTokens ||
                attempt.ProviderRequestId != (providerRequestId ?? attempt.ProviderRequestId) ||
                attempt.ReconciliationNote != note)
                throw new ApiException(409, "RECONCILIATION_CONFLICT",
                    "This provider attempt was already reconciled with different details.");
            var currentAccount = await db.CreditAccounts.AsNoTracking()
                .SingleAsync(x => x.CreditAccountId == request.ChatCreditAccountId!.Value, ct);
            await tx.CommitAsync(ct);
            return new ChatUsageReconciliationResult(requestId, attempt.RoutingAttemptId,
                attempt.CreditsConsumed ?? 0, attempt.ReservedCredits - (attempt.CreditsConsumed ?? 0),
                currentAccount.AvailableCredits, currentAccount.ReservedCredits, attempt.ReconciledAt.Value);
        }
        if (request.Status != "RECONCILIATION_REQUIRED" ||
            request.ChatCreditAccountId is not Guid accountId ||
            attempt.PricingId is not Guid pricingId ||
            attempt.InputCostPerMillionTokens is not decimal inputRate ||
            attempt.OutputCostPerMillionTokens is not decimal outputRate)
            throw new ApiException(409, "RECONCILIATION_NOT_READY",
                "The request is missing the reservation or pricing snapshot required for reconciliation.");

        var charged = resolution.ConfirmedNoCharge
            ? 0
            : Credits(Cost(inputTokens, outputTokens, inputRate, outputRate), request.ChatCreditsPerUsd);
        var reserved = request.ChatReservedCredits;
        if (charged > reserved)
            throw new ApiException(409, "USAGE_EXCEEDS_RESERVATION",
                "Confirmed provider usage exceeds the held reservation; credits remain held for review.");

        await LockAccountAsync(accountId, ct);
        var account = await db.CreditAccounts.SingleAsync(x => x.CreditAccountId == accountId, ct);
        if (account.ReservedCredits < reserved)
            throw new InvalidOperationException("The credit account does not contain the request's full reservation.");

        var now = DateTime.UtcNow;
        var refund = reserved - charged;
        if (charged > 0)
        {
            account.ReservedCredits -= charged;
            AddLedger(account, request, reconciledByUserId, "CONSUME", charged, 0, -charged,
                attempt.RoutingAttemptId);
        }
        if (refund > 0)
        {
            account.ReservedCredits -= refund;
            account.AvailableCredits += refund;
            AddLedger(account, request, reconciledByUserId, "RELEASE", refund, refund, -refund,
                attempt.RoutingAttemptId);
        }
        account.Version++;

        attempt.ProviderRequestId = providerRequestId ?? attempt.ProviderRequestId;
        attempt.InputTokens = inputTokens;
        attempt.OutputTokens = outputTokens;
        attempt.MonetaryCost = decimal.Round(
            Cost(inputTokens, outputTokens, inputRate, outputRate), 10, MidpointRounding.AwayFromZero);
        attempt.CreditsConsumed = charged;
        attempt.Status = "FAILED";
        attempt.ErrorCode = "PROVIDER_OUTCOME_RECONCILED";
        attempt.ReconciledAt = now;
        attempt.ReconciledByUserId = reconciledByUserId;
        attempt.ReconciliationConfirmedNoCharge = resolution.ConfirmedNoCharge;
        attempt.ReconciliationNote = note;
        attempt.CompletedAt = now;
        request.ProviderRequestId = attempt.ProviderRequestId;
        request.Status = "FAILED";
        request.FailureCode = "PROVIDER_OUTCOME_RECONCILED";
        request.FailureMessage = "Provider usage was reconciled by an administrator.";
        request.UpdatedAt = now;

        var usage = await db.UsageRecords.SingleOrDefaultAsync(x => x.RequestId == requestId, ct);
        if (usage is null)
        {
            db.UsageRecords.Add(new UsageRecord
            {
                UsageId = Guid.NewGuid(), RequestId = requestId, PricingId = pricingId,
                InputTokens = inputTokens, OutputTokens = outputTokens,
                MonetaryCost = attempt.MonetaryCost.Value, CreditsConsumed = charged,
                IsEstimated = false, SettlementStatus = "SETTLED",
                RecordedAt = now, SettledAt = now
            });
        }
        else
        {
            usage.PricingId = pricingId;
            usage.InputTokens = inputTokens;
            usage.OutputTokens = outputTokens;
            usage.MonetaryCost = attempt.MonetaryCost.Value;
            usage.CreditsConsumed = charged;
            usage.IsEstimated = false;
            usage.SettlementStatus = "SETTLED";
            usage.SettledAt = now;
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new ChatUsageReconciliationResult(requestId, attempt.RoutingAttemptId,
            charged, refund, account.AvailableCredits, account.ReservedCredits, now);
    }

    public async Task<bool> MarkForReconciliationAsync(Guid requestId, string partial,
        int? inputTokens, int? outputTokens, string? providerRequestId, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM ai_orchestration.ai_request WHERE request_id = {requestId} FOR UPDATE", ct);
        var request = await db.AiRequests.SingleOrDefaultAsync(x => x.RequestId == requestId, ct);
        if (request is null || request.Status != "PROCESSING")
            return false;
        if (inputTokens.HasValue != outputTokens.HasValue)
            throw new InvalidOperationException("Provider usage must include both token counts.");
        var attempt = await db.RequestRoutingAttempts.SingleOrDefaultAsync(
            x => x.RequestId == requestId && x.Status == "SENT", ct);
        if (attempt is not null)
        {
            attempt.Status = "UNKNOWN";
            attempt.ErrorCode = "PROVIDER_USAGE_UNKNOWN";
            attempt.ProviderRequestId = providerRequestId;
            attempt.InputTokens = inputTokens;
            attempt.OutputTokens = outputTokens;
            if (inputTokens is not null &&
                attempt.InputCostPerMillionTokens is decimal inputRate &&
                attempt.OutputCostPerMillionTokens is decimal outputRate)
            {
                var usd = Cost(inputTokens.Value, outputTokens!.Value, inputRate, outputRate);
                attempt.MonetaryCost = decimal.Round(usd, 10, MidpointRounding.AwayFromZero);
            }
            attempt.ReservedCredits = request.ChatReservedCredits;
            attempt.CompletedAt = DateTime.UtcNow;
        }
        request.Status = "RECONCILIATION_REQUIRED";
        request.FailureCode = "PROVIDER_USAGE_UNKNOWN";
        request.FailureMessage = "Confirm provider usage before releasing the reservation.";
        request.CompletedAt = DateTime.UtcNow;
        if (attempt is { InputTokens: not null, OutputTokens: not null, PricingId: Guid pricingId })
        {
            db.UsageRecords.Add(new UsageRecord
            {
                UsageId = Guid.NewGuid(),
                RequestId = requestId,
                PricingId = pricingId,
                InputTokens = attempt.InputTokens.Value,
                OutputTokens = attempt.OutputTokens.Value,
                MonetaryCost = attempt.MonetaryCost!.Value,
                CreditsConsumed = 0,
                IsEstimated = false,
                SettlementStatus = "RECONCILIATION_REQUIRED",
                RecordedAt = DateTime.UtcNow
            });
        }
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
