namespace Orchestra.Api.Modules.Usage;

/// <summary>Defines the inclusive date range covered by a usage summary.</summary>
public sealed record UsagePeriodDto(DateOnly From, DateOnly To);

/// <summary>Summarizes confirmed usage attributed to a model.</summary>
public sealed record ModelUsageSummaryDto(
    Guid ModelId,
    string ModelName,
    int RequestCount,
    decimal ConfirmedCredits);

/// <summary>Contains the signed-in user's usage totals for a date range.</summary>
public sealed record UsageSummaryDto(
    UsagePeriodDto Period,
    int TotalMessages,
    int CompletedRequests,
    int FailedRequests,
    decimal ConfirmedCreditsConsumed,
    decimal ReservedCredits,
    decimal UncertainCredits,
    IReadOnlyList<ModelUsageSummaryDto> ModelUsage);

/// <summary>Contains the signed-in user's usage grouped by UTC calendar period.</summary>
public sealed record UsageTimeSeriesDto(
    string Interval,
    IReadOnlyList<UsageTimeSeriesPointDto> Points);

public sealed record UsageTimeSeriesPointDto(
    DateOnly PeriodStart,
    int RequestCount,
    decimal ConfirmedCreditsConsumed);

/// <summary>Contains the signed-in user's finalized usage by model.</summary>
public sealed record UsageByModelDto(
    UsagePeriodDto Period,
    IReadOnlyList<UsageByModelItemDto> Items,
    decimal TotalConfirmedCredits);

public sealed record UsageByModelItemDto(
    Guid ModelId,
    string ModelName,
    int RequestCount,
    long InputTokens,
    long OutputTokens,
    decimal ConfirmedCreditsConsumed);
