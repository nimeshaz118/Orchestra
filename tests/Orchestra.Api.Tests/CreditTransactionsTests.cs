using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orchestra.Api.Data;
using Orchestra.Api.Models.Entities;
using Xunit;

namespace Orchestra.Api.Tests;

public sealed class CreditTransactionsTests
{
    [Fact]
    public async Task User_lists_transactions_for_their_preferred_credit_account()
    {
        await using var host = new ApiHost();
        var departmentId = await host.SeedDepartmentAsync("Transaction department", "ACTIVE");
        var otherDepartmentId = await host.SeedDepartmentAsync("Other transaction department", "ACTIVE");
        await host.SeedUserAsync("transaction-user@example.test", "USER", departmentId);
        await host.SeedUserAsync("other-transaction-user@example.test", "USER", otherDepartmentId);

        Guid departmentAccountId;
        Guid newestEntryId;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestraDbContext>();
            var now = DateTime.UtcNow;
            departmentAccountId = Guid.NewGuid();
            var organizationAccountId = Guid.NewGuid();
            var otherDepartmentAccountId = Guid.NewGuid();
            db.CreditAccounts.AddRange(
                new CreditAccount
                {
                    CreditAccountId = organizationAccountId,
                    ScopeType = "ORGANIZATION",
                    AvailableCredits = 1000m,
                    CreatedAt = now,
                    UpdatedAt = now
                },
                new CreditAccount
                {
                    CreditAccountId = departmentAccountId,
                    ScopeType = "DEPARTMENT",
                    DepartmentId = departmentId,
                    AvailableCredits = 100m,
                    CreatedAt = now,
                    UpdatedAt = now
                },
                new CreditAccount
                {
                    CreditAccountId = otherDepartmentAccountId,
                    ScopeType = "DEPARTMENT",
                    DepartmentId = otherDepartmentId,
                    AvailableCredits = 200m,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            newestEntryId = Guid.NewGuid();
            db.CreditLedgerEntries.AddRange(
                new CreditLedgerEntry
                {
                    LedgerEntryId = newestEntryId,
                    CreditAccountId = departmentAccountId,
                    EntryType = "ALLOCATION",
                    Amount = 100m,
                    AvailableDelta = 100m,
                    ReservedDelta = 0m,
                    AvailableBalanceAfter = 100m,
                    ReservedBalanceAfter = 0m,
                    IdempotencyKey = "transactions-department-allocation",
                    Description = "Department credit allocation",
                    CorrelationId = Guid.NewGuid(),
                    CreatedAt = now
                },
                new CreditLedgerEntry
                {
                    LedgerEntryId = Guid.NewGuid(),
                    CreditAccountId = departmentAccountId,
                    EntryType = "RESERVE",
                    Amount = 10m,
                    AvailableDelta = -10m,
                    ReservedDelta = 10m,
                    AvailableBalanceAfter = 90m,
                    ReservedBalanceAfter = 10m,
                    IdempotencyKey = "transactions-department-reserve",
                    CorrelationId = Guid.NewGuid(),
                    CreatedAt = now.AddMinutes(-1)
                },
                new CreditLedgerEntry
                {
                    LedgerEntryId = Guid.NewGuid(),
                    CreditAccountId = organizationAccountId,
                    EntryType = "ALLOCATION",
                    Amount = 1000m,
                    AvailableDelta = 1000m,
                    ReservedDelta = 0m,
                    AvailableBalanceAfter = 1000m,
                    ReservedBalanceAfter = 0m,
                    IdempotencyKey = "transactions-organization-allocation",
                    CorrelationId = Guid.NewGuid(),
                    CreatedAt = now.AddMinutes(1)
                },
                new CreditLedgerEntry
                {
                    LedgerEntryId = Guid.NewGuid(),
                    CreditAccountId = otherDepartmentAccountId,
                    EntryType = "ALLOCATION",
                    Amount = 200m,
                    AvailableDelta = 200m,
                    ReservedDelta = 0m,
                    AvailableBalanceAfter = 200m,
                    ReservedBalanceAfter = 0m,
                    IdempotencyKey = "transactions-other-department-allocation",
                    CorrelationId = Guid.NewGuid(),
                    CreatedAt = now.AddMinutes(2)
                });
            await db.SaveChangesAsync();
        }

        using var client = await host.LoginClientAsync("transaction-user@example.test");
        var response = await client.GetAsync("/api/v1/credits/transactions");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var transactions = await response.Content.ReadFromJsonAsync<List<TransactionResponse>>();
        Assert.NotNull(transactions);
        Assert.Equal(2, transactions.Count);
        Assert.Equal(newestEntryId, transactions[0].LedgerEntryId);
        Assert.Equal("ALLOCATION", transactions[0].EntryType);
        Assert.Equal(100m, transactions[0].Amount);
        Assert.Equal("Department credit allocation", transactions[0].Description);
        Assert.Equal("RESERVE", transactions[1].EntryType);
        Assert.Equal(10m, transactions[1].Amount);
    }

    [Fact]
    public async Task User_without_a_credit_account_gets_an_empty_transaction_list()
    {
        await using var host = new ApiHost();
        var departmentId = await host.SeedDepartmentAsync("No transactions department", "ACTIVE");
        await host.SeedUserAsync("no-transactions@example.test", "USER", departmentId);
        using var client = await host.LoginClientAsync("no-transactions@example.test");

        var response = await client.GetAsync("/api/v1/credits/transactions");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var transactions = await response.Content.ReadFromJsonAsync<List<TransactionResponse>>();
        Assert.NotNull(transactions);
        Assert.Empty(transactions);
    }

    private sealed record TransactionResponse(
        Guid LedgerEntryId,
        string EntryType,
        decimal Amount,
        decimal AvailableDelta,
        decimal ReservedDelta,
        decimal AvailableBalanceAfter,
        decimal ReservedBalanceAfter,
        Guid? RequestId,
        string? Description,
        DateTime CreatedAt);
}
