using Npgsql;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Application.Simulation;
using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Investigations;
using OpsPilot.Domain.Tenancy;
using OpsPilot.Infrastructure.Persistence;
using OpsPilot.Tests.Support;

namespace OpsPilot.Tests.Investigations;

/// <summary>Runs the real migration scripts on a disposable PostgreSQL database (ADR 0015).</summary>
public sealed class InvestigationSqlSchemaTests : IAsyncLifetime
{
    private PostgresTestDatabase? _database;

    [PostgresFact]
    public async Task Migrations_apply_twice_and_every_investigation_table_matches_the_ef_model()
    {
        await ApplyMigrationsAsync();
        var (tenant, incident) = await SeedIncidentAsync();

        await using var db = Context(tenant);
        var task = NewTask(tenant, incident, InvestigationTaskStatus.Running, "k1");
        db.InvestigationTasks.Add(task);
        await db.SaveChangesAsync();
        db.InvestigationEvents.Add(new InvestigationEvent
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, TaskId = task.Id, Sequence = 1, Type = "StepStarted", Step = "TRIAGE",
            PayloadJson = "{}", OccurredAtUtc = DateTimeOffset.UtcNow,
        });
        var evidence = NewEvidence(tenant, incident, task.Id, "DbPool|payment-api|60|");
        db.IncidentEvidenceItems.Add(evidence);
        db.RootCauseHypotheses.Add(new RootCauseHypothesis
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, IncidentId = incident, TaskId = task.Id, Rank = 1, Title = "t", Statement = "s",
            Confidence = 0.5, SupportingEvidenceIdsJson = $"[\"{evidence.Id}\"]", CitedChunkIdsJson = "[]", Status = HypothesisStatus.Supported,
        });
        foreach (var state in ScenarioCatalog.Default.CreateInitialStates(tenant, DateTimeOffset.UtcNow))
            db.ServiceStates.Add(state);
        await db.SaveChangesAsync();

        Assert.NotEqual(0u, (await db.InvestigationTasks.SingleAsync()).RowVersion);
        Assert.Single(await db.InvestigationEvents.ToListAsync());
        Assert.Single(await db.IncidentEvidenceItems.ToListAsync());
        Assert.Single(await db.RootCauseHypotheses.ToListAsync());
        var payment = await db.ServiceStates.SingleAsync(x => x.ServiceKey == "payment-api");
        Assert.NotEqual(0u, payment.RowVersion);
        Assert.Equal("payment-db-pool-exhaustion", payment.ActiveScenario);
        Assert.Equal(4, await db.ServiceStates.CountAsync());
    }

    [PostgresFact]
    public async Task The_filtered_unique_index_allows_one_active_task_per_incident()
    {
        await ApplyMigrationsAsync();
        var (tenant, incident) = await SeedIncidentAsync();
        await using var db = Context(tenant);
        var first = NewTask(tenant, incident, InvestigationTaskStatus.Queued, "k1");
        db.InvestigationTasks.Add(first);
        await db.SaveChangesAsync();

        db.InvestigationTasks.Add(NewTask(tenant, incident, InvestigationTaskStatus.Queued, "k2"));
        var duplicate = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.True(OpsPilotDatabase.IsUniqueViolation(duplicate));
        Assert.Contains("ux_investigation_tasks_active_per_incident", duplicate.InnerException!.Message);

        // Another incident, and the same incident once the first task is terminal, may have an active task.
        db.ChangeTracker.Clear();
        var other = await SeedIncidentAsync(tenant);
        db.InvestigationTasks.Add(NewTask(tenant, other.Incident, InvestigationTaskStatus.Running, "k3"));
        await db.SaveChangesAsync();
        var stored = await db.InvestigationTasks.SingleAsync(x => x.Id == first.Id);
        stored.Complete(InvestigationTaskStatus.Succeeded, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
        db.InvestigationTasks.Add(NewTask(tenant, incident, InvestigationTaskStatus.Dispatched, "k4"));
        await db.SaveChangesAsync();
        Assert.Equal(3, await db.InvestigationTasks.CountAsync());
    }

    [PostgresFact]
    public async Task The_idempotency_key_event_sequence_evidence_key_and_state_keys_are_unique()
    {
        await ApplyMigrationsAsync();
        var (tenant, incident) = await SeedIncidentAsync();
        await using var db = Context(tenant);
        var task = NewTask(tenant, incident, InvestigationTaskStatus.Succeeded, "same");
        db.InvestigationTasks.Add(task);
        db.InvestigationEvents.Add(new InvestigationEvent { Id = Guid.CreateVersion7(), TenantId = tenant, TaskId = task.Id, Sequence = 1, Type = "StepStarted", OccurredAtUtc = DateTimeOffset.UtcNow });
        db.IncidentEvidenceItems.Add(NewEvidence(tenant, incident, task.Id, "key"));
        db.ServiceStates.Add(new OpsPilot.Domain.Simulation.ServiceState { Id = Guid.CreateVersion7(), TenantId = tenant, ServiceKey = "payment-api", DeployedVersion = "1", Replicas = 1 });
        await db.SaveChangesAsync();

        await AssertUniqueViolationAsync(db, () => db.InvestigationTasks.Add(NewTask(tenant, incident, InvestigationTaskStatus.Failed, "same")));
        await AssertUniqueViolationAsync(db, () => db.InvestigationEvents.Add(new InvestigationEvent { Id = Guid.CreateVersion7(), TenantId = tenant, TaskId = task.Id, Sequence = 1, Type = "StepCompleted", OccurredAtUtc = DateTimeOffset.UtcNow }));
        await AssertUniqueViolationAsync(db, () => db.IncidentEvidenceItems.Add(NewEvidence(tenant, incident, task.Id, "key")));
        await AssertUniqueViolationAsync(db, () => db.ServiceStates.Add(new OpsPilot.Domain.Simulation.ServiceState { Id = Guid.CreateVersion7(), TenantId = tenant, ServiceKey = "payment-api", DeployedVersion = "2", Replicas = 1 }));
        await AssertUniqueViolationAsync(db, () => db.RootCauseHypotheses.AddRange(
            NewHypothesis(tenant, incident, task.Id, 1), NewHypothesis(tenant, incident, task.Id, 1)));
    }

    [PostgresFact]
    public async Task A_stale_task_rowversion_is_rejected()
    {
        await ApplyMigrationsAsync();
        var (tenant, incident) = await SeedIncidentAsync();
        await using (var seed = Context(tenant))
        {
            seed.InvestigationTasks.Add(NewTask(tenant, incident, InvestigationTaskStatus.Running, "r"));
            await seed.SaveChangesAsync();
        }
        await using var first = Context(tenant);
        await using var second = Context(tenant);
        var a = await first.InvestigationTasks.SingleAsync();
        var b = await second.InvestigationTasks.SingleAsync();
        a.CancellationRequested = true;
        await first.SaveChangesAsync();
        b.Complete(InvestigationTaskStatus.TimedOut, DateTimeOffset.UtcNow, "watchdog_timeout");

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
    }

    private static async Task AssertUniqueViolationAsync(OpsPilotDbContext db, Action add)
    {
        add();
        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.True(OpsPilotDatabase.IsUniqueViolation(exception));
        db.ChangeTracker.Clear();
    }

    private async Task<(Guid Tenant, Guid Incident)> SeedIncidentAsync(Guid? existingTenant = null)
    {
        var tenant = existingTenant ?? Guid.NewGuid();
        await using var db = Context(tenant);
        if (existingTenant is null)
        {
            db.Tenants.Add(new Tenant { Id = tenant, Name = "Test" });
            await db.SaveChangesAsync();
        }
        var incident = new Incident
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, Number = $"INC-{Random.Shared.Next(1, 999999):000000}", Title = "t",
            Severity = IncidentSeverity.High, Status = IncidentStatus.Investigating,
        };
        db.Incidents.Add(incident);
        await db.SaveChangesAsync();
        return (tenant, incident.Id);
    }

    private static InvestigationTask NewTask(Guid tenant, Guid incident, InvestigationTaskStatus status, string key) => new()
    {
        Id = Guid.CreateVersion7(), TenantId = tenant, IncidentId = incident, Status = status, IdempotencyKey = key,
        CreatedByUserId = Guid.NewGuid(), DeadlineAtUtc = DateTimeOffset.UtcNow.AddMinutes(10),
    };

    private static IncidentEvidence NewEvidence(Guid tenant, Guid incident, Guid task, string requestKey) => new()
    {
        Id = Guid.CreateVersion7(), TenantId = tenant, IncidentId = incident, TaskId = task, Kind = EvidenceKind.DbPool,
        ServiceKey = "payment-api", RequestKey = requestKey, Summary = "s", ResultJson = "{}", CapturedAtUtc = DateTimeOffset.UtcNow,
    };

    private static RootCauseHypothesis NewHypothesis(Guid tenant, Guid incident, Guid task, int rank) => new()
    {
        Id = Guid.CreateVersion7(), TenantId = tenant, IncidentId = incident, TaskId = task, Rank = rank, Title = "t", Statement = "s",
        Confidence = 0.5, Status = HypothesisStatus.Unverified,
    };

    public async Task InitializeAsync() => _database = await PostgresTestDatabase.CreateAsync("investigation");

    public async Task DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }

    private Task ApplyMigrationsAsync() => _database!.ApplySchemaScriptsAsync();

    private OpsPilotDbContext Context(Guid? tenant) => _database!.Context(tenant);
}
