using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Orchestra.Api.Common;
using Orchestra.Api.Modules.Catalog;
using Orchestra.Api.Modules.Conversations;
using Xunit;

namespace Orchestra.Api.Tests;

public sealed partial class WeekOneTests
{
    [WeekOneFact]
    public Task Week2_grant_requires_commit_exact_bytes_and_single_use() => RunAsync(async (db, data, config, client) =>
    {
        var planner = new ChatPlanningService(db, client, config);
        var user = data.Alpha;
        var credits = new ChatCredits(db);
        var chat = await new ChatPreparationService(db, credits, planner)
            .PrepareAsync(user.User, user.Conversation, Coding, "grant", default);
        var attempt = await db.RequestRoutingAttempts.AsNoTracking().SingleAsync();
        var digest = Convert.ToHexStringLower(SHA256.HashData(chat.Dispatch!.Envelope!.Bytes));
        var claim = new ExecutionClaim(chat.RequestId, chat.RequestId, attempt.RoutingAttemptId, digest);
        var trace = chat.Dispatch.CorrelationId;
        await using var verifier = Context(db.Database.GetConnectionString()!);
        var other = new ChatPlanningService(verifier, client, config);
        var catalog = new ReadinessCatalog(verifier);
        var held = await verifier.CreditLedgerEntries.AsNoTracking().SingleAsync();
        Assert.Equal("RESERVE", held.EntryType);
        Assert.Equal(chat.RequestId, held.RequestId);
        await Assert.ThrowsAsync<ApiException>(() => other.RedeemAsync(claim, Guid.NewGuid(), catalog, default));
        foreach (var invalid in new[] { claim with { Digest = new string('0', 64) },
                     claim with { ExecutionId = Guid.NewGuid() }, claim with { AttemptId = Guid.NewGuid() } })
            await Assert.ThrowsAsync<ApiException>(() => other.RedeemAsync(invalid, trace, catalog, default));
        var granted = Assert.Single(await other.RedeemAsync(claim, trace, catalog, default));
        Assert.Equal(data.CodingId, granted.ModelId);
        await Assert.ThrowsAsync<ApiException>(() => planner.RedeemAsync(claim, trace, new ReadinessCatalog(db), default));
        await credits.RecoverAbandonedAsync(default);
        Assert.Equal("PROCESSING", (await db.AiRequests.AsNoTracking().SingleAsync()).Status);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ai_orchestration.chat_execution_grant SET claimed_at = now() - interval '16 minutes'
            WHERE execution_id = {chat.RequestId}
            """);
        await credits.RecoverAbandonedAsync(default);
        await credits.RecoverAbandonedAsync(default);
        Assert.Equal("RECONCILIATION_REQUIRED", (await db.AiRequests.AsNoTracking().SingleAsync()).Status);
        Assert.Single(await db.CreditLedgerEntries.ToListAsync());
    });

    [WeekOneFact]
    public Task Week2_grant_rechecks_expiry_policy_price_and_quota_after_commit() =>
        RunAsync(async (db, data, config, client) =>
        {
            var planner = new ChatPlanningService(db, client, config);
            var credits = new ChatCredits(db);
            var a = data.Alpha;
            var chat = await new ChatPreparationService(db, credits, planner)
                .PrepareAsync(a.User, a.Conversation, Coding, "revoke", default);
            var attempt = await db.RequestRoutingAttempts.AsNoTracking().SingleAsync();
            var dispatch = chat.Dispatch!;
            var digest = Convert.ToHexStringLower(SHA256.HashData(dispatch.Envelope!.Bytes));
            var claim = new ExecutionClaim(chat.RequestId, chat.RequestId, attempt.RoutingAttemptId, digest);
            Task Denied() => Assert.ThrowsAsync<ApiException>(() => planner.RedeemAsync(claim,
                dispatch.CorrelationId, new ReadinessCatalog(db), default));
            var model = db.DepartmentModels.Where(x => x.DepartmentId == a.Department && x.ModelId == data.CodingId);
            await model.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsEnabled, false));
            await Denied();
            await model.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsEnabled, true));
            var price = db.ModelPricings.Where(p => p.ModelId == data.CodingId);
            await price.ExecuteUpdateAsync(s => s.SetProperty(p => p.OutputCostPerMillionTokens, 100m));
            await Denied();
            await price.ExecuteUpdateAsync(s => s.SetProperty(p => p.OutputCostPerMillionTokens, 8m));
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO ai_orchestration.quota_policy
                    (scope_type, department_id, period_type, credit_limit, is_active, effective_from)
                VALUES ('DEPARTMENT', {a.Department}, 'DAILY', 0.01, true, now())
                """);
            await Denied();
            await db.QuotaPolicies.Where(p => p.DepartmentId == a.Department).ExecuteDeleteAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE ai_orchestration.chat_execution_grant SET expires_at = now() - interval '1 second'
                WHERE execution_id = {chat.RequestId}
                """);
            await Denied();
            await credits.RecoverAbandonedAsync(default);
            await credits.RecoverAbandonedAsync(default);
            Assert.Equal("EXPIRED_BEFORE_DISPATCH", (await db.AiRequests.AsNoTracking().SingleAsync()).FailureCode);
            Assert.Equal(1, await db.CreditLedgerEntries.CountAsync(x => x.EntryType == "RELEASE"));
            Assert.Equal(2m, (await db.CreditAccounts.AsNoTracking().SingleAsync(x => x.DepartmentId == a.Department)).AvailableCredits);
            Assert.Empty(await db.UsageRecords.ToListAsync());
        });
}
