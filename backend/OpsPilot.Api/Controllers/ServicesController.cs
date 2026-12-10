using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Api.Authorization;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Api.Controllers;

[ApiController]
[Route("api/services")]
[Authorize]
public sealed class ServicesController(OpsPilotDbContext db) : ControllerBase
{
    public sealed record ServiceResponse(Guid Id, string Key, string Name, string? Description);

    [HttpGet]
    [Authorize(Policy = AuthorizationPolicies.Viewer)]
    public async Task<ActionResult<IReadOnlyList<ServiceResponse>>> List(CancellationToken cancellationToken)
    {
        var services = await db.IncidentServices
            .AsNoTracking()
            .OrderBy(x => x.Name)
            .Select(x => new ServiceResponse(x.Id, x.Key, x.Name, x.Description))
            .ToListAsync(cancellationToken);
        return services;
    }
}
