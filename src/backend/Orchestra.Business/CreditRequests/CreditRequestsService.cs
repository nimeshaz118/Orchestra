using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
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

public sealed record UpdateCreditRequestDraftRequest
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
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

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
        Guid userId, Guid requestId, CancellationToken ct)
    {
        var request = await db.AdditionalCreditRequests.AsNoTracking()
            .SingleOrDefaultAsync(item =>
                item.AdditionalCreditRequestId == requestId &&
                item.RequestedByUserId == userId, ct);

        return request is null
            ? throw new ApiException(404, "CREDIT_REQUEST_NOT_FOUND", "The credit request was not found.")
            : ToDto(request);
    }

    public async Task<CreditRequestDto> UpdateDraftAsync(
        Guid userId, Guid requestId, UpdateCreditRequestDraftRequest update, CancellationToken ct)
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
        if (update.ExpectedUpdatedAt is null)
            errors["expectedUpdatedAt"] = ["Provide the updatedAt value returned by the API."];

        if (errors.Count > 0)
            throw new ApiException(
                422, "INVALID_CREDIT_REQUEST_UPDATE", "The credit request update is invalid.", errors);

        var creditRequest = await db.AdditionalCreditRequests.SingleOrDefaultAsync(
                item => item.AdditionalCreditRequestId == requestId && item.RequestedByUserId == userId, ct)
            ?? throw CreditRequestNotFound();

        if (creditRequest.Status != "PENDING")
            throw new ApiException(
                409, "CREDIT_REQUEST_NOT_EDITABLE", "Only pending credit requests can be updated.");

        var expectedUpdatedAt = update.ExpectedUpdatedAt!.Value.UtcDateTime;
        if (creditRequest.UpdatedAt != expectedUpdatedAt)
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
        Guid userId, ListCreditRequestsQuery query, CancellationToken ct)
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
            .Where(request => request.RequestedByUserId == userId);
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

    private static CreditRequestDto ToDto(AdditionalCreditRequest request) =>
        new(
            request.AdditionalCreditRequestId,
            request.DepartmentId,
            request.RequestedByUserId,
            request.RequestedCredits,
            request.Reason,
            request.Status,
            new DateTimeOffset(request.CreatedAt, TimeSpan.Zero),
            new DateTimeOffset(request.UpdatedAt, TimeSpan.Zero));

    private static bool IsValidRequestedCredits(decimal amount) =>
        amount > 0 &&
        amount <= MaximumRequestedCredits &&
        decimal.Round(amount, 8) == amount;

    private static ApiException CreditRequestNotFound() =>
        new(404, "CREDIT_REQUEST_NOT_FOUND", "The credit request was not found.");

    private static ApiException CreditRequestVersionConflict() =>
        new(409, "CREDIT_REQUEST_VERSION_CONFLICT",
            "The credit request has changed. Reload it and retry your update.");
}
