using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orchestra.Api.Common;
using Orchestra.Api.Data;
using Orchestra.Api.Models.Entities;
using Orchestra.Api.Modules.Usage;
using Xunit;

namespace Orchestra.Api.Tests;

public sealed class UsageSummaryTests
{
    [Fact]
    public async Task User_gets_only_their_usage_in_summary_and_by_model()
    {
        await using var host = new ApiHost();
        var departmentId = await host.SeedDepartmentAsync("Usage department", "ACTIVE");
        var otherDepartmentId = await host.SeedDepartmentAsync("Other usage department", "ACTIVE");
        await host.SeedUserAsync("usage-user@example.test", "USER", departmentId);
        await host.SeedUserAsync("other-usage-user@example.test", "USER", otherDepartmentId);
        var firstModelId = await host.SeedModelAsync("ACTIVE");
        var secondModelId = await host.SeedModelAsync("ACTIVE");

        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestraDbContext>();
            var userId = await db.AppUsers.Where(user => user.Email == "usage-user@example.test")
                .Select(user => user.UserId).SingleAsync();
            var otherUserId = await db.AppUsers.Where(user => user.Email == "other-usage-user@example.test")
                .Select(user => user.UserId).SingleAsync();
            var ownConversation = NewConversation(userId, departmentId);
            var otherConversation = NewConversation(otherUserId, otherDepartmentId);
            db.Conversations.AddRange(ownConversation, otherConversation);

            var completed = NewRequest(ownConversation, firstModelId, "COMPLETED", Utc(5), 30m);
            var failed = NewRequest(ownConversation, firstModelId, "FAILED", Utc(6));
            var processing = NewRequest(ownConversation, secondModelId, "PROCESSING", Utc(7), 20m);
            var uncertain = NewRequest(
                ownConversation, secondModelId, "RECONCILIATION_REQUIRED", Utc(8), 9m);
            var estimated = NewRequest(ownConversation, firstModelId, "COMPLETED", Utc(9), 15m);
            var cancelled = NewRequest(ownConversation, firstModelId, "CANCELLED", Utc(10));
            var outsidePeriod = NewRequest(
                ownConversation, firstModelId, "COMPLETED", Utc(31).AddDays(1));
            var otherUsersRequest = NewRequest(
                otherConversation, firstModelId, "COMPLETED", Utc(11));
            db.AiRequests.AddRange(
                completed, failed, processing, uncertain, estimated, cancelled,
                outsidePeriod, otherUsersRequest);
            db.UsageRecords.AddRange(
                NewUsage(completed, 12m, estimated: false),
                NewUsage(estimated, 5m, estimated: true),
                NewUsage(outsidePeriod, 100m, estimated: false),
                NewUsage(otherUsersRequest, 200m, estimated: false));

            long sequenceId = 0;
            db.ConversationMessages.AddRange(
                NewMessage(ownConversation, completed, "USER", Utc(5), ++sequenceId),
                NewMessage(ownConversation, completed, "ASSISTANT", Utc(5).AddSeconds(1), ++sequenceId),
                NewMessage(ownConversation, failed, "USER", Utc(6), ++sequenceId),
                NewMessage(ownConversation, processing, "USER", Utc(7), ++sequenceId),
                NewMessage(ownConversation, uncertain, "USER", Utc(8), ++sequenceId),
                NewMessage(ownConversation, uncertain, "ASSISTANT", Utc(8).AddSeconds(1), ++sequenceId),
                NewMessage(ownConversation, estimated, "USER", Utc(9), ++sequenceId),
                NewMessage(ownConversation, estimated, "ASSISTANT", Utc(9).AddSeconds(1), ++sequenceId),
                NewMessage(ownConversation, cancelled, "USER", Utc(10), ++sequenceId),
                NewMessage(ownConversation, outsidePeriod, "USER", Utc(31).AddDays(1), ++sequenceId),
                NewMessage(otherConversation, otherUsersRequest, "USER", Utc(11), ++sequenceId));
            await db.SaveChangesAsync();
        }

        using var client = await host.LoginClientAsync("usage-user@example.test");
        var response = await client.GetAsync(
            "/api/v1/usage/summary?from=2026-12-01&to=2026-12-31");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var summary = await response.Content.ReadFromJsonAsync<UsageSummaryResponse>();
        Assert.NotNull(summary);
        Assert.Equal(new DateOnly(2026, 12, 1), summary.Period.From);
        Assert.Equal(new DateOnly(2026, 12, 31), summary.Period.To);
        Assert.Equal(9, summary.TotalMessages);
        Assert.Equal(2, summary.CompletedRequests);
        Assert.Equal(1, summary.FailedRequests);
        Assert.Equal(12m, summary.ConfirmedCreditsConsumed);
        Assert.Equal(20m, summary.ReservedCredits);
        Assert.Equal(14m, summary.UncertainCredits);

        var firstModelUsage = Assert.Single(summary.ModelUsage, item => item.ModelId == firstModelId);
        Assert.Equal(4, firstModelUsage.RequestCount);
        Assert.Equal(12m, firstModelUsage.ConfirmedCredits);
        var secondModelUsage = Assert.Single(summary.ModelUsage, item => item.ModelId == secondModelId);
        Assert.Equal(2, secondModelUsage.RequestCount);
        Assert.Equal(0m, secondModelUsage.ConfirmedCredits);

        using var byModelResponse = await client.GetAsync(
            "/api/v1/usage/by-model?from=2026-12-01&to=2026-12-31");
        Assert.Equal(HttpStatusCode.OK, byModelResponse.StatusCode);
        var byModel = await byModelResponse.Content.ReadFromJsonAsync<UsageByModelDto>();
        Assert.NotNull(byModel);
        Assert.Equal(new UsagePeriodDto(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31)), byModel.Period);
        var item = Assert.Single(byModel.Items);
        Assert.Equal(firstModelId, item.ModelId);
        Assert.Equal(1, item.RequestCount);
        Assert.Equal(10L, item.InputTokens);
        Assert.Equal(5L, item.OutputTokens);
        Assert.Equal(12m, item.ConfirmedCreditsConsumed);
        Assert.Equal(12m, byModel.TotalConfirmedCredits);
    }

    [Fact]
    public async Task Usage_summary_requires_a_valid_date_range_of_at_most_366_days()
    {
        await using var host = new ApiHost();
        var departmentId = await host.SeedDepartmentAsync("Usage validation", "ACTIVE");
        await host.SeedUserAsync("usage-validation@example.test", "USER", departmentId);
        using var client = await host.LoginClientAsync("usage-validation@example.test");

        var missingFrom = await client.GetAsync("/api/v1/usage/summary?to=2026-12-31");
        Assert.Equal(HttpStatusCode.BadRequest, missingFrom.StatusCode);

        var maximumRange = await client.GetAsync(
            "/api/v1/usage/summary?from=2026-01-01&to=2027-01-01");
        Assert.Equal(HttpStatusCode.OK, maximumRange.StatusCode);

        var tooLong = await client.GetAsync(
            "/api/v1/usage/summary?from=2026-01-01&to=2027-01-02");
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);

        var reversed = await client.GetAsync(
            "/api/v1/usage/summary?from=2026-12-31&to=2026-12-01");
        Assert.Equal(HttpStatusCode.BadRequest, reversed.StatusCode);
    }

    [Fact]
    public async Task Non_user_roles_cannot_get_a_usage_summary()
    {
        await using var host = new ApiHost();
        await host.SeedUserAsync("usage-admin@example.test", "ADMIN");
        using var client = await host.LoginClientAsync("usage-admin@example.test");

        var response = await client.GetAsync(
            "/api/v1/usage/summary?from=2026-12-01&to=2026-12-31");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("day", "2026-11-29", 1, 4)]
    [InlineData("week", "2026-11-23", 1, 2)]
    [InlineData("month", "2026-11-01", 2, 2)]
    public async Task Usage_timeseries_groups_only_the_callers_requests(
        string interval, string firstPeriodStart, int firstRequestCount, int pointCount)
    {
        await using var host = new ApiHost();
        var departmentId = await host.SeedDepartmentAsync("Usage charts", "ACTIVE");
        const string email = "usage-chart@example.test";
        const string otherEmail = "other-usage-chart@example.test";
        await host.SeedUserAsync(email, "USER", departmentId);
        await host.SeedUserAsync(otherEmail, "USER", departmentId);
        var modelId = await host.SeedModelAsync("ACTIVE");

        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestraDbContext>();
            var users = await db.AppUsers.Where(user => user.Email == email || user.Email == otherEmail)
                .ToDictionaryAsync(user => user.Email, user => user.UserId);
            var own = NewConversation(users[email], departmentId);
            var other = NewConversation(users[otherEmail], departmentId);
            db.Conversations.AddRange(own, other);

            var confirmed = NewRequest(own, modelId, "COMPLETED", Utc(1).Date.AddDays(-2));
            var estimated = NewRequest(own, modelId, "COMPLETED", Utc(1).AddDays(-1));
            var failed = NewRequest(own, modelId, "FAILED", Utc(1));
            var outOfRange = NewRequest(own, modelId, "COMPLETED", Utc(3).Date);
            var otherUser = NewRequest(other, modelId, "COMPLETED", Utc(1));
            db.AiRequests.AddRange(confirmed, estimated, failed, outOfRange, otherUser);
            db.UsageRecords.AddRange(
                NewUsage(confirmed, 2m, estimated: false),
                NewUsage(estimated, 20m, estimated: true),
                NewUsage(outOfRange, 50m, estimated: false),
                NewUsage(otherUser, 100m, estimated: false));
            await db.SaveChangesAsync();
        }

        using var client = await host.LoginClientAsync(email);
        using var response = await client.GetAsync(
            $"/api/v1/usage/timeseries?from=2026-11-29&to=2026-12-02&interval={interval}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var series = await response.Content.ReadFromJsonAsync<UsageTimeSeriesDto>();
        Assert.NotNull(series);
        Assert.Equal(interval, series.Interval);
        Assert.Equal(pointCount, series.Points.Count);
        Assert.Equal(firstPeriodStart, series.Points[0].PeriodStart.ToString("yyyy-MM-dd"));
        Assert.Equal(firstRequestCount, series.Points[0].RequestCount);
        Assert.Equal(2m, series.Points[0].ConfirmedCreditsConsumed);
        Assert.Equal(3, series.Points.Sum(point => point.RequestCount));
        Assert.Equal(2m, series.Points.Sum(point => point.ConfirmedCreditsConsumed));
        if (interval == "day")
            Assert.Equal(new UsageTimeSeriesPointDto(new DateOnly(2026, 12, 2), 0, 0m), series.Points[^1]);
    }

    [Theory]
    [InlineData("from=2026-12-02&to=2026-12-01&interval=day", "INVALID_DATE_RANGE")]
    [InlineData("from=2026-01-01&to=2027-01-02&interval=day", "INVALID_DATE_RANGE")]
    [InlineData("from=2026-12-01&to=2026-12-02", "INVALID_INTERVAL")]
    [InlineData("from=2026-12-01&to=2026-12-02&interval=hour", "INVALID_INTERVAL")]
    public async Task Usage_timeseries_rejects_invalid_date_ranges_and_intervals(
        string query, string expectedCode)
    {
        await using var host = new ApiHost();
        var departmentId = await host.SeedDepartmentAsync("Usage chart validation", "ACTIVE");
        await host.SeedUserAsync("chart-validation@example.test", "USER", departmentId);
        using var client = await host.LoginClientAsync("chart-validation@example.test");

        using var response = await client.GetAsync($"/api/v1/usage/timeseries?{query}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ApiError>();
        Assert.Equal(expectedCode, error?.Code);
    }

    private static DateTime Utc(int day) =>
        new(2026, 12, day, 12, 0, 0, DateTimeKind.Utc);

    private static Conversation NewConversation(Guid userId, Guid departmentId)
    {
        var now = Utc(1);
        return new Conversation
        {
            ConversationId = Guid.NewGuid(),
            UserId = userId,
            DepartmentId = departmentId,
            Title = "Usage test",
            CreatedAt = now,
            UpdatedAt = now,
            IsArchived = false,
            Version = 1
        };
    }

    private static AiRequest NewRequest(
        Conversation conversation, Guid modelId, string status, DateTime requestedAt,
        decimal reservedCredits = 0m) =>
        new()
        {
            RequestId = Guid.NewGuid(),
            ConversationId = conversation.ConversationId,
            IdempotencyKey = Guid.NewGuid().ToString("N"),
            CorrelationId = Guid.NewGuid(),
            PromptText = "Usage test prompt",
            SelectedModelId = modelId,
            ChatReservedCredits = reservedCredits,
            ChatCreditsPerUsd = 1000m,
            Status = status,
            RequestedAt = requestedAt,
            StartedAt = requestedAt,
            CompletedAt = status is "COMPLETED" or "FAILED" or "CANCELLED"
                ? requestedAt.AddSeconds(2)
                : null,
            UpdatedAt = requestedAt
        };

    private static UsageRecord NewUsage(AiRequest request, decimal credits, bool estimated) =>
        new()
        {
            UsageId = Guid.NewGuid(),
            RequestId = request.RequestId,
            InputTokens = 10,
            OutputTokens = 5,
            MonetaryCost = 0.01m,
            CreditsConsumed = credits,
            IsEstimated = estimated,
            SettlementStatus = "SETTLED",
            RecordedAt = request.RequestedAt.AddSeconds(2),
            SettledAt = request.RequestedAt.AddSeconds(2)
        };

    private static ConversationMessage NewMessage(
        Conversation conversation, AiRequest request, string role, DateTime createdAt, long sequence) =>
        new()
        {
            MessageId = Guid.NewGuid(),
            SequenceId = sequence,
            ConversationId = conversation.ConversationId,
            RequestId = request.RequestId,
            ModelId = request.SelectedModelId,
            Role = role,
            Content = "Usage test message",
            Status = "COMPLETED",
            CreatedAt = createdAt
        };

    private sealed record UsagePeriodResponse(DateOnly From, DateOnly To);

    private sealed record ModelUsageResponse(
        Guid ModelId,
        string ModelName,
        int RequestCount,
        decimal ConfirmedCredits);

    private sealed record UsageSummaryResponse(
        UsagePeriodResponse Period,
        int TotalMessages,
        int CompletedRequests,
        int FailedRequests,
        decimal ConfirmedCreditsConsumed,
        decimal ReservedCredits,
        decimal UncertainCredits,
        List<ModelUsageResponse> ModelUsage);
}
