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
        var dismissedId = Guid.NewGuid();
        var olderId = Guid.NewGuid();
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
                    NotificationId = dismissedId,
                    UserId = ownerId,
                    NotificationType = "SYSTEM",
                    Title = "Dismissed",
                    Message = "This should not be listed",
                    Data = "{}",
                    CreatedAt = now.AddMinutes(-1)
                },
                new Notification
                {
                    NotificationId = olderId,
                    UserId = ownerId,
                    NotificationType = "SYSTEM",
                    Title = "Older",
                    Message = "Older notification",
                    Data = "{}",
                    CreatedAt = now.AddMinutes(-2)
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
            db.NotificationUserStates.AddRange(
                new NotificationUserState
                {
                    NotificationId = dismissedId,
                    UserId = ownerId,
                    DismissedAt = now
                },
                new NotificationUserState
                {
                    NotificationId = olderId,
                    UserId = ownerId,
                    ReadAt = now.AddMinutes(-1)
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
    public async Task User_sees_personal_department_and_global_notifications_with_independent_state()
    {
        await using var host = new ApiHost();
        var departmentId = await host.SeedDepartmentAsync("Engineering", "ACTIVE");
        var otherDepartmentId = await host.SeedDepartmentAsync("Finance", "ACTIVE");
        await host.SeedUserAsync("notification-scope-owner@example.test", "USER", departmentId);
        await host.SeedUserAsync("notification-scope-peer@example.test", "USER", departmentId);
        await host.SeedUserAsync("notification-scope-outsider@example.test", "USER", otherDepartmentId);

        Guid globalId;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestraDbContext>();
            var ownerId = await db.AppUsers.Where(user => user.Email == "notification-scope-owner@example.test")
                .Select(user => user.UserId).SingleAsync();
            var peerId = await db.AppUsers.Where(user => user.Email == "notification-scope-peer@example.test")
                .Select(user => user.UserId).SingleAsync();
            globalId = Guid.NewGuid();
            db.Notifications.AddRange(
                new Notification
                {
                    UserId = ownerId,
                    NotificationType = "SYSTEM",
                    Title = "Personal",
                    Message = "Only for the owner",
                    Data = "{}",
                    CreatedAt = DateTime.UtcNow
                },
                new Notification
                {
                    UserId = peerId,
                    NotificationType = "SYSTEM",
                    Title = "Peer personal",
                    Message = "Not for the owner",
                    Data = "{}",
                    CreatedAt = DateTime.UtcNow
                },
                new Notification
                {
                    ScopeType = "DEPARTMENT",
                    DepartmentId = departmentId,
                    NotificationType = "SYSTEM",
                    Title = "Department",
                    Message = "For the department",
                    Data = "{}",
                    CreatedAt = DateTime.UtcNow
                },
                new Notification
                {
                    NotificationId = globalId,
                    ScopeType = "GLOBAL",
                    NotificationType = "SYSTEM",
                    Title = "Global",
                    Message = "For everyone",
                    Data = "{}",
                    CreatedAt = DateTime.UtcNow
                });
            await db.SaveChangesAsync();
        }

        using var ownerClient = await host.LoginClientAsync("notification-scope-owner@example.test");
        using var peerClient = await host.LoginClientAsync("notification-scope-peer@example.test");
        using var outsiderClient = await host.LoginClientAsync("notification-scope-outsider@example.test");
        var readResponse = await ownerClient.PatchAsync($"/api/v1/notifications/{globalId}/read", null);
        Assert.Equal(HttpStatusCode.OK, readResponse.StatusCode);
        var ownerResponse = await ownerClient.GetFromJsonAsync<List<NotificationResponse>>("/api/v1/notifications");
        var peerResponse = await peerClient.GetFromJsonAsync<List<NotificationResponse>>("/api/v1/notifications");
        var outsiderResponse = await outsiderClient.GetFromJsonAsync<List<NotificationResponse>>("/api/v1/notifications");

        Assert.NotNull(ownerResponse);
        Assert.Equal(new[] { "Global", "Department", "Personal" },
            ownerResponse.Select(notification => notification.Title).ToArray());
        Assert.Equal("GLOBAL", ownerResponse[0].ScopeType);
        Assert.NotNull(ownerResponse[0].ReadAt);
        Assert.NotNull(peerResponse);
        Assert.Null(peerResponse.Single(notification => notification.Title == "Global").ReadAt);
        Assert.Equal(new[] { "Global", "Department", "Peer personal" },
            peerResponse.Select(notification => notification.Title).ToArray());
        Assert.Equal(new[] { "Global" }, outsiderResponse!.Select(notification => notification.Title).ToArray());

        var dismissResponse = await ownerClient.DeleteAsync($"/api/v1/notifications/{globalId}");
        Assert.Equal(HttpStatusCode.NoContent, dismissResponse.StatusCode);
        ownerResponse = await ownerClient.GetFromJsonAsync<List<NotificationResponse>>("/api/v1/notifications");
        peerResponse = await peerClient.GetFromJsonAsync<List<NotificationResponse>>("/api/v1/notifications");
        Assert.DoesNotContain(ownerResponse!, notification => notification.Title == "Global");
        Assert.Contains(peerResponse!, notification => notification.Title == "Global");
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
        string ScopeType,
        Guid? DepartmentId,
        DateTime? ReadAt,
        DateTime CreatedAt);
}
