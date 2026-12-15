using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using OpsPilot.Domain.Tenancy;

namespace OpsPilot.Api.Authorization;

/// <summary>Maps an OIDC provider's configured claims to the application principal contract.</summary>
public static class OidcClaimsTransformer
{
    public static Task TransformAsync(TokenValidatedContext context)
    {
        var identity = context.Principal?.Identity as ClaimsIdentity;
        if (identity is null)
        {
            context.Fail("The OpenID Connect token has no claims identity.");
            return Task.CompletedTask;
        }

        var subject = ClaimValue(identity, context, "SubjectClaim", "sub");
        var tenant = ClaimValue(identity, context, "TenantClaim", "tenant_id");
        var role = ClaimValue(identity, context, "RoleClaim", "role");
        if (!Guid.TryParse(subject, out var userId) || !Guid.TryParse(tenant, out var tenantId) || !Enum.TryParse<Role>(role, true, out var parsedRole))
        {
            context.Fail("The OpenID Connect token must contain a GUID subject, GUID tenant, and an OpsPilot role.");
            return Task.CompletedTask;
        }

        AddOrReplace(identity, ClaimTypes.NameIdentifier, userId.ToString());
        AddOrReplace(identity, "tenant_id", tenantId.ToString());
        AddOrReplace(identity, ClaimTypes.Role, parsedRole.ToString());
        return Task.CompletedTask;
    }

    private static string? ClaimValue(ClaimsIdentity identity, TokenValidatedContext context, string setting, string defaultClaim) =>
        identity.FindFirst(context.HttpContext.RequestServices
            .GetRequiredService<IConfiguration>()[$"Auth:Oidc:{setting}"] ?? defaultClaim)?.Value;

    private static void AddOrReplace(ClaimsIdentity identity, string type, string value)
    {
        foreach (var claim in identity.FindAll(type).ToArray())
            identity.RemoveClaim(claim);
        identity.AddClaim(new Claim(type, value));
    }
}
