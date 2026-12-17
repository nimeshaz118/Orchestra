namespace Orchestra.Api.Models.Entities;

public partial class RequestRoutingAttempt
{
    public string? PolicyVersion { get; set; }
    public Guid? PricingId { get; set; }
    public int? PricingVersion { get; set; }
    public decimal? InputUsdPerMillion { get; set; }
    public decimal? OutputUsdPerMillion { get; set; }
}
