using System.Text.Json;

namespace Orchestra.Api.Modules.Notifications;

public sealed record NotificationDto(
    Guid NotificationId,
    string NotificationType,
    string Title,
    string Message,
    JsonElement Data,
    string ScopeType,
    Guid? DepartmentId,
    DateTime? ReadAt,
    DateTime CreatedAt);

public sealed record NotificationReadDto(Guid NotificationId, bool IsRead, DateTime ReadAt);
public sealed record ReadAllNotificationsDto(int UpdatedCount, DateTime ReadAt);
public sealed record UnreadNotificationsDto(int UnreadCount);
