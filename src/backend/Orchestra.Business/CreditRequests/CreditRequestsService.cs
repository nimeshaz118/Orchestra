using Microsoft.EntityFrameworkCore;
using Orchestra.Api.Common;
using Orchestra.Api.Data;
using Orchestra.Api.Models.Entities;

namespace Orchestra.Api.Modules.CreditRequests;

public sealed record CreateCreditRequestRequest(decimal RequestedCredits, string? Reason);

public sealed record CreditRequestDto(
    Guid Id,
    Guid DepartmentId,
    Guid RequestedByUserId,
    decimal RequestedCredits,
    string Reason,
    string Status,
    DateTimeOffset CreatedAt);

public sealed class CreditRequestsService(OrchestraDbContext db)
{
    private const decimal MaximumRequestedCredits = 999_999_999_999.99999999m;
    private const int MaximumReasonLength = 2000;

    public async Task<CreditRequestDto> CreateAsync(
        Guid userId, CreateCreditRequestRequest request, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.RequestedCredits <= 0 ||
            request.RequestedCredits > MaximumRequestedCredits ||
            decimal.Round(request.RequestedCredits, 8) != request.RequestedCredits)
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

        return new CreditRequestDto(
            creditRequest.AdditionalCreditRequestId,
            creditRequest.DepartmentId,
            creditRequest.RequestedByUserId,
            creditRequest.RequestedCredits,
            creditRequest.Reason,
            creditRequest.Status,
            new DateTimeOffset(creditRequest.CreatedAt, TimeSpan.Zero));
    }
}
