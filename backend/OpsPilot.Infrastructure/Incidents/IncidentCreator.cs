using Microsoft.EntityFrameworkCore;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Incidents;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Infrastructure.Incidents;

public sealed record NewIncident(
    string Title,
    string? Description,
    IncidentSeverity Severity,
    IncidentEnvironment Environment,
    IncidentSource Source,
    Guid? ServiceId,
    Guid? AssigneeId);

/// <summary>Who creates the incident: a signed-in user, or a service such as an alert integration (ADR 0035).</summary>
public sealed record IncidentActor(AuditActorType Type, string Id);

/// <summary>
/// The one path that creates incidents, for manual and alert-created incidents alike (ADR 0021, ADR 0035): it
/// allocates the per-tenant number and records the Created event and the audit record. It runs inside the
/// caller's serializable transaction and does not save, so the caller can add more changes to the same commit.
/// The caller validates text and references first.
/// </summary>
public sealed class IncidentCreator(OpsPilotDbContext db, IAuditWriter audit)
{
    public async Task<Incident> AddAsync(Guid tenantId, NewIncident request, IncidentActor actor, string correlationId, CancellationToken cancellationToken)
    {
        Incident.ValidateText(request.Title, request.Description);

        var counter = await db.TenantIncidentCounters
            .SingleOrDefaultAsync(x => x.TenantId == tenantId, cancellationToken);
        if (counter is null)
        {
            counter = new TenantIncidentCounter { TenantId = tenantId, NextIncidentNumber = 1 };
            db.TenantIncidentCounters.Add(counter);
        }

        var number = $"INC-{counter.NextIncidentNumber:000000}";
        counter.NextIncidentNumber++;

        var incident = new Incident
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Number = number,
            Title = request.Title.Trim(),
            Description = request.Description?.Trim(),
            Severity = request.Severity,
            Environment = request.Environment,
            Source = request.Source,
            Status = IncidentStatus.New,
            ServiceId = request.ServiceId,
            AssigneeId = request.AssigneeId
        };
        db.Incidents.Add(incident);
        db.IncidentEvents.Add(new IncidentEvent
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            IncidentId = incident.Id,
            Type = IncidentEventType.Created,
            ActorId = actor.Id,
            ToValue = incident.Status.ToString()
        });
        audit.Write(tenantId, actor.Type, actor.Id, "incident.create",
            "Incident", incident.Id.ToString(), correlationId, new { incident.Number, incident.Status });
        return incident;
    }
}
