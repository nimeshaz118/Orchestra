namespace Orchestra.Api.Models.Entities;

public sealed class ConversationCreateKey
{
    public Guid UserId { get; set; }
    public string IdempotencyKey { get; set; } = "";
    public string PayloadHash { get; set; } = "";
    public Guid ConversationId { get; set; }
}
