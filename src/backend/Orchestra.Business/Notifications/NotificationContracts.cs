namespace Orchestra.Api.Modules.Notifications;

public sealed record NotificationReadDto(Guid NotificationId, bool IsRead, DateTime ReadAt);
public sealed record ReadAllNotificationsDto(int UpdatedCount, DateTime ReadAt);
public sealed record UnreadNotificationsDto(int UnreadCount);
