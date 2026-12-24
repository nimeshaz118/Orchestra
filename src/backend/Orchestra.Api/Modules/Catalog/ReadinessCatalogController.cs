using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Orchestra.Api.Common;
using Orchestra.Api.Modules.Conversations;
using Orchestra.Api.Modules.Maintenance;

namespace Orchestra.Api.Modules.Catalog;

[ApiController]
[ApiExplorerSettings(IgnoreApi = true)]
[Route("internal/v1/readiness/providers")]
public sealed class ReadinessCatalogController(ReadinessCatalog catalog, IConfiguration configuration) : ControllerBase
{
    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<ReadinessProvider[]>> Get(CancellationToken ct)
    {
        RequireServiceToken();
        return Ok(await catalog.ListProvidersAsync(ct));
    }

    [HttpPost("/internal/v1/chat/models")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<List<ChatCatalogModel>>> ListChatModels(ChatCatalogModelRequest request,
        CancellationToken ct)
    {
        RequireServiceToken();
        if (request.ModelIds is not { Length: > 0 and <= 32 })
            throw new ApiException(422, "INVALID_CHAT_MODEL_IDS", "Supply between 1 and 32 model IDs.");

        return Ok(await catalog.ListChatModelsAsync(request.ModelIds, request.DepartmentId, ct));
    }

    [HttpPost("/internal/v1/chat/claim")]
    public async Task<ActionResult<List<ChatCatalogModel>>> Claim(ExecutionClaim claim,
        [FromServices] ChatPlanningService planner, [FromServices] MaintenanceService maintenance,
        CancellationToken ct)
    {
        RequireServiceToken();
        if (!Guid.TryParse(Request.Headers["X-Correlation-Id"], out var correlation) ||
            claim.Digest?.Length != 64 || (await maintenance.GetSystemStatusAsync(ct)).MaintenanceActive)
            throw new ApiException(422, "EXECUTION_DENIED", "Execution is unavailable.");
        try { return Ok(await planner.RedeemAsync(claim, correlation, catalog, ct)); }
        catch (ApiException error) when (error.Code != "EXECUTION_REPLAY")
        {
            throw new ApiException(422, "EXECUTION_DENIED", "Approval no longer valid.");
        }
    }

    private void RequireServiceToken()
    {
        var token = configuration["AiService:ServiceToken"];
        if (string.IsNullOrWhiteSpace(token) || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(Request.Headers.Authorization.ToString()),
                Encoding.UTF8.GetBytes($"Bearer {token}")))
        {
            Response.Headers.WWWAuthenticate = "Bearer";
            throw new ApiException(401, "INVALID_SERVICE_CREDENTIAL", "Valid service credentials are required.");
        }
    }
}

public sealed record ChatCatalogModelRequest(Guid[]? ModelIds, Guid? DepartmentId);
