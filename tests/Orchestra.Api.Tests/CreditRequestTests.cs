using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orchestra.Api.Common;
using Orchestra.Api.Data;
using Orchestra.Api.Models.Entities;
using Xunit;

namespace Orchestra.Api.Tests;

public sealed class CreditRequestTests
{
    [Fact]
    public async Task Admin_and_super_admin_can_view_all_credit_requests_without_mutation_access()
    {
        await using var host = new ApiHost();
        var departmentId = await host.SeedDepartmentAsync("Engineering", "ACTIVE");
        await host.SeedUserAsync("requester@example.test", "USER", departmentId);
        await host.SeedUserAsync("admin@example.test", "ADMIN");
        await host.SeedUserAsync("super@example.test", "SUPER_ADMIN");
        var requestId = await SeedCreditRequestAsync(host, "requester@example.test", departmentId,
            "PENDING", new DateTime(2025, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        var admin = await host.LoginClientAsync("admin@example.test");
        var superAdmin = await host.LoginClientAsync("super@example.test");

        foreach (var client in new[] { admin, superAdmin })
        {
            var listResponse = await client.GetAsync("/api/v1/credit-requests");
            Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
            var list = await listResponse.Content.ReadFromJsonAsync<CreditRequestPageResponse>();
            Assert.Equal(requestId, Assert.Single(list!.Items).Id);

            var getResponse = await client.GetAsync($"/api/v1/credit-requests/{requestId}");
            Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
            Assert.Equal(requestId,
                (await getResponse.Content.ReadFromJsonAsync<CreditRequestResponse>())?.Id);

            var createResponse = await client.PostAsJsonAsync("/api/v1/credit-requests",
                new { requestedCredits = 10m, reason = "Admin create attempt" });
            Assert.Equal(HttpStatusCode.Forbidden, createResponse.StatusCode);

            var updateResponse = await client.PatchAsJsonAsync($"/api/v1/credit-requests/{requestId}",
                new
                {
                    reason = "Admin update attempt",
                    expectedUpdatedAt = new DateTimeOffset(2025, 1, 2, 0, 0, 0, TimeSpan.Zero)
                });
            Assert.Equal(HttpStatusCode.Forbidden, updateResponse.StatusCode);
        }
    }

    [Fact]
    public async Task User_can_update_their_pending_credit_request_with_the_current_version()
    {
        await using var host = new ApiHost();
        var departmentId = await host.SeedDepartmentAsync("Engineering", "ACTIVE");
        await host.SeedUserAsync("requester@example.test", "USER", departmentId);
        var client = await host.LoginClientAsync("requester@example.test");
        var requestId = await SeedCreditRequestAsync(host, "requester@example.test", departmentId,
            "PENDING", new DateTime(2025, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        var currentResponse = await client.GetAsync($"/api/v1/credit-requests/{requestId}");
        var current = await currentResponse.Content.ReadFromJsonAsync<CreditRequestResponse>();

        Assert.Equal(HttpStatusCode.OK, currentResponse.StatusCode);
        Assert.NotNull(current);

        var update = await client.PatchAsJsonAsync($"/api/v1/credit-requests/{requestId}", new
        {
            requestedCredits = 75m,
            reason = "Updated project requirement",
            expectedUpdatedAt = current.UpdatedAt
        });

        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        var updated = await update.Content.ReadFromJsonAsync<CreditRequestResponse>();
        Assert.NotNull(updated);
        Assert.Equal(requestId, updated.Id);
        Assert.Equal(75m, updated.RequestedCredits);
        Assert.Equal("Updated project requirement", updated.Reason);
        Assert.Equal("PENDING", updated.Status);
        Assert.True(updated.UpdatedAt > current.UpdatedAt);

        var staleUpdate = await client.PatchAsJsonAsync($"/api/v1/credit-requests/{requestId}", new
        {
            reason = "Stale edit",
            expectedUpdatedAt = current.UpdatedAt
        });
        Assert.Equal(HttpStatusCode.Conflict, staleUpdate.StatusCode);
        Assert.Equal("CREDIT_REQUEST_VERSION_CONFLICT",
            (await staleUpdate.Content.ReadFromJsonAsync<ApiError>())?.Code);

        var finalResponse = await client.GetAsync($"/api/v1/credit-requests/{requestId}");
        var final = await finalResponse.Content.ReadFromJsonAsync<CreditRequestResponse>();
        Assert.Equal(75m, final?.RequestedCredits);
        Assert.Equal("Updated project requirement", final?.Reason);
    }

    [Fact]
    public async Task User_can_delete_only_their_own_pending_credit_request()
    {
        await using var host = new ApiHost();
        var departmentId = await host.SeedDepartmentAsync("Engineering", "ACTIVE");
        await host.SeedUserAsync("requester@example.test", "USER", departmentId);
        await host.SeedUserAsync("other@example.test", "USER", departmentId);
        await host.SeedUserAsync("admin@example.test", "ADMIN");
        var client = await host.LoginClientAsync("requester@example.test");
        var otherClient = await host.LoginClientAsync("other@example.test");
        var adminClient = await host.LoginClientAsync("admin@example.test");
        var pendingRequestId = await SeedCreditRequestAsync(host, "requester@example.test", departmentId,
            "PENDING", new DateTime(2025, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        var approvedRequestId = await SeedCreditRequestAsync(host, "requester@example.test", departmentId,
            "APPROVED", new DateTime(2025, 1, 3, 0, 0, 0, DateTimeKind.Utc));
        var otherRequestId = await SeedCreditRequestAsync(host, "other@example.test", departmentId,
            "PENDING", new DateTime(2025, 1, 4, 0, 0, 0, DateTimeKind.Utc));

        var denied = await adminClient.DeleteAsync($"/api/v1/credit-requests/{pendingRequestId}");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        var otherOwner = await client.DeleteAsync($"/api/v1/credit-requests/{otherRequestId}");
        Assert.Equal(HttpStatusCode.NotFound, otherOwner.StatusCode);

        var missing = await client.DeleteAsync($"/api/v1/credit-requests/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("CREDIT_REQUEST_NOT_FOUND",
            (await missing.Content.ReadFromJsonAsync<ApiError>())?.Code);

        var finalized = await client.DeleteAsync($"/api/v1/credit-requests/{approvedRequestId}");
        Assert.Equal(HttpStatusCode.Conflict, finalized.StatusCode);
        Assert.Equal("CREDIT_REQUEST_NOT_DELETABLE",
            (await finalized.Content.ReadFromJsonAsync<ApiError>())?.Code);

        var deleted = await client.DeleteAsync($"/api/v1/credit-requests/{pendingRequestId}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestraDbContext>();
        Assert.False(await db.AdditionalCreditRequests
            .AnyAsync(item => item.AdditionalCreditRequestId == pendingRequestId));
        Assert.True(await db.AdditionalCreditRequests
            .AnyAsync(item => item.AdditionalCreditRequestId == otherRequestId));
        Assert.True(await db.AdditionalCreditRequests
            .AnyAsync(item => item.AdditionalCreditRequestId == approvedRequestId));
    }

    [Fact]
    public async Task Credit_request_pending_update_rejects_finalized_or_invalid_requests()
    {
        await using var host = new ApiHost();
        var departmentId = await host.SeedDepartmentAsync("Engineering", "ACTIVE");
        await host.SeedUserAsync("requester@example.test", "USER", departmentId);
        await host.SeedUserAsync("other@example.test", "USER", departmentId);
        var client = await host.LoginClientAsync("requester@example.test");
        var approvedRequestId = await SeedCreditRequestAsync(host, "requester@example.test", departmentId,
            "APPROVED", new DateTime(2025, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        var pendingRequestId = await SeedCreditRequestAsync(host, "requester@example.test", departmentId,
            "PENDING", new DateTime(2025, 1, 3, 0, 0, 0, DateTimeKind.Utc));
        var otherRequestId = await SeedCreditRequestAsync(host, "other@example.test", departmentId,
            "PENDING", new DateTime(2025, 1, 4, 0, 0, 0, DateTimeKind.Utc));

        var approvedUpdate = await client.PatchAsJsonAsync(
            $"/api/v1/credit-requests/{approvedRequestId}",
            new { reason = "Cannot edit", expectedUpdatedAt = new DateTimeOffset(2025, 1, 2, 0, 0, 0, TimeSpan.Zero) });
        Assert.Equal(HttpStatusCode.Conflict, approvedUpdate.StatusCode);
        Assert.Equal("CREDIT_REQUEST_NOT_EDITABLE",
            (await approvedUpdate.Content.ReadFromJsonAsync<ApiError>())?.Code);

        var otherOwnerUpdate = await client.PatchAsJsonAsync(
            $"/api/v1/credit-requests/{otherRequestId}",
            new
            {
                reason = "Cannot edit another user's request",
                expectedUpdatedAt = new DateTimeOffset(2025, 1, 4, 0, 0, 0, TimeSpan.Zero)
            });
        Assert.Equal(HttpStatusCode.NotFound, otherOwnerUpdate.StatusCode);

        var updateWithoutVersion = await client.PatchAsJsonAsync(
            $"/api/v1/credit-requests/{pendingRequestId}", new { reason = "Missing version" });
        Assert.Equal(HttpStatusCode.OK, updateWithoutVersion.StatusCode);
        Assert.Equal("Missing version",
            (await updateWithoutVersion.Content.ReadFromJsonAsync<CreditRequestResponse>())?.Reason);

        var invalidAmount = await client.PatchAsJsonAsync(
            $"/api/v1/credit-requests/{pendingRequestId}",
            new
            {
                requestedCredits = 0m,
                expectedUpdatedAt = new DateTimeOffset(2025, 1, 3, 0, 0, 0, TimeSpan.Zero)
            });
        Assert.Equal((HttpStatusCode)422, invalidAmount.StatusCode);

        var nonEditableField = await client.PatchAsJsonAsync(
            $"/api/v1/credit-requests/{pendingRequestId}",
            new
            {
                status = "APPROVED",
                expectedUpdatedAt = new DateTimeOffset(2025, 1, 3, 0, 0, 0, TimeSpan.Zero)
            });
        Assert.Equal((HttpStatusCode)422, nonEditableField.StatusCode);
    }

    [Fact]
    public async Task User_can_get_their_credit_request_but_not_another_users_or_missing_request()
    {
        await using var host = new ApiHost();
        var departmentId = await host.SeedDepartmentAsync("Engineering", "ACTIVE");
        await host.SeedUserAsync("requester@example.test", "USER", departmentId);
        await host.SeedUserAsync("other@example.test", "USER", departmentId);
        var client = await host.LoginClientAsync("requester@example.test");
        var ownRequestId = await SeedCreditRequestAsync(host, "requester@example.test", departmentId,
            "PENDING", new DateTime(2025, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        var otherRequestId = await SeedCreditRequestAsync(host, "other@example.test", departmentId,
            "APPROVED", new DateTime(2025, 1, 3, 0, 0, 0, DateTimeKind.Utc));

        var ownResponse = await client.GetAsync($"/api/v1/credit-requests/{ownRequestId}");

        Assert.Equal(HttpStatusCode.OK, ownResponse.StatusCode);
        var ownRequest = await ownResponse.Content.ReadFromJsonAsync<CreditRequestResponse>();
        Assert.NotNull(ownRequest);
        Assert.Equal(ownRequestId, ownRequest.Id);
        Assert.Equal(departmentId, ownRequest.DepartmentId);
        Assert.Equal(25m, ownRequest.RequestedCredits);
        Assert.Equal("PENDING", ownRequest.Status);

        foreach (var requestId in new[] { otherRequestId, Guid.NewGuid() })
        {
            var response = await client.GetAsync($"/api/v1/credit-requests/{requestId}");

            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("CREDIT_REQUEST_NOT_FOUND",
                (await response.Content.ReadFromJsonAsync<ApiError>())?.Code);
        }
    }

    [Fact]
    public async Task User_can_list_only_their_credit_requests_with_stable_pagination()
    {
        await using var host = new ApiHost();
        var departmentId = await host.SeedDepartmentAsync("Engineering", "ACTIVE");
        await host.SeedUserAsync("requester@example.test", "USER", departmentId);
        await host.SeedUserAsync("other@example.test", "USER", departmentId);
        var client = await host.LoginClientAsync("requester@example.test");
        var older = await SeedCreditRequestAsync(host, "requester@example.test", departmentId,
            "APPROVED", new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var newer = await SeedCreditRequestAsync(host, "requester@example.test", departmentId,
            "PENDING", new DateTime(2025, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        var latest = await SeedCreditRequestAsync(host, "requester@example.test", departmentId,
            "REJECTED", new DateTime(2025, 1, 3, 0, 0, 0, DateTimeKind.Utc));
        var otherUserRequest = await SeedCreditRequestAsync(host, "other@example.test", departmentId,
            "PENDING", new DateTime(2025, 1, 4, 0, 0, 0, DateTimeKind.Utc));

        var response = await client.GetAsync("/api/v1/credit-requests?page=1&pageSize=2");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<CreditRequestPageResponse>();
        Assert.NotNull(result);
        Assert.Equal(3, result.TotalCount);
        Assert.Equal(1, result.Page);
        Assert.Equal(2, result.PageSize);
        Assert.Equal([latest, newer], result.Items.Select(request => request.Id));
        Assert.DoesNotContain(result.Items, request => request.Id == otherUserRequest);
    }

    [Fact]
    public async Task User_can_filter_credit_requests_by_status_and_inclusive_created_date_range()
    {
        await using var host = new ApiHost();
        var departmentId = await host.SeedDepartmentAsync("Engineering", "ACTIVE");
        await host.SeedUserAsync("requester@example.test", "USER", departmentId);
        var client = await host.LoginClientAsync("requester@example.test");
        var matching = await SeedCreditRequestAsync(host, "requester@example.test", departmentId,
            "APPROVED", new DateTime(2025, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        await SeedCreditRequestAsync(host, "requester@example.test", departmentId,
            "APPROVED", new DateTime(2025, 1, 3, 0, 0, 0, DateTimeKind.Utc));
        await SeedCreditRequestAsync(host, "requester@example.test", departmentId,
            "PENDING", new DateTime(2025, 1, 2, 0, 0, 0, DateTimeKind.Utc));

        var response = await client.GetAsync(
            "/api/v1/credit-requests?status=approved&createdFrom=2025-01-02T00%3A00%3A00Z" +
            "&createdTo=2025-01-02T00%3A00%3A00Z");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<CreditRequestPageResponse>();
        Assert.NotNull(result);
        Assert.Equal(1, result.TotalCount);
        Assert.Equal(matching, Assert.Single(result.Items).Id);
    }

    [Fact]
    public async Task Credit_request_list_rejects_invalid_filters_and_requires_authentication()
    {
        await using var host = new ApiHost();
        await host.SeedUserAsync("requester@example.test", "USER");
        await host.SeedUserAsync("admin@example.test", "ADMIN");
        var client = await host.LoginClientAsync("requester@example.test");

        var invalidStatus = await client.GetAsync("/api/v1/credit-requests?status=UNKNOWN");
        Assert.Equal((HttpStatusCode)422, invalidStatus.StatusCode);
        Assert.Equal("INVALID_CREDIT_REQUEST_FILTER",
            (await invalidStatus.Content.ReadFromJsonAsync<ApiError>())?.Code);

        var invalidRange = await client.GetAsync(
            "/api/v1/credit-requests?createdFrom=2025-01-02T00%3A00%3A00Z" +
            "&createdTo=2025-01-01T00%3A00%3A00Z");
        Assert.Equal((HttpStatusCode)422, invalidRange.StatusCode);

        var invalidPageSize = await client.GetAsync("/api/v1/credit-requests?pageSize=101");
        Assert.Equal((HttpStatusCode)422, invalidPageSize.StatusCode);

        var unauthenticated = await host.CreateClient().GetAsync("/api/v1/credit-requests");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        var admin = await host.LoginClientAsync("admin@example.test");
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/v1/credit-requests")).StatusCode);
    }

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

    [Fact]
    public async Task Admin_can_approve_and_reject_pending_requests_and_only_approval_allocates_user_credits()
    {
        await using var host = new ApiHost();
        var departmentId = await host.SeedDepartmentAsync("Engineering", "ACTIVE");
        await host.SeedUserAsync("requester@example.test", "USER", departmentId);
        await host.SeedUserAsync("admin@example.test", "ADMIN");
        await host.SeedUserAsync("super@example.test", "SUPER_ADMIN");
        var approvedRequestId = await SeedCreditRequestAsync(host, "requester@example.test", departmentId,
            "PENDING", DateTime.UtcNow);
        var secondApprovedRequestId = await SeedCreditRequestAsync(host, "requester@example.test", departmentId,
            "PENDING", DateTime.UtcNow.AddTicks(1));
        var rejectedRequestId = await SeedCreditRequestAsync(host, "requester@example.test", departmentId,
            "PENDING", DateTime.UtcNow.AddTicks(2));
        var admin = await host.LoginClientAsync("admin@example.test");
        var superAdmin = await host.LoginClientAsync("super@example.test");

        var approval = await admin.PostAsJsonAsync(
            $"/api/v1/credit-requests/{approvedRequestId}/approve",
            new { decisionNote = "Approved for the current project" });
        Assert.Equal(HttpStatusCode.OK, approval.StatusCode);
        var approved = await approval.Content.ReadFromJsonAsync<CreditRequestDecisionResponse>();
        Assert.NotNull(approved);
        Assert.Equal(approvedRequestId, approved.Request.Id);
        Assert.Equal("APPROVED", approved.Request.Status);
        Assert.Equal("Approved for the current project", approved.Request.DecisionNote);
        Assert.NotNull(approved.Request.ReviewedByUserId);
        Assert.NotNull(approved.Request.ReviewedAt);
        Assert.Equal(25m, approved.UserAvailableCredits);

        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestraDbContext>();
            var user = await db.AppUsers.SingleAsync(item => item.Email == "requester@example.test");
            var account = await db.CreditAccounts.SingleAsync();
            Assert.Equal("USER", account.ScopeType);
            Assert.Equal(user.UserId, account.UserId);
            Assert.Equal(25m, account.AvailableCredits);
            var ledger = await db.CreditLedgerEntries.SingleAsync();
            Assert.Equal(approvedRequestId, ledger.CreditRequestId);
            Assert.Equal("ALLOCATION", ledger.EntryType);
            Assert.Equal(25m, ledger.Amount);
            Assert.Equal(25m, ledger.AvailableDelta);
            Assert.Equal(25m, ledger.AvailableBalanceAfter);
            Assert.Equal(0m, ledger.ReservedBalanceAfter);
        }

        var repeatedApproval = await admin.PostAsJsonAsync(
            $"/api/v1/credit-requests/{approvedRequestId}/approve", new { });
        Assert.Equal(HttpStatusCode.Conflict, repeatedApproval.StatusCode);
        Assert.Equal("CREDIT_REQUEST_NOT_PENDING",
            (await repeatedApproval.Content.ReadFromJsonAsync<ApiError>())?.Code);

        var secondApproval = await superAdmin.PostAsJsonAsync(
            $"/api/v1/credit-requests/{secondApprovedRequestId}/approve", new { });
        Assert.Equal(HttpStatusCode.OK, secondApproval.StatusCode);
        Assert.Equal(50m,
            (await secondApproval.Content.ReadFromJsonAsync<CreditRequestDecisionResponse>())
            ?.UserAvailableCredits);

        var rejection = await superAdmin.PostAsJsonAsync(
            $"/api/v1/credit-requests/{rejectedRequestId}/reject",
            new { decisionNote = "Please provide a clearer estimate" });
        Assert.Equal(HttpStatusCode.OK, rejection.StatusCode);
        var rejected = await rejection.Content.ReadFromJsonAsync<CreditRequestResponse>();
        Assert.NotNull(rejected);
        Assert.Equal("REJECTED", rejected.Status);
        Assert.Equal("Please provide a clearer estimate", rejected.DecisionNote);
        Assert.NotNull(rejected.ReviewedByUserId);

        var repeatedRejection = await admin.PostAsJsonAsync(
            $"/api/v1/credit-requests/{rejectedRequestId}/reject", new { });
        Assert.Equal(HttpStatusCode.Conflict, repeatedRejection.StatusCode);

        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestraDbContext>();
            Assert.Equal(50m, (await db.CreditAccounts.SingleAsync()).AvailableCredits);
            Assert.Equal(2, await db.CreditLedgerEntries.CountAsync());
        }
    }

    [Fact]
    public async Task Credit_request_decisions_require_admin_and_validate_request_and_decision_note()
    {
        await using var host = new ApiHost();
        var departmentId = await host.SeedDepartmentAsync("Engineering", "ACTIVE");
        await host.SeedUserAsync("requester@example.test", "USER", departmentId);
        await host.SeedUserAsync("admin@example.test", "ADMIN");
        var requestId = await SeedCreditRequestAsync(host, "requester@example.test", departmentId,
            "PENDING", DateTime.UtcNow);
        var user = await host.LoginClientAsync("requester@example.test");
        var admin = await host.LoginClientAsync("admin@example.test");

        var denied = await user.PostAsJsonAsync(
            $"/api/v1/credit-requests/{requestId}/approve", new { });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        var missing = await admin.PostAsJsonAsync(
            $"/api/v1/credit-requests/{Guid.NewGuid()}/approve", new { });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("CREDIT_REQUEST_NOT_FOUND",
            (await missing.Content.ReadFromJsonAsync<ApiError>())?.Code);

        var invalidNote = await admin.PostAsJsonAsync(
            $"/api/v1/credit-requests/{requestId}/reject",
            new { decisionNote = new string('x', 2001) });
        Assert.Equal((HttpStatusCode)422, invalidNote.StatusCode);
        Assert.Equal("INVALID_CREDIT_REQUEST_DECISION",
            (await invalidNote.Content.ReadFromJsonAsync<ApiError>())?.Code);

        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestraDbContext>();
        Assert.Equal("PENDING", (await db.AdditionalCreditRequests.SingleAsync()).Status);
        Assert.Empty(await db.CreditAccounts.ToListAsync());
        Assert.Empty(await db.CreditLedgerEntries.ToListAsync());
    }

    private static async Task<int> GetRequestCountAsync(ApiHost host)
    {
        using var scope = host.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<OrchestraDbContext>()
            .AdditionalCreditRequests.CountAsync();
    }

    private static async Task<Guid> SeedCreditRequestAsync(
        ApiHost host, string email, Guid departmentId, string status, DateTime createdAt)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestraDbContext>();
        var userId = await db.AppUsers.Where(user => user.Email == email)
            .Select(user => user.UserId).SingleAsync();
        var request = new AdditionalCreditRequest
        {
            AdditionalCreditRequestId = Guid.NewGuid(),
            DepartmentId = departmentId,
            RequestedByUserId = userId,
            RequestedCredits = 25,
            Reason = "Test credit request",
            Status = status,
            CreatedAt = createdAt,
            UpdatedAt = createdAt
        };
        db.AdditionalCreditRequests.Add(request);
        await db.SaveChangesAsync();
        return request.AdditionalCreditRequestId;
    }

    private sealed record CreditRequestResponse(
        Guid Id,
        Guid DepartmentId,
        Guid RequestedByUserId,
        decimal RequestedCredits,
        string Reason,
        string Status,
        Guid? ReviewedByUserId,
        DateTimeOffset? ReviewedAt,
        string? DecisionNote,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt);

    private sealed record CreditRequestDecisionResponse(
        CreditRequestResponse Request,
        decimal? UserAvailableCredits);

    private sealed record CreditRequestPageResponse(
        IReadOnlyList<CreditRequestResponse> Items,
        int Page,
        int PageSize,
        int TotalCount);
}
