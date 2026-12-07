using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orchestra.Api.Data;
using Orchestra.Api.Models.Entities;
using Xunit;

namespace Orchestra.Api.Tests;

public sealed class NotificationListTests
{
    [Fact]
    public async Task User_lists_only_their_visible_notifications_in_newest_first_order()
    {
        await using var host = new ApiHost();
        await host.SeedUserAsync("notification-owner@example.test", "USER");
        await host.SeedUserAsync("notification-other@example.test", "USER");

        Guid newestId;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestraDbContext>();
            var ownerId = await db.AppUsers
                .Where(user => user.Email == "notification-owner@example.test")
                .Select(user => user.UserId)
                .SingleAsync();
            var otherId = await db.AppUsers
                .Where(user => user.Email == "notification-other@example.test")
                .Select(user => user.UserId)
                .SingleAsync();
            var now = DateTime.UtcNow;
            newestId = Guid.NewGuid();
            db.Notifications.AddRange(
                new Notification
                {
                    NotificationId = newestId,
                    UserId = ownerId,
                    NotificationType = "CREDIT",
                    Title = "Newest",
                    Message = "Newest notification",
                    Data = "{\"amount\":5}",
                    CreatedAt = now
                },
                new Notification
                {
                    NotificationId = Guid.NewGuid(),
                    UserId = ownerId,
                    NotificationType = "SYSTEM",
                    Title = "Dismissed",
                    Message = "This should not be listed",
                    Data = "{}",
                    CreatedAt = now.AddMinutes(-1),
                    DismissedAt = now
                },
                new Notification
                {
                    NotificationId = Guid.NewGuid(),
                    UserId = ownerId,
                    NotificationType = "SYSTEM",
                    Title = "Older",
                    Message = "Older notification",
                    Data = "{}",
                    CreatedAt = now.AddMinutes(-2),
                    ReadAt = now.AddMinutes(-1)
                },
                new Notification
                {
                    NotificationId = Guid.NewGuid(),
                    UserId = otherId,
                    NotificationType = "SYSTEM",
                    Title = "Other user",
                    Message = "Must not leak",
                    Data = "{}",
                    CreatedAt = now.AddMinutes(1)
                });
            await db.SaveChangesAsync();
        }

        using var client = await host.LoginClientAsync("notification-owner@example.test");
        var response = await client.GetAsync("/api/v1/notifications");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var notifications = await response.Content.ReadFromJsonAsync<List<NotificationResponse>>();
        Assert.NotNull(notifications);
        Assert.Equal(2, notifications.Count);
        Assert.Equal(newestId, notifications[0].NotificationId);
        Assert.Equal("Newest", notifications[0].Title);
        Assert.Equal(JsonValueKind.Object, notifications[0].Data.ValueKind);
        Assert.Equal("Older", notifications[1].Title);
        Assert.NotNull(notifications[1].ReadAt);
    }

    [Fact]
    public async Task Notifications_endpoint_requires_authentication()
    {
        await using var host = new ApiHost();
        using var client = host.CreateClient();

        var response = await client.GetAsync("/api/v1/notifications");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private sealed record NotificationResponse(
        Guid NotificationId,
        string NotificationType,
        string Title,
        string Message,
        JsonElement Data,
        DateTime? ReadAt,
        DateTime CreatedAt);
}
