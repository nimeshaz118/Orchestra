using Microsoft.EntityFrameworkCore;
using Orchestra.Api.Common;
using Orchestra.Api.Data;

namespace Orchestra.Api.Modules.Notifications;

public sealed record NotificationReadDto(Guid NotificationId, bool IsRead, DateTime ReadAt);
public sealed record ReadAllNotificationsDto(int UpdatedCount, DateTime ReadAt);
public sealed record UnreadNotificationsDto(int UnreadCount);

public sealed class NotificationsService(OrchestraDbContext db)
{
    public async Task<NotificationReadDto> ReadAsync(Guid userId, Guid notificationId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        await db.Notifications.Where(x => x.UserId == userId &&
                x.NotificationId == notificationId && x.DismissedAt == null && x.ReadAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ReadAt, now), ct);

        // A repeated read returns the original read time. A dismissed or unowned
        // notification returns the same 404 as an unknown notification.
        var readAt = await db.Notifications.AsNoTracking()
            .Where(x => x.UserId == userId && x.NotificationId == notificationId &&
                        x.DismissedAt == null)
            .Select(x => x.ReadAt)
            .SingleOrDefaultAsync(ct);
        if (readAt is null)
            throw new ApiException(404, "NOTIFICATION_NOT_FOUND", "Notification not found.");
        return new NotificationReadDto(notificationId, true, readAt.Value);
    }

    public async Task<ReadAllNotificationsDto> ReadAllAsync(Guid userId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var updated = await db.Notifications.Where(x => x.UserId == userId &&
                x.DismissedAt == null && x.ReadAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ReadAt, now), ct);
        return new ReadAllNotificationsDto(updated, now);
    }

    public async Task<UnreadNotificationsDto> UnreadCountAsync(Guid userId, CancellationToken ct) =>
        new(await db.Notifications.AsNoTracking().CountAsync(x =>
            x.UserId == userId && x.ReadAt == null && x.DismissedAt == null, ct));

    public async Task DismissAsync(Guid userId, Guid notificationId, CancellationToken ct)
    {
        var updated = await db.Notifications.Where(x => x.UserId == userId &&
                x.NotificationId == notificationId && x.DismissedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.DismissedAt, DateTime.UtcNow), ct);
        if (updated != 0)
            return;

        // Repeated dismissal of one's own notification is safe, but ownership
        // is never revealed for another user's ID.
        if (!await db.Notifications.AsNoTracking().AnyAsync(x =>
                x.UserId == userId && x.NotificationId == notificationId, ct))
            throw new ApiException(404, "NOTIFICATION_NOT_FOUND", "Notification not found.");
    }
}
