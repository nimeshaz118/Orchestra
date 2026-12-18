using System;
using System.Collections.Generic;

namespace Orchestra.Api.Models.Entities;

public partial class RequestRoutingAttempt
{
    public Guid RoutingAttemptId { get; set; }

    public Guid RequestId { get; set; }

    public int AttemptNumber { get; set; }

    public Guid ModelId { get; set; }

    public Guid? RoutingPolicyId { get; set; }

    public Guid? PricingId { get; set; }

    public decimal? InputCostPerMillionTokens { get; set; }

    public decimal? OutputCostPerMillionTokens { get; set; }

    public string? ProviderRequestId { get; set; }

    public string? RoutingReason { get; set; }

    public string Status { get; set; } = null!;

    public string? ErrorCode { get; set; }

    public int? InputTokens { get; set; }

    public int? OutputTokens { get; set; }

    public decimal? MonetaryCost { get; set; }

    public decimal ReservedCredits { get; set; }

    public decimal? CreditsConsumed { get; set; }

    public DateTime? ReconciledAt { get; set; }

    public Guid? ReconciledByUserId { get; set; }

    public bool? ReconciliationConfirmedNoCharge { get; set; }

    public string? ReconciliationNote { get; set; }

    public DateTime StartedAt { get; set; }

    public DateTime? CompletedAt { get; set; }

    public virtual AiModel Model { get; set; } = null!;

    public virtual AiRequest Request { get; set; } = null!;
}
