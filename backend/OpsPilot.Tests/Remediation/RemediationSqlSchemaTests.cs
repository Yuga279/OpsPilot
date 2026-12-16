using Npgsql;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Investigations;
using OpsPilot.Domain.Remediation;
using OpsPilot.Domain.Simulation;
using OpsPilot.Domain.Tenancy;
using OpsPilot.Infrastructure.Persistence;
using OpsPilot.Tests.Support;
using OpsPilot.Tests.Investigations;

namespace OpsPilot.Tests.Remediation;

/// <summary>Runs the real migration scripts, including 005-remediation.sql and its tenant-scoped foreign keys, on a disposable PostgreSQL database (ADR 0015).</summary>
public sealed class RemediationSqlSchemaTests : IAsyncLifetime
{
    private PostgresTestDatabase? _database;

    [PostgresFact]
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

        Assert.NotEqual(0u, (await db.RemediationPlans.SingleAsync()).RowVersion);
        Assert.NotEqual(0u, (await db.Approvals.SingleAsync()).RowVersion);
        Assert.NotEqual(0u, (await db.AgentActions.SingleAsync()).RowVersion);
        Assert.Single(await db.RecoveryVerifications.ToListAsync());
        Assert.Single(await db.IncidentReports.ToListAsync());
        Assert.Single(await db.AppliedSimulatedActions.ToListAsync());
        Assert.Equal(EvidenceKind.PostActionCheck, (await db.IncidentEvidenceItems.SingleAsync()).Kind);
    }

    [Trait("Category", "FailureInjection")]
    [PostgresFact]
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
        Assert.Contains("ck_approvals_decider_is_not_requester", violation.InnerException!.Message);
    }

    [PostgresFact]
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
            Assert.Contains("fk_remediation_plans_incidents_tenant", violation.InnerException!.Message);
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
            Assert.Contains("fk_incident_evidence_tasks_tenant", violation.InnerException!.Message);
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
    [PostgresFact]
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
        Assert.True(OpsPilotDatabase.IsUniqueViolation(exception));
        db.ChangeTracker.Clear();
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

    public async Task InitializeAsync() => _database = await PostgresTestDatabase.CreateAsync("remediation");

    public async Task DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }

    private Task ApplyMigrationsAsync() => _database!.ApplySchemaScriptsAsync();

    private OpsPilotDbContext Context(Guid? tenant) => _database!.Context(tenant);
}
