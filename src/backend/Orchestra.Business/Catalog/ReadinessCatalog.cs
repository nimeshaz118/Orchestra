using Microsoft.EntityFrameworkCore;
using Orchestra.Api.Data;
using Orchestra.Api.Models.Entities;

namespace Orchestra.Api.Modules.Catalog;

public sealed record ReadinessProvider(
    string BaseUrl, string? CredentialReference, int TimeoutSeconds, string[] ModelKeys);

public sealed record ChatCatalogModel(Guid ModelId, Guid ProviderId, string ProviderModelKey, int? ContextWindowTokens,
    string BaseUrl, string? CredentialReference, int TimeoutSeconds);

public sealed class ReadinessCatalog(OrchestraDbContext db)
{
    public async Task<ReadinessProvider[]> ListProvidersAsync(CancellationToken ct)
    {
        var models = await EligibleModels(anyDepartment: true)
            .Select(model => new
            {
                model.ProviderId, model.Provider.BaseUrl, model.Provider.CredentialReference, model.Provider.TimeoutSeconds,
                model.ProviderModelKey
            }).ToListAsync(ct);

        return models.GroupBy(model => new { model.ProviderId, model.BaseUrl, model.CredentialReference, model.TimeoutSeconds })
            .Select(group => new ReadinessProvider(group.Key.BaseUrl, group.Key.CredentialReference,
                group.Key.TimeoutSeconds, group.Select(model => model.ProviderModelKey).Distinct().ToArray()))
            .ToArray();
    }

    public Task<List<ChatCatalogModel>> ListChatModelsAsync(Guid[] modelIds, Guid? departmentId, CancellationToken ct) =>
        EligibleModels(departmentId).Where(model => modelIds.Contains(model.ModelId))
            .Select(model => new ChatCatalogModel(model.ModelId, model.ProviderId, model.ProviderModelKey,
                model.ContextWindowTokens, model.Provider.BaseUrl, model.Provider.CredentialReference,
                model.Provider.TimeoutSeconds))
            .ToListAsync(ct);

    private IQueryable<AiModel> EligibleModels(Guid? departmentId = null, bool anyDepartment = false) =>
        db.AiModels.AsNoTracking()
            .Where(model => model.Status == "ACTIVE" && model.ModelType == "CHAT" && model.Provider.Status == "ACTIVE")
            .Where(model => db.RoutingPolicies.Any(policy =>
                policy.ModelId == model.ModelId && policy.IsActive && policy.IsEnabled &&
                (policy.ScopeType == "GLOBAL" ||
                 (policy.ScopeType == "DEPARTMENT" && (anyDepartment || policy.DepartmentId == departmentId) &&
                  db.DepartmentModels.Any(eligibility =>
                      eligibility.DepartmentId == policy.DepartmentId && eligibility.ModelId == model.ModelId &&
                      eligibility.IsEnabled && eligibility.Department.Status == "ACTIVE")))));
}
