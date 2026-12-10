using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Api.Controllers;
using OpsPilot.Domain.Incidents;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Tests;

public sealed class DashboardApiTests
{
    private static readonly Guid TenantA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TenantB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Summary_counts_open_work_and_resolution_time_for_the_callers_tenant_only()
    {
        var options = NewOptions();
        var paymentsId = Guid.CreateVersion7();
        var criticalId = Guid.CreateVersion7();
        await using (var seed = new OpsPilotDbContext(options))
        {
            seed.IncidentServices.Add(new Service { Id = paymentsId, TenantId = TenantA, Key = "payments", Name = "Payments API" });
            seed.Incidents.AddRange(
                NewIncident(TenantA, criticalId, IncidentStatus.Investigating, IncidentSeverity.Critical, paymentsId),
                NewIncident(TenantA, Guid.CreateVersion7(), IncidentStatus.AwaitingApproval, IncidentSeverity.Medium, paymentsId),
                NewIncident(TenantA, Guid.CreateVersion7(), IncidentStatus.Failed, IncidentSeverity.High, null),
                // Resolved in 60 and 120 minutes within the window: mean 90.
                NewIncident(TenantA, Guid.CreateVersion7(), IncidentStatus.Resolved, IncidentSeverity.High, null, Now.AddHours(-3), Now.AddHours(-2)),
                NewIncident(TenantA, Guid.CreateVersion7(), IncidentStatus.Resolved, IncidentSeverity.Low, null, Now.AddHours(-5), Now.AddHours(-3)),
                // Resolved outside the 7-day window: excluded from the mean.
                NewIncident(TenantA, Guid.CreateVersion7(), IncidentStatus.Resolved, IncidentSeverity.Low, null, Now.AddDays(-20), Now.AddDays(-10)),
                // Another tenant's open critical incident must never be counted.
                NewIncident(TenantB, Guid.CreateVersion7(), IncidentStatus.New, IncidentSeverity.Critical, null));
            seed.IncidentEvents.AddRange(
                NewEvent(TenantA, criticalId, IncidentEventType.Created, Now.AddMinutes(-30)),
                NewEvent(TenantA, criticalId, IncidentEventType.StatusChanged, Now.AddMinutes(-5)));
            await seed.SaveChangesAsync();
            // SaveChanges stamps creation and event times on insert; restore the intended values.
            foreach (var incident in seed.Incidents.Local)
                incident.CreatedAtUtc = CreatedAt.GetValueOrDefault(incident.Id, Now.AddHours(-1));
            foreach (var incidentEvent in seed.IncidentEvents.Local)
                incidentEvent.OccurredAtUtc = CreatedAt[incidentEvent.Id];
            await seed.SaveChangesAsync();
        }

        await using var db = new OpsPilotDbContext(options, TenantA);
        var controller = new DashboardController(db, new FixedTimeProvider(Now));

        var summary = (await controller.Summary(cancellationToken: CancellationToken.None)).Value!;

        Assert.Equal(3, summary.OpenIncidents);
        Assert.Equal(2, summary.CriticalOrHighOpen);
        Assert.Equal(1, summary.AwaitingApproval);
        Assert.Equal(2, summary.ResolvedLast7Days);
        Assert.Equal(90, summary.MeanTimeToResolveMinutes);

        var payments = Assert.Single(summary.Services, x => x.ServiceId == paymentsId);
        Assert.Equal("Payments API", payments.ServiceName);
        Assert.Equal(2, payments.OpenIncidents);
        Assert.Equal(1, payments.CriticalOrHighOpen);
        Assert.Equal(3, summary.Services.Sum(x => x.OpenIncidents));

        Assert.Equal(30, summary.Trend.Count);
        Assert.Equal(new DateOnly(2026, 12, 10), summary.Trend[^1].Date);
        Assert.Equal(new DateOnly(2026, 11, 11), summary.Trend[0].Date);
        // Today: three opened in the last hour (Critical, Medium, High) plus two resolved earlier today (High, Low).
        var today = summary.Trend[^1];
        Assert.Equal((1, 2, 1, 1), (today.Critical, today.High, today.Medium, today.Low));
        // Plus the Low opened 20 days ago; the other tenant's incident is never counted.
        Assert.Equal(6, summary.Trend.Sum(x => x.Critical + x.High + x.Medium + x.Low));

        Assert.Equal(2, summary.RecentActivity.Count);
        Assert.Equal(IncidentEventType.StatusChanged, summary.RecentActivity[0].Type);
        Assert.Equal("INC-000001", summary.RecentActivity[0].IncidentNumber);
    }

    [Fact]
    public async Task Trend_buckets_by_the_callers_local_day_and_rejects_invalid_offsets()
    {
        var options = NewOptions();
        await using (var seed = new OpsPilotDbContext(options))
        {
            // 20:00 UTC on 9 Dec is 01:30 on 10 Dec in UTC+05:30.
            seed.Incidents.Add(NewIncident(TenantA, Guid.CreateVersion7(), IncidentStatus.New, IncidentSeverity.High, null, new DateTimeOffset(2026, 12, 9, 20, 0, 0, TimeSpan.Zero)));
            await seed.SaveChangesAsync();
            foreach (var incident in seed.Incidents.Local)
                incident.CreatedAtUtc = CreatedAt[incident.Id];
            await seed.SaveChangesAsync();
        }

        await using var db = new OpsPilotDbContext(options, TenantA);
        var controller = new DashboardController(db, new FixedTimeProvider(Now));

        var utc = (await controller.Summary(0, CancellationToken.None)).Value!;
        Assert.Equal(1, utc.Trend.Single(x => x.Date == new DateOnly(2026, 12, 9)).High);

        var india = (await controller.Summary(330, CancellationToken.None)).Value!;
        Assert.Equal(new DateOnly(2026, 12, 10), india.Trend[^1].Date);
        Assert.Equal(1, india.Trend[^1].High);
        Assert.Equal(0, india.Trend.Single(x => x.Date == new DateOnly(2026, 12, 9)).High);

        var invalid = await controller.Summary(900, CancellationToken.None);
        Assert.IsType<ObjectResult>(invalid.Result);
        Assert.Equal(400, ((ObjectResult)invalid.Result!).StatusCode);
    }

    [Fact]
    public async Task Summary_for_an_empty_tenant_has_no_mean_resolution_time()
    {
        await using var db = new OpsPilotDbContext(NewOptions(), TenantA);
        var summary = (await new DashboardController(db, new FixedTimeProvider(Now)).Summary(cancellationToken: CancellationToken.None)).Value!;

        Assert.Equal(0, summary.OpenIncidents);
        Assert.Null(summary.MeanTimeToResolveMinutes);
        Assert.Empty(summary.Services);
        Assert.Empty(summary.RecentActivity);
        Assert.Equal(30, summary.Trend.Count);
        Assert.All(summary.Trend, x => Assert.Equal(0, x.Critical + x.High + x.Medium + x.Low));
        Assert.Equal(Now, summary.GeneratedAtUtc);
    }

    private static readonly Dictionary<Guid, DateTimeOffset> CreatedAt = [];

    private static DateTimeOffset Remember(Guid id, DateTimeOffset createdAt)
    {
        lock (CreatedAt) CreatedAt[id] = createdAt;
        return createdAt;
    }

    private static DbContextOptions<OpsPilotDbContext> NewOptions() =>
        new DbContextOptionsBuilder<OpsPilotDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

    private static Incident NewIncident(
        Guid tenantId,
        Guid id,
        IncidentStatus status,
        IncidentSeverity severity,
        Guid? serviceId,
        DateTimeOffset? createdAt = null,
        DateTimeOffset? resolvedAt = null) => new()
    {
        Id = id,
        TenantId = tenantId,
        Number = "INC-000001",
        Title = "Payment failures",
        Severity = severity,
        Environment = IncidentEnvironment.Production,
        Status = status,
        ServiceId = serviceId,
        CreatedAtUtc = Remember(id, createdAt ?? Now.AddHours(-1)),
        UpdatedAtUtc = resolvedAt ?? Now.AddHours(-1),
        ResolvedAtUtc = resolvedAt,
        RowVersion = [1]
    };

    private static IncidentEvent NewEvent(Guid tenantId, Guid incidentId, IncidentEventType type, DateTimeOffset at)
    {
        var id = Guid.CreateVersion7();
        Remember(id, at);
        return NewEventWithId(id, tenantId, incidentId, type, at);
    }

    private static IncidentEvent NewEventWithId(Guid id, Guid tenantId, Guid incidentId, IncidentEventType type, DateTimeOffset at) => new()
    {
        Id = id,
        TenantId = tenantId,
        IncidentId = incidentId,
        Type = type,
        ActorId = "10000000-0000-0000-0000-000000000002",
        OccurredAtUtc = at
    };

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
