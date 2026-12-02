namespace Orchestra.Api.Models.Entities;

public partial class AiRequest
{
    public string? PromptHash { get; set; }
    public Guid? ChatCreditAccountId { get; set; }
    public Guid? ChatPricingId { get; set; }
    public decimal ChatReservedCredits { get; set; }
    public decimal ChatCreditsPerUsd { get; set; }
    public DateTime? CancellationRequestedAt { get; set; }
}
