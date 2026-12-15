using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Orchestra.Api.Common;
using Orchestra.Api.Data;
using Orchestra.Api.Models.Entities;

namespace Orchestra.Api.Modules.CreditRequests;

public sealed record CreateCreditRequestRequest(decimal RequestedCredits, string? Reason);

public sealed record ListCreditRequestsQuery(
    string? Status = null,
    DateTimeOffset? CreatedFrom = null,
    DateTimeOffset? CreatedTo = null,
    int Page = 1,
    int PageSize = 20);

public sealed record UpdateCreditRequestRequest
{
    public JsonElement RequestedCredits { get; init; }
    public JsonElement Reason { get; init; }
    public DateTimeOffset? ExpectedUpdatedAt { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }
}

public sealed record CreditRequestDto(
    Guid Id,
    Guid DepartmentId,
    Guid RequestedByUserId,
    decimal RequestedCredits,
    string Reason,
    string Status,
    Guid? ReviewedByUserId,
    DateTimeOffset? ReviewedAt,
    string? DecisionNote,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record ReviewCreditRequestRequest(string? DecisionNote = null);

public sealed record CreditRequestDecisionDto(
    CreditRequestDto Request,
    decimal? UserAvailableCredits);

public sealed record CreditRequestPageDto(
    IReadOnlyList<CreditRequestDto> Items,
    int Page,
    int PageSize,
    int TotalCount);

public sealed class CreditRequestsService(OrchestraDbContext db)
{
    private const decimal MaximumRequestedCredits = 999_999_999_999.99999999m;
    private const int MaximumReasonLength = 2000;
    private const int MaximumPageSize = 100;
    private static readonly string[] CreditRequestStatuses = ["PENDING", "APPROVED", "REJECTED", "CANCELLED"];

    public async Task<CreditRequestDto> GetAsync(
        Guid userId, Guid requestId, bool includeAllRequests, CancellationToken ct)
    {
        var request = await db.AdditionalCreditRequests.AsNoTracking()
            .SingleOrDefaultAsync(item =>
                item.AdditionalCreditRequestId == requestId &&
                (includeAllRequests || item.RequestedByUserId == userId), ct);

        return request is null
            ? throw new ApiException(404, "CREDIT_REQUEST_NOT_FOUND", "The credit request was not found.")
            : ToDto(request);
    }

    public async Task DeletePendingAsync(Guid userId, Guid requestId, CancellationToken ct)
    {
        var creditRequest = await db.AdditionalCreditRequests.SingleOrDefaultAsync(
                item => item.AdditionalCreditRequestId == requestId &&
                        item.RequestedByUserId == userId, ct)
            ?? throw CreditRequestNotFound();

        if (creditRequest.Status != "PENDING")
            throw new ApiException(
                409, "CREDIT_REQUEST_NOT_DELETABLE", "Only pending credit requests can be deleted.");

        db.AdditionalCreditRequests.Remove(creditRequest);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ApiException(
                409, "CREDIT_REQUEST_NOT_DELETABLE", "Only pending credit requests can be deleted.");
        }
    }

    public async Task<CreditRequestDto> UpdatePendingAsync(
        Guid userId, Guid requestId, UpdateCreditRequestRequest update, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (update.AdditionalProperties is { Count: > 0 } additionalProperties)
        {
            foreach (var field in additionalProperties.Keys)
                errors[field] = ["This field cannot be changed."];
        }

        decimal? requestedCredits = null;
        if (update.RequestedCredits.ValueKind != JsonValueKind.Undefined)
        {
            if (update.RequestedCredits.ValueKind != JsonValueKind.Number ||
                !update.RequestedCredits.TryGetDecimal(out var amount) ||
                !IsValidRequestedCredits(amount))
                errors["requestedCredits"] =
                    ["Enter a positive amount with at most 12 integer digits and 8 decimal places."];
            else
                requestedCredits = amount;
        }

        string? reason = null;
        if (update.Reason.ValueKind != JsonValueKind.Undefined)
        {
            if (update.Reason.ValueKind != JsonValueKind.String)
            {
                errors["reason"] = ["A reason is required and must be a string."];
            }
            else
            {
                reason = update.Reason.GetString()?.Trim();
                if (string.IsNullOrWhiteSpace(reason))
                    errors["reason"] = ["A reason is required."];
                else if (reason.Length > MaximumReasonLength)
                    errors["reason"] = [$"Reason cannot exceed {MaximumReasonLength} characters."];
            }
        }

        if (requestedCredits is null && update.RequestedCredits.ValueKind == JsonValueKind.Undefined &&
            update.Reason.ValueKind == JsonValueKind.Undefined)
            errors["request"] = ["Provide requestedCredits or reason to update."];

        if (errors.Count > 0)
            throw new ApiException(
                422, "INVALID_CREDIT_REQUEST_UPDATE", "The credit request update is invalid.", errors);

        var creditRequest = await db.AdditionalCreditRequests.SingleOrDefaultAsync(
                item => item.AdditionalCreditRequestId == requestId && item.RequestedByUserId == userId, ct)
            ?? throw CreditRequestNotFound();

        if (creditRequest.Status != "PENDING")
            throw new ApiException(
                409, "CREDIT_REQUEST_NOT_EDITABLE", "Only pending credit requests can be updated.");

        if (update.ExpectedUpdatedAt is { } expectedUpdatedAt &&
            creditRequest.UpdatedAt != expectedUpdatedAt.UtcDateTime)
            throw CreditRequestVersionConflict();

        if (requestedCredits is { } amountToSet)
            creditRequest.RequestedCredits = amountToSet;
        if (update.Reason.ValueKind != JsonValueKind.Undefined)
            creditRequest.Reason = reason!;

        var updatedAt = DateTime.UtcNow;
        if (updatedAt <= creditRequest.UpdatedAt)
            updatedAt = creditRequest.UpdatedAt.AddTicks(1);
        creditRequest.UpdatedAt = updatedAt;

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw CreditRequestVersionConflict();
        }

        await db.Entry(creditRequest).ReloadAsync(ct);
        return ToDto(creditRequest);
    }

    public async Task<CreditRequestPageDto> ListAsync(
        Guid userId, ListCreditRequestsQuery query, bool includeAllRequests, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var status = query.Status?.Trim().ToUpperInvariant();
        if (query.Status is not null &&
            (string.IsNullOrEmpty(status) || !CreditRequestStatuses.Contains(status, StringComparer.Ordinal)))
            errors["status"] = ["Choose PENDING, APPROVED, REJECTED, or CANCELLED."];

        if (query.CreatedFrom is { } createdFrom && query.CreatedTo is { } createdTo &&
            createdFrom > createdTo)
            errors["createdTo"] = ["Created-to must be on or after created-from."];

        if (query.Page < 1)
            errors["page"] = ["Page must be greater than zero."];
        if (query.PageSize < 1 || query.PageSize > MaximumPageSize)
            errors["pageSize"] = [$"Page size must be between 1 and {MaximumPageSize}."];
        if (query.Page > 0 && query.PageSize > 0 &&
            (long)(query.Page - 1) * query.PageSize > int.MaxValue)
            errors["page"] = ["Page is too large."];

        if (errors.Count > 0)
            throw new ApiException(
                422, "INVALID_CREDIT_REQUEST_FILTER", "One or more credit request filters are invalid.", errors);

        var requests = db.AdditionalCreditRequests.AsNoTracking()
            .Where(request => includeAllRequests || request.RequestedByUserId == userId);
        if (status is not null)
            requests = requests.Where(request => request.Status == status);
        if (query.CreatedFrom is { } from)
        {
            var fromUtc = from.UtcDateTime;
            requests = requests.Where(request => request.CreatedAt >= fromUtc);
        }
        if (query.CreatedTo is { } to)
        {
            var toUtc = to.UtcDateTime;
            requests = requests.Where(request => request.CreatedAt <= toUtc);
        }

        var totalCount = await requests.CountAsync(ct);
        var items = await requests
            .OrderByDescending(request => request.CreatedAt)
            .ThenByDescending(request => request.AdditionalCreditRequestId)
            .Skip((int)((long)(query.Page - 1) * query.PageSize))
            .Take(query.PageSize)
            .ToListAsync(ct);

        return new CreditRequestPageDto(
            items.Select(ToDto).ToList(), query.Page, query.PageSize, totalCount);
    }

    public async Task<CreditRequestDto> CreateAsync(
        Guid userId, CreateCreditRequestRequest request, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (!IsValidRequestedCredits(request.RequestedCredits))
        {
            errors["requestedCredits"] =
                ["Enter a positive amount with at most 12 integer digits and 8 decimal places."];
        }

        var reason = request.Reason?.Trim();
        if (string.IsNullOrWhiteSpace(reason))
            errors["reason"] = ["A reason is required."];
        else if (reason.Length > MaximumReasonLength)
            errors["reason"] = [$"Reason cannot exceed {MaximumReasonLength} characters."];

        if (errors.Count > 0)
            throw new ApiException(
                422, "INVALID_CREDIT_REQUEST", "The credit request is invalid.", errors);

        var user = await db.AppUsers.AsNoTracking()
            .SingleOrDefaultAsync(u => u.UserId == userId, ct)
            ?? throw new ApiException(401, "INVALID_SESSION", "Please sign in again.");

        if (user.Status != "ACTIVE" || user.DeletedAt is not null)
            throw new ApiException(401, "INVALID_SESSION", "Please sign in again.");

        if (user.DepartmentId is not Guid departmentId)
            throw new ApiException(
                422, "DEPARTMENT_REQUIRED", "A department is required to request additional credits.");

        var departmentIsActive = await db.Departments.AsNoTracking()
            .AnyAsync(d => d.DepartmentId == departmentId && d.Status == "ACTIVE", ct);
        if (!departmentIsActive)
            throw new ApiException(
                422, "DEPARTMENT_NOT_AVAILABLE", "The user's department is not available.");

        var now = DateTime.UtcNow;
        var creditRequest = new AdditionalCreditRequest
        {
            AdditionalCreditRequestId = Guid.NewGuid(),
            DepartmentId = departmentId,
            RequestedByUserId = userId,
            RequestedCredits = request.RequestedCredits,
            Reason = reason!,
            Status = "PENDING",
            CreatedAt = now,
            UpdatedAt = now
        };

        db.AdditionalCreditRequests.Add(creditRequest);
        await db.SaveChangesAsync(ct);

        return ToDto(creditRequest);
    }

    public async Task<CreditRequestDecisionDto> ApproveAsync(
        Guid requestId, Guid reviewerId, ReviewCreditRequestRequest decision, CancellationToken ct)
    {
        var decisionNote = ValidateDecisionNote(decision.DecisionNote);
        if (db.Database.IsNpgsql())
            return await ReviewWithPostgresAsync(
                requestId, reviewerId, "APPROVED", decisionNote, ct);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        var transition = await TransitionPendingRequestAsync(
            requestId, reviewerId, "APPROVED", decisionNote, ct);
        var (accountId, available, reserved) = await AddUserCreditsInMemoryAsync(
            transition.UserId, transition.Amount, ct);

        db.CreditLedgerEntries.Add(new CreditLedgerEntry
        {
            LedgerEntryId = Guid.NewGuid(),
            CreditAccountId = accountId,
            CreditRequestId = requestId,
            EntryType = "ALLOCATION",
            Amount = transition.Amount,
            AvailableDelta = transition.Amount,
            ReservedDelta = 0,
            AvailableBalanceAfter = available,
            ReservedBalanceAfter = reserved,
            IdempotencyKey = $"credit-request:{requestId}:approved",
            Description = decisionNote ?? "Credit request approved",
            CorrelationId = Guid.NewGuid(),
            PerformedByUserId = reviewerId,
            CreatedAt = DateTime.UtcNow
        });

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        var request = await db.AdditionalCreditRequests.AsNoTracking()
            .SingleAsync(item => item.AdditionalCreditRequestId == requestId, ct);
        return new CreditRequestDecisionDto(ToDto(request), available);
    }

    public async Task<CreditRequestDto> RejectAsync(
        Guid requestId, Guid reviewerId, ReviewCreditRequestRequest decision, CancellationToken ct)
    {
        var decisionNote = ValidateDecisionNote(decision.DecisionNote);
        if (db.Database.IsNpgsql())
            return (await ReviewWithPostgresAsync(
                requestId, reviewerId, "REJECTED", decisionNote, ct)).Request;

        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        await TransitionPendingRequestAsync(
            requestId, reviewerId, "REJECTED", decisionNote, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        var request = await db.AdditionalCreditRequests.AsNoTracking()
            .SingleAsync(item => item.AdditionalCreditRequestId == requestId, ct);
        return ToDto(request);
    }

    private async Task<(Guid UserId, decimal Amount)> TransitionPendingRequestAsync(
        Guid requestId, Guid reviewerId, string status, string? decisionNote, CancellationToken ct)
    {
        var reviewedAt = DateTime.UtcNow;
        var request = await db.AdditionalCreditRequests.SingleOrDefaultAsync(
                item => item.AdditionalCreditRequestId == requestId, ct)
            ?? throw CreditRequestNotFound();

        if (request.Status != "PENDING")
            throw CreditRequestNotPending();

        request.Status = status;
        request.ReviewedByUserId = reviewerId;
        request.ReviewedAt = reviewedAt;
        request.DecisionNote = decisionNote;
        request.UpdatedAt = reviewedAt;
        return (request.RequestedByUserId, request.RequestedCredits);
    }

    private async Task<CreditRequestDecisionDto> ReviewWithPostgresAsync(
        Guid requestId, Guid reviewerId, string decision, string? decisionNote, CancellationToken ct)
    {
        try
        {
            var rows = await db.ReadProcedureAsync(
                "CALL ai_orchestration.api_review_additional_credit_request($1, $2, $3, $4, 'api_rows')",
                ReadCreditRequestDecision,
                ct,
                requestId,
                reviewerId,
                decision,
                decisionNote ?? string.Empty);
            return rows.SingleOrDefault()
                ?? throw new ApiException(
                    500, "CREDIT_REQUEST_REVIEW_FAILED", "The credit request review returned no result.");
        }
        catch (PostgresException ex) when (ex.SqlState == "P0002")
        {
            throw CreditRequestNotFound();
        }
        catch (PostgresException ex) when (ex.SqlState == "P0001")
        {
            throw CreditRequestNotPending();
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.NumericValueOutOfRange)
        {
            throw CreditBalanceLimitExceeded();
        }
    }

    private static CreditRequestDecisionDto ReadCreditRequestDecision(NpgsqlDataReader row)
    {
        var request = new CreditRequestDto(
            row.GetGuid(0),
            row.GetGuid(1),
            row.GetGuid(2),
            row.GetDecimal(3),
            row.GetString(4),
            row.GetString(5),
            row.IsDBNull(6) ? null : row.GetGuid(6),
            row.IsDBNull(7) ? null : AsUtcOffset(row.GetDateTime(7)),
            row.IsDBNull(8) ? null : row.GetString(8),
            AsUtcOffset(row.GetDateTime(9)),
            AsUtcOffset(row.GetDateTime(10)));

        return new CreditRequestDecisionDto(
            request, row.IsDBNull(11) ? null : row.GetDecimal(11));
    }

    private async Task<(Guid AccountId, decimal Available, decimal Reserved)> AddUserCreditsInMemoryAsync(
        Guid userId, decimal amount, CancellationToken ct)
    {
        var account = await db.CreditAccounts.SingleOrDefaultAsync(
            item => item.ScopeType == "USER" && item.UserId == userId, ct);
        if (account is null)
        {
            account = new CreditAccount
            {
                CreditAccountId = Guid.NewGuid(),
                ScopeType = "USER",
                UserId = userId,
                AvailableCredits = amount,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                Version = 1
            };
            db.CreditAccounts.Add(account);
        }
        else
        {
            if (account.AvailableCredits > MaximumRequestedCredits - amount)
                throw CreditBalanceLimitExceeded();
            account.AvailableCredits += amount;
            account.Version++;
            account.UpdatedAt = DateTime.UtcNow;
        }

        return (account.CreditAccountId, account.AvailableCredits, account.ReservedCredits);
    }

    private static string? ValidateDecisionNote(string? value)
    {
        var note = value?.Trim();
        if (note?.Length > MaximumReasonLength)
            throw new ApiException(
                422,
                "INVALID_CREDIT_REQUEST_DECISION",
                "The credit request decision is invalid.",
                new Dictionary<string, string[]> { ["decisionNote"] = ["Decision note cannot exceed 2000 characters."] });
        return string.IsNullOrEmpty(note) ? null : note;
    }

    private static CreditRequestDto ToDto(AdditionalCreditRequest request) =>
        new(
            request.AdditionalCreditRequestId,
            request.DepartmentId,
            request.RequestedByUserId,
            request.RequestedCredits,
            request.Reason,
            request.Status,
            request.ReviewedByUserId,
            request.ReviewedAt is null
                ? null
                : AsUtcOffset(request.ReviewedAt.Value),
            request.DecisionNote,
            AsUtcOffset(request.CreatedAt),
            AsUtcOffset(request.UpdatedAt));

    private static DateTimeOffset AsUtcOffset(DateTime value) =>
        new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private static bool IsValidRequestedCredits(decimal amount) =>
        amount > 0 &&
        amount <= MaximumRequestedCredits &&
        decimal.Round(amount, 8) == amount;

    private static ApiException CreditRequestNotFound() =>
        new(404, "CREDIT_REQUEST_NOT_FOUND", "The credit request was not found.");

    private static ApiException CreditRequestVersionConflict() =>
        new(409, "CREDIT_REQUEST_VERSION_CONFLICT",
            "The credit request has changed. Reload it and retry your update.");

    private static ApiException CreditRequestNotPending() =>
        new(409, "CREDIT_REQUEST_NOT_PENDING",
            "Only pending credit requests can be approved or rejected.");

    private static ApiException CreditBalanceLimitExceeded() =>
        new(409, "USER_CREDIT_BALANCE_LIMIT",
            "The user's credit balance cannot exceed the supported maximum.");
}
