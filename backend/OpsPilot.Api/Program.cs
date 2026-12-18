using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using OpsPilot.Infrastructure;
using OpsPilot.Infrastructure.Persistence;
using OpsPilot.Domain.Tenancy;
using OpsPilot.Api;
using OpsPilot.Api.Authorization;
using OpsPilot.Api.Controllers;
using OpsPilot.Application.Knowledge;
using OpsPilot.Application.Simulation;
using OpsPilot.Infrastructure.Knowledge;
using OpsPilot.Integrations.Rag;
using System.Threading.RateLimiting;
using OpenTelemetry.Resources;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpsPilot.Integrations.Faults;
using OpenTelemetry.Trace;
using OpsPilot.Application.Observability;
using OpsPilot.Infrastructure.Alerting;
using OpsPilot.Infrastructure.Incidents;
using System.Text.Json.Serialization;

var builder = WebApplication.CreateBuilder(args);

var telemetryEndpoint = builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
var telemetry = builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService("opspilot-api"))
    .WithTracing(tracing =>
    {
        tracing
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddSource("OpsPilot.Api");
        if (!string.IsNullOrWhiteSpace(telemetryEndpoint))
            tracing.AddOtlpExporter(options => options.Endpoint = new Uri(telemetryEndpoint, UriKind.Absolute));
        else if (builder.Environment.IsDevelopment())
            tracing.AddConsoleExporter();
    })
    .WithMetrics(metrics =>
    {
        // Prometheus text at /metrics (ADR 0029); names and labels in docs/operations/metrics.md.
        metrics
            .AddAspNetCoreInstrumentation()
            .AddMeter(OpsPilotMetrics.MeterName)
            .AddPrometheusExporter();
    });
// Logs go to the same OTLP collector as traces (ADR 0034: Alloy, then Loki); the console logger stays.
if (!string.IsNullOrWhiteSpace(telemetryEndpoint))
{
    telemetry.WithLogging(
        logging => logging.AddOtlpExporter(options => options.Endpoint = new Uri(telemetryEndpoint, UriKind.Absolute)),
        options =>
        {
            options.IncludeFormattedMessage = true;
            options.IncludeScopes = true;
        });
}

var devAuthEnabled = builder.Configuration.GetValue<bool>("DevAuth:Enabled");
if (devAuthEnabled && !builder.Environment.IsDevelopment())
{
    throw new InvalidOperationException("Development sign-in cannot be enabled outside Development.");
}

builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    });
builder.Services.AddAntiforgery(options =>
{
    options.Cookie.Name = "__Host-OpsPilot.Antiforgery";
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
        ? CookieSecurePolicy.SameAsRequest
        : CookieSecurePolicy.Always;
    options.HeaderName = "X-OpsPilot-Antiforgery";
});
builder.Services.AddScoped<CookieAntiforgeryFilter>();
builder.Services.Configure<Microsoft.AspNetCore.Mvc.MvcOptions>(options =>
    options.Filters.AddService<CookieAntiforgeryFilter>());
// Two generated documents, committed under contracts/ and checked for drift by ContractSnapshotTests (ADR 0013).
builder.Services.AddOpenApi(ContractDocuments.Public, ContractDocuments.ConfigurePublic);
builder.Services.AddOpenApi(ContractDocuments.Internal, ContractDocuments.ConfigureInternal);
builder.Services.AddProblemDetails();
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
    // Render and Cloudflare sit in front of the container on dynamic proxy IPs; clear default loopback-only restrictions.
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<IAuditWriter, AuditWriter>();

var connectionString = builder.Configuration.GetConnectionString("Default");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("ConnectionStrings:Default must be configured.");
}
// A postgresql:// URL (Render, Neon, Supabase) becomes an Npgsql connection string for every reader of
// ConnectionStrings:Default: EF Core, the health check and the outbox store.
connectionString = PostgresConnectionString.Normalize(connectionString);
builder.Configuration["ConnectionStrings:Default"] = connectionString;

await SchemaVersionVerifier.VerifyRequiredVersionAsync(
    connectionString,
    builder.Configuration["Database:RequiredSchemaVersion"]);

builder.Services.AddDbContext<OpsPilotDbContext>(options =>
{
    options.UseOpsPilotDatabase(connectionString);
});
builder.Services.AddScoped(serviceProvider =>
{
    var httpContext = serviceProvider.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>().HttpContext;
    var tenantClaim = httpContext?.User.FindFirst("tenant_id")?.Value;
    var tenantId = Guid.TryParse(tenantClaim, out var parsedTenantId) ? parsedTenantId : (Guid?)null;

    return new OpsPilotDbContext(serviceProvider.GetRequiredService<DbContextOptions<OpsPilotDbContext>>(), tenantId, serviceProvider.GetRequiredService<TimeProvider>());
});

var productionOidc = !builder.Environment.IsDevelopment();
var authentication = builder.Services.AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.DefaultSignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        // Keep API challenges on the cookie scheme (401 Unauthorized); GET /api/auth/sign-in explicitly challenges OIDC.
        options.DefaultChallengeScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    })
    .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, options =>
    {
        options.Cookie.Name = "OpsPilot.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
            ? CookieSecurePolicy.SameAsRequest
            : CookieSecurePolicy.Always;
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    });

if (productionOidc)
{
    var authority = builder.Configuration["Auth:Oidc:Authority"];
    var clientId = builder.Configuration["Auth:Oidc:ClientId"];
    if (string.IsNullOrWhiteSpace(authority) || string.IsNullOrWhiteSpace(clientId))
        throw new InvalidOperationException("Auth:Oidc:Authority and Auth:Oidc:ClientId must be configured outside Development.");

    authentication.AddOpenIdConnect(OpenIdConnectDefaults.AuthenticationScheme, options =>
    {
        options.Authority = authority;
        options.ClientId = clientId;
        options.ClientSecret = builder.Configuration["Auth:Oidc:ClientSecret"];
        options.ResponseType = "code";
        options.UsePkce = true;
        options.SaveTokens = false;
        options.MapInboundClaims = false;
        options.GetClaimsFromUserInfoEndpoint = false;
        options.Events.OnTokenValidated = OidcClaimsTransformer.TransformAsync;
    });
}

authentication.AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, ServiceTokenAuthenticationHandler>(
    ServiceTokenDefaults.Scheme, _ => { });
// Alert ingestion keys, accepted on /ingest/* only (ADR 0035).
authentication.AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, AlertIngestionKeyAuthenticationHandler>(
    AlertIngestionDefaults.Scheme, _ => { });

builder.Services.AddScoped<IncidentCreator>();
builder.Services.AddScoped<AlertIngestionService>();

builder.Services.AddAuthorization(AuthorizationPolicies.Configure);

// The simulation engine is pure and holds only the embedded scenario (ADR 0007).
builder.Services.AddSingleton(SimulationScenarios.Embedded());

builder.Services.AddSingleton<IDocumentStore>(_ => DocumentStoreFactory.Create(builder.Configuration));

// Interactive search calls the RAG API directly with a 10-second timeout (ADR 0016).
var ragOptions = new RagClientOptions
{
    BaseUrl = builder.Configuration["Integrations:RagBaseUrl"] ?? builder.Configuration["RAG_SERVICE_URL"],
    Token = builder.Configuration["ServiceTokens:DotNetApiToRag"] ?? builder.Configuration["DOTNET_API_TO_RAG_TOKEN"],
    ServiceName = "dotnet-api",
};
builder.Services.AddSingleton(ragOptions);
// Fault injection (ADR 0015): allowed only in Development and Test; startup fails elsewhere.
var apiRagFaults = HttpFaultPlan.For(key => builder.Configuration[key], "Rag");
HttpFaultPlan.EnsureAllowed(builder.Environment.IsDevelopment() || builder.Environment.IsEnvironment("Test"),
    [("Faults:Http:Rag", !apiRagFaults.IsEmpty)]);
builder.Services.AddHttpClient<IRagClient, RagClient>(client => client.Timeout = TimeSpan.FromSeconds(10))
    .AddHttpMessageHandler(() => new HttpFaultHandler(apiRagFaults));

var searchPermitsPerMinute = builder.Configuration.GetValue("KnowledgeSearch:PermitsPerMinute", 30);
var uploadPermitsPerMinute = builder.Configuration.GetValue("KnowledgeUpload:PermitsPerMinute", 20);
var investigationStartPermitsPerMinute = builder.Configuration.GetValue("InvestigationStart:PermitsPerMinute", 10);
var alertIngestionPermitsPerMinute = builder.Configuration.GetValue("AlertIngestion:PermitsPerMinute", 60);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Per tenant: uploads cost disk space and shared embedding and vector-store quota.
    options.AddPolicy(KnowledgeController.UploadRateLimitPolicy, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            httpContext.User.FindFirstValue("tenant_id") ?? "anonymous",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = uploadPermitsPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));
    options.AddPolicy(KnowledgeController.SearchRateLimitPolicy, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "anonymous",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = searchPermitsPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));
    options.AddPolicy(InvestigationsController.StartRateLimitPolicy, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "anonymous",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = investigationStartPermitsPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));
    // Per alert integration (ADR 0035 decision 8). Authorization has already set the integration claim.
    options.AddPolicy(AlertIngestionDefaults.RateLimitPolicy, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            httpContext.User.FindFirstValue(AlertIngestionDefaults.IntegrationClaim) ?? "anonymous",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = alertIngestionPermitsPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));
});

builder.Services.AddHealthChecks()
                .AddCheck("self", () => HealthCheckResult
                .Healthy(), tags: new[] { "live" })
                .AddCheck<DatabaseHealthCheck>("database", tags: new[] { "ready" });

var frontendOrigin = builder.Configuration["Frontend:Origin"];
if (string.IsNullOrWhiteSpace(frontendOrigin))
{
    throw new InvalidOperationException("Frontend:Origin must be configured.");
}

builder.Services.AddCors(options => options
                .AddDefaultPolicy(policy => policy
                .WithOrigins(frontendOrigin)
                .AllowAnyHeader()
                .AllowAnyMethod()
                .AllowCredentials()
                // The frontend is on another origin, so the browser hides ETag unless it is exposed; without it the
                // incident page sends no If-Match and every PATCH gets 428.
                .WithExposedHeaders("ETag")));

var app = builder.Build();

// Fail deployment startup for an invalid R2 configuration rather than during the first document upload.
_ = app.Services.GetRequiredService<IDocumentStore>();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi().AllowAnonymous();
}

app.UseForwardedHeaders();
// Browsers must not sniff a response into an executable type: every API response declares its content type.
app.Use((context, next) =>
{
    context.Response.Headers.XContentTypeOptions = "nosniff";
    return next(context);
});
app.UseExceptionHandler();
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapHealthChecks("/health/live",
                new HealthCheckOptions
                {
                    Predicate = check => check.Tags.Contains("live"),
                }).AllowAnonymous();
app.MapHealthChecks("/health/ready",
                new HealthCheckOptions
                {
                    Predicate = check => check.Tags.Contains("ready"),
                }).AllowAnonymous();
// Anonymous Prometheus scraping: on by default only in Development (docs/operations/metrics.md).
if (app.Configuration.GetValue("Metrics:Enabled", app.Environment.IsDevelopment()))
    app.MapPrometheusScrapingEndpoint().AllowAnonymous();
app.MapControllers();

app.Run();

public partial class Program;
