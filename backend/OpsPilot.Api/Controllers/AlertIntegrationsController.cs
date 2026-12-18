using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Api.Authorization;
using OpsPilot.Application.Alerting;
using OpsPilot.Domain.Alerting;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Incidents;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Api.Controllers;

/// <summary>
/// Admins manage the alert integrations of their tenant (ADR 0035 decision 3). A key is returned only by create
/// and rotate, and only once; it is stored as a SHA-256 hash.
/// </summary>
[ApiController]
[Route("api/alert-integrations")]
[Authorize(Policy = AuthorizationPolicies.Admin)]
public sealed partial class AlertIntegrationsController(OpsPilotDbContext db, IAuditWriter audit, TimeProvider clock) : ControllerBase
{
    public sealed record AlertIntegrationResponse(
        Guid Id,
        string Name,
        AlertIntegrationFormat Format,
        string KeyPrefix,
        IncidentSeverity DefaultSeverity,
        IncidentEnvironment DefaultEnvironment,
        string ServiceLabel,
        bool Active,
        DateTimeOffset CreatedAtUtc,
        DateTimeOffset? LastUsedAtUtc,
        DateTimeOffset? RevokedAtUtc,
        string IngestPath);

    /// <summary>The key is shown once. Store it in the sender's secret store.</summary>
    public sealed record AlertIntegrationWithKey(AlertIntegrationResponse Integration, string Key);

    public sealed record CreateAlertIntegrationRequest(
        string Name,
        AlertIntegrationFormat Format,
        IncidentSeverity DefaultSeverity,
        IncidentEnvironment DefaultEnvironment,
        string? ServiceLabel);

    public sealed record UpdateAlertIntegrationRequest(
        string? Name,
        IncidentSeverity? DefaultSeverity,
        IncidentEnvironment? DefaultEnvironment,
        string? ServiceLabel,
        bool? Active);

    [HttpGet]
    [ProducesResponseType<IReadOnlyList<AlertIntegrationResponse>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<AlertIntegrationResponse>>> List(CancellationToken cancellationToken)
    {
        var integrations = await db.AlertIntegrations.AsNoTracking().OrderBy(x => x.Name).ToListAsync(cancellationToken);
        return integrations.Select(Map).ToList();
    }

    [HttpPost]
    [ProducesResponseType<AlertIntegrationWithKey>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Create(CreateAlertIntegrationRequest request, CancellationToken cancellationToken)
    {
        if (!TryTenant(out var tenantId, out var userId))
            return NotFound();
        var name = request.Name?.Trim() ?? string.Empty;
        var serviceLabel = string.IsNullOrWhiteSpace(request.ServiceLabel) ? AlertIntegration.DefaultServiceLabel : request.ServiceLabel.Trim();
        if (Validate(name, serviceLabel) is { } invalid)
            return invalid;
        if (!Enum.IsDefined(request.Format) || !Enum.IsDefined(request.DefaultSeverity) || !Enum.IsDefined(request.DefaultEnvironment))
            return Invalid("Format, default severity and default environment must be known values.");
        if (await NameTakenAsync(name, null, cancellationToken))
            return NameConflict();

        var key = AlertIngestionKey.Generate();
        var integration = new AlertIntegration
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Name = name,
            Format = request.Format,
            KeyPrefix = key.Prefix,
            KeyHash = key.Hash,
            DefaultSeverity = request.DefaultSeverity,
            DefaultEnvironment = request.DefaultEnvironment,
            ServiceLabel = serviceLabel,
            Active = true,
            CreatedByUserId = userId,
            CreatedAtUtc = clock.GetUtcNow(),
        };
        db.AlertIntegrations.Add(integration);
        audit.Write(tenantId, AuditActorType.User, ActorId(), "alert_integration.create", "AlertIntegration", integration.Id.ToString(),
            CorrelationId(), new { integration.Name, integration.Format, integration.KeyPrefix });
        if (!await TrySaveAsync(cancellationToken))
            return NameConflict();
        return Created($"/api/alert-integrations/{integration.Id}", new AlertIntegrationWithKey(Map(integration), key.Key));
    }

    [HttpPatch("{id:guid}")]
    [ProducesResponseType<AlertIntegrationResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Update(Guid id, UpdateAlertIntegrationRequest request, CancellationToken cancellationToken)
    {
        if (!TryTenant(out var tenantId, out _))
            return NotFound();
        var integration = await db.AlertIntegrations.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (integration is null)
            return NotFound();

        var name = request.Name?.Trim() ?? integration.Name;
        var serviceLabel = request.ServiceLabel?.Trim() ?? integration.ServiceLabel;
        if (Validate(name, serviceLabel) is { } invalid)
            return invalid;
        if ((request.DefaultSeverity is { } severity && !Enum.IsDefined(severity))
            || (request.DefaultEnvironment is { } environment && !Enum.IsDefined(environment)))
            return Invalid("Default severity and default environment must be known values.");
        if (request.Active == true && integration.IsRevoked)
            return Conflict(new ProblemDetails { Status = 409, Title = "Integration revoked", Detail = "A revoked integration cannot be activated. Create a new one." });
        if (!string.Equals(name, integration.Name, StringComparison.Ordinal) && await NameTakenAsync(name, integration.Id, cancellationToken))
            return NameConflict();

        var before = new { integration.Name, integration.DefaultSeverity, integration.DefaultEnvironment, integration.ServiceLabel, integration.Active };
        integration.Name = name;
        integration.ServiceLabel = serviceLabel;
        integration.DefaultSeverity = request.DefaultSeverity ?? integration.DefaultSeverity;
        integration.DefaultEnvironment = request.DefaultEnvironment ?? integration.DefaultEnvironment;
        integration.Active = request.Active ?? integration.Active;
        audit.Write(tenantId, AuditActorType.User, ActorId(), "alert_integration.update", "AlertIntegration", integration.Id.ToString(),
            CorrelationId(), new
            {
                before,
                after = new { integration.Name, integration.DefaultSeverity, integration.DefaultEnvironment, integration.ServiceLabel, integration.Active },
            });
        if (!await TrySaveAsync(cancellationToken))
            return NameConflict();
        return Ok(Map(integration));
    }

    /// <summary>Issues a new key; the old one stops working at once.</summary>
    [HttpPost("{id:guid}/rotate")]
    [ProducesResponseType<AlertIntegrationWithKey>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Rotate(Guid id, CancellationToken cancellationToken)
    {
        if (!TryTenant(out var tenantId, out _))
            return NotFound();
        var integration = await db.AlertIntegrations.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (integration is null)
            return NotFound();
        if (integration.IsRevoked)
            return Conflict(new ProblemDetails { Status = 409, Title = "Integration revoked", Detail = "A revoked integration has no key to rotate." });

        var key = AlertIngestionKey.Generate();
        var previousPrefix = integration.KeyPrefix;
        integration.KeyPrefix = key.Prefix;
        integration.KeyHash = key.Hash;
        audit.Write(tenantId, AuditActorType.User, ActorId(), "alert_integration.rotate", "AlertIntegration", integration.Id.ToString(),
            CorrelationId(), new { previousPrefix, integration.KeyPrefix });
        await db.SaveChangesAsync(cancellationToken);
        return Ok(new AlertIntegrationWithKey(Map(integration), key.Key));
    }

    /// <summary>Revokes the integration: its key gets 401 from now on. Its incidents and alerts are kept.</summary>
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Revoke(Guid id, CancellationToken cancellationToken)
    {
        if (!TryTenant(out var tenantId, out _))
            return NotFound();
        var integration = await db.AlertIntegrations.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (integration is null)
            return NotFound();
        if (!integration.IsRevoked)
        {
            integration.Active = false;
            integration.RevokedAtUtc = clock.GetUtcNow();
            audit.Write(tenantId, AuditActorType.User, ActorId(), "alert_integration.revoke", "AlertIntegration", integration.Id.ToString(),
                CorrelationId(), new { integration.Name, integration.KeyPrefix });
            await db.SaveChangesAsync(cancellationToken);
        }
        return NoContent();
    }

    public static string IngestPathFor(AlertIntegrationFormat format) =>
        format == AlertIntegrationFormat.Alertmanager ? "/ingest/v1/alerts/alertmanager" : "/ingest/v1/alerts/generic";

    private static AlertIntegrationResponse Map(AlertIntegration x) => new(
        x.Id, x.Name, x.Format, x.KeyPrefix, x.DefaultSeverity, x.DefaultEnvironment, x.ServiceLabel, x.Active,
        x.CreatedAtUtc, x.LastUsedAtUtc, x.RevokedAtUtc, IngestPathFor(x.Format));

    private ObjectResult? Validate(string name, string serviceLabel)
    {
        if (name.Length == 0 || name.Length > AlertIntegration.MaxNameLength)
            return Invalid($"The name is required and at most {AlertIntegration.MaxNameLength} characters.");
        if (!ServiceLabelRegex().IsMatch(serviceLabel))
            return Invalid("The service label must be a label name: letters, digits and underscores, not starting with a digit, at most 100 characters.");
        return null;
    }

    private Task<bool> NameTakenAsync(string name, Guid? except, CancellationToken cancellationToken)
    {
        var lowered = name.ToLowerInvariant();
        return db.AlertIntegrations.AnyAsync(x => x.Name.ToLower() == lowered && x.Id != except, cancellationToken);
    }

    /// <summary>The case-insensitive unique index decides a race between two creates with the same name.</summary>
    private async Task<bool> TrySaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException exception) when (OpsPilotDatabase.IsUniqueViolation(exception))
        {
            return false;
        }
    }

    private ObjectResult Invalid(string detail) =>
        BadRequest(new ProblemDetails { Status = 400, Title = "Validation failed", Detail = detail });

    private ObjectResult NameConflict() =>
        Conflict(new ProblemDetails { Status = 409, Title = "Name taken", Detail = "An alert integration with this name already exists." });

    private bool TryTenant(out Guid tenantId, out Guid userId)
    {
        userId = Guid.Empty;
        return Guid.TryParse(User.FindFirstValue("tenant_id"), out tenantId)
               && Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out userId);
    }

    private string ActorId() => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown";

    private string CorrelationId() => Request.Headers.TryGetValue("X-Correlation-Id", out var value) ? value.ToString() : HttpContext.TraceIdentifier;

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,99}$")]
    private static partial Regex ServiceLabelRegex();
}
