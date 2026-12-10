using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Tenancy;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Api.Controllers;

[ApiController]
[Route("api")]
public sealed class AuthController(OpsPilotDbContext db, IAuditWriter audit, IWebHostEnvironment environment, IConfiguration configuration) : ControllerBase
{
    public sealed record SignInRequest(Guid UserId);
    public sealed record MeResponse(Guid UserId, Guid TenantId, string DisplayName, string Email, string Role);

    [AllowAnonymous]
    [HttpPost("dev/sign-in")]
    public async Task<IActionResult> SignIn(SignInRequest request, CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment() || !configuration.GetValue<bool>("DevAuth:Enabled"))
            return NotFound();

        var user = await db.Users.IgnoreQueryFilters()
            .Include(x => x.Tenant)
            .SingleOrDefaultAsync(x => x.Id == request.UserId && x.Active, cancellationToken);
        if (user is null)
            return NotFound();

        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim(ClaimTypes.Name, user.DisplayName),
            new Claim(ClaimTypes.Email, user.Email),
            new Claim(ClaimTypes.Role, user.Role.ToString()),
            new Claim("tenant_id", user.TenantId.ToString())
        };
        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        await HttpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity),
            new AuthenticationProperties { IsPersistent = false });

        audit.Write(user.TenantId, AuditActorType.User, user.Id.ToString(),
            "auth.sign-in", "User", user.Id.ToString(), GetCorrelationId(), new { });
        await db.SaveChangesAsync(cancellationToken);
        return Ok(new MeResponse(user.Id, user.TenantId, user.DisplayName, user.Email, user.Role.ToString()));
    }

    [Authorize]
    [HttpPost("auth/sign-out")]
    public async Task<IActionResult> SignOut(CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var tenantId = ParseTenantId();
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        if (tenantId is Guid tenant)
        {
            audit.Write(tenant, AuditActorType.User, userId ?? "unknown",
                "auth.sign-out", "User", userId ?? "unknown", GetCorrelationId(), new { });
            await db.SaveChangesAsync(cancellationToken);
        }
        return NoContent();
    }

    [Authorize]
    [HttpGet("me")]
    public async Task<ActionResult<MeResponse>> Me(CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(userId, out var id))
            return Unauthorized();
        var user = await db.Users.Include(x => x.Tenant)
            .SingleOrDefaultAsync(x => x.Id == id && x.Active, cancellationToken);
        if (user is null)
            return Unauthorized();
        return new MeResponse(user.Id, user.TenantId, user.DisplayName, user.Email, user.Role.ToString());
    }

    private Guid? ParseTenantId()
    {
        var value = User.FindFirstValue("tenant_id");
        return Guid.TryParse(value, out var id) ? id : null;
    }

    private string GetCorrelationId()
    {
        return Request.Headers.TryGetValue("X-Correlation-Id", out var value)
            ? value.ToString()
            : HttpContext.TraceIdentifier;
    }
}
