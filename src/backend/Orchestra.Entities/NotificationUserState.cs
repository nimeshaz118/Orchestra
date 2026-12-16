namespace Orchestra.Api.Models.Entities;

public sealed class NotificationUserState
{
    public Guid NotificationId { get; set; }

    public Guid UserId { get; set; }

    public DateTime? ReadAt { get; set; }

    public DateTime? DismissedAt { get; set; }
}
