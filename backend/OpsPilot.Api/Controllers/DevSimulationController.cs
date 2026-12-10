using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Api.Authorization;
using OpsPilot.Application.Investigations;
using OpsPilot.Application.Simulation;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Simulation;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Api.Controllers;

/// <summary>Development-only helpers for the simulation (contract section 5).</summary>
[ApiController]
[Route("api/dev/simulation")]
[Authorize]
public sealed class DevSimulationController(
    OpsPilotDbContext db,
    IAuditWriter audit,
    SimulationEngine engine,
    TimeProvider timeProvider,
    IWebHostEnvironment environment,
    IConfiguration configuration) : ControllerBase
{
    public sealed record ResetResponse(string Scenario, IReadOnlyList<SimulationStateResponse> Services);

    /// <summary>Restores the scenario state for the caller's tenant, anchored five minutes before now.</summary>
    [HttpPost("reset")]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    public async Task<IActionResult> Reset(CancellationToken cancellationToken)
    {
        // Gated like api/dev/sign-in: absent outside Development.
        if (!environment.IsDevelopment() || !configuration.GetValue<bool>("DevAuth:Enabled"))
            return NotFound();
        if (!Guid.TryParse(User.FindFirstValue("tenant_id"), out var tenantId))
            return Unauthorized();

        var scenario = engine.Scenario;
        var now = timeProvider.GetUtcNow();
        var existing = await db.ServiceStates.ToDictionaryAsync(x => x.ServiceKey, StringComparer.Ordinal, cancellationToken);
        var states = new List<ServiceState>();
        foreach (var service in scenario.Services)
        {
            if (existing.TryGetValue(service.Key, out var state))
            {
                scenario.ApplyInitialState(state, service, now);
            }
            else
            {
                state = new ServiceState { Id = Guid.CreateVersion7(), TenantId = tenantId, ServiceKey = service.Key };
                scenario.ApplyInitialState(state, service, now);
                db.ServiceStates.Add(state);
            }
            states.Add(state);
        }

        audit.Write(tenantId, AuditActorType.User, User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown",
            "simulation.reset", "Simulation", scenario.Id, InvestigationHttp.CorrelationId(HttpContext), new { scenario = scenario.Id });
        await db.SaveChangesAsync(cancellationToken);
        return Ok(new ResetResponse(scenario.Id, states.Select(InvestigationMapper.ToResponse).ToList()));
    }
}
