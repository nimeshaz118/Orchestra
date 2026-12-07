using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Orchestra.Api.Common;
using Orchestra.Api.Data;
using Orchestra.Api.Models.Entities;

namespace Orchestra.Api.Modules.Usage;

public sealed class UsageSummaryService(OrchestraDbContext db)
{
    public async Task<UsageSummaryDto> GetSummaryAsync(
        Guid userId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var (periodFrom, periodTo) = ValidatePeriod(from, to);
        var fromUtc = periodFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var toExclusiveUtc = periodTo.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

        if (db.Database.IsNpgsql())
        {
            var rows = await db.ReadProcedureAsync(
                "CALL ai_orchestration.api_get_personal_usage_summary($1, $2, $3, 'api_rows')",
                ReadSummary, ct, userId, fromUtc, toExclusiveUtc);
            return rows.Single();
        }

        return await GetSummaryFromEntitiesAsync(
            userId, periodFrom, periodTo, fromUtc, toExclusiveUtc, ct);
    }

    private async Task<UsageSummaryDto> GetSummaryFromEntitiesAsync(
        Guid userId, DateOnly from, DateOnly to, DateTime fromUtc,
        DateTime toExclusiveUtc, CancellationToken ct)
    {
        var isActiveUser = await db.AppUsers.AsNoTracking().AnyAsync(user =>
            user.UserId == userId &&
            user.RoleCode == "USER" &&
            user.Status == "ACTIVE" &&
            user.DeletedAt == null, ct);
        if (!isActiveUser)
            return EmptySummary(from, to);

        var requests = await (
            from request in db.AiRequests.AsNoTracking()
            join conversation in db.Conversations.AsNoTracking()
                on request.ConversationId equals conversation.ConversationId
            where conversation.UserId == userId &&
                  request.RequestedAt >= fromUtc &&
                  request.RequestedAt < toExclusiveUtc
            select request)
            .ToListAsync(ct);

        var totalMessages = await (
            from message in db.ConversationMessages.AsNoTracking()
            join conversation in db.Conversations.AsNoTracking()
                on message.ConversationId equals conversation.ConversationId
            where conversation.UserId == userId &&
                  message.CreatedAt >= fromUtc &&
                  message.CreatedAt < toExclusiveUtc
            select message.MessageId)
            .CountAsync(ct);

        var requestIds = requests.Select(request => request.RequestId).ToArray();
        var usageRecords = requestIds.Length == 0
            ? []
            : await db.UsageRecords.AsNoTracking()
                .Where(usage => requestIds.Contains(usage.RequestId))
                .ToListAsync(ct);
        var usageByRequest = usageRecords.ToDictionary(usage => usage.RequestId);

        var modelIds = requests
            .Where(request => request.SelectedModelId.HasValue)
            .Select(request => request.SelectedModelId!.Value)
            .Distinct()
            .ToArray();
        var modelNames = modelIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await db.AiModels.AsNoTracking()
                .Where(model => modelIds.Contains(model.ModelId))
                .ToDictionaryAsync(model => model.ModelId, model => model.DisplayName, ct);

        var modelUsage = requests
            .Where(request => request.SelectedModelId is Guid modelId &&
                              modelNames.ContainsKey(modelId))
            .GroupBy(request => request.SelectedModelId!.Value)
            .Select(group => new ModelUsageSummaryDto(
                group.Key,
                modelNames[group.Key],
                group.Count(),
                group.Sum(request => usageByRequest.TryGetValue(request.RequestId, out var usage) &&
                                     IsConfirmed(usage)
                    ? usage.CreditsConsumed
                    : 0m)))
            .OrderBy(summary => summary.ModelName, StringComparer.Ordinal)
            .ThenBy(summary => summary.ModelId)
            .ToList();

        return new UsageSummaryDto(
            new UsagePeriodDto(from, to),
            totalMessages,
            requests.Count(request => request.Status == "COMPLETED"),
            requests.Count(request => request.Status is "FAILED" or "TIMED_OUT"),
            requests.Sum(request =>
                usageByRequest.TryGetValue(request.RequestId, out var usage) && IsConfirmed(usage)
                    ? usage.CreditsConsumed
                    : 0m),
            requests.Sum(request => request.Status is "QUEUED" or "PROCESSING"
                ? request.ChatReservedCredits
                : 0m),
            requests.Sum(request =>
                usageByRequest.TryGetValue(request.RequestId, out var usage)
                    ? UncertainCredits(request, usage)
                    : request.Status == "RECONCILIATION_REQUIRED"
                        ? request.ChatReservedCredits
                        : 0m),
            modelUsage);
    }

    private static (DateOnly From, DateOnly To) ValidatePeriod(
        DateOnly? from, DateOnly? to)
    {
        var errors = new Dictionary<string, string[]>();
        if (!from.HasValue)
            errors["from"] = ["The from date is required."];
        if (!to.HasValue)
            errors["to"] = ["The to date is required."];

        if (from.HasValue && to.HasValue)
        {
            if (from.Value > to.Value)
                errors["to"] = ["The to date must be on or after the from date."];
            else if (to.Value.DayNumber - from.Value.DayNumber + 1 > 366)
                errors["to"] = ["The date range cannot exceed 366 days."];

            if (to.Value == DateOnly.MaxValue)
                errors["to"] = ["The to date is outside the supported range."];
        }

        if (errors.Count > 0)
            throw new ApiException(
                400, "INVALID_USAGE_PERIOD", "The usage date range is invalid.", errors);

        return (from!.Value, to!.Value);
    }

    private static UsageSummaryDto EmptySummary(DateOnly from, DateOnly to) =>
        new(new UsagePeriodDto(from, to), 0, 0, 0, 0m, 0m, 0m,
            Array.Empty<ModelUsageSummaryDto>());

    private static bool IsConfirmed(UsageRecord usage) =>
        usage.SettlementStatus == "SETTLED" && !usage.IsEstimated;

    private static decimal UncertainCredits(AiRequest request, UsageRecord usage)
    {
        if (request.Status is "QUEUED" or "PROCESSING")
            return 0m;
        if (request.Status == "RECONCILIATION_REQUIRED")
            return request.ChatReservedCredits;
        if (usage.SettlementStatus is "PENDING" or "RECONCILIATION_REQUIRED")
            return Math.Max(usage.CreditsConsumed, request.ChatReservedCredits);
        return usage.SettlementStatus == "SETTLED" && usage.IsEstimated
            ? usage.CreditsConsumed
            : 0m;
    }

    private static UsageSummaryDto ReadSummary(NpgsqlDataReader row)
    {
        using var modelUsageJson = JsonDocument.Parse(row.GetString(8));
        var modelUsage = modelUsageJson.RootElement.EnumerateArray()
            .Select(model => new ModelUsageSummaryDto(
                model.GetProperty("modelId").GetGuid(),
                model.GetProperty("modelName").GetString()!,
                model.GetProperty("requestCount").GetInt32(),
                model.GetProperty("confirmedCredits").GetDecimal()))
            .ToList();

        var from = DateOnly.FromDateTime(DateTime.SpecifyKind(row.GetDateTime(0), DateTimeKind.Utc));
        var to = DateOnly.FromDateTime(DateTime.SpecifyKind(row.GetDateTime(1), DateTimeKind.Utc));
        return new UsageSummaryDto(
            new UsagePeriodDto(from, to),
            row.GetInt32(2),
            row.GetInt32(3),
            row.GetInt32(4),
            row.GetDecimal(5),
            row.GetDecimal(6),
            row.GetDecimal(7),
            modelUsage);
    }
}
