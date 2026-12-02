using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orchestra.Api.Data;
using Orchestra.Api.Models.Entities;
using Xunit;

namespace Orchestra.Api.Tests;

public sealed class CreditSummaryTests
{
    [Fact]
    public async Task User_can_get_their_department_credit_summary()
    {
        await using var host = new ApiHost();
        var departmentId = await host.SeedDepartmentAsync("Credits department", "ACTIVE");
        await host.SeedUserAsync("credits-user@example.test", "USER", departmentId);

        Guid accountId;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestraDbContext>();
            _ = await db.AppUsers.SingleAsync(u => u.Email == "credits-user@example.test");
            accountId = Guid.NewGuid();
            var organizationAccountId = Guid.NewGuid();
            var now = DateTime.UtcNow;
            db.CreditAccounts.Add(new CreditAccount
            {
                CreditAccountId = organizationAccountId,
                ScopeType = "ORGANIZATION",
                AvailableCredits = 900m,
                ReservedCredits = 0m,
                CreatedAt = now,
                UpdatedAt = now
            });
            db.CreditAccounts.Add(new CreditAccount
            {
                CreditAccountId = accountId,
                ScopeType = "DEPARTMENT",
                DepartmentId = departmentId,
                AvailableCredits = 15m,
                ReservedCredits = 5m,
                CreatedAt = now,
                UpdatedAt = now
            });
            db.QuotaPolicies.Add(new QuotaPolicy
            {
                QuotaPolicyId = Guid.NewGuid(),
                ScopeType = "ORGANIZATION",
                CreditLimit = 1000m,
                PeriodType = "MONTHLY",
                WarningThresholdPercent = 80m,
                CriticalThresholdPercent = 95m,
                IsActive = true,
                EffectiveFrom = now.AddMonths(-2),
                CreatedAt = now,
                UpdatedAt = now
            });
            db.QuotaPolicies.Add(new QuotaPolicy
            {
                QuotaPolicyId = Guid.NewGuid(),
                ScopeType = "DEPARTMENT",
                DepartmentId = departmentId,
                CreditLimit = 100m,
                PeriodType = "MONTHLY",
                WarningThresholdPercent = 80m,
                CriticalThresholdPercent = 95m,
                IsActive = true,
                EffectiveFrom = now.AddMonths(-2),
                CreatedAt = now,
                UpdatedAt = now
            });
            db.CreditLedgerEntries.AddRange(
                new CreditLedgerEntry
                {
                    LedgerEntryId = Guid.NewGuid(),
                    CreditAccountId = accountId,
                    EntryType = "CONSUME",
                    Amount = 80m,
                    AvailableDelta = 0m,
                    ReservedDelta = -80m,
                    AvailableBalanceAfter = 15m,
                    ReservedBalanceAfter = 5m,
                    IdempotencyKey = "credit-summary-current-consume",
                    CorrelationId = Guid.NewGuid(),
                    CreatedAt = now
                },
                new CreditLedgerEntry
                {
                    LedgerEntryId = Guid.NewGuid(),
                    CreditAccountId = accountId,
                    EntryType = "CONSUME",
                    Amount = 90m,
                    AvailableDelta = 0m,
                    ReservedDelta = -90m,
                    AvailableBalanceAfter = 15m,
                    ReservedBalanceAfter = 5m,
                    IdempotencyKey = "credit-summary-old-consume",
                    CorrelationId = Guid.NewGuid(),
                    CreatedAt = now.AddMonths(-2)
                });
            await db.SaveChangesAsync();
        }

        using var client = await host.LoginClientAsync("credits-user@example.test");
        var response = await client.GetAsync("/api/v1/credits/summary");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var summary = await response.Content.ReadFromJsonAsync<CreditsSummaryResponse>();
        Assert.NotNull(summary);
        Assert.Equal(100m, summary.Allocated);
        Assert.Equal(5m, summary.Reserved);
        Assert.Equal(80m, summary.Used);
        Assert.Equal(15m, summary.Remaining);
        Assert.Equal("WARNING", summary.ThresholdState);
        Assert.True(summary.ResetAt > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task Non_user_roles_cannot_get_a_credit_summary()
    {
        await using var host = new ApiHost();
        await host.SeedUserAsync("credits-admin@example.test", "ADMIN");
        using var client = await host.LoginClientAsync("credits-admin@example.test");

        var response = await client.GetAsync("/api/v1/credits/summary");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task User_without_a_configured_credit_summary_gets_not_found()
    {
        await using var host = new ApiHost();
        var departmentId = await host.SeedDepartmentAsync("Unconfigured credits", "ACTIVE");
        await host.SeedUserAsync("unconfigured-credits@example.test", "USER", departmentId);
        using var client = await host.LoginClientAsync("unconfigured-credits@example.test");

        var response = await client.GetAsync("/api/v1/credits/summary");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private sealed record CreditsSummaryResponse(
        decimal Allocated,
        decimal Reserved,
        decimal Used,
        decimal Remaining,
        DateTimeOffset ResetAt,
        string ThresholdState);
}
