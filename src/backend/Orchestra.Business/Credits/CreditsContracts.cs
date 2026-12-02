namespace Orchestra.Api.Modules.Credits;

/// <summary>Summarizes the authenticated user's department credit balance and quota.</summary>
public sealed record CreditsSummaryDto(
    decimal Allocated,
    decimal Reserved,
    decimal Used,
    decimal Remaining,
    DateTimeOffset ResetAt,
    string ThresholdState);
