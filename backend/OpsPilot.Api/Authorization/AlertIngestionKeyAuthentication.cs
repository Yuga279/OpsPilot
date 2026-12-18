using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpsPilot.Application.Alerting;
using OpsPilot.Domain.Alerting;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Api.Authorization;

/// <summary>
/// Authentication for <c>/ingest/*</c> only (ADR 0035 decision 2). Cookie users and service tokens are not accepted
/// here, and an ingestion key is not accepted by any other scheme, so neither can reach the other's routes.
/// </summary>
public static class AlertIngestionDefaults
{
    public const string Scheme = "AlertIngestionKey";
    public const string IntegrationClaim = "alert_integration_id";
    public const string RateLimitPolicy = "alert-ingestion";
}

public sealed class AlertIngestionKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    DbContextOptions<OpsPilotDbContext> dbOptions) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    // One message for every refusal, so a caller cannot tell a revoked key from an unknown one.
    private const string Refused = "Invalid ingestion key.";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var authorization = Request.Headers.Authorization.ToString();
        if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return AuthenticateResult.Fail("A bearer ingestion key is required.");
        var presented = authorization["Bearer ".Length..].Trim();
        if (!AlertIngestionKey.TryGetPrefix(presented, out var prefix))
            return AuthenticateResult.Fail(Refused);

        // Not the request-scoped context: that one takes its tenant from the user when first resolved, and must
        // be created after this handler has set the tenant claim. This read crosses tenants on purpose.
        await using var db = new OpsPilotDbContext(dbOptions);
        var integration = await db.AlertIntegrations.IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(x => x.KeyPrefix == prefix, Context.RequestAborted);
        if (integration is null || !integration.Active || integration.IsRevoked || !AlertIngestionKey.Matches(presented, integration.KeyHash))
            return AuthenticateResult.Fail(Refused);

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, AlertIntegration.ActorIdFor(integration.Id)),
            new("tenant_id", integration.TenantId.ToString()),
            new(AlertIngestionDefaults.IntegrationClaim, integration.Id.ToString()),
        };
        var identity = new ClaimsIdentity(claims, Scheme.Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        return Task.CompletedTask;
    }
}
