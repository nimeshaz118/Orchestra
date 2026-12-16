using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Orchestra.Api.Common;
using Orchestra.Api.Data;
using Orchestra.Api.Models.Entities;

namespace Orchestra.Api.Modules.Notifications;

public sealed class NotificationsService(OrchestraDbContext db)
{
    public async Task<List<NotificationDto>> ListAsync(Guid userId, CancellationToken ct)
    {
        if (db.Database.IsNpgsql())
            return await db.ReadProcedureAsync(
                "CALL ai_orchestration.api_list_notifications($1, 'api_rows')",
                ReadNotification, ct, userId);

        var departmentId = await GetDepartmentIdAsync(userId, ct);
        var notifications = await (
                from notification in VisibleNotifications(userId, departmentId).AsNoTracking()
                join state in db.NotificationUserStates.AsNoTracking().Where(x => x.UserId == userId)
                    on notification.NotificationId equals state.NotificationId into states
                from state in states.DefaultIfEmpty()
                where state == null || state.DismissedAt == null
                orderby notification.CreatedAt descending, notification.NotificationId descending
                select new { Notification = notification, ReadAt = state == null ? null : state.ReadAt })
            .ToListAsync(ct);

        return notifications.Select(x => MapNotification(x.Notification, x.ReadAt)).ToList();
    }

    public async Task<NotificationReadDto> ReadAsync(Guid userId, Guid notificationId, CancellationToken ct)
    {
        var departmentId = await GetDepartmentIdAsync(userId, ct);
        if (!await VisibleNotifications(userId, departmentId).AnyAsync(
                x => x.NotificationId == notificationId, ct))
            throw new ApiException(404, "NOTIFICATION_NOT_FOUND", "Notification not found.");

        var state = await FindStateAsync(userId, notificationId, ct);
        if (state?.DismissedAt is not null)
            throw new ApiException(404, "NOTIFICATION_NOT_FOUND", "Notification not found.");

        var readAt = state?.ReadAt ?? DateTime.UtcNow;
        if (state is null)
        {
            db.NotificationUserStates.Add(new NotificationUserState
            {
                UserId = userId,
                NotificationId = notificationId,
                ReadAt = readAt
            });
        }
        else if (state.ReadAt is null)
        {
            state.ReadAt = readAt;
        }

        await db.SaveChangesAsync(ct);
        return new NotificationReadDto(notificationId, true, readAt);
    }

    public async Task<ReadAllNotificationsDto> ReadAllAsync(Guid userId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var departmentId = await GetDepartmentIdAsync(userId, ct);
        var notifications = await (
                from notification in VisibleNotifications(userId, departmentId)
                join state in db.NotificationUserStates.Where(x => x.UserId == userId)
                    on notification.NotificationId equals state.NotificationId into states
                from state in states.DefaultIfEmpty()
                where state == null || state.DismissedAt == null
                select new { notification.NotificationId, State = state })
            .ToListAsync(ct);

        var updated = 0;
        foreach (var item in notifications)
        {
            if (item.State is null)
            {
                db.NotificationUserStates.Add(new NotificationUserState
                {
                    UserId = userId,
                    NotificationId = item.NotificationId,
                    ReadAt = now
                });
                updated++;
            }
            else if (item.State.ReadAt is null)
            {
                item.State.ReadAt = now;
                updated++;
            }
        }

        await db.SaveChangesAsync(ct);
        return new ReadAllNotificationsDto(updated, now);
    }

    public async Task<UnreadNotificationsDto> UnreadCountAsync(Guid userId, CancellationToken ct)
    {
        var departmentId = await GetDepartmentIdAsync(userId, ct);
        var count = await VisibleNotifications(userId, departmentId).AsNoTracking()
            .CountAsync(notification =>
                !db.NotificationUserStates.Any(state =>
                    state.UserId == userId && state.NotificationId == notification.NotificationId &&
                    state.ReadAt != null) &&
                !db.NotificationUserStates.Any(state =>
                    state.UserId == userId && state.NotificationId == notification.NotificationId &&
                    state.DismissedAt != null), ct);
        return new UnreadNotificationsDto(count);
    }

    public async Task DismissAsync(Guid userId, Guid notificationId, CancellationToken ct)
    {
        var departmentId = await GetDepartmentIdAsync(userId, ct);
        if (!await VisibleNotifications(userId, departmentId).AnyAsync(
                x => x.NotificationId == notificationId, ct))
            throw new ApiException(404, "NOTIFICATION_NOT_FOUND", "Notification not found.");

        var state = await FindStateAsync(userId, notificationId, ct);
        if (state?.DismissedAt is not null)
            return;

        if (state is null)
        {
            db.NotificationUserStates.Add(new NotificationUserState
            {
                UserId = userId,
                NotificationId = notificationId,
                DismissedAt = DateTime.UtcNow
            });
        }
        else
        {
            state.DismissedAt = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
    }

    private static NotificationDto ReadNotification(NpgsqlDataReader row) =>
        new(
            row.GetGuid(0),
            row.GetString(1),
            row.GetString(2),
            row.GetString(3),
            JsonDocument.Parse(row.GetString(4)).RootElement.Clone(),
            row.GetString(5),
            row.IsDBNull(6) ? null : row.GetGuid(6),
            row.IsDBNull(7) ? null : row.GetDateTime(7),
            row.GetDateTime(8));

    private static NotificationDto MapNotification(Notification notification, DateTime? readAt) =>
        new(
            notification.NotificationId,
            notification.NotificationType,
            notification.Title,
            notification.Message,
            JsonDocument.Parse(notification.Data).RootElement.Clone(),
            notification.ScopeType,
            notification.DepartmentId,
            readAt,
            notification.CreatedAt);

    private IQueryable<Notification> VisibleNotifications(Guid userId, Guid? departmentId) =>
        db.Notifications.Where(notification =>
            (notification.ScopeType == "PERSONAL" && notification.UserId == userId) ||
            (notification.ScopeType == "DEPARTMENT" && departmentId != null &&
             notification.DepartmentId == departmentId) ||
            notification.ScopeType == "GLOBAL");

    private Task<Guid?> GetDepartmentIdAsync(Guid userId, CancellationToken ct) =>
        db.AppUsers.AsNoTracking()
            .Where(user => user.UserId == userId)
            .Select(user => user.DepartmentId)
            .SingleAsync(ct);

    private Task<NotificationUserState?> FindStateAsync(
        Guid userId,
        Guid notificationId,
        CancellationToken ct) =>
        db.NotificationUserStates.SingleOrDefaultAsync(
            state => state.UserId == userId && state.NotificationId == notificationId, ct);
}
