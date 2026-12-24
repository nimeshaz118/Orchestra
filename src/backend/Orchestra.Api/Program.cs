using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Orchestra.Api.Common;
using Orchestra.Api.Controllers.UserPreference;
using Orchestra.Api.Data;
using Orchestra.Api.Models.Entities;
using Orchestra.Api.Modules.Auth;
using Orchestra.Api.Modules.Catalog;
using Orchestra.Api.Modules.CreditRequests;
using Orchestra.Api.Modules.Credits;
using Orchestra.Api.Modules.Departments;
using Orchestra.Api.Modules.FeatureFlags;
using Orchestra.Api.Modules.Maintenance;
using Orchestra.Api.Modules.PlatformSettings;
using Orchestra.Api.Modules.Users;
using Orchestra.Api.Modules.Users.Service;
using Orchestra.Api.Modules.Users.UseCases;
using Orchestra.Api.Modules.Users.Interfaces;
using Orchestra.Api.Modules.Domains;
using Orchestra.Api.Modules.RoutingPolicies;
using Orchestra.Api.Modules.Providers;
using Orchestra.Api.Modules.Models;
using Orchestra.Api.Modules.Conversations;
using Orchestra.Api.Modules.Notifications;
using Orchestra.Api.Modules.AiRequests;
using Orchestra.Api.Modules.Usage;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(provider =>
{
    var settings = provider.GetRequiredService<IConfiguration>()
        .GetSection("Auth").Get<AuthSettings>() ?? new AuthSettings();
    settings.Validate();
    return settings;
});

builder.Services.AddControllers();
builder.Services.AddOpenApi();
builder.Services.AddAutoMapper(cfg => cfg.AddProfile<ApiMappingProfile>());
builder.Services.AddDbContext<OrchestraDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("OrchestraDb")));
builder.Services.AddScoped<IPasswordHasher<AppUser>, PasswordHasher<AppUser>>();
builder.Services.AddScoped<AuthService>();
builder.Services.AddScoped<SessionValidator>();
builder.Services.AddScoped<MeService>();
builder.Services.AddScoped<AvatarService>();
builder.Services.AddScoped<DepartmentsService>();
builder.Services.AddScoped<CreditRequestsService>();
builder.Services.AddScoped<PlatformSettingsService>();
builder.Services.AddScoped<FeatureFlagsService>();
builder.Services.AddScoped<UserPreferenceService>();
builder.Services.AddScoped<DomainsService>();
builder.Services.AddScoped<RoutingPoliciesService>();
builder.Services.AddScoped<ModelsService>();
builder.Services.AddScoped<ConversationsService>();
builder.Services.AddScoped<ChatCredits>();
builder.Services.AddScoped<ChatPreparationService>();
builder.Services.AddScoped<ChatPlanningService>();
builder.Services.AddHttpClient<IChatPlanClient, ChatPlanClient>("private-ai");
builder.Services.AddScoped<ChatRequestStateService>();
builder.Services.AddScoped<ChatStreamService>();
builder.Services.AddScoped<NotificationsService>();
builder.Services.AddHttpClient("private-ai", client =>
{
    var endpoint = builder.Configuration["AiService:BaseUrl"] ?? "http://127.0.0.1:8000/";
    client.BaseAddress = new Uri(endpoint.EndsWith('/') ? endpoint : endpoint + "/");
    client.Timeout = Timeout.InfiniteTimeSpan;
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AllowAutoRedirect = false,
    UseCookies = false
});
builder.Services.AddHttpClient<ChatExecutionService>("private-ai");
builder.Services.AddHttpClient<AiRequestsService>("private-ai");
builder.Services.AddScoped<CreditsService>();
builder.Services.AddScoped<UsageSummaryService>();
builder.Services.AddSingleton<CodeService>();
builder.Services.AddSingleton<TokenService>();
builder.Services.AddScoped<RevokeSessionUseCase>();
builder.Services.AddScoped<RevokeOtherSessionsUseCase>();
builder.Services.AddScoped<ProvidersService>();
builder.Services.AddScoped<ProviderHealthService>();
builder.Services.AddScoped<CatalogTestsService>();
builder.Services.AddScoped<ReadinessCatalog>();
builder.Services.AddSingleton<MaintenanceRequests>();
builder.Services.AddScoped<MaintenanceService>();
builder.Services.AddScoped<IMaintenanceReadiness, MaintenanceReadiness>();
builder.Services.AddHttpClient<AiDiagnosticsClient>(client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });

builder.Services.AddScoped<ISessionService, SessionService>();
builder.Services.AddHttpClient<IEmailSender, ResendEmailSender>(client =>
{
    client.BaseAddress = new Uri("https://api.resend.com/");
    client.Timeout = TimeSpan.FromSeconds(15);
});
builder.Services.AddHostedService<PrivilegedAccountBootstrap>();

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
        var settings = builder.Configuration.GetSection("Auth").Get<AuthSettings>() ?? new AuthSettings();
        settings.Validate();
        options.TokenValidationParameters = new TokenService(settings).ValidationParameters();
        options.Events = new JwtBearerEvents
        {
            OnChallenge = async context =>
            {
                context.HandleResponse();
                var disabled = context.HttpContext.Items.ContainsKey("AccountUnavailable");
                var hasBearerToken = context.Request.Headers.Authorization
                    .ToString()
                    .StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);
                context.Response.StatusCode = disabled ? 403 : 401;
                if (!disabled) context.Response.Headers.WWWAuthenticate = "Bearer";
                await context.Response.WriteAsJsonAsync(new ApiError(
                    disabled ? "ACCOUNT_DISABLED" : hasBearerToken ? "INVALID_SESSION" : "UNAUTHENTICATED",
                    disabled ? "This account is unavailable." :
                        hasBearerToken ? "Please sign in again." : "Sign in to access this resource.",
                    context.HttpContext.TraceIdentifier));
            },
            OnTokenValidated = async context =>
            {
                var validator = context.HttpContext.RequestServices.GetRequiredService<SessionValidator>();
                var result = await validator.ValidateAsync(context.Principal, context.HttpContext.RequestAborted);
                if (!result.Succeeded)
                {
                    if (result.AccountUnavailable)
                        context.HttpContext.Items["AccountUnavailable"] = true;
                    context.Fail(result.FailureMessage!);
                    return;
                }
                if (result.MustChangePassword)
                    context.Principal!.AddIdentity(new ClaimsIdentity([new Claim("must_change_password", "true")]));
            }
        };
    });
builder.Services.AddAuthorization();

var origins = builder.Configuration.GetSection("Frontend:Origins").Get<string[]>() ?? [];
builder.Services.AddCors(options => options.AddPolicy("frontend", policy =>
    policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod().AllowCredentials()));


builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, ct) =>
    {
        context.HttpContext.Response.Headers.RetryAfter = "60";
        await context.HttpContext.Response.WriteAsJsonAsync(new ApiError("RATE_LIMITED",
            "Too many requests. Try again later.", context.HttpContext.TraceIdentifier, Retryable: true), ct);
    };
    options.AddPolicy("auth", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0,
            AutoReplenishment = true
        }));
    options.AddPolicy("sessionRevoke", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 5, Window = TimeSpan.FromMinutes(1), QueueLimit = 0,
            AutoReplenishment = true
        }));
    options.AddPolicy("systemStatus", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0,
            AutoReplenishment = true
        }));
});

builder.Services.Configure<ApiBehaviorOptions>(options =>
{
    options.InvalidModelStateResponseFactory = context =>
    {
        var errors = context.ModelState
            .Where(field => field.Value?.Errors.Count > 0)
            .ToDictionary(
                field => field.Key,
                field => field.Value!.Errors
                    .Select(error => string.IsNullOrWhiteSpace(error.ErrorMessage)
                        ? "The supplied value is invalid."
                        : error.ErrorMessage)
                    .ToArray());

        var maintenance = context.ActionDescriptor is ControllerActionDescriptor controller &&
            controller.ControllerTypeInfo.AsType() == typeof(MaintenanceController);
        var badRequest = maintenance ||
            context.HttpContext.Request.Path.Equals("/api/v1/auth/login", StringComparison.OrdinalIgnoreCase);
        return new ObjectResult(new ApiError(
            maintenance ? "VALIDATION_ERROR" : "VALIDATION_FAILED", "The request contains invalid fields.",
            context.HttpContext.TraceIdentifier, Errors: errors))
        { StatusCode = badRequest ? 400 : 422 };
    };
});

const string readyHealthCheckTag = "ready";
string[] readinessTags = [readyHealthCheckTag];
builder.Services.AddHealthChecks()
    .AddDbContextCheck<OrchestraDbContext>(
        name: "postgresql",
        tags: readinessTags);

var app = builder.Build();
if (args is ["--recover-abandoned-chat"])
{
    await using var scope = app.Services.CreateAsyncScope();
    var credits = scope.ServiceProvider.GetRequiredService<ChatCredits>();
    await credits.RecoverAbandonedAsync(CancellationToken.None);
    return;
}
app.UseExceptionHandler(handler => handler.Run(async context =>
{
    var exception = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
    if (exception is ApiException apiError)
    {
        context.Response.StatusCode = apiError.StatusCode;
        await context.Response.WriteAsJsonAsync(new ApiError(
            apiError.Code,
            apiError.Message,
            context.TraceIdentifier,
            apiError.Retryable,
            apiError.Errors));
        return;
    }

    app.Logger.LogError(exception, "Unhandled API error. Request ID: {RequestId}", context.TraceIdentifier);
    context.Response.StatusCode = 500;
    await context.Response.WriteAsJsonAsync(new ApiError("INTERNAL_ERROR", "An unexpected error occurred.",
        context.TraceIdentifier));
}));

app.UseStatusCodePages(async statusCodeContext =>
{
    var context = statusCodeContext.HttpContext;
    var status = context.Response.StatusCode;

    var (code, message, retryable) = status switch
    {
        400 => ("BAD_REQUEST", "The request could not be understood.", false),
        401 => ("UNAUTHENTICATED", "Sign in to access this resource.", false),
        403 => ("FORBIDDEN", "You do not have permission to perform this action.", false),
        404 => ("NOT_FOUND", "The requested resource was not found.", false),
        405 => ("METHOD_NOT_ALLOWED", "This HTTP method is not supported for this resource.", false),
        409 => ("CONFLICT", "The request conflicts with the current resource state.", false),
        413 => ("REQUEST_TOO_LARGE", "The request body is too large.", false),
        415 => ("UNSUPPORTED_MEDIA_TYPE", "The request content type is not supported.", false),
        422 => ("VALIDATION_FAILED", "The request contains invalid fields.", false),
        429 => ("RATE_LIMITED", "Too many requests. Try again later.", true),
        _ => ("REQUEST_FAILED", "The request could not be completed.", false)
    };

    await context.Response.WriteAsJsonAsync(
        new ApiError(code, message, context.TraceIdentifier, retryable),
        context.RequestAborted);
});

// Resolve the HTTPS port when requests arrive, after the server has bound its addresses.
app.UseHttpsRedirection();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseRouting();
app.UseCors("frontend");
app.UseRateLimiter();
app.UseAuthentication();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api/v1") &&
        context.User.HasClaim("must_change_password", "true") &&
        !context.Request.Path.StartsWithSegments("/api/v1/auth/change-password") &&
        !context.Request.Path.StartsWithSegments("/api/v1/me/password") &&
        !context.Request.Path.StartsWithSegments("/api/v1/auth/session") &&
        !context.Request.Path.StartsWithSegments("/api/v1/auth/logout-all") &&
        !context.Request.Path.StartsWithSegments("/api/v1/auth/logout"))
    {
        context.Response.StatusCode = 403;
        await context.Response.WriteAsJsonAsync(new ApiError("PASSWORD_CHANGE_REQUIRED",
            "Change your initial password before continuing.", context.TraceIdentifier));
        return;
    }
    await next();
});
app.UseAuthorization();
app.UseMiddleware<MaintenanceMiddleware>();
app.MapControllers();

// Confirms that the API can respond, without checking dependencies.
app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = _ => false
});

// Checks PostgreSQL connectivity through OrchestraDbContext.
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains(readyHealthCheckTag)
});

await app.RunAsync();

// Entry point for the PostgreSQL and Kestrel integration host.
public partial class Program { }
