using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Investigations;
using OpsPilot.Domain.Remediation;
using OpsPilot.Domain.Simulation;
using OpsPilot.Domain.Tenancy;
using OpsPilot.Infrastructure.Persistence;
using OpsPilot.Tests.Investigations;

namespace OpsPilot.Tests.Remediation;

/// <summary>Runs the real migration scripts, including 004-remediation.sql and 005-tenant-scoped-keys.sql, on a disposable SQL Server database (ADR 0015).</summary>
public sealed class RemediationSqlSchemaTests : IAsyncLifetime
{
    private readonly string? _baseConnectionString = Environment.GetEnvironmentVariable("OPSPILOT_TEST_SQL_CONNECTION");
    private string? _databaseName;
    private string? _connectionString;

    [SqlServerFact]
    public async Task Migrations_apply_twice_and_every_remediation_table_matches_the_ef_model()
    {
        await ApplyMigrationsAsync();
        var (tenant, incident, task) = await SeedAsync();
        await using var db = Context(tenant);
        var (plan, approval, action) = NewChain(tenant, incident, task, 1);
        db.RemediationPlans.Add(plan);
        db.Approvals.Add(approval);
        db.AgentActions.Add(action);
        db.RecoveryVerifications.Add(new RecoveryVerification
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, IncidentId = incident, ActionId = action.Id,
            Outcome = VerificationOutcome.Recovered, Reason = "ok", CriteriaJson = "{}", EvidenceIdsJson = "[]",
        });
        db.IncidentReports.Add(new IncidentReport { Id = Guid.CreateVersion7(), TenantId = tenant, IncidentId = incident, Version = 1, Trigger = ReportTrigger.Verification });
        db.AppliedSimulatedActions.Add(new AppliedSimulatedAction { Id = Guid.CreateVersion7(), TenantId = tenant, IdempotencyKey = action.IdempotencyKey, ActionType = "RollbackDeployment", ServiceKey = "payment-api" });
        // The new evidence kinds pass the widened check constraint.
        db.IncidentEvidenceItems.Add(new IncidentEvidence
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, IncidentId = incident, TaskId = task, Kind = EvidenceKind.PostActionCheck,
            ServiceKey = "payment-api", RequestKey = $"PostActionCheck|{action.Id}", Summary = "s", ResultJson = "{}", CapturedAtUtc = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        Assert.NotEmpty((await db.RemediationPlans.SingleAsync()).RowVersion);
        Assert.NotEmpty((await db.Approvals.SingleAsync()).RowVersion);
        Assert.NotEmpty((await db.AgentActions.SingleAsync()).RowVersion);
        Assert.Single(await db.RecoveryVerifications.ToListAsync());
        Assert.Single(await db.IncidentReports.ToListAsync());
        Assert.Single(await db.AppliedSimulatedActions.ToListAsync());
        Assert.Equal(EvidenceKind.PostActionCheck, (await db.IncidentEvidenceItems.SingleAsync()).Kind);
    }

    [Trait("Category", "FailureInjection")]
    [SqlServerFact]
    public async Task Unique_keys_and_the_separation_of_duties_check_hold_in_sql()
    {
        await ApplyMigrationsAsync();
        var (tenant, incident, task) = await SeedAsync();
        await using var db = Context(tenant);
        var (plan, approval, action) = NewChain(tenant, incident, task, 1);
        db.RemediationPlans.Add(plan);
        db.Approvals.Add(approval);
        db.AgentActions.Add(action);
        await db.SaveChangesAsync();

        // Same version, same idempotency key, a second approval for a plan, a second action for an approval.
        await AssertUniqueViolationAsync(db, () => db.RemediationPlans.Add(NewChain(tenant, incident, task, 1).Plan));
        await AssertUniqueViolationAsync(db, () =>
        {
            var duplicate = NewChain(tenant, incident, task, 2).Plan;
            duplicate.IdempotencyKey = plan.IdempotencyKey;
            db.RemediationPlans.Add(duplicate);
        });
        await AssertUniqueViolationAsync(db, () =>
        {
            var second = NewChain(tenant, incident, task, 1).Approval;
            second.PlanId = plan.Id;
            db.Approvals.Add(second);
        });
        await AssertUniqueViolationAsync(db, () =>
        {
            var second = NewChain(tenant, incident, task, 3).Action;
            second.PlanId = plan.Id;
            second.ApprovalId = approval.Id;
            db.AgentActions.Add(second);
        });
        await AssertUniqueViolationAsync(db, () => db.AppliedSimulatedActions.AddRange(
            new AppliedSimulatedAction { Id = Guid.CreateVersion7(), TenantId = tenant, IdempotencyKey = "k", ActionType = "a", ServiceKey = "s" },
            new AppliedSimulatedAction { Id = Guid.CreateVersion7(), TenantId = tenant, IdempotencyKey = "k", ActionType = "a", ServiceKey = "s" }));

        var stored = await db.Approvals.SingleAsync();
        stored.DecidedByUserId = stored.RequestedByUserId;
        var violation = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Contains("CK_Approvals_DeciderIsNotRequester", violation.InnerException!.Message);
    }

    [SqlServerFact]
    public async Task A_row_cannot_reference_a_parent_of_another_tenant()
    {
        await ApplyMigrationsAsync();
        var (tenant, incident, task) = await SeedAsync();
        var (other, otherIncident, _) = await SeedAsync();

        // A plan of one tenant that points at another tenant's incident is rejected by the database itself.
        await using (var db = Context(tenant))
        {
            var (plan, _, _) = NewChain(tenant, otherIncident, task, 1);
            db.RemediationPlans.Add(plan);
            var violation = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Contains("FK_RemediationPlans_Incidents_Tenant", violation.InnerException!.Message);
        }

        // So is evidence of one tenant attached to another tenant's investigation task.
        await using (var db = Context(other))
        {
            db.IncidentEvidenceItems.Add(new IncidentEvidence
            {
                Id = Guid.CreateVersion7(), TenantId = other, IncidentId = otherIncident, TaskId = task, Kind = EvidenceKind.DbPool,
                ServiceKey = "payment-api", RequestKey = "k", Summary = "s", ResultJson = "{}", CapturedAtUtc = DateTimeOffset.UtcNow,
            });
            var violation = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Contains("FK_IncidentEvidence_Tasks_Tenant", violation.InnerException!.Message);
        }

        // The same rows within one tenant are accepted.
        await using (var db = Context(tenant))
        {
            var (plan, _, _) = NewChain(tenant, incident, task, 1);
            db.RemediationPlans.Add(plan);
            await db.SaveChangesAsync();
        }
    }

    [Trait("Category", "FailureInjection")]
    [SqlServerFact]
    public async Task A_stale_approval_rowversion_is_rejected()
    {
        await ApplyMigrationsAsync();
        var (tenant, incident, task) = await SeedAsync();
        await using (var db = Context(tenant))
        {
            var (plan, approval, _) = NewChain(tenant, incident, task, 1);
            db.RemediationPlans.Add(plan);
            db.Approvals.Add(approval);
            await db.SaveChangesAsync();
        }
        await using var first = Context(tenant);
        await using var second = Context(tenant);
        var a = await first.Approvals.SingleAsync();
        var b = await second.Approvals.SingleAsync();
        a.Status = ApprovalStatus.Approved;
        a.DecidedByUserId = Guid.NewGuid();
        await first.SaveChangesAsync();
        b.Status = ApprovalStatus.Rejected;
        b.DecidedByUserId = Guid.NewGuid();
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
    }

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(_baseConnectionString))
            return;
        var master = new SqlConnectionStringBuilder(_baseConnectionString) { InitialCatalog = "master" };
        _databaseName = $"OpsPilotRemediationTests_{Guid.NewGuid():N}";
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

    private static (RemediationPlan Plan, Approval Approval, AgentAction Action) NewChain(Guid tenant, Guid incident, Guid task, int version)
    {
        var plan = new RemediationPlan
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, IncidentId = incident, SourceTaskId = task, Version = version,
            ActionType = "RollbackDeployment", TargetService = "payment-api", ParametersJson = "{\"to_version\":\"2.3.1\"}",
            RiskLevel = RiskLevel.R4, RequiresApproval = true, ActionHash = new string('a', 64), Rationale = "r",
            Status = RemediationPlanStatus.Requested, RequestedByUserId = Guid.NewGuid(), IdempotencyKey = $"key-{version}-{Guid.NewGuid():N}",
        };
        var approval = new Approval
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, IncidentId = incident, PlanId = plan.Id, PlanVersion = version,
            ActionHash = plan.ActionHash, RiskLevel = RiskLevel.R4, RequestedByUserId = plan.RequestedByUserId,
            RequestedAtUtc = DateTimeOffset.UtcNow, ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(30),
        };
        var action = new AgentAction
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, IncidentId = incident, PlanId = plan.Id, ApprovalId = approval.Id,
            IdempotencyKey = AgentAction.KeyFor(approval.Id), ActionType = plan.ActionType, TargetService = plan.TargetService,
            ParametersJson = plan.ParametersJson,
        };
        return (plan, approval, action);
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

    private async Task<(Guid Tenant, Guid Incident, Guid Task)> SeedAsync()
    {
        var tenant = Guid.NewGuid();
        await using var db = Context(tenant);
        db.Tenants.Add(new Tenant { Id = tenant, Name = "Test" });
        await db.SaveChangesAsync();
        var incident = new Incident
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, Number = $"INC-{Random.Shared.Next(1, 999999):000000}", Title = "t",
            Severity = IncidentSeverity.High, Status = IncidentStatus.Investigating,
        };
        var task = new InvestigationTask
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, IncidentId = incident.Id, Status = InvestigationTaskStatus.Succeeded,
            IdempotencyKey = "k", CreatedByUserId = Guid.NewGuid(), DeadlineAtUtc = DateTimeOffset.UtcNow.AddMinutes(10),
        };
        db.Incidents.Add(incident);
        db.InvestigationTasks.Add(task);
        await db.SaveChangesAsync();
        return (tenant, incident.Id, task.Id);
    }

    private OpsPilotDbContext Context(Guid? tenant) =>
        new(new DbContextOptionsBuilder<OpsPilotDbContext>().UseSqlServer(_connectionString).Options, tenant);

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
