using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Api.Authorization;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Tenancy;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Api.Controllers;

[ApiController]
[Route("api/users")]
[Authorize]
public sealed class UsersController(OpsPilotDbContext db, IAuditWriter audit) : ControllerBase
{
    public sealed record UserResponse(Guid Id, string DisplayName, string Email, string Role, bool Active);
    public sealed record CreateUserRequest(string DisplayName, string Email, Role Role);
    public sealed record UpdateUserRequest(Role? Role, bool? Active);

    [HttpGet]
    [Authorize(Policy = AuthorizationPolicies.Viewer)]
    public async Task<ActionResult<ActionSnapshotResponse>> Get(CancellationToken cancellationToken)
    {
        var users = await db.Users
            .AsNoTracking()
            .OrderBy(x => x.DisplayName)
            .Select(x => new UserResponse(x.Id, x.DisplayName, x.Email, x.Role.ToString(), x.Active))
            .ToListAsync(cancellationToken);
        return new ActionSnapshotResponse(users);
    }

    [HttpPost]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    [ProducesResponseType<UserResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UserResponse>> Create(CreateUserRequest request, CancellationToken cancellationToken)
    {
        var tenantId = TenantId();
        if (!tenantId.HasValue)
            return NotFound();
        var user = new User
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId.Value,
            DisplayName = request.DisplayName.Trim(),
            Email = request.Email.Trim().ToLowerInvariant(),
            Role = request.Role,
            Active = true
        };
        db.Users.Add(user);
        audit.Write(tenantId.Value, AuditActorType.User, ActorId(), "user.create",
            "User", user.Id.ToString(), CorrelationId(), new { user.Role, user.Active });
        await db.SaveChangesAsync(cancellationToken);
        return Created($"/api/users/{user.Id}", new UserResponse(user.Id, user.DisplayName, user.Email, user.Role.ToString(), user.Active));
    }

    [HttpPatch("{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    [ProducesResponseType<UserResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UserResponse>> Update(Guid id, UpdateUserRequest request, CancellationToken cancellationToken)
    {
        var tenantId = TenantId();
        if (!tenantId.HasValue)
            return NotFound();
        var user = await db.Users.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (user is null)
            return NotFound();
        var originalRole = user.Role;
        var originalActive = user.Active;
        if (request.Role.HasValue)
            user.Role = request.Role.Value;
        if (request.Active.HasValue)
            user.Active = request.Active.Value;
        audit.Write(tenantId.Value, AuditActorType.User, ActorId(), "user.update",
            "User", user.Id.ToString(), CorrelationId(),
            new { originalRole, originalActive, role = user.Role, active = user.Active });
        await db.SaveChangesAsync(cancellationToken);
        return new UserResponse(user.Id, user.DisplayName, user.Email, user.Role.ToString(), user.Active);
    }

    public sealed record ActionSnapshotResponse(IReadOnlyList<UserResponse> Users);

    private Guid? TenantId()
    {
        var value = User.FindFirstValue("tenant_id");
        return Guid.TryParse(value, out var id) ? id : null;
    }

    private string ActorId() => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown";
    private string CorrelationId() => Request.Headers.TryGetValue("X-Correlation-Id", out var value) ? value.ToString() : HttpContext.TraceIdentifier;
}
