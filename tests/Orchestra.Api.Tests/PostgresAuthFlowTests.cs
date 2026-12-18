using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Orchestra.Api.Common;
using Orchestra.Api.Data;
using Orchestra.Api.Modules.Auth;
using Orchestra.Api.Modules.Catalog;
using Orchestra.Api.Modules.Conversations;
using Orchestra.Api.Modules.Departments;
using Orchestra.Api.Modules.Domains;
using Orchestra.Api.Modules.FeatureFlags;
using Orchestra.Api.Modules.Maintenance;
using Orchestra.Api.Modules.Providers;
using Orchestra.Api.Modules.Usage;
using Orchestra.Api.Modules.Users;
using Xunit;

namespace Orchestra.Api.Tests;

public sealed class PostgresAuthFlowTests
{
    private static readonly string[] UnavailableProviderErrors = ["AI_SERVICE_UNAVAILABLE", "CATALOG_TEST_TIMEOUT"];
    private static readonly string[] PublicDepartmentNames = ["Biology", "Zoology"];
    private static readonly string[] ManagedDepartmentNames = ["Accounting", "Biology", "Zoology"];
    private static readonly string[] ManagedDomains = ["a.example.test", "z.example.test"];

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public Task Super_admin_can_create_models_using_the_stored_procedure() => WithDatabaseAsync(async connection =>
    {
        var providerId = Guid.NewGuid();
        await using (var database = new NpgsqlConnection(connection))
        {
            await database.OpenAsync();
            await using var seed = new NpgsqlCommand("""
                INSERT INTO ai_orchestration.ai_provider
                    (provider_id, provider_name, base_url, status, timeout_seconds)
                VALUES ($1, 'Model creation test provider', 'https://provider.example.test', 'INACTIVE', 60);
                """, database);
            seed.Parameters.Add(new NpgsqlParameter { Value = providerId });
            await seed.ExecuteNonQueryAsync();
        }

        using var host = new PostgresHost(connection);
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });

        async Task SignInAsync(string password)
        {
            client.DefaultRequestHeaders.Authorization = null;
            using var login = await client.PostAsJsonAsync("/api/v1/auth/login",
                new { email = "super@example.test", password });
            login.EnsureSuccessStatusCode();
            var session = (await login.Content.ReadFromJsonAsync<LoginResponse>())!;
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", session.AccessToken);
        }

        const string initialPassword = "initial-super-passphrase";
        const string changedPassword = "changed-super-passphrase";
        await SignInAsync(initialPassword);
        using (var change = await client.PostAsJsonAsync("/api/v1/auth/change-password",
            new { currentPassword = initialPassword, newPassword = changedPassword }))
            change.EnsureSuccessStatusCode();
        await SignInAsync(changedPassword);

        var request = new
        {
            providerId,
            providerModelKey = $"test/model-{Guid.NewGuid():N}",
            displayName = "Test model",
            modelType = "CHAT",
            contextWindowTokens = 4096,
            qualityTier = 3,
            capabilities = new { streaming = true }
        };
        using var created = await client.PostAsJsonAsync(
            "/api/v1/super-admin/models", request);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var model = (await created.Content.ReadFromJsonAsync<CreatedModelResponse>())!;
        Assert.NotEqual(Guid.Empty, model.Id);
        Assert.Equal("INACTIVE", model.Status);
        Assert.Equal($"/api/v1/super-admin/models/{model.Id}", created.Headers.Location?.OriginalString);

        using var duplicate = await client.PostAsJsonAsync(
            "/api/v1/super-admin/models", request);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        var missingProviderRequest = new
        {
            providerId = Guid.NewGuid(),
            request.providerModelKey,
            request.displayName,
            request.modelType,
            request.contextWindowTokens,
            request.qualityTier,
            request.capabilities
        };
        using var missingProvider = await client.PostAsJsonAsync(
            "/api/v1/super-admin/models", missingProviderRequest);
        Assert.Equal(HttpStatusCode.NotFound, missingProvider.StatusCode);
    });

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public Task Maintenance_transitions_and_audits_are_shared_by_two_api_hosts() => WithDatabaseAsync(async connection =>
    {
        const string startPath = "/api/v1/super-admin/maintenance/start";
        const string endPath = "/api/v1/super-admin/maintenance/end";
        var settings = new Dictionary<string, string?>
        {
            ["AiService:BaseUrl"] = "",
            ["AiService:ServiceToken"] = ""
        };
        using var baseHost = new PostgresHost(connection);
        using var firstHost = baseHost.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration(
            (_, config) => config.AddInMemoryCollection(settings)));
        using var secondHost = baseHost.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration(
            (_, config) => config.AddInMemoryCollection(settings)));
        var clientOptions = new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") };
        using var first = firstHost.CreateClient(clientOptions);
        using var second = secondHost.CreateClient(clientOptions);

        const string email = "super@example.test";
        const string initialPassword = "initial-super-passphrase";
        const string newPassword = "changed-super-passphrase";
        async Task<AuthenticationHeaderValue> SignInAsync(string password)
        {
            using var response = await first.PostAsJsonAsync("/api/v1/auth/login", new { email, password });
            response.EnsureSuccessStatusCode();
            return new AuthenticationHeaderValue("Bearer",
                (await response.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken);
        }

        first.DefaultRequestHeaders.Authorization = await SignInAsync(initialPassword);
        using var change = await first.PostAsJsonAsync("/api/v1/auth/change-password",
            new { currentPassword = initialPassword, newPassword });
        change.EnsureSuccessStatusCode();
        first.DefaultRequestHeaders.Authorization = await SignInAsync(newPassword);
        second.DefaultRequestHeaders.Authorization = first.DefaultRequestHeaders.Authorization;

        const string settingsPath = "/api/v1/super-admin/platform-settings";
        var settingsList = (await first.GetFromJsonAsync<List<PlatformSettingDto>>(settingsPath))!;
        Assert.DoesNotContain(settingsList, setting => setting.Key == "system.maintenance");
        using var edit = await first.PatchAsJsonAsync(settingsPath, new { key = "system.maintenance", value = false });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, edit.StatusCode);
        using var apply = await first.PostAsJsonAsync(settingsPath + "/apply",
            new { key = "system.maintenance", action = "REVOKE" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, apply.StatusCode);

        var input = new StartMaintenanceRequest("Test concurrency", "A scheduled update is running.",
            DateTimeOffset.Parse("2028-02-01T15:00:00.1234567+05:30"), "authenticated_operations", "allow_finish");
        using var firstStart = new HttpRequestMessage(HttpMethod.Post, startPath) { Content = JsonContent.Create(input) };
        using var secondStart = new HttpRequestMessage(HttpMethod.Post, startPath) { Content = JsonContent.Create(input) };
        firstStart.Headers.Add("Idempotency-Key", "shared-postgres-start");
        secondStart.Headers.Add("Idempotency-Key", "shared-postgres-start");
        var starts = await Task.WhenAll(first.SendAsync(firstStart), second.SendAsync(secondStart));
        using var started = starts[0];
        using var replayed = starts[1];
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replayed.StatusCode);
        var session = (await started.Content.ReadFromJsonAsync<MaintenanceStarted>())!;
        Assert.Equal(session, await replayed.Content.ReadFromJsonAsync<MaintenanceStarted>());

        using var startConflict = await second.PostAsJsonAsync(startPath, input);
        Assert.Equal(HttpStatusCode.Conflict, startConflict.StatusCode);
        Assert.Equal("MAINTENANCE_ALREADY_ACTIVE", (await startConflict.Content.ReadFromJsonAsync<ApiError>())?.Code);
        using var changedRequest = new HttpRequestMessage(HttpMethod.Post, startPath)
        {
            Content = JsonContent.Create(input with { Reason = "Changed reason" })
        };
        changedRequest.Headers.Add("Idempotency-Key", "shared-postgres-start");
        using var changed = await second.SendAsync(changedRequest);
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        Assert.Equal("IDEMPOTENCY_CONFLICT", (await changed.Content.ReadFromJsonAsync<ApiError>())?.Code);
        using var blocked = await second.GetAsync("/api/v1/me");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, blocked.StatusCode);
        Assert.True((await second.GetFromJsonAsync<SystemStatus>("/api/v1/system/status"))!.MaintenanceActive);

        var outcome = new EndMaintenanceRequest("The concurrent maintenance test finished.");
        var ends = await Task.WhenAll(first.PostAsJsonAsync(endPath, outcome), second.PostAsJsonAsync(endPath, outcome));
        using var ended = Assert.Single(ends, response => response.StatusCode == HttpStatusCode.OK);
        using var endConflict = Assert.Single(ends, response => response.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal("MAINTENANCE_NOT_ACTIVE", (await endConflict.Content.ReadFromJsonAsync<ApiError>())?.Code);
        var result = (await ended.Content.ReadFromJsonAsync<MaintenanceEnded>())!;
        Assert.Equal(session.MaintenanceId, result.MaintenanceId);
        Assert.Equal("authenticated_api", Assert.Single(result.RestoredServices));
        Assert.Equal("ai", Assert.Single(result.UnavailableServices));
        using var resumed = await second.GetAsync("/api/v1/me");
        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        Assert.False((await second.GetFromJsonAsync<SystemStatus>("/api/v1/system/status"))!.MaintenanceActive);
        using var replayRequest = new HttpRequestMessage(HttpMethod.Post, startPath) { Content = JsonContent.Create(input) };
        replayRequest.Headers.Add("Idempotency-Key", "shared-postgres-start");
        using var replayAfterEnd = await second.SendAsync(replayRequest);
        Assert.Equal(HttpStatusCode.OK, replayAfterEnd.StatusCode);
        Assert.Equal(session, await replayAfterEnd.Content.ReadFromJsonAsync<MaintenanceStarted>());
        Assert.False((await second.GetFromJsonAsync<SystemStatus>("/api/v1/system/status"))!.MaintenanceActive);

        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var audit = new NpgsqlCommand("""
            SELECT action FROM ai_orchestration.audit_log
            WHERE target_type = 'maintenance_session' AND target_id = $1
            ORDER BY occurred_at;
            """, db);
        audit.Parameters.Add(new NpgsqlParameter { Value = session.MaintenanceId });
        await using var rows = await audit.ExecuteReaderAsync();
        Assert.True(await rows.ReadAsync());
        Assert.Equal("MAINTENANCE_STARTED", rows.GetString(0));
        Assert.True(await rows.ReadAsync());
        Assert.Equal("MAINTENANCE_ENDED", rows.GetString(0));
        Assert.False(await rows.ReadAsync());

    });

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public Task Super_admin_can_test_providers_and_models_loaded_from_stored_procedures() => WithDatabaseAsync(async connection =>
    {
        var providerId = Guid.NewGuid();
        var modelId = Guid.NewGuid();
        await using (var db = new NpgsqlConnection(connection))
        {
            await db.OpenAsync();
            await using var seed = new NpgsqlCommand("""
                WITH provider AS (
                    INSERT INTO ai_orchestration.ai_provider
                        (provider_id, provider_name, base_url, credential_reference, status, timeout_seconds, configuration)
                    VALUES ($1, 'NVIDIA fixture', 'https://provider.example.test/catalog/v1',
                        'CATALOG_API_KEY', 'INACTIVE', 30,
                        '{"adapter":"nvidia","testText":"Database probe text","testMaxOutputTokens":5,"unrelated":"ignored"}')
                    RETURNING provider_id
                )
                INSERT INTO ai_orchestration.ai_model
                    (model_id, provider_id, provider_model_key, display_name, model_type, status, quality_tier)
                SELECT $2, provider_id, 'test/chat', 'Chat', 'CHAT', 'INACTIVE', 1 FROM provider;
                """, db);
            seed.Parameters.Add(new NpgsqlParameter { Value = providerId });
            seed.Parameters.Add(new NpgsqlParameter { Value = modelId });
            await seed.ExecuteNonQueryAsync();
        }

        using var diagnostics = new DiagnosticsHandler();
        using var baseHost = new PostgresHost(connection);
        using var host = baseHost.WithWebHostBuilder(builder => builder
            .ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AiService:BaseUrl"] = "https://ai-service.example.test",
                ["AiService:ServiceToken"] = "test-service-token"
            }))
            .ConfigureServices(services => services.AddHttpClient<AiDiagnosticsClient>()
                .ConfigurePrimaryHttpMessageHandler(() => diagnostics)));
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        var providerPath = $"/api/v1/super-admin/providers/{providerId}/test";
        var healthPath = $"/api/v1/super-admin/providers/{providerId}/health";
        var modelPath = $"/api/v1/super-admin/models/{modelId}/test";
        foreach (var path in new[] { providerPath, modelPath })
        {
            using var anonymous = await client.PostAsync(path, null);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        }
        using var anonymousHealth = await client.GetAsync(healthPath);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousHealth.StatusCode);

        async Task SignInAsync(string email, string password)
        {
            client.DefaultRequestHeaders.Authorization = null;
            using var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { email, password });
            login.EnsureSuccessStatusCode();
            var session = (await login.Content.ReadFromJsonAsync<LoginResponse>())!;
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        }

        async Task InitializePasswordAsync(string email, string initialPassword, string newPassword)
        {
            await SignInAsync(email, initialPassword);
            using var change = await client.PostAsJsonAsync("/api/v1/auth/change-password",
                new { currentPassword = initialPassword, newPassword });
            change.EnsureSuccessStatusCode();
            await SignInAsync(email, newPassword);
        }

        await InitializePasswordAsync("admin@example.test", "initial-admin-passphrase", "changed-admin-passphrase");
        foreach (var path in new[] { providerPath, modelPath })
        {
            using var forbidden = await client.PostAsync(path, null);
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        }
        using var forbiddenHealth = await client.GetAsync(healthPath);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenHealth.StatusCode);

        await InitializePasswordAsync("super@example.test", "initial-super-passphrase", "changed-super-passphrase");
        foreach (var (resource, code) in new[] { ("providers", "PROVIDER_NOT_FOUND"), ("models", "MODEL_NOT_FOUND") })
        {
            using var missing = await client.PostAsync($"/api/v1/super-admin/{resource}/{Guid.NewGuid()}/test", null);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Contains(code, await missing.Content.ReadAsStringAsync());
        }
        using var missingHealth = await client.GetAsync($"/api/v1/super-admin/providers/{Guid.NewGuid()}/health");
        Assert.Equal(HttpStatusCode.NotFound, missingHealth.StatusCode);
        Assert.Equal("PROVIDER_NOT_FOUND", (await missingHealth.Content.ReadFromJsonAsync<ApiError>())?.Code);
        var emptyHealth = (await client.GetFromJsonAsync<ProviderHealthDto>(healthPath))!;
        Assert.Equal("unknown", emptyHealth.CurrentStatus);
        Assert.Null(emptyHealth.AvailabilityPercent24h);
        Assert.Null(emptyHealth.LastCheckedAt);
        Assert.Empty(diagnostics.Requests);

        foreach (var path in new[] { providerPath, modelPath })
        {
            using var response = await client.PostAsync(path, null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var result = (await response.Content.ReadFromJsonAsync<CatalogTestResult>())!;
            Assert.True(result.Success);
            Assert.True(result.LatencyMs >= 0);
        }

        Assert.Collection(diagnostics.Requests,
            provider =>
            {
                Assert.Equal(JsonValueKind.Null, provider.GetProperty("modelKey").ValueKind);
                Assert.Equal(JsonValueKind.Null, provider.GetProperty("modelType").ValueKind);
                Assert.Equal(JsonValueKind.Null, provider.GetProperty("testText").ValueKind);
            },
            model =>
            {
                Assert.Equal("test/chat", model.GetProperty("modelKey").GetString());
                Assert.Equal("CHAT", model.GetProperty("modelType").GetString());
                Assert.Equal("nvidia", model.GetProperty("adapter").GetString());
                Assert.Equal("Database probe text", model.GetProperty("testText").GetString());
                Assert.Equal(5, model.GetProperty("testMaxOutputTokens").GetInt32());
            });
        Assert.All(diagnostics.Requests, request =>
        {
            Assert.Equal("https://provider.example.test/catalog/v1", request.GetProperty("baseUrl").GetString());
            Assert.Equal("CATALOG_API_KEY", request.GetProperty("credentialReference").GetString());
            Assert.Equal(30, request.GetProperty("timeoutSeconds").GetInt32());
            Assert.False(request.TryGetProperty("configuration", out _));
        });

        foreach (var (upstream, expected, code, retryable) in new[]
        {
            (HttpStatusCode.UnprocessableEntity, HttpStatusCode.UnprocessableEntity, "INVALID_TEST_CONFIGURATION", false),
            (HttpStatusCode.BadGateway, HttpStatusCode.BadGateway, "CATALOG_TEST_FAILED", false),
            (HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable, "PROVIDER_UNAVAILABLE", true),
            (HttpStatusCode.GatewayTimeout, HttpStatusCode.GatewayTimeout, "CATALOG_TEST_TIMEOUT", true),
            (HttpStatusCode.Unauthorized, HttpStatusCode.ServiceUnavailable, "AI_SERVICE_UNAVAILABLE", true)
        })
        {
            diagnostics.Status = upstream;
            using var response = await client.PostAsync(modelPath, null);
            Assert.Equal(expected, response.StatusCode);
            var error = (await response.Content.ReadFromJsonAsync<ApiError>())!;
            Assert.Equal(code, error.Code);
            Assert.Equal(retryable, error.Retryable);
            Assert.DoesNotContain("private upstream details", error.Message);
        }

        var healthy = (await client.GetFromJsonAsync<ProviderHealthDto>(healthPath))!;
        Assert.Equal(providerId, healthy.ProviderId);
        Assert.Equal("healthy", healthy.CurrentStatus);
        Assert.Equal(100.0, healthy.AvailabilityPercent24h);
        Assert.NotNull(healthy.AverageLatencyMs24h);
        Assert.Equal(healthy.LastSuccessfulCheckAt, healthy.LastCheckedAt);
        Assert.Empty(healthy.RecentSafeErrorCategories);

        diagnostics.Status = HttpStatusCode.GatewayTimeout;
        using var timeout = await client.PostAsync(providerPath, null);
        Assert.Equal(HttpStatusCode.GatewayTimeout, timeout.StatusCode);

        // A private service error is recorded, but it gives no evidence about the provider.
        diagnostics.Status = HttpStatusCode.Unauthorized;
        using var diagnosticsUnavailable = await client.PostAsync(providerPath, null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, diagnosticsUnavailable.StatusCode);
        var probeCount = diagnostics.Requests.Count;
        var unavailable = (await client.GetFromJsonAsync<ProviderHealthDto>(healthPath))!;
        Assert.Equal("unavailable", unavailable.CurrentStatus);
        Assert.Equal(50.0, unavailable.AvailabilityPercent24h);
        Assert.Equal(healthy.AverageLatencyMs24h, unavailable.AverageLatencyMs24h);
        Assert.Equal(healthy.LastSuccessfulCheckAt, unavailable.LastSuccessfulCheckAt);
        Assert.True(unavailable.LastCheckedAt > unavailable.LastSuccessfulCheckAt);
        Assert.Equal(UnavailableProviderErrors, unavailable.RecentSafeErrorCategories);
        Assert.Equal(probeCount, diagnostics.Requests.Count);

        const string providersPath = "/api/v1/super-admin/providers";
        using var second = await client.PostAsJsonAsync(providersPath, new
        {
            providerName = "Same endpoint, second key", baseUrl = "https://provider.example.test/catalog/v1",
            credentialReference = "CATALOG_API_KEY_2"
        });
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        var secondProvider = (await second.Content.ReadFromJsonAsync<ProviderDto>())!;
        diagnostics.Status = HttpStatusCode.NoContent;
        using var secondTest = await client.PostAsync($"{providersPath}/{secondProvider.ProviderId}/test", null);
        Assert.Equal(HttpStatusCode.OK, secondTest.StatusCode);
        Assert.Equal("CATALOG_API_KEY_2", diagnostics.Requests.Last().GetProperty("credentialReference").GetString());
    });

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public Task Stored_procedure_endpoints_preserve_scoping_and_session_revocation() => WithDatabaseAsync(async connection =>
    {
        await using (var db = new NpgsqlConnection(connection))
        {
            await db.OpenAsync();
            await using var seed = new NpgsqlCommand("""
                INSERT INTO ai_orchestration.department(department_name, description, status)
                VALUES ('Zoology', NULL, 'ACTIVE'), ('Accounting', 'Closed', 'INACTIVE'), ('Biology', NULL, 'ACTIVE');
                INSERT INTO ai_orchestration.approved_email_domain(domain_name, is_active)
                VALUES ('z.example.test', TRUE), ('a.example.test', FALSE);
                """, db);
            await seed.ExecuteNonQueryAsync();
        }

        using var host = new PostgresHost(connection);
        using var first = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var second = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        var publicDepartments = (await first.GetFromJsonAsync<List<DepartmentDto>>("/api/v1/public/departments"))!;
        Assert.Equal(PublicDepartmentNames, publicDepartments.Select(d => d.Name));

        async Task SignInAsync(HttpClient client, string password)
        {
            using var login = await client.PostAsJsonAsync("/api/v1/auth/login",
                new { email = "super@example.test", password });
            login.EnsureSuccessStatusCode();
            var session = (await login.Content.ReadFromJsonAsync<LoginResponse>())!;
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        }

        await SignInAsync(first, "initial-super-passphrase");
        var sessionUser = (await first.GetFromJsonAsync<UserDto>("/api/v1/auth/session"))!;
        Assert.True(sessionUser.MustChangePassword);
        Assert.Equal("SUPER_ADMIN", sessionUser.Role);
        using var initialChange = await first.PostAsJsonAsync("/api/v1/auth/change-password",
            new { currentPassword = "initial-super-passphrase", newPassword = "changed-super-passphrase" });
        initialChange.EnsureSuccessStatusCode();
        await SignInAsync(first, "changed-super-passphrase");
        await SignInAsync(second, "changed-super-passphrase");

        using (var createdSetting = await first.PostAsJsonAsync("/api/v1/super-admin/platform-settings",
            new
            {
                key = "integration.maintenance-mode",
                value = true,
                description = "Enable maintenance mode",
                isSensitive = false
            }))
        {
            Assert.Equal(HttpStatusCode.Created, createdSetting.StatusCode);
            var created = (await createdSetting.Content.ReadFromJsonAsync<PlatformSettingDto>())!;
            Assert.Equal("integration.maintenance-mode", created.Key);
            Assert.False(created.IsApplied);
            Assert.True(created.Value!.Value.GetBoolean());

            var effectiveBeforeApply = (await first.GetFromJsonAsync<List<PlatformSettingDto>>(
                "/api/v1/super-admin/platform-settings"))!;
            Assert.Contains(effectiveBeforeApply, setting =>
                setting.Key == "integration.maintenance-mode" && !setting.IsApplied);

            using var duplicateSetting = await first.PostAsJsonAsync(
                "/api/v1/super-admin/platform-settings",
                new { key = "integration.maintenance-mode", value = false, isSensitive = false });
            Assert.Equal(HttpStatusCode.Conflict, duplicateSetting.StatusCode);

            using var apply = await first.PostAsJsonAsync(
                "/api/v1/super-admin/platform-settings/apply",
                new { key = created.Key, action = "APPLY" });
            Assert.Equal(HttpStatusCode.OK, apply.StatusCode);
            Assert.True((await apply.Content.ReadFromJsonAsync<PlatformSettingDto>())!.IsApplied);
        }

        using (var duplicateSetting = await first.PostAsJsonAsync("/api/v1/super-admin/platform-settings",
            new { key = "integration.maintenance-mode", value = false, isSensitive = false }))
            Assert.Equal(HttpStatusCode.Conflict, duplicateSetting.StatusCode);

        using (var updatedSetting = await first.PatchAsJsonAsync("/api/v1/super-admin/platform-settings",
            new
            {
                key = "integration.maintenance-mode",
                value = false,
                description = (string?)null,
                isSensitive = true
            }))
        {
            Assert.Equal(HttpStatusCode.OK, updatedSetting.StatusCode);
            var updated = (await updatedSetting.Content.ReadFromJsonAsync<PlatformSettingDto>())!;
            Assert.True(updated.IsSensitive);
            Assert.Null(updated.Value);
            Assert.Null(updated.Description);
            Assert.True(updated.IsApplied);
        }

        using (var missingSetting = await first.PatchAsJsonAsync("/api/v1/super-admin/platform-settings",
            new { key = "integration.missing", value = true }))
            Assert.Equal(HttpStatusCode.NotFound, missingSetting.StatusCode);

        var platformSettings = (await first.GetFromJsonAsync<List<PlatformSettingDto>>(
            "/api/v1/super-admin/platform-settings"))!;
        Assert.Null(platformSettings.Single(setting =>
            setting.Key == "integration.maintenance-mode").Value);

        await using (var settingsDb = new NpgsqlConnection(connection))
        {
            await settingsDb.OpenAsync();
            await using var saved = new NpgsqlCommand(
                "SELECT setting_value::text, description, is_sensitive, updated_by_user_id, is_applied " +
                "FROM ai_orchestration.platform_setting WHERE setting_key = $1",
                settingsDb);
            saved.Parameters.Add(new NpgsqlParameter { Value = "integration.maintenance-mode" });
            await using var reader = await saved.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("false", reader.GetString(0));
            Assert.True(reader.IsDBNull(1));
            Assert.True(reader.GetBoolean(2));
            Assert.Equal(sessionUser.Id, reader.GetGuid(3));
            Assert.True(reader.GetBoolean(4));
        }

        var departments = (await first.GetFromJsonAsync<List<DepartmentDto>>("/api/v1/super-admin/departments"))!;
        Assert.Equal(ManagedDepartmentNames, departments.Select(d => d.Name));
        var inactive = departments[0];
        Assert.Equal("INACTIVE", inactive.Status);
        Assert.Equal(inactive, await first.GetFromJsonAsync<DepartmentDto>($"/api/v1/super-admin/departments/{inactive.Id}"));
        Assert.Equal(HttpStatusCode.NotFound, (await first.GetAsync($"/api/v1/super-admin/departments/{Guid.NewGuid()}")).StatusCode);
        var domains = (await first.GetFromJsonAsync<List<DomainDto>>("/api/v1/admin/domains"))!;
        Assert.Equal(ManagedDomains, domains.Select(d => d.DomainName));
        Assert.False(domains[0].IsActive);

        var profile = (await first.GetFromJsonAsync<MeDto>("/api/v1/me"))!;
        Assert.Equal(sessionUser.Id, profile.Id);
        Assert.False(profile.MustChangePassword);
        Assert.Null(profile.DepartmentId);
        Assert.Empty((await first.GetFromJsonAsync<Dictionary<string, JsonElement>>("/api/v1/me/preferences"))!);
        using var savedPreferences = await first.PatchAsJsonAsync("/api/v1/me/preferences", new { layout = new { compact = true } });
        savedPreferences.EnsureSuccessStatusCode();
        var preferences = (await second.GetFromJsonAsync<Dictionary<string, JsonElement>>("/api/v1/me/preferences"))!;
        Assert.True(preferences["layout"].GetProperty("compact").GetBoolean());

        Assert.Equal(HttpStatusCode.NotFound, (await first.GetAsync("/api/v1/me/avatar")).StatusCode);
        await using (var db = new NpgsqlConnection(connection))
        {
            await db.OpenAsync();
            await using var avatar = new NpgsqlCommand(
                "UPDATE ai_orchestration.app_user SET avatar_data = decode('010203', 'hex') WHERE user_id = $1", db);
            avatar.Parameters.Add(new NpgsqlParameter { Value = profile.Id });
            await avatar.ExecuteNonQueryAsync();
        }
        Assert.Equal(new byte[] { 1, 2, 3 }, await first.GetByteArrayAsync("/api/v1/me/avatar"));

        var sessions = (await first.GetFromJsonAsync<List<SessionDto>>("/api/v1/me/sessions"))!;
        Assert.Equal(2, sessions.Count);
        Assert.False(sessions[0].IsCurrent);
        Assert.True(sessions[1].IsCurrent);
        using var wrongPassword = await first.PostAsJsonAsync("/api/v1/me/password",
            new { currentPassword = "wrong-current-password", newPassword = "another-super-passphrase" });
        Assert.Equal(HttpStatusCode.BadRequest, wrongPassword.StatusCode);
        using var passwordChange = await first.PostAsJsonAsync("/api/v1/me/password",
            new { currentPassword = "changed-super-passphrase", newPassword = "another-super-passphrase" });
        passwordChange.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.GetAsync("/api/v1/auth/session")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.PostAsync("/api/v1/auth/refresh", null)).StatusCode);
        await SignInAsync(first, "another-super-passphrase");
    });

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public Task Super_admin_can_list_only_non_sensitive_boolean_feature_flags() => WithDatabaseAsync(async connection =>
    {
        const string url = "/api/v1/super-admin/feature-flags";
        using var host = new PostgresHost(connection);
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        using var anonymous = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        async Task SignInAsync(string email, string password)
        {
            client.DefaultRequestHeaders.Authorization = null;
            using var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { email, password });
            login.EnsureSuccessStatusCode();
            var session = (await login.Content.ReadFromJsonAsync<LoginResponse>())!;
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        }

        async Task SignInAfterPasswordChangeAsync(string email, string currentPassword, string newPassword)
        {
            await SignInAsync(email, currentPassword);
            using var change = await client.PostAsJsonAsync("/api/v1/auth/change-password", new { currentPassword, newPassword });
            change.EnsureSuccessStatusCode();
            await SignInAsync(email, newPassword);
        }

        await SignInAfterPasswordChangeAsync("admin@example.test", "initial-admin-passphrase", "changed-admin-passphrase");
        using var admin = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.Forbidden, admin.StatusCode);

        await SignInAfterPasswordChangeAsync("super@example.test", "initial-super-passphrase", "changed-super-passphrase");
        Assert.Empty((await client.GetFromJsonAsync<List<FeatureFlagDto>>(url))!);

        await using (var db = new NpgsqlConnection(connection))
        {
            await db.OpenAsync();
            await using var seed = new NpgsqlCommand("""
                INSERT INTO ai_orchestration.platform_setting (setting_key, setting_value, description, is_sensitive, updated_at)
                VALUES ('feature_flag.zeta', 'false', NULL, FALSE, '2026-01-01 00:00:00+00'),
                       ('feature_flag.alpha', 'true', 'Alpha feature', FALSE, '2026-01-01 00:00:00+00'),
                       ('feature_flag.secret', 'true', 'Sensitive flag', TRUE, '2026-01-01 00:00:00+00'),
                       ('feature_flag.invalid', '"true"', NULL, FALSE, '2026-01-01 00:00:00+00'),
                       ('feature_flag.', 'true', NULL, FALSE, '2026-01-01 00:00:00+00'),
                       ('featureXflag.unrelated', 'true', NULL, FALSE, '2026-01-01 00:00:00+00');
                """, db);
            await seed.ExecuteNonQueryAsync();
        }

        var flags = await client.GetFromJsonAsync<List<FeatureFlagDto>>(url);
        var updatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(new[]
        {
            new FeatureFlagDto("alpha", true, "Alpha feature", updatedAt),
            new FeatureFlagDto("zeta", false, null, updatedAt)
        }, flags);
    });

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public Task Verification_refresh_reuse_and_password_reset_are_single_use() => WithDatabaseAsync(async connection =>
        {
            using var host = new PostgresHost(connection);
            using var client = host.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://localhost")
            });
            var department = await client.PostAsJsonAsync("/api/v1/super-admin/departments",
                new { name = "Not authorized" });
            Assert.Equal(HttpStatusCode.Unauthorized, department.StatusCode);

            var initialAdmin = await client.PostAsJsonAsync("/api/v1/auth/login",
                new { email = "admin@example.test", password = "initial-admin-passphrase" });
            Assert.Equal(HttpStatusCode.OK, initialAdmin.StatusCode);
            var initialAdminToken = (await initialAdmin.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken;
            client.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", initialAdminToken);
            Assert.Equal(HttpStatusCode.Forbidden,
                (await client.GetAsync("/api/v1/admin/departments")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/v1/auth/change-password",
                new { currentPassword = "initial-admin-passphrase", newPassword = "changed-admin-passphrase" })).StatusCode);
            client.DefaultRequestHeaders.Authorization = null;
            var adminLogin = await client.PostAsJsonAsync("/api/v1/auth/login",
                new { email = "admin@example.test", password = "changed-admin-passphrase" });
            Assert.Equal(HttpStatusCode.OK, adminLogin.StatusCode);
            var adminToken = (await adminLogin.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken;
            client.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", adminToken);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/admin/departments")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,
                (await client.GetAsync("/api/v1/super-admin/departments")).StatusCode);

            client.DefaultRequestHeaders.Authorization = null;
            var initialSuper = await client.PostAsJsonAsync("/api/v1/auth/login",
                new { email = "super@example.test", password = "initial-super-passphrase" });
            Assert.Equal(HttpStatusCode.OK, initialSuper.StatusCode);
            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",
                (await initialSuper.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/v1/auth/change-password",
                new { currentPassword = "initial-super-passphrase", newPassword = "changed-super-passphrase" })).StatusCode);
            client.DefaultRequestHeaders.Authorization = null;
            var superLogin = await client.PostAsJsonAsync("/api/v1/auth/login",
                new { email = "super@example.test", password = "changed-super-passphrase" });
            Assert.Equal(HttpStatusCode.OK, superLogin.StatusCode);
            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",
                (await superLogin.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/admin/departments")).StatusCode);
            Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/v1/super-admin/departments",
                new { name = "Finance", description = "Finance team" })).StatusCode);
            client.DefaultRequestHeaders.Authorization = null;

            await using (var database = new NpgsqlConnection(connection))
            {
                await database.OpenAsync();
                await using var seed = new NpgsqlCommand(
                    "INSERT INTO ai_orchestration.department(department_name) VALUES ('Engineering') RETURNING department_id", database);
                var departmentId = (Guid)(await seed.ExecuteScalarAsync())!;
                var registration = await client.PostAsJsonAsync("/api/v1/auth/register", new
                {
                    email = "integration@example.test", password = "long-passphrase-123",
                    firstName = "Integration", lastName = "User", departmentId
                });
                Assert.Equal(HttpStatusCode.Created, registration.StatusCode);
            }
           

            // Confirm the initial registration email was generated.
            Assert.Single(host.Email.Sent);

            // Move the initial code's creation time back by 61 seconds.
            // This simulates waiting for the resend cooldown.
            await using (var resendConnection = new NpgsqlConnection(connection))
            {
                await resendConnection.OpenAsync();

                await using var command = new NpgsqlCommand("""
                    UPDATE ai_orchestration.verification_code
                    SET created_at = created_at - INTERVAL '61 seconds'
                    WHERE user_id = (
                        SELECT user_id
                        FROM ai_orchestration.app_user
                        WHERE email = 'integration@example.test'
                    )
                    AND purpose = 'EMAIL_VERIFICATION'
                    """, resendConnection);

                await command.ExecuteNonQueryAsync();
            }

            // Request another verification email.
            var resendResponse = await client.PostAsJsonAsync(
                "/api/v1/auth/resend-verification",
                new { email = "integration@example.test" });

            // Successful resend returns 200.
            Assert.Equal(
                HttpStatusCode.OK,
                resendResponse.StatusCode);

            // Two verification emails should now be recorded.
            Assert.Equal(2, host.Email.Sent.Count);

            // Use the newly issued code for the existing verification test.
            var verifyCode = host.Email.Sent.Last().Code;
                                

            //var verifyCode = Assert.Single(host.Email.Sent).Code;
            
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/v1/auth/verify-email",
                new { email = "integration@example.test", code = verifyCode })).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/v1/auth/verify-email",
                new { email = "integration@example.test", code = verifyCode })).StatusCode);

            var login = await client.PostAsJsonAsync("/api/v1/auth/login",
                new { email = "integration@example.test", password = "long-passphrase-123" });
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            var oldCookie = login.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
            var oldAccess = (await login.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken;
            // Upgrade a previously applied separate-table version without losing its image.
            await using (var upgradeConnection = new NpgsqlConnection(connection))
            {
                await upgradeConnection.OpenAsync();
                await using var oldTable = new NpgsqlCommand("""
                    CREATE TABLE ai_orchestration.user_avatar (
                        user_id uuid PRIMARY KEY REFERENCES ai_orchestration.app_user(user_id),
                        image_data bytea NOT NULL);
                    INSERT INTO ai_orchestration.user_avatar
                    SELECT user_id, decode('010203', 'hex') FROM ai_orchestration.app_user
                    WHERE email = 'integration@example.test';
                    """, upgradeConnection);
                await oldTable.ExecuteNonQueryAsync();
                var upgradeSql = await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(FindSchemaFile())!, "002_user_avatar.sql"));
                await using var upgrade = new NpgsqlCommand(upgradeSql, upgradeConnection);
                await upgrade.ExecuteNonQueryAsync();
                await upgrade.ExecuteNonQueryAsync(); // Safe to rerun after the column exists.
                await using var copied = new NpgsqlCommand("SELECT avatar_data FROM ai_orchestration.app_user WHERE email = 'integration@example.test'", upgradeConnection);
                Assert.Equal(new byte[] { 1, 2, 3 }, (byte[])(await copied.ExecuteScalarAsync())!);
                await using var removed = new NpgsqlCommand("SELECT to_regclass('ai_orchestration.user_avatar')::text", upgradeConnection);
                Assert.Equal(DBNull.Value, await removed.ExecuteScalarAsync());
            }
            // A new API host reads the same bytes from PostgreSQL after upload.
            using (var avatarHost = new PostgresHost(connection))
            using (var avatarClient = avatarHost.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") }))
            {
                avatarClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", oldAccess);
                using var bitmap = new SkiaSharp.SKBitmap(4, 4);
                bitmap.Erase(SkiaSharp.SKColors.Blue);
                using var image = SkiaSharp.SKImage.FromBitmap(bitmap);
                using var png = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                using var file = new ByteArrayContent(png.ToArray());
                file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
                using var form = new MultipartFormDataContent { { file, "file", "avatar.png" } };
                Assert.Equal(HttpStatusCode.OK, (await avatarClient.PutAsync("/api/v1/me/avatar", form)).StatusCode);
            }
            using (var restartedHost = new PostgresHost(connection))
            using (var restartedClient = restartedHost.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") }))
            {
                restartedClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", oldAccess);
                var stored = await restartedClient.GetByteArrayAsync("/api/v1/me/avatar");
                await using var avatarConnection = new NpgsqlConnection(connection);
                await avatarConnection.OpenAsync();
                await using var query = new NpgsqlCommand("SELECT avatar_data FROM ai_orchestration.app_user WHERE email = 'integration@example.test'", avatarConnection);
                Assert.Equal(stored, (byte[])(await query.ExecuteScalarAsync())!);
                Assert.Equal(HttpStatusCode.NoContent, (await restartedClient.DeleteAsync("/api/v1/me/avatar")).StatusCode);
                Assert.Equal(DBNull.Value, await query.ExecuteScalarAsync());
            }

            var rotated = await client.PostAsync("/api/v1/auth/refresh", null);
            Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
            var rotatedCookie = rotated.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
            Assert.NotEqual(oldCookie, rotatedCookie);
            Assert.False(string.IsNullOrWhiteSpace(
                (await rotated.Content.ReadFromJsonAsync<LoginResponse>())?.AccessToken));
            using var replayClient = host.CreateClient(new WebApplicationFactoryClientOptions
            {
                HandleCookies = false, BaseAddress = new Uri("https://localhost")
            });
            using var replay = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh");
            replay.Headers.TryAddWithoutValidation("Cookie", oldCookie);
            Assert.Equal(HttpStatusCode.Conflict, (await replayClient.SendAsync(replay)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await client.PostAsync("/api/v1/auth/refresh", null)).StatusCode);

            var logoutLogin = await client.PostAsJsonAsync("/api/v1/auth/login",
                new { email = "integration@example.test", password = "long-passphrase-123" });
            Assert.Equal(HttpStatusCode.OK, logoutLogin.StatusCode);
            var logoutCookie = logoutLogin.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
            using var logoutRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/logout");
            logoutRequest.Headers.TryAddWithoutValidation("Cookie", logoutCookie);
            var logout = await client.SendAsync(logoutRequest);
            Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
            var logoutBody = await logout.Content.ReadFromJsonAsync<LogoutResponse>();
            Assert.Equal("Logged out successfully.", logoutBody?.Message);
            Assert.Contains(logout.Headers.GetValues("Set-Cookie"),
                value => value.StartsWith("orchestra_refresh=", StringComparison.OrdinalIgnoreCase));
            using var loggedOutRefresh = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh");
            loggedOutRefresh.Headers.TryAddWithoutValidation("Cookie", logoutCookie);
            Assert.Equal(HttpStatusCode.Unauthorized, (await replayClient.SendAsync(loggedOutRefresh)).StatusCode);

            // Competing refresh requests must never leave two usable successors.
            using var concurrencyHost = new PostgresHost(connection);
            using var concurrencyClient = concurrencyHost.CreateClient(new WebApplicationFactoryClientOptions
                { HandleCookies = false, BaseAddress = new Uri("https://localhost") });
            var concurrentLogin = await concurrencyClient.PostAsJsonAsync("/api/v1/auth/login",
                new { email = "integration@example.test", password = "long-passphrase-123" });
            var concurrentCookie = concurrentLogin.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
            using var firstRotation = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh");
            using var secondRotation = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh");
            firstRotation.Headers.TryAddWithoutValidation("Cookie", concurrentCookie);
            secondRotation.Headers.TryAddWithoutValidation("Cookie", concurrentCookie);
            var rotations = await Task.WhenAll(concurrencyClient.SendAsync(firstRotation), concurrencyClient.SendAsync(secondRotation));
            Assert.Single(rotations, r => r.StatusCode == HttpStatusCode.OK);
            Assert.Single(rotations, r => r.StatusCode == HttpStatusCode.Conflict);
            var winner = rotations.Single(r => r.StatusCode == HttpStatusCode.OK);
            using var successor = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh");
            successor.Headers.TryAddWithoutValidation("Cookie", winner.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
            Assert.Equal(HttpStatusCode.Unauthorized, (await concurrencyClient.SendAsync(successor)).StatusCode);

            // Logout-all must also revoke a token created by a competing refresh.
            var deviceA = await concurrencyClient.PostAsJsonAsync("/api/v1/auth/login",
                new { email = "integration@example.test", password = "long-passphrase-123" });
            var deviceB = await concurrencyClient.PostAsJsonAsync("/api/v1/auth/login",
                new { email = "integration@example.test", password = "long-passphrase-123" });
            deviceA.EnsureSuccessStatusCode();
            deviceB.EnsureSuccessStatusCode();
            var accessA = (await deviceA.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken;
            var accessB = (await deviceB.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken;
            var cookieA = deviceA.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
            var cookieB = deviceB.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
            using var logoutAll = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/logout-all");
            logoutAll.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessA);
            using var competingRefresh = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh");
            competingRefresh.Headers.TryAddWithoutValidation("Cookie", cookieB);
            var results = await Task.WhenAll(concurrencyClient.SendAsync(logoutAll), concurrencyClient.SendAsync(competingRefresh));
            Assert.Equal(HttpStatusCode.OK, results[0].StatusCode);
            Assert.Contains(results[1].StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Unauthorized });
            var cookies = new List<string> { cookieA, cookieB };
            if (results[1].IsSuccessStatusCode)
                cookies.Add(results[1].Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
            foreach (var cookie in cookies)
            {
                using var refresh = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh");
                refresh.Headers.TryAddWithoutValidation("Cookie", cookie);
                // The rotated historical token is a replay; all live tokens are unauthorized.
                var result = await concurrencyClient.SendAsync(refresh);
                Assert.Contains(result.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Conflict });
            }
            foreach (var access in new[] { accessA, accessB })
            {
                using var me = new HttpRequestMessage(HttpMethod.Get, "/api/v1/me");
                me.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", access);
                Assert.Equal(HttpStatusCode.Unauthorized, (await concurrencyClient.SendAsync(me)).StatusCode);
            }

            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/v1/auth/forgot-password",
                new { email = "integration@example.test" })).StatusCode);
            var resetCode = host.Email.Sent.Last().Code;
            var resetResponse = await client.PostAsJsonAsync("/api/v1/auth/verify-reset-code",
                new { email = "integration@example.test", code = resetCode });
            Assert.Equal(HttpStatusCode.OK, resetResponse.StatusCode);
            var resetToken = (await resetResponse.Content.ReadFromJsonAsync<ResetTokenResponse>())!.ResetToken;
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/v1/auth/reset-password",
                new { resetToken, newPassword = "different-passphrase-456" })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/auth/reset-password",
                new { resetToken, newPassword = "different-passphrase-456" })).StatusCode);
            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", oldAccess);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/me")).StatusCode);
        });

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public Task Usage_procedures_return_utc_buckets_and_finalized_model_totals() => WithDatabaseAsync(async connection =>
    {
        var userId = Guid.NewGuid();
        await using (var database = new NpgsqlConnection(connection))
        {
            await database.OpenAsync();
            await using var seed = new NpgsqlCommand("""
                WITH department AS (
                    INSERT INTO ai_orchestration.department (department_name)
                    VALUES ('Usage charts')
                    RETURNING department_id
                ), app_user AS (
                    INSERT INTO ai_orchestration.app_user
                        (user_id, email, password_hash, role_code, department_id, first_name, last_name, status)
                    SELECT $1, 'chart@example.test', 'unused', 'USER', department_id, 'Chart', 'User', 'ACTIVE'
                    FROM department
                    RETURNING user_id, department_id
                ), conversation AS (
                    INSERT INTO ai_orchestration.conversation (user_id, department_id)
                    SELECT user_id, department_id FROM app_user
                    RETURNING conversation_id
                ), provider AS (
                    INSERT INTO ai_orchestration.ai_provider (provider_name, base_url)
                    VALUES ('Chart provider', 'https://provider.example.test')
                    RETURNING provider_id
                ), model AS (
                    INSERT INTO ai_orchestration.ai_model (provider_id, provider_model_key, display_name)
                    SELECT provider_id, 'chart-model', 'Chart model' FROM provider
                    RETURNING model_id
                ), request AS (
                    INSERT INTO ai_orchestration.ai_request
                        (conversation_id, selected_model_id, idempotency_key, prompt_text, requested_at)
                    SELECT conversation_id, model_id, 'chart-request', 'Test',
                           '2026-11-30 00:30:00+01'::timestamptz
                    FROM conversation CROSS JOIN model
                    RETURNING request_id
                )
                INSERT INTO ai_orchestration.usage_record
                    (request_id, credits_consumed, input_tokens, output_tokens, settlement_status)
                SELECT request_id, 3.25, 13, 8, 'SETTLED' FROM request;
                """, database);
            seed.Parameters.Add(new NpgsqlParameter { Value = userId });
            await seed.ExecuteNonQueryAsync();
        }

        var options = new DbContextOptionsBuilder<OrchestraDbContext>().UseNpgsql(connection).Options;
        await using var db = new OrchestraDbContext(options);
        var service = new UsageSummaryService(db);

        var series = await service.GetTimeSeriesAsync(
            userId, new DateOnly(2026, 11, 29), new DateOnly(2026, 11, 30), "week", default);

        Assert.Equal("week", series.Interval);
        Assert.Collection(series.Points,
            point => Assert.Equal(new UsageTimeSeriesPointDto(new DateOnly(2026, 11, 23), 1, 3.25m), point),
            point => Assert.Equal(new UsageTimeSeriesPointDto(new DateOnly(2026, 11, 30), 0, 0m), point));

        var byModel = await service.GetByModelAsync(
            userId, new DateOnly(2026, 11, 29), new DateOnly(2026, 11, 30), default);
        var item = Assert.Single(byModel.Items);
        Assert.Equal("Chart model", item.ModelName);
        Assert.Equal(1, item.RequestCount);
        Assert.Equal(13L, item.InputTokens);
        Assert.Equal(8L, item.OutputTokens);
        Assert.Equal(3.25m, item.ConfirmedCreditsConsumed);
        Assert.Equal(3.25m, byModel.TotalConfirmedCredits);
    });

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public Task Conversation_bills_the_model_selected_by_python_and_releases_unused_credits() => WithDatabaseAsync(async connection =>
    {
        var userId = Guid.NewGuid();
        var departmentId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var providerId = Guid.NewGuid();
        var primary = Guid.NewGuid();
        var backup = Guid.NewGuid();
        var backupPriceId = Guid.NewGuid();
        await using (var database = new NpgsqlConnection(connection))
        {
            await database.OpenAsync();
            await using var seed = new NpgsqlCommand("""
                INSERT INTO ai_orchestration.department (department_id, department_name) VALUES (@departmentId, 'Chat test');
                INSERT INTO ai_orchestration.app_user
                    (user_id, email, password_hash, role_code, department_id, first_name, last_name, status)
                VALUES (@userId, 'chat@example.test', 'unused', 'USER', @departmentId, 'Chat', 'User', 'ACTIVE');
                INSERT INTO ai_orchestration.conversation (conversation_id, user_id, department_id) VALUES (@conversationId, @userId, @departmentId);
                INSERT INTO ai_orchestration.ai_provider (provider_id, provider_name, base_url)
                VALUES (@providerId, 'Chat test', 'https://provider.example.test');
                INSERT INTO ai_orchestration.ai_model (model_id, provider_id, provider_model_key, display_name, context_window_tokens)
                VALUES (@primary, @providerId, 'primary', 'Primary', 4096), (@backup, @providerId, 'backup', 'Backup', 4096);
                INSERT INTO ai_orchestration.department_model (department_id, model_id) VALUES (@departmentId, @primary), (@departmentId, @backup);
                INSERT INTO ai_orchestration.routing_policy
                    (policy_name, model_id, task_category, scope_type, priority, created_by)
                VALUES ('Primary', @primary, 'GENERAL_PURPOSE', 'GLOBAL', 1, @userId),
                       ('Backup', @backup, 'GENERAL_PURPOSE', 'GLOBAL', 2, @userId);
                INSERT INTO ai_orchestration.model_selection_policy
                    (policy_name, maximum_cost_per_request)
                VALUES ('Chat request cap', 0.05);
                INSERT INTO ai_orchestration.model_pricing
                    (pricing_id, model_id, version_number, input_cost_per_million_tokens, output_cost_per_million_tokens, effective_from)
                VALUES (gen_random_uuid(), @primary, 1, 10, 20, now()), (@backupPriceId, @backup, 1, 3, 5, now());
                INSERT INTO ai_orchestration.credit_account (scope_type, department_id, available_credits)
                VALUES ('DEPARTMENT', @departmentId, 100);
                """, database);
            seed.Parameters.AddWithValue("departmentId", departmentId);
            seed.Parameters.AddWithValue("userId", userId);
            seed.Parameters.AddWithValue("conversationId", conversationId);
            seed.Parameters.AddWithValue("providerId", providerId);
            seed.Parameters.AddWithValue("primary", primary);
            seed.Parameters.AddWithValue("backup", backup);
            seed.Parameters.AddWithValue("backupPriceId", backupPriceId);
            await seed.ExecuteNonQueryAsync();
        }

        var options = new DbContextOptionsBuilder<OrchestraDbContext>().UseNpgsql(connection).Options;
        await using var db = new OrchestraDbContext(options);
        using var configuration = new ConfigurationManager();
        configuration["AiService:BaseUrl"] = "http://ai-service.example.test/";
        configuration["AiService:ServiceToken"] = "test-service-token";
        configuration["AiChat:MaxOutputTokens"] = "64";
        var credits = new ChatCredits(db);
        var preparation = new ChatPreparationService(db, credits, configuration);
        var openingAccount = await db.CreditAccounts.AsNoTracking()
            .SingleAsync(x => x.DepartmentId == departmentId);
        Assert.Equal(100m, openingAccount.AvailableCredits);
        Assert.Equal(0m, openingAccount.ReservedCredits);
        var prepared = await preparation.PrepareAsync(userId, conversationId, "Hello", "first", default);
        var saved = await db.AiRequests.AsNoTracking().SingleAsync();
        Assert.Null(saved.SelectedModelId);
        Assert.Equal("GENERAL_PURPOSE", saved.TaskCategory);
        Assert.NotNull(saved.ChatSelectionPolicyId);
        Assert.Equal(0.05m, saved.ChatBudgetCapUsd);
        Assert.Equal(4.032m, saved.ChatReservedCredits);
        var duplicate = await preparation.PrepareAsync(userId, conversationId, "Hello", "first", default);
        Assert.Null(duplicate.Dispatch);
        Assert.Equal(1, await db.AiRequests.CountAsync());
        Assert.Equal(1, await db.CreditLedgerEntries.CountAsync(x => x.EntryType == "RESERVE"));
        var supersedingPriceTime = DateTime.UtcNow;
        await db.ModelPricings.Where(x => x.PricingId == backupPriceId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.EffectiveTo, supersedingPriceTime));
        db.ModelPricings.Add(new Orchestra.Api.Models.Entities.ModelPricing
        {
            PricingId = Guid.NewGuid(),
            ModelId = backup,
            VersionNumber = 2,
            CurrencyCode = "USD",
            InputCostPerMillionTokens = 300m,
            OutputCostPerMillionTokens = 500m,
            EffectiveFrom = supersedingPriceTime,
            CreatedAt = supersedingPriceTime
        });
        await db.SaveChangesAsync();

        using var handler = new ChatSelectionHandler(
            $$"""
            event: model
            data: {"modelId":"{{backup}}","providerId":"{{providerId}}"}

            event: token
            data: {"text":"Answer"}

            event: usage
            data: {"inputTokens":20,"outputTokens":10,"providerUsageId":"provider-response-1"}

            event: completed
            data: {"status":"completed"}
            """);
        using var client = new HttpClient(handler) { BaseAddress = new Uri(configuration["AiService:BaseUrl"]!) };
        var execution = new ChatExecutionService(credits, new ChatRequestStateService(db), client,
            configuration, NullLogger<ChatExecutionService>.Instance);
        var events = new List<(string Name, JsonElement Data)>();
        Task Capture(string name, object data, CancellationToken _)
        {
            events.Add((name, JsonSerializer.SerializeToElement(data, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
            return Task.CompletedTask;
        }
        await execution.StreamAsync(prepared, Capture, default);
        Assert.Equal(new[] { "request", "model", "token", "completed" }, events.Select(x => x.Name));
        Assert.Equal("Backup", events[1].Data.GetProperty("displayName").GetString());
        var sent = Assert.Single(handler.Requests);
        Assert.Equal("Hello", sent.GetProperty("message").GetString());
        Assert.Empty(sent.GetProperty("recentHistory").EnumerateArray());
        Assert.Equal(departmentId, sent.GetProperty("serviceRestrictions").GetProperty("departmentId").GetGuid());
        Assert.Equal(new[] { primary, backup }, sent.GetProperty("permittedModelCandidates")
            .EnumerateArray().Select(candidate => candidate.GetProperty("modelId").GetGuid()));

        saved = await db.AiRequests.AsNoTracking().SingleAsync();
        Assert.Equal(backup, saved.SelectedModelId);
        Assert.Equal(backupPriceId, saved.ChatPricingId);
        Assert.Equal("COMPLETED", saved.Status);
        var usage = await db.UsageRecords.AsNoTracking().SingleAsync();
        Assert.Equal(backupPriceId, usage.PricingId);
        Assert.Equal(0.011m, usage.CreditsConsumed);
        var attempt = await db.RequestRoutingAttempts.AsNoTracking().SingleAsync();
        Assert.Equal(1, attempt.AttemptNumber);
        Assert.Equal(backup, attempt.ModelId);
        Assert.Equal(backupPriceId, attempt.PricingId);
        Assert.Equal(3m, attempt.InputCostPerMillionTokens);
        Assert.Equal(5m, attempt.OutputCostPerMillionTokens);
        Assert.NotNull(attempt.RoutingPolicyId);
        Assert.Equal("GLOBAL_POLICY", attempt.RoutingReason);
        Assert.Equal("provider-response-1", attempt.ProviderRequestId);
        Assert.Equal("SUCCEEDED", attempt.Status);
        Assert.Equal(20, attempt.InputTokens);
        Assert.Equal(10, attempt.OutputTokens);
        Assert.Equal(0.00011m, attempt.MonetaryCost);
        Assert.Equal(0.011m, attempt.CreditsConsumed);
        var reservationEntry = await db.CreditLedgerEntries.AsNoTracking()
            .SingleAsync(x => x.RequestId == prepared.RequestId && x.EntryType == "RESERVE");
        Assert.Null(reservationEntry.RoutingAttemptId);
        var account = await db.CreditAccounts.AsNoTracking().SingleAsync(x => x.DepartmentId == departmentId);
        Assert.Equal(99.989m, account.AvailableCredits);
        Assert.Equal(0m, account.ReservedCredits);
        var settlementEntries = await db.CreditLedgerEntries.AsNoTracking()
            .Where(x => x.RoutingAttemptId == attempt.RoutingAttemptId)
            .ToListAsync();
        Assert.Equal(new[] { "CONSUME", "RELEASE" },
            settlementEntries.Select(x => x.EntryType).OrderBy(x => x));

        var replay = await preparation.PrepareAsync(userId, conversationId, "Hello", "first", default);
        events.Clear();
        await execution.StreamAsync(replay, Capture, default);
        Assert.Equal("Backup", events[1].Data.GetProperty("displayName").GetString());
        Assert.Single(handler.Requests);
        Assert.Equal(1, await db.UsageRecords.CountAsync());

        handler.Stream = $$"""
            event: model
            data: {"modelId":"{{backup}}","providerId":"{{providerId}}"}

            event: cancelled
            data: {"usage":null,"providerStarted":false}
            """;
        var cancelled = await preparation.PrepareAsync(userId, conversationId, "Second prompt", "second", default);
        events.Clear();
        await execution.StreamAsync(cancelled, Capture, default);
        Assert.Equal(new[] { "request", "cancelled" }, events.Select(x => x.Name));
        Assert.Equal("CANCELLED", (await db.AiRequests.AsNoTracking()
            .SingleAsync(x => x.RequestId == cancelled.RequestId)).Status);
        var cancelledAttempt = await db.RequestRoutingAttempts.AsNoTracking()
            .SingleAsync(x => x.RequestId == cancelled.RequestId);
        Assert.Equal("NOT_STARTED", cancelledAttempt.Status);
        Assert.Single(await db.CreditLedgerEntries.AsNoTracking().Where(x =>
            x.RequestId == cancelled.RequestId && x.EntryType == "RELEASE" &&
            x.RoutingAttemptId == cancelledAttempt.RoutingAttemptId).ToListAsync());
        account = await db.CreditAccounts.AsNoTracking().SingleAsync(x => x.DepartmentId == departmentId);
        Assert.Equal(99.989m, account.AvailableCredits);
        Assert.Equal(0m, account.ReservedCredits);
        Assert.Equal(1, await db.UsageRecords.CountAsync());

        var sameKeyConversation = Guid.NewGuid();
        await using (var seedSameKeyConversation = new NpgsqlCommand("""
            INSERT INTO ai_orchestration.conversation (conversation_id, user_id, department_id)
            VALUES (@conversationId, @userId, @departmentId)
            """, (NpgsqlConnection)db.Database.GetDbConnection()))
        {
            seedSameKeyConversation.Parameters.AddWithValue("conversationId", sameKeyConversation);
            seedSameKeyConversation.Parameters.AddWithValue("userId", userId);
            seedSameKeyConversation.Parameters.AddWithValue("departmentId", departmentId);
            await seedSameKeyConversation.ExecuteNonQueryAsync();
        }
        async Task<PreparedChat> PrepareSameKeyConcurrently()
        {
            await using var concurrentDb = new OrchestraDbContext(options);
            var concurrentPreparation = new ChatPreparationService(
                concurrentDb, new ChatCredits(concurrentDb), configuration);
            return await concurrentPreparation.PrepareAsync(
                userId, sameKeyConversation, "Same key", "same-key-race", default);
        }
        var sameKeyResults = await Task.WhenAll(
            PrepareSameKeyConcurrently(), PrepareSameKeyConcurrently());
        Assert.Equal(sameKeyResults[0].RequestId, sameKeyResults[1].RequestId);
        Assert.Single(sameKeyResults, result => result.Dispatch is not null);
        Assert.Single(sameKeyResults, result => result.Dispatch is null);
        Assert.Equal(1, await db.CreditLedgerEntries.CountAsync(x =>
            x.RequestId == sameKeyResults[0].RequestId && x.EntryType == "RESERVE"));
        Assert.Equal(4.032m, await credits.CancelBeforeProviderAsync(
            sameKeyResults[0].RequestId, confirmedNoProvider: true, default));
        account = await db.CreditAccounts.AsNoTracking().SingleAsync(x => x.DepartmentId == departmentId);
        Assert.Equal(99.989m, account.AvailableCredits);
        Assert.Equal(0m, account.ReservedCredits);

        var concurrentConversations = new[] { Guid.NewGuid(), Guid.NewGuid() };
        await using (var seedConversations = new NpgsqlCommand("""
            INSERT INTO ai_orchestration.conversation (conversation_id, user_id, department_id)
            VALUES (@conversationOne, @userId, @departmentId), (@conversationTwo, @userId, @departmentId)
            """, (NpgsqlConnection)db.Database.GetDbConnection()))
        {
            seedConversations.Parameters.AddWithValue("conversationOne", concurrentConversations[0]);
            seedConversations.Parameters.AddWithValue("conversationTwo", concurrentConversations[1]);
            seedConversations.Parameters.AddWithValue("userId", userId);
            seedConversations.Parameters.AddWithValue("departmentId", departmentId);
            await seedConversations.ExecuteNonQueryAsync();
        }
        await db.CreditAccounts.Where(x => x.DepartmentId == departmentId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.AvailableCredits, 4.032m));
        async Task<string?> TryPrepareConcurrently(Guid concurrentConversation, string key)
        {
            await using var concurrentDb = new OrchestraDbContext(options);
            var concurrentPreparation = new ChatPreparationService(
                concurrentDb, new ChatCredits(concurrentDb), configuration);
            try
            {
                await concurrentPreparation.PrepareAsync(
                    userId, concurrentConversation, "Concurrent", key, default);
                return null;
            }
            catch (ApiException error)
            {
                return error.Code;
            }
        }
        var concurrentResults = await Task.WhenAll(
            TryPrepareConcurrently(concurrentConversations[0], "concurrent-one"),
            TryPrepareConcurrently(concurrentConversations[1], "concurrent-two"));
        Assert.Single(concurrentResults, result => result is null);
        Assert.Single(concurrentResults, result => result == "INSUFFICIENT_CREDITS");

        account = await db.CreditAccounts.AsNoTracking().SingleAsync(x => x.DepartmentId == departmentId);
        var preflightAvailable = account.AvailableCredits;
        var preflightReserved = account.ReservedCredits;
        var preflightVersion = account.Version;
        var preflightRequestCount = await db.AiRequests.CountAsync();
        var preflightMessageCount = await db.ConversationMessages.CountAsync();
        var preflightLedgerCount = await db.CreditLedgerEntries.CountAsync();
        await db.ModelSelectionPolicies.ExecuteUpdateAsync(setters =>
            setters.SetProperty(x => x.MaximumCostPerRequest, 0.001m));
        var budgetError = await Assert.ThrowsAsync<ApiException>(() =>
            preparation.PrepareAsync(userId, conversationId, "Over budget", "budget", default));
        Assert.Equal("REQUEST_BUDGET_EXCEEDED", budgetError.Code);
        account = await db.CreditAccounts.AsNoTracking().SingleAsync(x => x.DepartmentId == departmentId);
        Assert.Equal(preflightAvailable, account.AvailableCredits);
        Assert.Equal(preflightReserved, account.ReservedCredits);
        Assert.Equal(preflightVersion, account.Version);
        Assert.Equal(preflightRequestCount, await db.AiRequests.CountAsync());
        Assert.Equal(preflightMessageCount, await db.ConversationMessages.CountAsync());
        Assert.Equal(preflightLedgerCount, await db.CreditLedgerEntries.CountAsync());
    });

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public Task Unknown_provider_usage_keeps_the_attempt_reservation_for_reconciliation() =>
        WithDatabaseAsync(async connection =>
        {
            var userId = Guid.NewGuid();
            var departmentId = Guid.NewGuid();
            var conversationId = Guid.NewGuid();
            var providerId = Guid.NewGuid();
            var modelId = Guid.NewGuid();
            await using (var database = new NpgsqlConnection(connection))
            {
                await database.OpenAsync();
                await using var seed = new NpgsqlCommand("""
                    INSERT INTO ai_orchestration.department (department_id, department_name)
                    VALUES (@departmentId, 'Unknown usage test');
                    INSERT INTO ai_orchestration.app_user
                        (user_id, email, password_hash, role_code, department_id,
                         first_name, last_name, status)
                    VALUES (@userId, 'unknown-usage@example.test', 'unused', 'USER', @departmentId,
                        'Unknown', 'Usage', 'ACTIVE');
                    INSERT INTO ai_orchestration.conversation
                        (conversation_id, user_id, department_id)
                    VALUES (@conversationId, @userId, @departmentId);
                    INSERT INTO ai_orchestration.ai_provider
                        (provider_id, provider_name, base_url)
                    VALUES (@providerId, 'Unknown usage provider', 'https://provider.example.test');
                    INSERT INTO ai_orchestration.ai_model
                        (model_id, provider_id, provider_model_key, display_name, context_window_tokens)
                    VALUES (@modelId, @providerId, 'unknown-model', 'Unknown model', 4096);
                    INSERT INTO ai_orchestration.department_model (department_id, model_id)
                    VALUES (@departmentId, @modelId);
                    INSERT INTO ai_orchestration.routing_policy
                        (policy_name, model_id, task_category, scope_type, priority, created_by)
                    VALUES ('Unknown usage route', @modelId, 'GENERAL_PURPOSE', 'GLOBAL', 1, @userId);
                    INSERT INTO ai_orchestration.model_pricing
                        (model_id, version_number, input_cost_per_million_tokens,
                         output_cost_per_million_tokens, effective_from)
                    VALUES (@modelId, 1, 10, 20, now());
                    INSERT INTO ai_orchestration.credit_account
                        (scope_type, department_id, available_credits)
                    VALUES ('DEPARTMENT', @departmentId, 100);
                    """, database);
                seed.Parameters.AddWithValue("departmentId", departmentId);
                seed.Parameters.AddWithValue("userId", userId);
                seed.Parameters.AddWithValue("conversationId", conversationId);
                seed.Parameters.AddWithValue("providerId", providerId);
                seed.Parameters.AddWithValue("modelId", modelId);
                await seed.ExecuteNonQueryAsync();
            }

            var options = new DbContextOptionsBuilder<OrchestraDbContext>().UseNpgsql(connection).Options;
            await using var db = new OrchestraDbContext(options);
            using var configuration = new ConfigurationManager();
            configuration["AiService:BaseUrl"] = "http://ai-service.example.test/";
            configuration["AiService:ServiceToken"] = "test-service-token";
            configuration["AiChat:MaxOutputTokens"] = "64";
            var credits = new ChatCredits(db);
            var prepared = await new ChatPreparationService(db, credits, configuration)
                .PrepareAsync(userId, conversationId, "Unknown usage", "unknown", default);
            using var handler = new ChatSelectionHandler(
                $$"""
                event: model
                data: {"modelId":"{{modelId}}","providerId":"{{providerId}}"}

                event: token
                data: {"text":"Partial answer"}

                event: error
                data: {"safeErrorCategory":"PROVIDER_TIMEOUT","providerRequestId":"provider-uncertain"}
                """);
            using var client = new HttpClient(handler) { BaseAddress = new Uri(configuration["AiService:BaseUrl"]!) };
            var execution = new ChatExecutionService(credits, new ChatRequestStateService(db), client,
                configuration, NullLogger<ChatExecutionService>.Instance);
            await execution.StreamAsync(prepared, (_, _, _) => Task.CompletedTask, default);

            var request = await db.AiRequests.AsNoTracking()
                .SingleAsync(x => x.RequestId == prepared.RequestId);
            var attempt = await db.RequestRoutingAttempts.AsNoTracking()
                .SingleAsync(x => x.RequestId == prepared.RequestId);
            var account = await db.CreditAccounts.AsNoTracking()
                .SingleAsync(x => x.DepartmentId == departmentId);
            Assert.Equal("RECONCILIATION_REQUIRED", request.Status);
            Assert.Equal("UNKNOWN", attempt.Status);
            Assert.Equal("provider-uncertain", attempt.ProviderRequestId);
            Assert.Null(attempt.InputTokens);
            Assert.Null(attempt.OutputTokens);
            Assert.Equal(request.ChatReservedCredits, attempt.ReservedCredits);
            Assert.Equal(95.968m, account.AvailableCredits);
            Assert.Equal(4.032m, account.ReservedCredits);
            Assert.Equal(1, await db.CreditLedgerEntries.CountAsync(x =>
                x.RequestId == prepared.RequestId && x.EntryType == "RESERVE"));
            Assert.Equal(0, await db.CreditLedgerEntries.CountAsync(x =>
                x.RequestId == prepared.RequestId &&
                (x.EntryType == "CONSUME" || x.EntryType == "RELEASE")));

            var reconciliation = new ReconcileChatUsageRequest(
                ConfirmedNoCharge: false,
                InputTokens: 20,
                OutputTokens: 10,
                ProviderRequestId: "provider-uncertain",
                Note: "Usage confirmed against provider record usage-123.");
            var resolved = await credits.ReconcileUnknownUsageAsync(
                prepared.RequestId, userId, reconciliation, default);
            Assert.Equal(0.011m, resolved.CreditsCharged);
            Assert.Equal(4.021m, resolved.CreditsReleased);
            Assert.Equal(99.989m, resolved.AvailableCredits);
            Assert.Equal(0m, resolved.ReservedCredits);

            request = await db.AiRequests.AsNoTracking()
                .SingleAsync(x => x.RequestId == prepared.RequestId);
            attempt = await db.RequestRoutingAttempts.AsNoTracking()
                .SingleAsync(x => x.RequestId == prepared.RequestId);
            account = await db.CreditAccounts.AsNoTracking()
                .SingleAsync(x => x.DepartmentId == departmentId);
            var usage = await db.UsageRecords.AsNoTracking()
                .SingleAsync(x => x.RequestId == prepared.RequestId);
            Assert.Equal("FAILED", request.Status);
            Assert.Equal("FAILED", attempt.Status);
            Assert.Equal("PROVIDER_OUTCOME_RECONCILED", attempt.ErrorCode);
            Assert.Equal(userId, attempt.ReconciledByUserId);
            Assert.False(attempt.ReconciliationConfirmedNoCharge);
            Assert.Equal(reconciliation.Note, attempt.ReconciliationNote);
            Assert.Equal("SETTLED", usage.SettlementStatus);
            Assert.Equal(0.011m, usage.CreditsConsumed);
            Assert.Equal(99.989m, account.AvailableCredits);
            Assert.Equal(0m, account.ReservedCredits);
            Assert.Equal(1, await db.CreditLedgerEntries.CountAsync(x =>
                x.RequestId == prepared.RequestId && x.EntryType == "CONSUME"));
            Assert.Equal(1, await db.CreditLedgerEntries.CountAsync(x =>
                x.RequestId == prepared.RequestId && x.EntryType == "RELEASE"));

            var replayedResolution = await credits.ReconcileUnknownUsageAsync(
                prepared.RequestId, userId, reconciliation, default);
            Assert.Equal(resolved.CreditsCharged, replayedResolution.CreditsCharged);
            Assert.Equal(resolved.CreditsReleased, replayedResolution.CreditsReleased);
            Assert.Equal(1, await db.UsageRecords.CountAsync(x => x.RequestId == prepared.RequestId));
            Assert.Equal(1, await db.CreditLedgerEntries.CountAsync(x =>
                x.RequestId == prepared.RequestId && x.EntryType == "CONSUME"));

            var noChargePrepared = await new ChatPreparationService(db, credits, configuration)
                .PrepareAsync(userId, conversationId, "Confirmed no charge", "no-charge", default);
            using var noChargeHandler = new ChatSelectionHandler(
                $$"""
                event: model
                data: {"modelId":"{{modelId}}","providerId":"{{providerId}}"}

                event: error
                data: {"safeErrorCategory":"PROVIDER_TIMEOUT","providerRequestId":"provider-no-charge"}
                """);
            using var noChargeClient = new HttpClient(noChargeHandler)
                { BaseAddress = new Uri(configuration["AiService:BaseUrl"]!) };
            var noChargeExecution = new ChatExecutionService(credits,
                new ChatRequestStateService(db), noChargeClient, configuration,
                NullLogger<ChatExecutionService>.Instance);
            await noChargeExecution.StreamAsync(noChargePrepared, (_, _, _) => Task.CompletedTask, default);
            var noChargeResolution = new ReconcileChatUsageRequest(
                ConfirmedNoCharge: true,
                InputTokens: null,
                OutputTokens: null,
                ProviderRequestId: "provider-no-charge",
                Note: "Provider confirmed that this request incurred no charge.");
            var noChargeResult = await credits.ReconcileUnknownUsageAsync(
                noChargePrepared.RequestId, userId, noChargeResolution, default);
            Assert.Equal(0m, noChargeResult.CreditsCharged);
            Assert.Equal(4.032m, noChargeResult.CreditsReleased);
            Assert.Equal(99.989m, noChargeResult.AvailableCredits);
            Assert.Equal(0m, noChargeResult.ReservedCredits);
            Assert.Equal(0, await db.CreditLedgerEntries.CountAsync(x =>
                x.RequestId == noChargePrepared.RequestId && x.EntryType == "CONSUME"));
            Assert.Equal(1, await db.CreditLedgerEntries.CountAsync(x =>
                x.RequestId == noChargePrepared.RequestId && x.EntryType == "RELEASE"));
            var noChargeUsage = await db.UsageRecords.AsNoTracking()
                .SingleAsync(x => x.RequestId == noChargePrepared.RequestId);
            Assert.Equal(0, noChargeUsage.InputTokens);
            Assert.Equal(0, noChargeUsage.OutputTokens);
            Assert.Equal(0m, noChargeUsage.CreditsConsumed);
        });

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public Task Chat_attempt_migration_preserves_existing_ledger_and_backfills_selected_requests() =>
        WithDatabaseAsync(async connection =>
        {
            var userId = Guid.NewGuid();
            var departmentId = Guid.NewGuid();
            var conversationId = Guid.NewGuid();
            var providerId = Guid.NewGuid();
            var modelId = Guid.NewGuid();
            var pricingId = Guid.NewGuid();
            var requestId = Guid.NewGuid();
            await using var database = new NpgsqlConnection(connection);
            await database.OpenAsync();
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO ai_orchestration.department (department_id, department_name)
                VALUES (@departmentId, 'Migration test');
                INSERT INTO ai_orchestration.app_user
                    (user_id, email, password_hash, role_code, department_id, first_name, last_name, status)
                VALUES (@userId, 'migration-chat@example.test', 'unused', 'USER', @departmentId,
                    'Migration', 'Test', 'ACTIVE');
                INSERT INTO ai_orchestration.conversation (conversation_id, user_id, department_id)
                VALUES (@conversationId, @userId, @departmentId);
                INSERT INTO ai_orchestration.ai_provider (provider_id, provider_name, base_url)
                VALUES (@providerId, 'Migration provider', 'https://provider.example.test');
                INSERT INTO ai_orchestration.ai_model
                    (model_id, provider_id, provider_model_key, display_name)
                VALUES (@modelId, @providerId, 'migration-model', 'Migration model');
                INSERT INTO ai_orchestration.model_pricing
                    (pricing_id, model_id, version_number, input_cost_per_million_tokens,
                     output_cost_per_million_tokens, effective_from)
                VALUES (@pricingId, @modelId, 1, 10, 20, now() - INTERVAL '1 day');
                INSERT INTO ai_orchestration.credit_account
                    (scope_type, department_id, available_credits, reserved_credits)
                VALUES ('DEPARTMENT', @departmentId, 20, 3);
                INSERT INTO ai_orchestration.ai_request
                    (request_id, conversation_id, idempotency_key, prompt_text, selected_model_id,
                     provider_request_id, status, requested_at, started_at, completed_at,
                     chat_pricing_id, chat_reserved_credits)
                VALUES (@requestId, @conversationId, 'migration-chat-request', 'Hello', @modelId,
                     'legacy-provider-request', 'COMPLETED', now() - INTERVAL '5 minutes',
                     now() - INTERVAL '4 minutes', now() - INTERVAL '3 minutes', @pricingId, 3);
                INSERT INTO ai_orchestration.usage_record
                    (request_id, pricing_id, input_tokens, output_tokens, monetary_cost,
                     credits_consumed, settlement_status, recorded_at, settled_at)
                VALUES (@requestId, @pricingId, 10, 2, 0.001, 1, 'SETTLED',
                     now() - INTERVAL '3 minutes', now() - INTERVAL '3 minutes');
                INSERT INTO ai_orchestration.credit_ledger_entry
                    (credit_account_id, request_id, entry_type, amount, available_delta,
                     reserved_delta, available_balance_after, reserved_balance_after,
                     idempotency_key, correlation_id)
                SELECT credit_account_id, @requestId, 'CONSUME', 1, 0, -1, 20, 3,
                       'migration-chat-consume', gen_random_uuid()
                FROM ai_orchestration.credit_account
                WHERE scope_type = 'DEPARTMENT' AND department_id = @departmentId;
                """, database))
            {
                seed.Parameters.AddWithValue("departmentId", departmentId);
                seed.Parameters.AddWithValue("userId", userId);
                seed.Parameters.AddWithValue("conversationId", conversationId);
                seed.Parameters.AddWithValue("providerId", providerId);
                seed.Parameters.AddWithValue("modelId", modelId);
                seed.Parameters.AddWithValue("pricingId", pricingId);
                seed.Parameters.AddWithValue("requestId", requestId);
                await seed.ExecuteNonQueryAsync();
            }

            var migration = Path.Combine(Path.GetDirectoryName(FindSchemaFile())!,
                "014_chat_attempt_tracking.sql");
            await using (var apply = new NpgsqlCommand(await File.ReadAllTextAsync(migration), database))
                await apply.ExecuteNonQueryAsync();

            await using var verify = new NpgsqlCommand("""
                SELECT request.task_category, attempt.attempt_number, attempt.status,
                       attempt.pricing_id, attempt.input_cost_per_million_tokens,
                       attempt.output_cost_per_million_tokens, attempt.provider_request_id,
                       attempt.input_tokens, attempt.output_tokens, attempt.credits_consumed,
                       request.chat_reserved_credits,
                       account.available_credits, account.reserved_credits,
                       (SELECT COUNT(*) FROM ai_orchestration.credit_ledger_entry
                        WHERE request_id = request.request_id),
                       (SELECT COUNT(*) FROM ai_orchestration.credit_ledger_entry
                        WHERE request_id = request.request_id AND routing_attempt_id IS NOT NULL)
                FROM ai_orchestration.ai_request AS request
                JOIN ai_orchestration.request_routing_attempt AS attempt
                  ON attempt.request_id = request.request_id
                JOIN ai_orchestration.conversation AS conversation
                  ON conversation.conversation_id = request.conversation_id
                JOIN ai_orchestration.credit_account AS account
                  ON account.department_id = conversation.department_id
                WHERE request.request_id = @requestId
                """, database);
            verify.Parameters.AddWithValue("requestId", requestId);
            await using var row = await verify.ExecuteReaderAsync();
            Assert.True(await row.ReadAsync());
            Assert.Equal("GENERAL_PURPOSE", row.GetString(0));
            Assert.Equal(1, row.GetInt32(1));
            Assert.Equal("SUCCEEDED", row.GetString(2));
            Assert.Equal(pricingId, row.GetGuid(3));
            Assert.Equal(10m, row.GetDecimal(4));
            Assert.Equal(20m, row.GetDecimal(5));
            Assert.Equal("legacy-provider-request", row.GetString(6));
            Assert.Equal(10, row.GetInt32(7));
            Assert.Equal(2, row.GetInt32(8));
            Assert.Equal(1m, row.GetDecimal(9));
            Assert.Equal(3m, row.GetDecimal(10));
            Assert.Equal(20m, row.GetDecimal(11));
            Assert.Equal(3m, row.GetDecimal(12));
            Assert.Equal(1L, row.GetInt64(13));
            Assert.Equal(0L, row.GetInt64(14));
        }, applyAttemptMigration: false);

    private sealed class ChatSelectionHandler(string stream) : HttpMessageHandler
    {
        internal string Stream { get; set; } = stream;
        internal List<JsonElement> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/internal/chat/stream", request.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer test-service-token", request.Headers.Authorization?.ToString());
            Assert.True(Guid.TryParse(Assert.Single(request.Headers.GetValues("X-Correlation-Id")), out _));
            Requests.Add(await request.Content!.ReadFromJsonAsync<JsonElement>(ct));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Stream, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static Task WithDatabaseAsync(Func<string, Task> test) =>
        WithDatabaseAsync(test, applyAttemptMigration: true);

    private static async Task WithDatabaseAsync(Func<string, Task> test, bool applyAttemptMigration)
    {
        var source = Environment.GetEnvironmentVariable("ORCHESTRA_TEST_ADMIN_CONNECTION") ??
            new ConfigurationBuilder().AddUserSecrets(typeof(Program).Assembly, optional: true)
                .Build().GetConnectionString("OrchestraDb");
        Assert.False(string.IsNullOrWhiteSpace(source),
            "Set ORCHESTRA_TEST_ADMIN_CONNECTION or the API's OrchestraDb User Secret.");
        var databaseName = "orchestra_auth_test_" + Guid.NewGuid().ToString("N")[..12];
        var testBuilder = new NpgsqlConnectionStringBuilder(source) { Database = databaseName, Pooling = false };
        await using var admin = new NpgsqlConnection(source);
        await admin.OpenAsync();
        var created = false;
        try
        {
            await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", admin))
                await create.ExecuteNonQueryAsync();
            created = true;
            await using (var database = new NpgsqlConnection(testBuilder.ConnectionString))
            {
                await database.OpenAsync();
                var baseline = FindSchemaFile();
                var migrations = Path.GetDirectoryName(baseline)!;
                var setupFiles = new List<string> { baseline, Path.Combine(migrations, "002_user_avatar.sql"),
                    Path.Combine(migrations, "003_api_stored_procedures.sql"),
                    Path.Combine(migrations, "004_model_creation_procedure.sql"),
                    Path.Combine(migrations, "004_platform_setting_procedures.sql"),
                    Path.Combine(migrations, "004_provider_read_procedures.sql"),
                    Path.Combine(migrations, "004_routing_policies.sql"),
                    Path.Combine(migrations, "004_super_admin_feature_flags.sql"),
                    Path.Combine(migrations, "005_platform_setting_apply_flag.sql"),
                    Path.Combine(migrations, "005_provide_health_&_Maintenanace.sql"),
                    Path.Combine(migrations, "006_provider_diagnostic_adapters.sql"),
                    Path.Combine(migrations, "006_routing_policy_delete.sql"),
                    Path.Combine(migrations, "007_routing_policy_patch_and_deleted_reads.sql"),
                    Path.Combine(migrations, "008_routing_policy_read_shape.sql"),
                    Path.Combine(migrations, "009_routing_policy_uniqueness_and_reads.sql"),
                    Path.Combine(migrations, "010_routing_policy_delete_feedback.sql"),
                    Path.Combine(migrations, "011_conversation_chat.sql"),
                    Path.Combine(migrations, "011_credit_request_user_accounts_and_review.sql"),
                    Path.Combine(migrations, "011_credit_summary.sql"),
                    Path.Combine(migrations, "012_notification_dismissal_and_ai_cancellation.sql"),
                    Path.Combine(migrations, "013_notification_scopes_and_user_state.sql"),
                    Path.Combine(migrations, "013_usage_timeseries.sql") };
                if (applyAttemptMigration)
                {
                    setupFiles.Add(Path.Combine(migrations, "014_chat_attempt_tracking.sql"));
                    setupFiles.Add(Path.Combine(migrations, "015_chat_usage_reconciliation.sql"));
                }
                foreach (var file in setupFiles)
                {
                    await using var apply = new NpgsqlCommand(await File.ReadAllTextAsync(file), database);
                    await apply.ExecuteNonQueryAsync();
                }
            }
            await test(testBuilder.ConnectionString);
        }
        finally
        {
            if (created)
            {
                await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{databaseName}\" WITH (FORCE)", admin);
                await drop.ExecuteNonQueryAsync();
            }
        }
    }

    private static string FindSchemaFile()
    {
        var path = new DirectoryInfo(AppContext.BaseDirectory);
        while (path is not null && !File.Exists(Path.Combine(path.FullName, "Orchestra.sln")))
            path = path.Parent;
        if (path is null) throw new FileNotFoundException("Orchestra.sln was not found.");
        return Path.Combine(path.FullName, "infrastructure", "database", "migrations", "001_initial_schema.sql");
    }

    private sealed record ResetTokenResponse(string ResetToken);
    private sealed record CreatedModelResponse(Guid Id, string Status);
    private sealed record PlatformSettingDto(
        string Key, JsonElement? Value, string? Description, bool IsSensitive, bool IsApplied);

    private sealed class DiagnosticsHandler : HttpMessageHandler
    {
        internal List<JsonElement> Requests { get; } = [];
        internal HttpStatusCode Status { get; set; } = HttpStatusCode.NoContent;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://ai-service.example.test/internal/v1/catalog/test", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer test-service-token", request.Headers.Authorization?.ToString());
            Requests.Add(await request.Content!.ReadFromJsonAsync<JsonElement>(ct));
            return new HttpResponseMessage(Status)
            {
                Content = Status == HttpStatusCode.NoContent ? null : new StringContent("private upstream details")
            };
        }
    }

    private sealed class PostgresHost(string connection) : WebApplicationFactory<Program>
    {
        public FakeEmailSender Email { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Auth:SigningKey"] = new string('s', 48),
                ["Auth:CodeHashKey"] = new string('c', 48),
                ["DevelopmentEmail:AllowAnyDomain"] = "true",
                ["DevelopmentEmail:Recipient"] = "tester@example.test",
                ["ConnectionStrings:OrchestraDb"] = connection,
                ["Bootstrap:Admin:Email"] = "admin@example.test",
                ["Bootstrap:Admin:Password"] = "initial-admin-passphrase",
                ["Bootstrap:SuperAdmin:Email"] = "super@example.test",
                ["Bootstrap:SuperAdmin:Password"] = "initial-super-passphrase"
            }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IEmailSender>();
                services.AddSingleton<IEmailSender>(Email);
            });
        }
    }
}
