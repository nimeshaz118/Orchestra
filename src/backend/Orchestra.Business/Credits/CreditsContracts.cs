namespace Orchestra.Api.Modules.Credits;

/// <summary>Summarizes the authenticated user's department credit balance and quota.</summary>
public sealed record CreditsSummaryDto(
    decimal Allocated,
    decimal Reserved,
    decimal Used,
    decimal Remaining,
    DateTimeOffset ResetAt,
    string ThresholdState);

/// <summary>Represents one credit ledger transaction.</summary>
public sealed record CreditTransactionDto(
    Guid LedgerEntryId,
    string EntryType,
    decimal Amount,
    decimal AvailableDelta,
    decimal ReservedDelta,
    decimal AvailableBalanceAfter,
    decimal ReservedBalanceAfter,
    Guid? RequestId,
    string? Description,
    DateTime CreatedAt);
