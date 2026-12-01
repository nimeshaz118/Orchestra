namespace Orchestra.Api.Models.Entities;

public sealed class ConversationMessage
{
    public Guid MessageId { get; set; }
    public long SequenceId { get; set; }
    public Guid ConversationId { get; set; }
    public Guid? RequestId { get; set; }
    public Guid? ModelId { get; set; }
    public string Role { get; set; } = "";
    public string Content { get; set; } = "";
    public string Status { get; set; } = "COMPLETED";
    public DateTime CreatedAt { get; set; }
    public DateTime? DeletedAt { get; set; }
}
