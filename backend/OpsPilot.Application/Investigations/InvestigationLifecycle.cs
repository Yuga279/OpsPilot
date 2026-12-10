using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Investigations;

namespace OpsPilot.Application.Investigations;

/// <summary>Incident-side effects of an investigation task ending (contract section 5, "Incident outcomes").</summary>
public static class InvestigationLifecycle
{
    public const string SystemActor = "system:investigation";

    /// <summary>
    /// Moves the incident for a terminal task status: Succeeded leaves it Investigating, Failed and TimedOut set
    /// Failed, Cancelled sets Triaging. Returns the status-change event to add, or null when nothing changed.
    /// </summary>
    public static IncidentEvent? ApplyOutcome(Incident incident, InvestigationTaskStatus terminal)
    {
        var target = terminal switch
        {
            InvestigationTaskStatus.Failed or InvestigationTaskStatus.TimedOut => IncidentStatus.Failed,
            InvestigationTaskStatus.Cancelled => IncidentStatus.Triaging,
            _ => (IncidentStatus?)null
        };
        if (target is null || incident.Status == target || !incident.CanSystemTransition(target.Value))
            return null;
        return Transition(incident, target.Value, SystemActor);
    }

    /// <summary>Starts an investigation: a system transition to Investigating (no event when already there).</summary>
    public static IncidentEvent? ApplyStart(Incident incident, string actorId)
    {
        if (incident.Status == IncidentStatus.Investigating)
            return null;
        return Transition(incident, IncidentStatus.Investigating, actorId);
    }

    public static IncidentEvent NoteEvent(Incident incident, string from, string to) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = incident.TenantId,
        IncidentId = incident.Id,
        Type = IncidentEventType.FieldChanged,
        ActorId = SystemActor,
        FieldName = "Investigation",
        FromValue = from,
        ToValue = to
    };

    private static IncidentEvent Transition(Incident incident, IncidentStatus target, string actorId)
    {
        var from = incident.Status;
        incident.ApplySystemTransition(target);
        return new IncidentEvent
        {
            Id = Guid.CreateVersion7(),
            TenantId = incident.TenantId,
            IncidentId = incident.Id,
            Type = IncidentEventType.StatusChanged,
            ActorId = actorId,
            FromValue = from.ToString(),
            ToValue = target.ToString()
        };
    }
}
