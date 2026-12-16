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
    SimulationScenarios scenarios,
    TimeProvider timeProvider,
    IWebHostEnvironment environment,
    IConfiguration configuration) : ControllerBase
{
    public sealed record ResetResponse(string Scenario, IReadOnlyList<SimulationStateResponse> Services);

    /// <summary>
    /// Restores a scenario's state for the caller's tenant, anchored five minutes before now. <paramref name="scenario"/>
    /// picks one of the embedded scenarios (default: the payment demo scenario); the Phase 6 agent evaluation uses it.
    /// </summary>
    [HttpPost("reset")]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    [ProducesResponseType<ResetResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Reset([FromQuery] string? scenario, CancellationToken cancellationToken)
    {
        // Gated like api/dev/sign-in: absent outside Development.
        if (!environment.IsDevelopment() || !configuration.GetValue<bool>("DevAuth:Enabled"))
            return NotFound();
        if (!Guid.TryParse(User.FindFirstValue("tenant_id"), out var tenantId))
            return Unauthorized();

        var engine = scenario is null ? scenarios.Default : scenarios.Find(scenario);
        if (engine is null)
            return Problem(statusCode: 400, title: "Unknown scenario.",
                detail: $"Known scenarios: {string.Join(", ", scenarios.Ids)}.");
        var definition = engine.Scenario;
        var now = timeProvider.GetUtcNow();
        var existing = await db.ServiceStates.ToDictionaryAsync(x => x.ServiceKey, StringComparer.Ordinal, cancellationToken);
        var states = new List<ServiceState>();
        foreach (var service in definition.Services)
        {
            if (existing.TryGetValue(service.Key, out var state))
            {
                definition.ApplyInitialState(state, service, now);
            }
            else
            {
                state = new ServiceState { Id = Guid.CreateVersion7(), TenantId = tenantId, ServiceKey = service.Key };
                definition.ApplyInitialState(state, service, now);
                db.ServiceStates.Add(state);
            }
            states.Add(state);
        }

        audit.Write(tenantId, AuditActorType.User, User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown",
            "simulation.reset", "Simulation", definition.Id, InvestigationHttp.CorrelationId(HttpContext), new { scenario = definition.Id });
        await db.SaveChangesAsync(cancellationToken);
        return Ok(new ResetResponse(definition.Id, states.Select(InvestigationMapper.ToResponse).ToList()));
    }
}
