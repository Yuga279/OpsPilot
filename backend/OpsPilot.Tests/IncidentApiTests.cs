using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Api.Controllers;
using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Tenancy;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Tests;

public sealed class IncidentApiTests
{
    [Fact]
    public async Task Missing_if_match_and_stale_if_match_are_rejected()
    {
        var options = NewOptions();
        var tenantId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var incidentId = Guid.CreateVersion7();

        await using (var seed = new OpsPilotDbContext(options))
        {
            seed.Incidents.Add(NewIncident(tenantId, incidentId));
            await seed.SaveChangesAsync();
        }

        await using var db = new OpsPilotDbContext(options, tenantId);
        var incident = await db.Incidents.SingleAsync(x => x.Id == incidentId);
        incident.RowVersion = 123;
        await db.SaveChangesAsync();

        var controller = NewController(db, tenantId);
        var missing = await controller.Patch(
            incidentId,
            JsonDocument.Parse("""{"title":"Updated"}""").RootElement,
            CancellationToken.None);
        Assert.IsType<StatusCodeResult>(missing);
        Assert.Equal(428, ((StatusCodeResult)missing).StatusCode);

        controller.Request.Headers.IfMatch = "\"stale\"";
        var stale = await controller.Patch(
            incidentId,
            JsonDocument.Parse("""{"title":"Updated"}""").RootElement,
            CancellationToken.None);
        Assert.IsType<StatusCodeResult>(stale);
        Assert.Equal(412, ((StatusCodeResult)stale).StatusCode);
    }

    [Fact]
    public async Task Invalid_transition_returns_conflict_and_cross_tenant_get_returns_not_found()
    {
        var options = NewOptions();
        var tenantA = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var tenantB = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var incidentId = Guid.CreateVersion7();

        await using (var seed = new OpsPilotDbContext(options))
        {
            seed.Incidents.Add(NewIncident(tenantA, incidentId));
            await seed.SaveChangesAsync();
        }

        await using var dbA = new OpsPilotDbContext(options, tenantA);
        var incident = await dbA.Incidents.SingleAsync(x => x.Id == incidentId);
        incident.RowVersion = 1;
        await dbA.SaveChangesAsync();
        var controller = NewController(dbA, tenantA);
        controller.Request.Headers.IfMatch = "\"1\"";
        var conflict = await controller.Patch(
            incidentId,
            JsonDocument.Parse("""{"status":"Investigating"}""").RootElement,
            CancellationToken.None);
        Assert.IsType<ObjectResult>(conflict);
        Assert.Equal(409, ((ObjectResult)conflict).StatusCode);

        await using var dbB = new OpsPilotDbContext(options, tenantB);
        var crossTenantController = NewController(dbB, tenantB);
        var get = await crossTenantController.Get(incidentId, CancellationToken.None);
        Assert.IsType<NotFoundResult>(get);
        var events = await crossTenantController.Events(incidentId, 1, 20, CancellationToken.None);
        Assert.IsType<NotFoundResult>(events);
    }

    [Fact]
    public async Task Create_event_and_audit_are_persisted_with_an_incident()
    {
        var options = NewOptions();
        var tenantId = Guid.Parse("11111111-1111-1111-1111-111111111111");

        await using var db = new OpsPilotDbContext(options, tenantId);
        db.Tenants.Add(new Tenant { Id = tenantId, Name = "Demo" });
        db.TenantIncidentCounters.Add(new TenantIncidentCounter
        {
            TenantId = tenantId,
            NextIncidentNumber = 1
        });
        await db.SaveChangesAsync();

        var incident = new Incident
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Number = "INC-000001",
            Title = "Payment failures",
            Severity = IncidentSeverity.High,
            Environment = IncidentEnvironment.Production,
            Source = IncidentSource.Manual,
            Status = IncidentStatus.New
        };
        db.Incidents.Add(incident);
        db.IncidentEvents.Add(new IncidentEvent
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            IncidentId = incident.Id,
            Type = IncidentEventType.Created,
            ActorId = "10000000-0000-0000-0000-000000000002"
        });
        var audit = new AuditWriter(db);
        audit.Write(tenantId, OpsPilot.Domain.Audit.AuditActorType.User,
            "10000000-0000-0000-0000-000000000002", "incident.create",
            "Incident", incident.Id.ToString(), "test", new { incident.Number });
        await db.SaveChangesAsync();

        Assert.Single(await db.IncidentEvents.Where(x => x.IncidentId == incident.Id).ToListAsync());
        Assert.Single(await db.AuditEvents.Where(x => x.ResourceId == incident.Id.ToString()).ToListAsync());
    }

    private static DbContextOptions<OpsPilotDbContext> NewOptions() =>
        new DbContextOptionsBuilder<OpsPilotDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

    private static Incident NewIncident(Guid tenantId, Guid incidentId) => new()
    {
        Id = incidentId,
        TenantId = tenantId,
        Number = "INC-000001",
        Title = "Payment failures",
        Severity = IncidentSeverity.High,
        Environment = IncidentEnvironment.Production,
        Source = IncidentSource.Manual,
        Status = IncidentStatus.New
    };

    internal static IncidentsController NewController(OpsPilotDbContext db, Guid tenantId)
    {
        var audit = new AuditWriter(db);
        var controller = new IncidentsController(db, audit, new OpsPilot.Infrastructure.Incidents.IncidentCreator(db, audit))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [
                            new Claim(ClaimTypes.NameIdentifier, "10000000-0000-0000-0000-000000000002"),
                            new Claim(ClaimTypes.Role, nameof(Role.Engineer)),
                            new Claim("tenant_id", tenantId.ToString())
                        ],
                        "test"))
                }
            }
        };
        return controller;
    }
}
