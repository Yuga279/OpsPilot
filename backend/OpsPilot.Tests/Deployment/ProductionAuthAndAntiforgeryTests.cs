extern alias ApiAssembly;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using OpsPilot.Api.Authorization;
using OpsPilot.Application.Simulation;
using OpsPilot.Domain.Tenancy;
using OpsPilot.Infrastructure.Persistence;
using OpsPilot.Tests.Investigations;

namespace OpsPilot.Tests.Deployment;

public sealed class ProductionAuthAndAntiforgeryTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ProductionApiFactory _factory = new();

    public Task InitializeAsync() => _factory.SeedAsync();

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public void Startup_rejects_dev_auth_enabled_outside_development()
    {
        using var factory = new ProductionApiFactory { DevAuthEnabled = true };

        var exception = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());

        Assert.Contains("Development sign-in cannot be enabled outside Development", exception.Message);
    }

    [Fact]
    public void Startup_rejects_missing_oidc_configuration_outside_development()
    {
        using var factory = new ProductionApiFactory { OidcAuthority = "" };

        var exception = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());

        Assert.Contains("Auth:Oidc:Authority", exception.Message);
    }

    [Fact]
    public async Task Dev_sign_in_and_simulation_reset_return_404_in_production()
    {
        using var client = CreateHttpsClient();

        var devSignIn = await client.PostAsJsonAsync("/api/dev/sign-in", new { userId = ProductionApiFactory.AdminUser });
        Assert.Equal(HttpStatusCode.NotFound, devSignIn.StatusCode);

        await SignInWithTestCookieAsync(client, ProductionApiFactory.AdminUser, ProductionApiFactory.ActiveTenant, Role.Admin);
        var antiforgery = await GetAntiforgeryTokenAsync(client);

        using var resetRequest = new HttpRequestMessage(HttpMethod.Post, "/api/dev/simulation/reset");
        resetRequest.Headers.Add("X-OpsPilot-Antiforgery", antiforgery);
        var reset = await client.SendAsync(resetRequest);
        Assert.Equal(HttpStatusCode.NotFound, reset.StatusCode);
    }

    [Fact]
    public async Task Unauthenticated_api_request_returns_401_and_production_sign_in_challenges_oidc_over_forwarded_https()
    {
        using var devFactory = new InvestigationApiFactory();
        await devFactory.SeedAsync();
        using var devClient = devFactory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var devResponse = await devClient.GetAsync("/api/auth/sign-in");
        Assert.Equal(HttpStatusCode.NotFound, devResponse.StatusCode);

        using var prodClient = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("http://api.internal"),
            AllowAutoRedirect = false,
        });

        // Unauthenticated API calls must return 401 (never a 302 OIDC redirect that breaks fetch CORS).
        var unauthenticatedMe = await prodClient.GetAsync("/api/me");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticatedMe.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/sign-in");
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("X-Forwarded-Host", "api.example.com");

        var response = await prodClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location?.ToString();
        Assert.NotNull(location);
        Assert.StartsWith("https://idp.example.test/authorize", location);
        Assert.Contains("redirect_uri=https%3A%2F%2Fapi.example.com%2Fsignin-oidc", location);
    }

    [Fact]
    public async Task Cookie_authenticated_mutations_require_antiforgery_token_while_internal_service_tokens_do_not()
    {
        using var client = CreateHttpsClient();
        await SignInWithTestCookieAsync(client, ProductionApiFactory.EngineerUser, ProductionApiFactory.ActiveTenant, Role.Engineer);

        // Missing antiforgery token -> 400 ProblemDetails
        var missingToken = await client.PostAsJsonAsync("/api/diagnostics/ping", new { });
        Assert.Equal(HttpStatusCode.BadRequest, missingToken.StatusCode);
        var problem = await missingToken.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.Equal("https://opspilot.local/problems/antiforgery_validation_failed", problem.GetProperty("type").GetString());

        // With valid antiforgery token -> 200 OK
        var token = await GetAntiforgeryTokenAsync(client);
        using var validRequest = new HttpRequestMessage(HttpMethod.Post, "/api/diagnostics/ping");
        validRequest.Headers.Add("X-OpsPilot-Antiforgery", token);
        var created = await client.SendAsync(validRequest);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        // Sign-out with antiforgery returns 204 NoContent (no CORS-breaking cross-origin 302)
        using var signOutRequest = new HttpRequestMessage(HttpMethod.Post, "/api/auth/sign-out");
        signOutRequest.Headers.Add("X-OpsPilot-Antiforgery", token);
        var signedOut = await client.SendAsync(signOutRequest);
        Assert.Equal(HttpStatusCode.NoContent, signedOut.StatusCode);

        var meAfterSignOut = await client.GetAsync("/api/me");
        Assert.Equal(HttpStatusCode.Unauthorized, meAfterSignOut.StatusCode);

        // Internal service-token calls do not require browser antiforgery tokens
        using var internalClient = CreateHttpsClient();
        using var internalRequest = new HttpRequestMessage(HttpMethod.Post, "/internal/v1/simulation/evidence")
        {
            Content = JsonContent.Create(new { service = "payment-api", operation = "DbPool", window_minutes = 60 }),
        };
        internalRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ProductionApiFactory.InternalAgentToken);
        internalRequest.Headers.Add("X-Service-Name", "agent-runtime");
        internalRequest.Headers.Add("X-Tenant-Id", ProductionApiFactory.ActiveTenant.ToString());
        internalRequest.Headers.Add("X-Task-Id", ProductionApiFactory.SeededTaskId.ToString());
        internalRequest.Headers.Add("X-Correlation-Id", "corr-1");
        internalRequest.Headers.Add("X-Request-Id", "req-1");
        internalRequest.Headers.Add("Idempotency-Key", "idem-1");
        var internalResponse = await internalClient.SendAsync(internalRequest);
        Assert.Equal(HttpStatusCode.OK, internalResponse.StatusCode);
    }

    [Fact]
    public async Task Me_rejects_user_in_inactive_tenant()
    {
        using var client = CreateHttpsClient();
        await SignInWithTestCookieAsync(client, ProductionApiFactory.InactiveTenantUser, ProductionApiFactory.InactiveTenant, Role.Admin);

        var me = await client.GetAsync("/api/me");

        Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);

        // Contrast: active tenant user with the same cookie flow succeeds on /api/me.
        using var activeClient = CreateHttpsClient();
        await SignInWithTestCookieAsync(activeClient, ProductionApiFactory.EngineerUser, ProductionApiFactory.ActiveTenant, Role.Engineer);
        var activeMe = await activeClient.GetAsync("/api/me");
        Assert.Equal(HttpStatusCode.OK, activeMe.StatusCode);
    }

    [Fact]
    public async Task Oidc_claims_transformer_maps_valid_claims_and_supports_custom_claim_names()
    {
        var userId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Auth:Oidc:SubjectClaim"] = "oid",
                ["Auth:Oidc:TenantClaim"] = "tid",
                ["Auth:Oidc:RoleClaim"] = "roles",
            })
            .Build();
        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .BuildServiceProvider();
        var httpContext = new DefaultHttpContext { RequestServices = services };
        var identity = new ClaimsIdentity(
        [
            new Claim("oid", userId.ToString()),
            new Claim("tid", tenantId.ToString()),
            new Claim("roles", "approver"),
        ], "oidc");
        var context = new TokenValidatedContext(
            httpContext,
            new AuthenticationScheme("oidc", null, typeof(OpenIdConnectHandler)),
            new OpenIdConnectOptions(),
            new ClaimsPrincipal(identity),
            new AuthenticationProperties());

        await OidcClaimsTransformer.TransformAsync(context);

        Assert.Null(context.Result);
        Assert.Equal(userId.ToString(), context.Principal!.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.Equal(tenantId.ToString(), context.Principal!.FindFirstValue("tenant_id"));
        Assert.Equal(nameof(Role.Approver), context.Principal!.FindFirstValue(ClaimTypes.Role));
    }

    [Theory]
    [InlineData("not-a-guid", "11111111-1111-1111-1111-111111111111", "Engineer")]
    [InlineData("10000000-0000-0000-0000-000000000001", "not-a-guid", "Engineer")]
    [InlineData("10000000-0000-0000-0000-000000000001", "11111111-1111-1111-1111-111111111111", "SuperUser")]
    public async Task Oidc_claims_transformer_rejects_invalid_claims(string sub, string tenant, string role)
    {
        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .BuildServiceProvider();
        var httpContext = new DefaultHttpContext { RequestServices = services };
        var identity = new ClaimsIdentity(
        [
            new Claim("sub", sub),
            new Claim("tenant_id", tenant),
            new Claim("role", role),
        ], "oidc");
        var context = new TokenValidatedContext(
            httpContext,
            new AuthenticationScheme("oidc", null, typeof(OpenIdConnectHandler)),
            new OpenIdConnectOptions(),
            new ClaimsPrincipal(identity),
            new AuthenticationProperties());

        await OidcClaimsTransformer.TransformAsync(context);

        Assert.NotNull(context.Result?.Failure);
    }

    private HttpClient CreateHttpsClient() =>
        _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = true,
            AllowAutoRedirect = false,
        });

    private static async Task SignInWithTestCookieAsync(HttpClient client, Guid userId, Guid tenantId, Role role)
    {
        var response = await client.PostAsJsonAsync("/__test__/cookie-sign-in", new { userId, tenantId, role = role.ToString() });
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.Contains("Set-Cookie"), "Test sign-in did not emit Set-Cookie header.");
    }

    private static async Task<string> GetAntiforgeryTokenAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/auth/antiforgery");
        response.EnsureSuccessStatusCode();
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        return payload.GetProperty("token").GetString()!;
    }

    private sealed class ProductionApiFactory : WebApplicationFactory<ApiAssembly::Program>
    {
        public const string InternalAgentToken = "prod-test-agent-token";
        public static readonly Guid ActiveTenant = Guid.Parse("11111111-1111-1111-1111-111111111111");
        public static readonly Guid InactiveTenant = Guid.Parse("22222222-2222-2222-2222-222222222222");
        public static readonly Guid EngineerUser = Guid.Parse("10000000-0000-0000-0000-000000000002");
        public static readonly Guid AdminUser = Guid.Parse("10000000-0000-0000-0000-000000000004");
        public static readonly Guid InactiveTenantUser = Guid.Parse("20000000-0000-0000-0000-000000000001");
        public static readonly Guid SeededTaskId = Guid.Parse("30000000-0000-0000-0000-000000000001");

        private readonly string _databaseName = Guid.NewGuid().ToString();

        public bool DevAuthEnabled { get; init; }
        public string OidcAuthority { get; init; } = "https://idp.example.test";
        public string OidcClientId { get; init; } = "opspilot-web";

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:Default", "Server=unused.invalid;Database=unused");
            builder.UseSetting("Frontend:Origin", "https://app.example.com");
            builder.UseSetting("DevAuth:Enabled", DevAuthEnabled ? "true" : "false");
            builder.UseSetting("Auth:Oidc:Authority", OidcAuthority);
            builder.UseSetting("Auth:Oidc:ClientId", OidcClientId);
            builder.UseSetting("ServiceTokens:AgentRuntimeToApi", InternalAgentToken);

            builder.ConfigureTestServices(services =>
            {
                var options = new DbContextOptionsBuilder<OpsPilotDbContext>()
                    .UseInMemoryDatabase(_databaseName)
                    .Options;
                services.RemoveAll<DbContextOptions<OpsPilotDbContext>>();
                services.AddScoped(_ => options);
                services.PostConfigure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, oidc =>
                {
                    oidc.ConfigurationManager = new StaticConfigurationManager();
                });
                services.AddSingleton<IStartupFilter, TestCookieSignInStartupFilter>();
            });
        }

        public async Task SeedAsync()
        {
            var options = new DbContextOptionsBuilder<OpsPilotDbContext>()
                .UseInMemoryDatabase(_databaseName)
                .Options;
            await using var db = new OpsPilotDbContext(options);
            db.Tenants.AddRange(
                new Tenant { Id = ActiveTenant, Name = "Active", Active = true },
                new Tenant { Id = InactiveTenant, Name = "Inactive", Active = false });
            db.Users.AddRange(
                new User { Id = EngineerUser, TenantId = ActiveTenant, DisplayName = "Prod Engineer", Email = "eng@example.com", Role = Role.Engineer, Active = true },
                new User { Id = AdminUser, TenantId = ActiveTenant, DisplayName = "Prod Admin", Email = "admin@example.com", Role = Role.Admin, Active = true },
                new User { Id = InactiveTenantUser, TenantId = InactiveTenant, DisplayName = "Inactive Admin", Email = "inactive@example.com", Role = Role.Admin, Active = true });
            db.ServiceStates.AddRange(ScenarioCatalog.Default.CreateInitialStates(ActiveTenant, DateTimeOffset.UtcNow));
            var incidentId = Guid.CreateVersion7();
            db.Incidents.Add(new OpsPilot.Domain.Incidents.Incident
            {
                Id = incidentId,
                TenantId = ActiveTenant,
                Number = "INC-000001",
                Title = "Payment pool issue",
                Severity = OpsPilot.Domain.Incidents.IncidentSeverity.High,
                Status = OpsPilot.Domain.Incidents.IncidentStatus.Investigating,
            });
            db.InvestigationTasks.Add(new OpsPilot.Domain.Investigations.InvestigationTask
            {
                Id = SeededTaskId,
                TenantId = ActiveTenant,
                IncidentId = incidentId,
                Status = OpsPilot.Domain.Investigations.InvestigationTaskStatus.Running,
                IdempotencyKey = "prod-test-task",
                CreatedByUserId = EngineerUser,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                DeadlineAtUtc = DateTimeOffset.UtcNow.AddMinutes(10),
            });
            await db.SaveChangesAsync();
        }

        private sealed class TestCookieSignInStartupFilter : IStartupFilter
        {
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
            {
                app.Use(async (context, nextMiddleware) =>
                {
                    if (context.Request.Path == "/__test__/cookie-sign-in" && HttpMethods.IsPost(context.Request.Method))
                    {
                        var payload = await context.Request.ReadFromJsonAsync<TestSignInPayload>();
                        var claims = new[]
                        {
                            new Claim(ClaimTypes.NameIdentifier, payload!.UserId.ToString()),
                            new Claim("tenant_id", payload.TenantId.ToString()),
                            new Claim(ClaimTypes.Role, payload.Role),
                        };
                        await context.SignInAsync(
                            CookieAuthenticationDefaults.AuthenticationScheme,
                            new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)));
                        context.Response.StatusCode = StatusCodes.Status204NoContent;
                        return;
                    }
                    await nextMiddleware();
                });
                next(app);
            };

            private sealed record TestSignInPayload(Guid UserId, Guid TenantId, string Role);
        }

        private sealed class StaticConfigurationManager : Microsoft.IdentityModel.Protocols.IConfigurationManager<OpenIdConnectConfiguration>
        {
            private static readonly OpenIdConnectConfiguration Config = new()
            {
                Issuer = "https://idp.example.test",
                AuthorizationEndpoint = "https://idp.example.test/authorize",
                TokenEndpoint = "https://idp.example.test/token",
            };

            public Task<OpenIdConnectConfiguration> GetConfigurationAsync(CancellationToken cancel) => Task.FromResult(Config);
            public void RequestRefresh() { }
        }
    }
}
