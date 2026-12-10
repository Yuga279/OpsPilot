using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Domain.Audit;

namespace OpsPilot.Infrastructure.Persistence;

public interface IAuditWriter
{
    void Write(
        Guid tenantId,
        AuditActorType actorType,
        string actorId,
        string action,
        string resourceType,
        string resourceId,
        string correlationId,
        object details);
}

public sealed class AuditWriter(OpsPilotDbContext dbContext) : IAuditWriter
{
    public void Write(
        Guid tenantId,
        AuditActorType actorType,
        string actorId,
        string action,
        string resourceType,
        string resourceId,
        string correlationId,
        object details)
    {
        dbContext.AuditEvents.Add(new AuditEvent
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ActorType = actorType,
            ActorId = actorId,
            Action = action,
            ResourceType = resourceType,
            ResourceId = resourceId,
            CorrelationId = correlationId,
            DetailsJson = JsonSerializer.Serialize(details)
        });
    }
}
