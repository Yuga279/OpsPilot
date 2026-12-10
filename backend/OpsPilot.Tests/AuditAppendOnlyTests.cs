using Microsoft.EntityFrameworkCore;
using OpsPilot.Domain.Audit;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Tests;

public sealed class AuditAppendOnlyTests
{
    [Fact]
    public async Task Audit_event_cannot_be_updated_or_deleted()
    {
        var options = new DbContextOptionsBuilder<OpsPilotDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new OpsPilotDbContext(options);
        var audit = new AuditEvent
        {
            Id = Guid.CreateVersion7(),
            TenantId = Guid.CreateVersion7(),
            ActorType = AuditActorType.System,
            ActorId = "test",
            Action = "test.action",
            ResourceType = "Test",
            ResourceId = "1",
            CorrelationId = "correlation",
            DetailsJson = "{}"
        };
        db.AuditEvents.Add(audit);
        await db.SaveChangesAsync();

        audit.Action = "changed";
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => db.SaveChangesAsync());

        db.Entry(audit).State = EntityState.Unchanged;
        db.Entry(audit).State = EntityState.Deleted;
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => db.SaveChangesAsync());
    }
}
