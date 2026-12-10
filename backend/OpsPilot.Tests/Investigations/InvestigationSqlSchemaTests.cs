using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Application.Simulation;
using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Investigations;
using OpsPilot.Domain.Tenancy;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Tests.Investigations;

/// <summary>Runs the real migration scripts on a disposable SQL Server database (ADR 0015).</summary>
public sealed class InvestigationSqlSchemaTests : IAsyncLifetime
{
    private readonly string? _baseConnectionString = Environment.GetEnvironmentVariable("OPSPILOT_TEST_SQL_CONNECTION");
    private string? _databaseName;
    private string? _connectionString;

    [SqlServerFact]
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

        Assert.NotEmpty((await db.InvestigationTasks.SingleAsync()).RowVersion);
        Assert.Single(await db.InvestigationEvents.ToListAsync());
        Assert.Single(await db.IncidentEvidenceItems.ToListAsync());
        Assert.Single(await db.RootCauseHypotheses.ToListAsync());
        var payment = await db.ServiceStates.SingleAsync(x => x.ServiceKey == "payment-api");
        Assert.NotEmpty(payment.RowVersion);
        Assert.Equal("payment-db-pool-exhaustion", payment.ActiveScenario);
        Assert.Equal(4, await db.ServiceStates.CountAsync());
    }

    [SqlServerFact]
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
        Assert.Contains(((SqlException)duplicate.InnerException!).Number, new[] { 2601, 2627 });
        Assert.Contains("UX_InvestigationTasks_ActivePerIncident", duplicate.InnerException!.Message);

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

    [SqlServerFact]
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

    [SqlServerFact]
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

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(_baseConnectionString))
            return;
        var master = new SqlConnectionStringBuilder(_baseConnectionString) { InitialCatalog = "master" };
        _databaseName = $"OpsPilotInvestigationTests_{Guid.NewGuid():N}";
        await using (var connection = new SqlConnection(master.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE DATABASE [{_databaseName}]";
            await command.ExecuteNonQueryAsync();
        }
        master.InitialCatalog = _databaseName;
        _connectionString = master.ConnectionString;
    }

    public async Task DisposeAsync()
    {
        if (_baseConnectionString is null || _databaseName is null)
            return;
        SqlConnection.ClearAllPools();
        var master = new SqlConnectionStringBuilder(_baseConnectionString) { InitialCatalog = "master" };
        await using var connection = new SqlConnection(master.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"ALTER DATABASE [{_databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_databaseName}];";
        await command.ExecuteNonQueryAsync();
    }

    private static async Task AssertUniqueViolationAsync(OpsPilotDbContext db, Action add)
    {
        add();
        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Contains(((SqlException)exception.InnerException!).Number, new[] { 2601, 2627 });
        db.ChangeTracker.Clear();
    }

    private async Task ApplyMigrationsAsync()
    {
        var directory = FindSqlDirectory();
        foreach (var file in Directory.GetFiles(directory, "*.sql").Order(StringComparer.Ordinal))
        {
            for (var pass = 0; pass < 2; pass++)
            {
                await using var connection = new SqlConnection(_connectionString);
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = await File.ReadAllTextAsync(file);
                await command.ExecuteNonQueryAsync();
            }
        }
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

    private OpsPilotDbContext Context(Guid? tenant) =>
        new(new DbContextOptionsBuilder<OpsPilotDbContext>().UseSqlServer(_connectionString).Options, tenant);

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

    private static string FindSqlDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "infrastructure", "sql")))
            directory = directory.Parent;
        return directory is null
            ? throw new DirectoryNotFoundException("infrastructure/sql was not found above the test output directory.")
            : Path.Combine(directory.FullName, "infrastructure", "sql");
    }
}
