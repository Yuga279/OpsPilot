using System.Data;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Api.Authorization;
using OpsPilot.Application.Alerting;
using OpsPilot.Domain.Alerting;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Remediation;
using OpsPilot.Application.Remediation;
using OpsPilot.Domain.Investigations;
using OpsPilot.Domain.Tenancy;
using OpsPilot.Infrastructure.Incidents;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Api.Controllers;

[ApiController]
[Route("api/incidents")]
[Authorize]
public sealed class IncidentsController(OpsPilotDbContext db, IAuditWriter audit, IncidentCreator creator) : ControllerBase
{
    public sealed record IncidentAlertResponse(
        Guid Id,
        string Fingerprint,
        string AlertName,
        AlertStatus Status,
        IReadOnlyDictionary<string, string> Labels,
        IReadOnlyDictionary<string, string> Annotations,
        string? GeneratorUrl,
        DateTimeOffset StartsAtUtc,
        DateTimeOffset? EndsAtUtc,
        DateTimeOffset FirstSeenAtUtc,
        DateTimeOffset LastSeenAtUtc);

    /// <summary><c>AllCleared</c> is true when the incident has alerts and none is firing (ADR 0035 decision 5).</summary>
    public sealed record IncidentAlertList(IReadOnlyList<IncidentAlertResponse> Items, bool AllCleared);

    public sealed record CreateIncidentRequest(
        string Title,
        string? Description,
        IncidentSeverity Severity,
        IncidentEnvironment Environment,
        Guid? ServiceId,
        Guid? AssigneeId);

    public sealed record IncidentResponse(
        Guid Id,
        string Number,
        string Title,
        string? Description,
        IncidentSeverity Severity,
        IncidentEnvironment Environment,
        IncidentSource Source,
        IncidentStatus Status,
        Guid? ServiceId,
        string? ServiceName,
        Guid? AssigneeId,
        string? AssigneeName,
        bool ManualResolution,
        DateTimeOffset? ResolvedAtUtc,
        DateTimeOffset CreatedAtUtc,
        DateTimeOffset UpdatedAtUtc,
        IReadOnlyList<IncidentStatus> ManualTransitions);

    public sealed record IncidentEventPage(IReadOnlyList<IncidentEvent> Items, int Page, int PageSize, int Total);

    public sealed record IncidentListResponse(IReadOnlyList<IncidentResponse> Items, int Page, int PageSize, int Total);

    [HttpPost]
    [Authorize(Policy = AuthorizationPolicies.Engineer)]
    [ProducesResponseType<IncidentResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Create(CreateIncidentRequest request, CancellationToken cancellationToken)
    {
        var tenantId = TenantId();
        if (!tenantId.HasValue)
            return NotFound();
        try
        {
            Incident.ValidateText(request.Title, request.Description);
        }
        catch (InvalidOperationException exception)
        {
            return BadRequest(new ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Title = "Validation failed",
                Detail = exception.Message
            });
        }

        if (request.ServiceId.HasValue && !await db.IncidentServices.AnyAsync(
                x => x.Id == request.ServiceId.Value && x.TenantId == tenantId.Value, cancellationToken))
            return BadRequest(new ProblemDetails { Status = 400, Title = "Validation failed", Detail = "The selected service is invalid." });
        if (request.AssigneeId.HasValue)
        {
            var assignee = await db.Users.SingleOrDefaultAsync(
                x => x.Id == request.AssigneeId.Value && x.TenantId == tenantId.Value, cancellationToken);
            if (assignee is null || !assignee.Active || assignee.Role == Role.Viewer)
                return BadRequest(new ProblemDetails { Status = 400, Title = "Validation failed", Detail = "The assignee must be an active Engineer or higher." });
        }

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await ValidateReferences(tenantId.Value, request.ServiceId, request.AssigneeId, cancellationToken);

        var incident = await creator.AddAsync(
            tenantId.Value,
            new NewIncident(request.Title, request.Description, request.Severity, request.Environment,
                IncidentSource.Manual, request.ServiceId, request.AssigneeId),
            new IncidentActor(AuditActorType.User, ActorId()),
            CorrelationId(),
            cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        Response.Headers.ETag = ETag(incident.RowVersion);
        return Created($"/api/incidents/{incident.Id}", await Map(incident, cancellationToken));
    }

    [HttpGet]
    [Authorize(Policy = AuthorizationPolicies.Viewer)]
    [ProducesResponseType<IncidentListResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IncidentListResponse>> List(
        [FromQuery] IncidentStatus? status,
        [FromQuery] IncidentSeverity? severity,
        [FromQuery] Guid? service,
        [FromQuery] IncidentEnvironment? environment,
        [FromQuery] Guid? assignee,
        [FromQuery] string? search,
        [FromQuery] string sort = "created",
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] IncidentSource? source = null,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var query = db.Incidents.Include(x => x.Service).Include(x => x.Assignee).AsQueryable();
        if (status.HasValue) query = query.Where(x => x.Status == status.Value);
        if (severity.HasValue) query = query.Where(x => x.Severity == severity.Value);
        if (service.HasValue) query = query.Where(x => x.ServiceId == service.Value);
        if (environment.HasValue) query = query.Where(x => x.Environment == environment.Value);
        if (assignee.HasValue) query = query.Where(x => x.AssigneeId == assignee.Value);
        if (source.HasValue) query = query.Where(x => x.Source == source.Value);
        if (!string.IsNullOrWhiteSpace(search))
        {
            // Case-insensitive (ADR 0032 row 6). PostgreSQL compares text case-sensitively, so both sides are
            // lowercased; Contains becomes strpos(), so % and _ in the term match literally.
            var term = search.Trim().ToLowerInvariant();
            query = query.Where(x => x.Title.ToLower().Contains(term) || x.Number.ToLower().Contains(term));
        }

        var total = await query.CountAsync(cancellationToken);
        query = sort.ToLowerInvariant() switch
        {
            "updated" => query.OrderByDescending(x => x.UpdatedAtUtc),
            "severity" => query.OrderBy(x => x.Severity).ThenByDescending(x => x.CreatedAtUtc),
            _ => query.OrderByDescending(x => x.CreatedAtUtc)
        };
        var items = await query.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken);
        var responses = new List<IncidentResponse>(items.Count);
        foreach (var item in items)
            responses.Add(await Map(item, cancellationToken));
        return new IncidentListResponse(responses, page, pageSize, total);
    }

    [HttpGet("{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.Viewer)]
    [ProducesResponseType<IncidentResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        var incident = await db.Incidents.Include(x => x.Service).Include(x => x.Assignee)
            .SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (incident is null) return NotFound();
        Response.Headers.ETag = ETag(incident.RowVersion);
        return Ok(await Map(incident, cancellationToken));
    }

    [HttpPatch("{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.Engineer)]
    [ProducesResponseType<IncidentResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status428PreconditionRequired)]
    public async Task<IActionResult> Patch(Guid id, [FromBody] JsonElement patch, CancellationToken cancellationToken)
    {
        if (patch.ValueKind != JsonValueKind.Object)
            return BadRequest();
        if (!Request.Headers.TryGetValue("If-Match", out var ifMatch) || string.IsNullOrWhiteSpace(ifMatch))
            return StatusCode(428);

        var incident = await db.Incidents.Include(x => x.Service).Include(x => x.Assignee)
            .SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (incident is null) return NotFound();
        if (!string.Equals(ifMatch.ToString().Trim(' ', '"'), ETagValue(incident.RowVersion), StringComparison.Ordinal))
            return StatusCode(412);

        var tenantId = TenantId();
        if (!tenantId.HasValue) return NotFound();
        var changed = false;
        var manualResolution = false;

        foreach (var property in patch.EnumerateObject())
        {
            switch (property.Name.ToLowerInvariant())
            {
                case "title":
                    if (property.Value.ValueKind == JsonValueKind.Null)
                        return BadRequest();
                    var title = property.Value.GetString()?.Trim();
                    try
                    {
                        Incident.ValidateText(title ?? string.Empty, incident.Description);
                    }
                    catch (InvalidOperationException exception)
                    {
                        return BadRequest(new ProblemDetails { Status = 400, Title = "Validation failed", Detail = exception.Message });
                    }
                    AddFieldEvent(incident, "Title", incident.Title, title);
                    incident.Title = title!;
                    changed = true;
                    break;
                case "description":
                    if (property.Value.ValueKind is JsonValueKind.Null)
                    {
                        AddFieldEvent(incident, "Description", incident.Description, null);
                        incident.Description = null;
                    }
                    else
                    {
                        var value = property.Value.GetString();
                        try
                        {
                            Incident.ValidateText(incident.Title, value);
                        }
                        catch (InvalidOperationException exception)
                        {
                            return BadRequest(new ProblemDetails { Status = 400, Title = "Validation failed", Detail = exception.Message });
                        }
                        AddFieldEvent(incident, "Description", incident.Description, value);
                        incident.Description = value;
                    }
                    changed = true;
                    break;
                case "severity":
                    if (!TryParseEnum<IncidentSeverity>(property.Value, out var severity))
                        return BadRequest();
                    AddFieldEvent(incident, "Severity", incident.Severity.ToString(), severity.ToString());
                    incident.Severity = severity;
                    changed = true;
                    break;
                case "environment":
                    if (!TryParseEnum<IncidentEnvironment>(property.Value, out var environment))
                        return BadRequest();
                    // The risk level and action hash are bound to the environment (ADR 0025), so it cannot change
                    // while a remediation plan is open or running.
                    if (environment != incident.Environment && await HasRemediationInProgress(incident, cancellationToken))
                        return RemediationHttp.Problem(this, 409, "remediation-in-progress",
                            "The environment cannot change while a remediation is awaiting approval or running.");
                    AddFieldEvent(incident, "Environment", incident.Environment.ToString(), environment.ToString());
                    incident.Environment = environment;
                    changed = true;
                    break;
                case "status":
                    if (!TryParseEnum<IncidentStatus>(property.Value, out var status))
                        return BadRequest();
                    var note = GetStatusNote(patch);
                    if (!incident.TryGetManualTransition(status, await HasActiveInvestigation(incident, cancellationToken), note, out var reason))
                        return StatusCode(409, ProblemDetailsFor("invalid-transition", reason!));
                    var oldStatus = incident.Status;
                    incident.Status = status;
                    if (status == IncidentStatus.Resolved)
                    {
                        incident.ResolutionNote = note;
                        incident.ManualResolution = true;
                        incident.ResolvedAtUtc = DateTimeOffset.UtcNow;
                        manualResolution = true;
                    }
                    if (incident.Status == IncidentStatus.Triaging && oldStatus == IncidentStatus.Resolved)
                    {
                        incident.ResolutionNote = note;
                        incident.ManualResolution = false;
                        incident.ResolvedAtUtc = null;
                    }
                    db.IncidentEvents.Add(NewEvent(incident, tenantId.Value, oldStatus == IncidentStatus.Resolved
                        ? IncidentEventType.Reopened : IncidentEventType.StatusChanged,
                        ActorId(), null, oldStatus.ToString(), incident.Status.ToString()));
                    changed = true;
                    break;
                case "resolutionnote":
                    if (property.Value.ValueKind != JsonValueKind.Null)
                        incident.ResolutionNote = property.Value.GetString();
                    changed = true;
                    break;
                case "assignee":
                    Guid? assigneeId = property.Value.ValueKind == JsonValueKind.Null ? null : property.Value.GetGuid();
                    if (assigneeId.HasValue)
                    {
                        try
                        {
                            await ValidateAssignee(tenantId.Value, assigneeId.Value, cancellationToken);
                        }
                        catch (InvalidOperationException exception)
                        {
                            return BadRequest(new ProblemDetails { Status = 400, Title = "Validation failed", Detail = exception.Message });
                        }
                    }
                    AddFieldEvent(incident, "Assignee", incident.AssigneeId?.ToString(), assigneeId?.ToString());
                    incident.AssigneeId = assigneeId;
                    changed = true;
                    break;
                case "service":
                    Guid? serviceId = property.Value.ValueKind == JsonValueKind.Null ? null : property.Value.GetGuid();
                    if (serviceId.HasValue)
                    {
                        try
                        {
                            await ValidateService(tenantId.Value, serviceId.Value, cancellationToken);
                        }
                        catch (InvalidOperationException exception)
                        {
                            return BadRequest(new ProblemDetails { Status = 400, Title = "Validation failed", Detail = exception.Message });
                        }
                    }
                    AddFieldEvent(incident, "Service", incident.ServiceId?.ToString(), serviceId?.ToString());
                    incident.ServiceId = serviceId;
                    changed = true;
                    break;
                default:
                    return BadRequest();
            }
        }

        if (changed)
        {
            audit.Write(tenantId.Value, AuditActorType.User, ActorId(), "incident.update",
                "Incident", incident.Id.ToString(), CorrelationId(), new { incident.Status });
            if (manualResolution)
            {
                // ADR 0028: a manual resolution also produces a report.
                var version = (await db.IncidentReports.Where(x => x.IncidentId == incident.Id).MaxAsync(x => (int?)x.Version, cancellationToken) ?? 0) + 1;
                var (report, reportMessage) = RemediationLifecycle.QueueReport(tenantId.Value, incident.Id, version, ReportTrigger.ManualResolution, CorrelationId());
                db.IncidentReports.Add(report);
                db.OutboxMessages.Add(reportMessage);
                audit.Write(tenantId.Value, AuditActorType.User, ActorId(), "report.requested", "IncidentReport", report.Id.ToString(), CorrelationId(),
                    new { incidentId = incident.Id, report.Version, trigger = report.Trigger.ToString() });
            }
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException exception) when (exception is DbUpdateConcurrencyException || InvestigationHttp.IsUniqueViolation(exception))
            {
                // Another writer (for example the verification worker resolving the incident and queueing its report)
                // saved first; nothing of this update was stored. Same answer as a stale If-Match.
                return StatusCode(412);
            }
        }

        Response.Headers.ETag = ETag(incident.RowVersion);
        return Ok(await Map(incident, cancellationToken));
    }

    [HttpGet("{id:guid}/events")]
    [Authorize(Policy = AuthorizationPolicies.Viewer)]
    [ProducesResponseType<IncidentEventPage>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Events(Guid id, [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken cancellationToken = default)
    {
        if (!await db.Incidents.AnyAsync(x => x.Id == id, cancellationToken))
            return NotFound();
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var query = db.IncidentEvents.Where(x => x.IncidentId == id).OrderByDescending(x => x.OccurredAtUtc);
        var total = await query.CountAsync(cancellationToken);
        var items = await query.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken);
        return Ok(new IncidentEventPage(items, page, pageSize, total));
    }

    [HttpGet("{id:guid}/alerts")]
    [Authorize(Policy = AuthorizationPolicies.Viewer)]
    [ProducesResponseType<IncidentAlertList>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Alerts(Guid id, CancellationToken cancellationToken)
    {
        if (!await db.Incidents.AnyAsync(x => x.Id == id, cancellationToken))
            return NotFound();
        var alerts = await db.Alerts.Where(x => x.IncidentId == id)
            .OrderBy(x => x.StartsAtUtc).ThenBy(x => x.Fingerprint)
            .ToListAsync(cancellationToken);
        var items = alerts.Select(x => new IncidentAlertResponse(
            x.Id, x.Fingerprint, x.AlertName, x.Status,
            AlertIncidentMapping.ReadJson(x.LabelsJson), AlertIncidentMapping.ReadJson(x.AnnotationsJson),
            x.GeneratorUrl, x.StartsAtUtc, x.EndsAtUtc, x.FirstSeenAtUtc, x.LastSeenAtUtc)).ToList();
        return Ok(new IncidentAlertList(items, items.Count > 0 && items.All(x => x.Status == AlertStatus.Resolved)));
    }

    private void AddFieldEvent(Incident incident, string field, string? from, string? to)
    {
        db.IncidentEvents.Add(NewEvent(incident, incident.TenantId, IncidentEventType.FieldChanged,
            ActorId(), field, from, to));
    }

    private static IncidentEvent NewEvent(
        Incident incident,
        Guid tenantId,
        IncidentEventType type,
        string actorId,
        string? fieldName,
        string? from,
        string? to)
    {
        return new IncidentEvent
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            IncidentId = incident.Id,
            Type = type,
            ActorId = actorId,
            FieldName = fieldName,
            FromValue = from,
            ToValue = to
        };
    }

    private async Task ValidateReferences(Guid tenantId, Guid? serviceId, Guid? assigneeId, CancellationToken cancellationToken)
    {
        if (serviceId.HasValue) await ValidateService(tenantId, serviceId.Value, cancellationToken);
        if (assigneeId.HasValue) await ValidateAssignee(tenantId, assigneeId.Value, cancellationToken);
    }

    private async Task ValidateService(Guid tenantId, Guid serviceId, CancellationToken cancellationToken)
    {
        if (!await db.IncidentServices.AnyAsync(x => x.Id == serviceId && x.TenantId == tenantId, cancellationToken))
            throw new InvalidOperationException("The selected service is invalid.");
    }

    private async Task ValidateAssignee(Guid tenantId, Guid assigneeId, CancellationToken cancellationToken)
    {
        var assignee = await db.Users.SingleOrDefaultAsync(x => x.Id == assigneeId && x.TenantId == tenantId, cancellationToken);
        if (assignee is null || !assignee.Active || assignee.Role is Role.Viewer)
            throw new InvalidOperationException("The assignee must be an active Engineer or higher.");
    }

    private async Task<IncidentResponse> Map(Incident incident, CancellationToken cancellationToken)
    {
        if (incident.Service is null && incident.ServiceId.HasValue)
            incident.Service = await db.IncidentServices.SingleOrDefaultAsync(x => x.Id == incident.ServiceId.Value, cancellationToken);
        if (incident.Assignee is null && incident.AssigneeId.HasValue)
            incident.Assignee = await db.Users.SingleOrDefaultAsync(x => x.Id == incident.AssigneeId.Value, cancellationToken);

        var hasActiveInvestigation = await HasActiveInvestigation(incident, cancellationToken);
        var manual = new List<IncidentStatus>();
        foreach (var status in Enum.GetValues<IncidentStatus>())
        {
            if (incident.TryGetManualTransition(status, hasActiveInvestigation, status == IncidentStatus.Resolved ? "required" : null, out _))
                manual.Add(status);
        }

        return new IncidentResponse(
            incident.Id, incident.Number, incident.Title, incident.Description, incident.Severity,
            incident.Environment, incident.Source, incident.Status, incident.ServiceId,
            incident.Service?.Name, incident.AssigneeId, incident.Assignee?.DisplayName,
            incident.ManualResolution, incident.ResolvedAtUtc, incident.CreatedAtUtc, incident.UpdatedAtUtc, manual);
    }

    // Only an Investigating incident's manual transitions depend on a running investigation.
    private async Task<bool> HasActiveInvestigation(Incident incident, CancellationToken cancellationToken) =>
        incident.Status == IncidentStatus.Investigating
        && await db.InvestigationTasks.AnyAsync(
            x => x.IncidentId == incident.Id && x.Status <= InvestigationTaskStatus.Running, cancellationToken);

    private async Task<bool> HasRemediationInProgress(Incident incident, CancellationToken cancellationToken) =>
        incident.Status is IncidentStatus.AwaitingApproval or IncidentStatus.Remediating or IncidentStatus.Verifying
        || await db.RemediationPlans.AnyAsync(
            x => x.IncidentId == incident.Id
                 && (x.Status == RemediationPlanStatus.Requested || x.Status == RemediationPlanStatus.Proposed
                     || x.Status == RemediationPlanStatus.Approved || x.Status == RemediationPlanStatus.Executing),
            cancellationToken);

    private Guid? TenantId()
    {
        var value = User.FindFirstValue("tenant_id");
        return Guid.TryParse(value, out var id) ? id : null;
    }

    private string ActorId() => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown";
    private string CorrelationId() => Request.Headers.TryGetValue("X-Correlation-Id", out var value) ? value.ToString() : HttpContext.TraceIdentifier;
    private static string? GetStatusNote(JsonElement patch)
    {
        if (patch.TryGetProperty("resolutionNote", out var resolutionNote) &&
            resolutionNote.ValueKind != JsonValueKind.Null)
            return resolutionNote.GetString();
        if (patch.TryGetProperty("reopenReason", out var reopenReason) &&
            reopenReason.ValueKind != JsonValueKind.Null)
            return reopenReason.GetString();
        return null;
    }
    private static bool TryParseEnum<TEnum>(JsonElement value, out TEnum parsed) where TEnum : struct, Enum
    {
        parsed = default;
        if (value.ValueKind == JsonValueKind.String)
            return Enum.TryParse(value.GetString(), ignoreCase: true, out parsed);
        if (value.ValueKind == JsonValueKind.Number)
            return value.TryGetInt32(out var number) &&
                   Enum.IsDefined(typeof(TEnum), number) &&
                   Enum.TryParse(number.ToString(), out parsed);
        return false;
    }
    // The ETag is the row's PostgreSQL xmin (ADR 0032 row 5). Clients treat it as an opaque string.
    private static string ETag(uint rowVersion) => $"\"{ETagValue(rowVersion)}\"";
    private static string ETagValue(uint rowVersion) => rowVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
    private static ProblemDetails ProblemDetailsFor(string type, string detail) => new()
    {
        Status = StatusCodes.Status409Conflict,
        Title = "Incident transition rejected",
        Detail = detail,
        Type = $"https://opspilot.local/problems/{type}"
    };
}
