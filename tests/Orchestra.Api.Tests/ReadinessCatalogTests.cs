using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Orchestra.Api.Data;
using Orchestra.Api.Models.Entities;
using Orchestra.Api.Modules.Catalog;
using Xunit;

namespace Orchestra.Api.Tests;

public sealed class ReadinessCatalogTests
{
    private const string Path = "/internal/v1/readiness/providers";
    private const string ChatModelsPath = "/internal/v1/chat/models";
    private const string ServiceToken = "test-service-token";

    [Fact]
    public async Task Only_the_service_token_can_read_eligible_provider_configuration()
    {
        await using var baseHost = new ApiHost();
        await using var host = baseHost.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["AiService:ServiceToken"] = ServiceToken })));
        using var client = host.CreateClient();
        using var anonymous = await client.GetAsync(Path);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var anonymousChatModels = await client.PostAsJsonAsync(ChatModelsPath, new { modelIds = new[] { Guid.NewGuid() } });
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousChatModels.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token");
        using var denied = await client.GetAsync(Path);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestraDbContext>();
        var primary = MakeProvider("primary");
        var disabled = MakeProvider("disabled", "INACTIVE");
        var noPolicy = MakeProvider("no-policy");
        var department = new Department
        {
            DepartmentId = Guid.NewGuid(), DepartmentName = "Engineering", Status = "ACTIVE", Configuration = "{}"
        };
        db.Departments.Add(department);
        db.AiProviders.AddRange(primary, disabled, noPolicy);

        var eligible = MakeModel(primary, "eligible");
        var scoped = MakeModel(primary, "department-scoped");
        var noDepartmentAccess = MakeModel(primary, "disabled-in-department");
        var disabledModel = MakeModel(primary, "disabled-model", status: "INACTIVE");
        var disabledProviderModel = MakeModel(disabled, "disabled-provider");
        var embedding = MakeModel(primary, "embedding", type: "EMBEDDING");
        var disabledPolicyModel = MakeModel(noPolicy, "disabled-policy");
        var deletedPolicyModel = MakeModel(noPolicy, "deleted-policy");
        db.AiModels.AddRange(eligible, scoped, noDepartmentAccess, disabledModel, disabledProviderModel,
            embedding, disabledPolicyModel, deletedPolicyModel);
        db.DepartmentModels.Add(new DepartmentModel
        {
            DepartmentId = department.DepartmentId, ModelId = scoped.ModelId, IsEnabled = true
        });
        db.RoutingPolicies.AddRange(MakePolicy(eligible), MakePolicy(scoped, department),
            MakePolicy(noDepartmentAccess, department), MakePolicy(disabledModel), MakePolicy(disabledProviderModel),
            MakePolicy(embedding), MakePolicy(disabledPolicyModel, enabled: false),
            MakePolicy(deletedPolicyModel, active: false));
        await db.SaveChangesAsync();

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ServiceToken);
        var providers = await client.GetFromJsonAsync<ReadinessProvider[]>(Path);
        var result = Assert.Single(providers!);
        Assert.Equal(primary.BaseUrl, result.BaseUrl);
        Assert.Equal(primary.CredentialReference, result.CredentialReference);
        Assert.Equal(new[] { "department-scoped", "eligible" }, result.ModelKeys.Order());

        using var chatModelsResponse = await client.PostAsJsonAsync(ChatModelsPath,
            new { modelIds = new[] { eligible.ModelId, scoped.ModelId, disabledProviderModel.ModelId, Guid.NewGuid() } });
        chatModelsResponse.EnsureSuccessStatusCode();
        var chatModel = Assert.Single((await chatModelsResponse.Content.ReadFromJsonAsync<ChatCatalogModel[]>())!);
        Assert.Equal(eligible.ModelId, chatModel.ModelId);
        Assert.Equal(primary.ProviderId, chatModel.ProviderId);
        Assert.Equal(eligible.ProviderModelKey, chatModel.ProviderModelKey);
        Assert.Equal(primary.CredentialReference, chatModel.CredentialReference);

        using var scopedResponse = await client.PostAsJsonAsync(ChatModelsPath,
            new { modelIds = new[] { scoped.ModelId }, departmentId = department.DepartmentId });
        scopedResponse.EnsureSuccessStatusCode();
        Assert.Equal(scoped.ModelId, Assert.Single((await scopedResponse.Content.ReadFromJsonAsync<ChatCatalogModel[]>())!).ModelId);
    }

    private static AiProvider MakeProvider(string name, string status = "ACTIVE") => new()
    {
        ProviderId = Guid.NewGuid(), ProviderName = name, Status = status, Configuration = "{}",
        CredentialReference = "TEST_API_KEY", BaseUrl = $"https://{name}.example.test/v1", TimeoutSeconds = 30
    };

    private static AiModel MakeModel(AiProvider provider, string key, string status = "ACTIVE", string type = "CHAT") =>
        new()
        {
            ModelId = Guid.NewGuid(), ProviderId = provider.ProviderId, ProviderModelKey = key, DisplayName = key,
            Status = status, ModelType = type, Capabilities = "{}"
        };

    private static RoutingPolicy MakePolicy(
        AiModel model, Department? department = null, bool enabled = true, bool active = true) => new()
    {
        PolicyId = Guid.NewGuid(), PolicyName = model.DisplayName, ModelId = model.ModelId,
        ScopeType = department is null ? "GLOBAL" : "DEPARTMENT", DepartmentId = department?.DepartmentId,
        TaskCategory = "GENERAL_PURPOSE", IsActive = active, IsEnabled = enabled
    };
}
