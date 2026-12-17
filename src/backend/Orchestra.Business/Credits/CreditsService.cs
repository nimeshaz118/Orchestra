using Microsoft.EntityFrameworkCore;
using Npgsql;
using Orchestra.Api.Common;
using Orchestra.Api.Data;
using Orchestra.Api.Models.Entities;
using Orchestra.Api.Modules.Credits;

namespace Orchestra.Api.Modules.Credits;

public sealed class CreditsService(OrchestraDbContext db)
{
    public async Task<List<CreditTransactionDto>> GetTransactionsAsync(
        Guid userId, CancellationToken ct)
    {
        if (db.Database.IsNpgsql())
            return await db.ReadProcedureAsync(
                "CALL ai_orchestration.api_list_credit_transactions($1, 'api_rows')",
                ReadTransaction, ct, userId);

        var departmentId = await db.AppUsers.AsNoTracking()
            .Where(user => user.UserId == userId &&
                           user.RoleCode == "USER" &&
                           user.Status == "ACTIVE" &&
                           user.DeletedAt == null)
            .Select(user => user.DepartmentId)
            .SingleOrDefaultAsync(ct);

        if (!departmentId.HasValue)
            return [];

        var accountId = await db.CreditAccounts.AsNoTracking()
            .Where(account =>
                (account.ScopeType == "DEPARTMENT" &&
                 account.DepartmentId == departmentId) ||
                (account.ScopeType == "ORGANIZATION" &&
                 account.DepartmentId == null))
            .OrderByDescending(account => account.DepartmentId == departmentId)
            .Select(account => (Guid?)account.CreditAccountId)
            .FirstOrDefaultAsync(ct);

        if (!accountId.HasValue)
            return [];

        var entries = await db.CreditLedgerEntries.AsNoTracking()
            .Where(entry => entry.CreditAccountId == accountId.Value)
            .OrderByDescending(entry => entry.CreatedAt)
            .ThenByDescending(entry => entry.LedgerEntryId)
            .ToListAsync(ct);

        return entries.Select(MapTransaction).ToList();
    }

    public async Task<CreditsSummaryDto> GetSummaryAsync(Guid userId, CancellationToken ct)
    {
        CreditsSummaryDto? summary;
        if (db.Database.IsNpgsql())
        {
            var rows = await db.ReadProcedureAsync(
                "CALL ai_orchestration.api_get_credit_summary($1, 'api_rows')",
                ReadSummary, ct, userId);
            summary = rows.SingleOrDefault();
        }
        else
        {
            summary = await GetSummaryFromEntitiesAsync(userId, ct);
        }

        return summary ?? throw new ApiException(
            404, "CREDIT_SUMMARY_NOT_FOUND",
            "A credit summary is not configured for this user.");
    }

    private async Task<CreditsSummaryDto?> GetSummaryFromEntitiesAsync(
        Guid userId, CancellationToken ct)
    {
        var departmentId = await db.AppUsers.AsNoTracking()
            .Where(user => user.UserId == userId &&
                           user.RoleCode == "USER" &&
                           user.Status == "ACTIVE" &&
                           user.DeletedAt == null)
            .Select(user => user.DepartmentId)
            .SingleOrDefaultAsync(ct);

        if (!departmentId.HasValue)
            return null;

        var now = DateTime.UtcNow;
        var policy = await db.QuotaPolicies.AsNoTracking()
            .Where(candidate => candidate.IsActive &&
                                candidate.EffectiveFrom <= now &&
                                (candidate.EffectiveTo == null || candidate.EffectiveTo > now) &&
                                ((candidate.ScopeType == "DEPARTMENT" &&
                                  candidate.DepartmentId == departmentId) ||
                                 (candidate.ScopeType == "ORGANIZATION" &&
                                  candidate.DepartmentId == null)))
            .OrderByDescending(candidate => candidate.DepartmentId == departmentId)
            .Select(candidate => new
            {
                candidate.CreditLimit,
                candidate.PeriodType,
                candidate.WarningThresholdPercent,
                candidate.CriticalThresholdPercent
            })
            .FirstOrDefaultAsync(ct);

        if (policy is null)
            return null;

        var account = await db.CreditAccounts.AsNoTracking()
            .Where(candidate =>
                (candidate.ScopeType == "DEPARTMENT" &&
                 candidate.DepartmentId == departmentId) ||
                (candidate.ScopeType == "ORGANIZATION" &&
                 candidate.DepartmentId == null))
            .OrderByDescending(candidate => candidate.DepartmentId == departmentId)
            .Select(candidate => new
            {
                candidate.CreditAccountId,
                candidate.AvailableCredits,
                candidate.ReservedCredits
            })
            .FirstOrDefaultAsync(ct);

        if (account is null)
            return null;

        var (periodStart, resetAt) = GetPeriod(policy.PeriodType, now);
        var netConsumed = await db.CreditLedgerEntries.AsNoTracking()
            .Where(entry => entry.CreditAccountId == account.CreditAccountId &&
                            entry.CreatedAt >= periodStart &&
                            entry.CreatedAt < resetAt &&
                            (entry.EntryType == "CONSUME" || entry.EntryType == "REFUND"))
            .Select(entry => entry.EntryType == "CONSUME" ? entry.Amount : -entry.Amount)
            .SumAsync(ct);
        var used = Math.Max(0m, netConsumed);

        return new CreditsSummaryDto(
            policy.CreditLimit,
            account.ReservedCredits,
            used,
            account.AvailableCredits,
            new DateTimeOffset(resetAt, TimeSpan.Zero),
            GetThresholdState(
                used, policy.CreditLimit,
                policy.WarningThresholdPercent, policy.CriticalThresholdPercent));
    }

    internal static (DateTime PeriodStart, DateTime ResetAt) GetPeriod(
        string periodType, DateTime now)
    {
        var utcNow = DateTime.SpecifyKind(now, DateTimeKind.Utc);
        DateTime periodStart;
        DateTime resetAt;

        switch (periodType)
        {
            case "DAILY":
                periodStart = utcNow.Date;
                resetAt = periodStart.AddDays(1);
                break;
            case "WEEKLY":
                periodStart = utcNow.Date.AddDays(-(((int)utcNow.DayOfWeek + 6) % 7));
                resetAt = periodStart.AddDays(7);
                break;
            case "MONTHLY":
                periodStart = new DateTime(utcNow.Year, utcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);
                resetAt = periodStart.AddMonths(1);
                break;
            default:
                throw new InvalidOperationException($"Unsupported quota period '{periodType}'.");
        }

        return (periodStart, resetAt);
    }

    private static string GetThresholdState(
        decimal used, decimal allocated, decimal warningPercent, decimal criticalPercent)
    {
        if (used > 0 && used >= allocated)
            return "EXCEEDED";
        if (allocated > 0 && used * 100 >= allocated * criticalPercent)
            return "CRITICAL";
        if (allocated > 0 && used * 100 >= allocated * warningPercent)
            return "WARNING";
        return "NORMAL";
    }

    private static CreditsSummaryDto ReadSummary(NpgsqlDataReader row)
    {
        var resetAt = DateTime.SpecifyKind(row.GetDateTime(4), DateTimeKind.Utc);
        return new CreditsSummaryDto(
            row.GetDecimal(0),
            row.GetDecimal(1),
            row.GetDecimal(2),
            row.GetDecimal(3),
            new DateTimeOffset(resetAt),
            row.GetString(5));
    }

    private static CreditTransactionDto ReadTransaction(NpgsqlDataReader row) =>
        new(
            row.GetGuid(0),
            row.GetString(1),
            row.GetDecimal(2),
            row.GetDecimal(3),
            row.GetDecimal(4),
            row.GetDecimal(5),
            row.GetDecimal(6),
            row.IsDBNull(7) ? null : row.GetGuid(7),
            row.IsDBNull(8) ? null : row.GetString(8),
            row.GetDateTime(9));

    private static CreditTransactionDto MapTransaction(CreditLedgerEntry entry) =>
        new(
            entry.LedgerEntryId,
            entry.EntryType,
            entry.Amount,
            entry.AvailableDelta,
            entry.ReservedDelta,
            entry.AvailableBalanceAfter,
            entry.ReservedBalanceAfter,
            entry.RequestId,
            entry.Description,
            entry.CreatedAt);
}
