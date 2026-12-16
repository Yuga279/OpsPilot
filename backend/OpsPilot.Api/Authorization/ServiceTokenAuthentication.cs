using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;

namespace OpsPilot.Api.Authorization;

/// <summary>
/// Authentication for <c>/internal/*</c> routes only (ADR 0016). Cookie users are not authenticated here and
/// the service token is not accepted by the cookie scheme, so neither can reach the other's routes.
/// </summary>
public static class ServiceTokenDefaults
{
    public const string Scheme = "ServiceToken";
    public const string AgentRuntimeServiceName = "agent-runtime";
    public const string ServiceClaim = "service_name";
}

public sealed class ServiceTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IConfiguration configuration) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var expected = configuration["ServiceTokens:AgentRuntimeToApi"] ?? configuration["AGENT_RUNTIME_TO_API_TOKEN"];
        if (string.IsNullOrWhiteSpace(expected))
            return Task.FromResult(AuthenticateResult.Fail("The internal API token is not configured."));

        if (!Request.Headers.TryGetValue("Authorization", out var authorization)
            || !authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(AuthenticateResult.Fail("A bearer token is required."));
        var presented = authorization.ToString()["Bearer ".Length..].Trim();

        if (Request.Headers["X-Service-Name"].ToString() != ServiceTokenDefaults.AgentRuntimeServiceName)
            return Task.FromResult(AuthenticateResult.Fail("Unknown caller."));

        // Hash both values so the comparison has a fixed length and runs in constant time.
        var matches = CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(presented)),
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)));
        if (!matches)
            return Task.FromResult(AuthenticateResult.Fail("Invalid token."));

        var claims = new List<Claim> { new(ServiceTokenDefaults.ServiceClaim, ServiceTokenDefaults.AgentRuntimeServiceName) };
        // The runtime acts for one tenant per call; the tenant-scoped DbContext reads this claim, so every
        // query still passes through the tenant filter. Ownership of the task is checked by the controllers.
        if (Guid.TryParse(Request.Headers["X-Tenant-Id"].ToString(), out var tenantId))
            claims.Add(new Claim("tenant_id", tenantId.ToString()));
        var identity = new ClaimsIdentity(claims, Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}

/// <summary>Requires the context headers of contract section 2 on every internal request (400 when missing).</summary>
public sealed class InternalContextHeadersAttribute : ActionFilterAttribute
{
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        var request = context.HttpContext.Request;
        var missing = new List<string>();
        if (!Guid.TryParse(request.Headers["X-Tenant-Id"].ToString(), out _))
            missing.Add("X-Tenant-Id");
        if (string.IsNullOrWhiteSpace(request.Headers["X-Correlation-Id"]))
            missing.Add("X-Correlation-Id");
        if (string.IsNullOrWhiteSpace(request.Headers["X-Request-Id"]))
            missing.Add("X-Request-Id");
        if (HttpMethods.IsPost(request.Method) && string.IsNullOrWhiteSpace(request.Headers["Idempotency-Key"]))
            missing.Add("Idempotency-Key");
        if (missing.Count == 0)
            return;
        context.Result = new ObjectResult(new OpsPilot.Api.Controllers.InternalErrorBody(
            new OpsPilot.Api.Controllers.InternalErrorDetail("missing_context", $"Missing or invalid headers: {string.Join(", ", missing)}.")))
        { StatusCode = StatusCodes.Status400BadRequest };
    }
}
