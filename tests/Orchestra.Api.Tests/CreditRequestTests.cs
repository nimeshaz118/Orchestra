using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orchestra.Api.Common;
using Orchestra.Api.Data;
using Xunit;

namespace Orchestra.Api.Tests;

public sealed class CreditRequestTests
{
    [Fact]
    public async Task User_can_create_pending_credit_request_for_their_own_department()
    {
        await using var host = new ApiHost();
        var departmentId = await host.SeedDepartmentAsync("Engineering", "ACTIVE");
        await host.SeedUserAsync("requester@example.test", "USER", departmentId);
        var client = await host.LoginClientAsync("requester@example.test");

        var response = await client.PostAsJsonAsync("/api/v1/credit-requests", new
        {
            requestedCredits = 125.5m,
            reason = "Additional credits for the current project",
            departmentId = Guid.NewGuid()
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<CreditRequestResponse>();
        Assert.NotNull(result);
        Assert.NotEqual(Guid.Empty, result.Id);
        Assert.Equal(departmentId, result.DepartmentId);
        Assert.Equal(125.5m, result.RequestedCredits);
        Assert.Equal("Additional credits for the current project", result.Reason);
        Assert.Equal("PENDING", result.Status);
        Assert.NotEqual(default, result.CreatedAt);

        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestraDbContext>();
        var savedRequest = await db.AdditionalCreditRequests.SingleAsync();
        var user = await db.AppUsers.SingleAsync(u => u.Email == "requester@example.test");
        Assert.Equal(user.UserId, savedRequest.RequestedByUserId);
        Assert.Equal(departmentId, savedRequest.DepartmentId);
        Assert.Equal(125.5m, savedRequest.RequestedCredits);
    }

    [Fact]
    public async Task Credit_request_validates_amount_and_reason()
    {
        await using var host = new ApiHost();
        var departmentId = await host.SeedDepartmentAsync("Engineering", "ACTIVE");
        await host.SeedUserAsync("requester@example.test", "USER", departmentId);
        var client = await host.LoginClientAsync("requester@example.test");

        var invalidAmount = await client.PostAsJsonAsync("/api/v1/credit-requests", new
        {
            requestedCredits = 0m,
            reason = "Valid reason"
        });
        Assert.Equal((HttpStatusCode)422, invalidAmount.StatusCode);
        var amountError = await invalidAmount.Content.ReadFromJsonAsync<ApiError>();
        Assert.Equal("INVALID_CREDIT_REQUEST", amountError?.Code);
        Assert.Contains("requestedCredits", amountError!.Errors!.Keys);

        var excessPrecision = await client.PostAsJsonAsync("/api/v1/credit-requests", new
        {
            requestedCredits = 1.123456789m,
            reason = "Valid reason"
        });
        Assert.Equal((HttpStatusCode)422, excessPrecision.StatusCode);

        var invalidReason = await client.PostAsJsonAsync("/api/v1/credit-requests", new
        {
            requestedCredits = 1m,
            reason = "   "
        });
        Assert.Equal((HttpStatusCode)422, invalidReason.StatusCode);
        var reasonError = await invalidReason.Content.ReadFromJsonAsync<ApiError>();
        Assert.Contains("reason", reasonError!.Errors!.Keys);

        var longReason = await client.PostAsJsonAsync("/api/v1/credit-requests", new
        {
            requestedCredits = 1m,
            reason = new string('x', 2001)
        });
        Assert.Equal((HttpStatusCode)422, longReason.StatusCode);
        Assert.Equal(0, await GetRequestCountAsync(host));
    }

    [Fact]
    public async Task Credit_request_requires_user_role_and_active_department()
    {
        await using var host = new ApiHost();
        var departmentId = await host.SeedDepartmentAsync("Engineering", "ACTIVE");
        await host.SeedUserAsync("admin@example.test", "ADMIN");
        var adminClient = await host.LoginClientAsync("admin@example.test");
        var denied = await adminClient.PostAsJsonAsync("/api/v1/credit-requests", new
        {
            requestedCredits = 1m,
            reason = "Valid reason"
        });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        await host.SeedUserAsync("no-department@example.test", "USER");
        var userClient = await host.LoginClientAsync("no-department@example.test");
        var noDepartment = await userClient.PostAsJsonAsync("/api/v1/credit-requests", new
        {
            requestedCredits = 1m,
            reason = "Valid reason"
        });
        Assert.Equal((HttpStatusCode)422, noDepartment.StatusCode);
        Assert.Equal("DEPARTMENT_REQUIRED",
            (await noDepartment.Content.ReadFromJsonAsync<ApiError>())?.Code);

        var inactiveDepartmentId = await host.SeedDepartmentAsync("Archived", "INACTIVE");
        await host.SeedUserAsync("inactive-department@example.test", "USER", inactiveDepartmentId);
        var inactiveDepartmentClient = await host.LoginClientAsync("inactive-department@example.test");
        var unavailableDepartment = await inactiveDepartmentClient.PostAsJsonAsync(
            "/api/v1/credit-requests", new { requestedCredits = 1m, reason = "Valid reason" });
        Assert.Equal((HttpStatusCode)422, unavailableDepartment.StatusCode);
        Assert.Equal("DEPARTMENT_NOT_AVAILABLE",
            (await unavailableDepartment.Content.ReadFromJsonAsync<ApiError>())?.Code);
        Assert.Equal(0, await GetRequestCountAsync(host));
    }

    private static async Task<int> GetRequestCountAsync(ApiHost host)
    {
        using var scope = host.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<OrchestraDbContext>()
            .AdditionalCreditRequests.CountAsync();
    }

    private sealed record CreditRequestResponse(
        Guid Id,
        Guid DepartmentId,
        Guid RequestedByUserId,
        decimal RequestedCredits,
        string Reason,
        string Status,
        DateTimeOffset CreatedAt);
}
