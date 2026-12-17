using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Api.Controllers;
using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Investigations;
using OpsPilot.Domain.Tenancy;
using OpsPilot.Infrastructure.Persistence;
using OpsPilot.Tests.Support;

namespace OpsPilot.Tests.Deployment;

/// <summary>
/// The behaviour that ADR 0032 changes or must keep when moving from SQL Server to PostgreSQL: text
/// comparison (row 6), the xmin row version behind the incident ETag (row 5) and UTC-only times (row 7).
/// </summary>
public sealed class PostgresBehaviourTests : IAsyncLifetime
{
    private PostgresTestDatabase? _database;

    [PostgresFact]
    public async Task Incident_search_ignores_case_and_matches_percent_and_underscore_literally()
    {
        var tenant = await SeedTenantAsync();
        await using (var db = _database!.Context(tenant))
        {
            db.Incidents.AddRange(
                NewIncident(tenant, "INC-000001", "Payment failures"),
                NewIncident(tenant, "INC-000002", "Order API 50% slower"),
                NewIncident(tenant, "INC-000003", "Disk_full on inventory"),
                NewIncident(tenant, "INC-000004", "Disk full on notification"));
            await db.SaveChangesAsync();
        }

        Assert.Equal(["Payment failures"], await SearchAsync(tenant, "PAYMENT"));
        Assert.Equal(["Payment failures"], await SearchAsync(tenant, "inc-000001"));
        // On SQL Server LIKE these were wildcards; here they are plain characters.
        Assert.Equal(["Order API 50% slower"], await SearchAsync(tenant, "%"));
        Assert.Equal(["Disk_full on inventory"], await SearchAsync(tenant, "disk_"));
    }

    [PostgresFact]
    public async Task An_incident_update_changes_the_etag_and_a_stale_if_match_is_rejected()
    {
        var tenant = await SeedTenantAsync();
        var id = Guid.CreateVersion7();
        await using (var seed = _database!.Context(tenant))
        {
            seed.Incidents.Add(NewIncident(tenant, "INC-000001", "Payment failures", id));
            await seed.SaveChangesAsync();
        }

        await using var db = _database.Context(tenant);
        var reader = IncidentApiTests.NewController(db, tenant);
        Assert.IsType<OkObjectResult>(await reader.Get(id, CancellationToken.None));
        var original = reader.Response.Headers.ETag.ToString();
        Assert.Matches("^\"[0-9]+\"$", original);

        var writer = IncidentApiTests.NewController(db, tenant);
        writer.Request.Headers.IfMatch = original;
        Assert.IsType<OkObjectResult>(await writer.Patch(id, Json("""{"title":"Payment failures in checkout"}"""), CancellationToken.None));
        var updated = writer.Response.Headers.ETag.ToString();
        Assert.NotEqual(original, updated);

        db.ChangeTracker.Clear();
        var stale = IncidentApiTests.NewController(db, tenant);
        stale.Request.Headers.IfMatch = original;
        var rejected = await stale.Patch(id, Json("""{"title":"Lost update"}"""), CancellationToken.None);
        Assert.Equal(412, Assert.IsType<StatusCodeResult>(rejected).StatusCode);
    }

    [PostgresFact]
    public async Task Concurrent_incident_updates_raise_a_concurrency_exception()
    {
        var tenant = await SeedTenantAsync();
        await using (var seed = _database!.Context(tenant))
        {
            seed.Incidents.Add(NewIncident(tenant, "INC-000001", "Payment failures"));
            await seed.SaveChangesAsync();
        }

        await using var first = _database.Context(tenant);
        await using var second = _database.Context(tenant);
        var a = await first.Incidents.SingleAsync();
        var b = await second.Incidents.SingleAsync();
        Assert.Equal(a.RowVersion, b.RowVersion);
        a.Title = "First writer";
        await first.SaveChangesAsync();
        Assert.NotEqual(b.RowVersion, a.RowVersion);
        b.Title = "Second writer";

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
    }

    [PostgresFact]
    public async Task Emails_that_differ_only_in_case_collide_because_they_are_stored_lowercase()
    {
        var tenant = await SeedTenantAsync();
        await using var db = _database!.Context(tenant);
        var controller = UsersController(db, tenant);

        var created = await controller.Create(new UsersController.CreateUserRequest("Dana", "Dana@Example.COM", Role.Engineer), CancellationToken.None);
        var user = Assert.IsType<UsersController.UserResponse>(Assert.IsType<CreatedResult>(created.Result).Value);
        Assert.Equal("dana@example.com", user.Email);

        db.ChangeTracker.Clear();
        var duplicate = await Assert.ThrowsAsync<DbUpdateException>(() =>
            controller.Create(new UsersController.CreateUserRequest("Dana again", "dana@EXAMPLE.com", Role.Viewer), CancellationToken.None));
        Assert.True(OpsPilotDatabase.IsUniqueViolation(duplicate));
    }

    [PostgresFact]
    public async Task Idempotency_keys_that_differ_only_in_case_do_not_collide()
    {
        var tenant = await SeedTenantAsync();
        var incident = Guid.CreateVersion7();
        await using var db = _database!.Context(tenant);
        db.Incidents.Add(NewIncident(tenant, "INC-000001", "Payment failures", incident));
        db.InvestigationTasks.AddRange(NewTask(tenant, incident, "Retry-Key"), NewTask(tenant, incident, "retry-key"));

        await db.SaveChangesAsync();
        Assert.Equal(2, await db.InvestigationTasks.CountAsync());
    }

    [PostgresFact]
    public async Task A_time_that_is_not_utc_is_rejected_instead_of_stored_shifted()
    {
        var tenant = await SeedTenantAsync();
        await using var db = _database!.Context(tenant);
        var incident = NewIncident(tenant, "INC-000001", "Payment failures");
        incident.ResolvedAtUtc = new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.FromHours(5.5));
        db.Incidents.Add(incident);

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());
        Assert.Contains("Offset", exception.ToString(), StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task The_dashboard_trend_works_for_callers_outside_utc()
    {
        var tenant = await SeedTenantAsync();
        await using (var seed = _database!.Context(tenant))
        {
            seed.Incidents.Add(NewIncident(tenant, "INC-000001", "Payment failures"));
            await seed.SaveChangesAsync();
        }

        // The trend starts at local midnight; with a non-zero offset that instant must reach PostgreSQL as UTC.
        foreach (var offset in new[] { 330, -300, 0 })
        {
            await using var db = _database.Context(tenant);
            var summary = (await new DashboardController(db, TimeProvider.System)
                .Summary(utcOffsetMinutes: offset, cancellationToken: CancellationToken.None)).Value!;
            Assert.Equal(1, summary.OpenIncidents);
            Assert.Equal(1, summary.Trend.Sum(day => day.Critical + day.High + day.Medium + day.Low));
        }
    }

    public async Task InitializeAsync()
    {
        _database = await PostgresTestDatabase.CreateAsync("behaviour");
        if (_database is not null)
            await _database.ApplySchemaScriptsAsync(passes: 1);
    }

    public async Task DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var db = _database!.Context(tenant);
        db.Tenants.Add(new Tenant { Id = tenant, Name = "Test" });
        await db.SaveChangesAsync();
        return tenant;
    }

    private async Task<string[]> SearchAsync(Guid tenant, string term)
    {
        await using var db = _database!.Context(tenant);
        var result = await IncidentApiTests.NewController(db, tenant)
            .List(null, null, null, null, null, term, cancellationToken: CancellationToken.None);
        return result.Value!.Items.Select(x => x.Title).Order(StringComparer.Ordinal).ToArray();
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static Incident NewIncident(Guid tenant, string number, string title, Guid? id = null) => new()
    {
        Id = id ?? Guid.CreateVersion7(),
        TenantId = tenant,
        Number = number,
        Title = title,
        Severity = IncidentSeverity.High,
        Environment = IncidentEnvironment.Production,
        Source = IncidentSource.Manual,
        Status = IncidentStatus.New,
    };

    private static InvestigationTask NewTask(Guid tenant, Guid incident, string key) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        IncidentId = incident,
        Status = InvestigationTaskStatus.Succeeded,
        IdempotencyKey = key,
        CreatedByUserId = Guid.NewGuid(),
        DeadlineAtUtc = DateTimeOffset.UtcNow.AddMinutes(10),
    };

    private static UsersController UsersController(OpsPilotDbContext db, Guid tenant) => new(db, new AuditWriter(db))
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.NameIdentifier, "10000000-0000-0000-0000-000000000004"),
                        new Claim(ClaimTypes.Role, nameof(Role.Admin)),
                        new Claim("tenant_id", tenant.ToString()),
                    ],
                    "test")),
            },
        },
    };
}
