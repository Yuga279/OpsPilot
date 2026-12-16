using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Application.Investigations;
using OpsPilot.Application.Remediation;
using OpsPilot.Application.Reports;
using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Investigations;
using OpsPilot.Domain.Remediation;
using OpsPilot.Infrastructure.Persistence;
using OpsPilot.Tests.Investigations;
using OpsPilot.Worker;

namespace OpsPilot.Tests.Remediation;

public sealed class RemediationWorkerTests : IAsyncLifetime
{
    private readonly RemediationHarness _h = new();
    private static readonly Guid TenantA = InvestigationApiFactory.TenantA;
    private static readonly OutboxHandlingContext Context = new(5);

    public async Task InitializeAsync() => await _h.Api.SeedAsync();

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private OpsPilotDbContext Db() => _h.Api.NewContext(TenantA);

    private static OutboxDispatchMessage Execute(Guid action, int attempts = 1) =>
        RemediationHarness.ActionMessage(TenantA, RemediationMessageTypes.ExecuteAction, action, attempts);

    private static OutboxDispatchMessage Verify(Guid action) =>
        RemediationHarness.ActionMessage(TenantA, RemediationMessageTypes.VerifyAction, action);

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task Acceptance_a_rollback_executes_once_recovers_resolves_and_reports_facts_from_sql()
    {
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync();
        var (plan, approval, action) = await _h.RequestAndApproveAsync(incident);

        // Duplicate execute messages cause one execution.
        Assert.Equal(OutboxHandlerResult.Succeeded, await _h.ExecuteHandler().HandleAsync(Execute(action), Context, default));
        Assert.Equal(OutboxHandlerResult.Succeeded, await _h.ExecuteHandler().HandleAsync(Execute(action), Context, default));
        await using (var db = Db())
        {
            Assert.Equal(1, await db.AppliedSimulatedActions.CountAsync());
            var stored = await db.AgentActions.SingleAsync();
            Assert.Equal(AgentActionStatus.Succeeded, stored.Status);
            Assert.Equal(1, stored.Attempt);
            Assert.Equal(IncidentStatus.Verifying, (await db.Incidents.SingleAsync(x => x.Id == incident)).Status);
            Assert.Equal(1, await db.OutboxMessages.CountAsync(x => x.Type == RemediationMessageTypes.VerifyAction));
            var payment = await db.ServiceStates.SingleAsync(x => x.ServiceKey == "payment-api");
            Assert.Equal("2.3.1", payment.DeployedVersion);
            // The fault is off (no start time) but the tenant keeps its scenario (SimulationScenarios).
            Assert.Null(payment.ScenarioStartedAtUtc);
            Assert.Equal("payment-db-pool-exhaustion", payment.ActiveScenario);
            Assert.Equal(EvidenceKind.PreActionBaseline, (await db.IncidentEvidenceItems.SingleAsync(x => x.Id == stored.BaselineEvidenceId)).Kind);
        }

        Assert.Equal(OutboxHandlerResult.Succeeded, await _h.VerifyHandler().HandleAsync(Verify(action), Context, default));
        Assert.Equal(OutboxHandlerResult.Succeeded, await _h.VerifyHandler().HandleAsync(Verify(action), Context, default));
        foreach (var message in await _h.MessagesAsync(RemediationMessageTypes.GenerateReport))
            Assert.Equal(OutboxHandlerResult.Succeeded, await _h.ReportHandler().HandleAsync(message, Context, default));

        await using var check = Db();
        var verification = await check.RecoveryVerifications.SingleAsync();
        Assert.Equal(VerificationOutcome.Recovered, verification.Outcome);
        var resolved = await check.Incidents.SingleAsync(x => x.Id == incident);
        Assert.Equal(IncidentStatus.Resolved, resolved.Status);
        Assert.False(resolved.ManualResolution);
        Assert.Contains("verified by OpsPilot", resolved.ResolutionNote);
        Assert.Equal(1, await check.IncidentEvidenceItems.CountAsync(x => x.Kind == EvidenceKind.PostActionCheck));

        var report = await check.IncidentReports.SingleAsync();
        Assert.Equal(IncidentReportStatus.Ready, report.Status);
        Assert.Equal("openrouter", report.Provider);
        var facts = ReportJson.Deserialize<ReportFacts>(report.FactsJson)!;
        Assert.Equal(resolved.Number, facts.Incident.Number);
        Assert.Equal("Resolved", facts.Incident.Status);
        var remediation = Assert.Single(facts.Remediation);
        Assert.Equal(plan, remediation.PlanId);
        Assert.Equal(action, remediation.Action!.Id);
        Assert.Equal("2.3.1", remediation.Parameters["to_version"].ToString());
        var approvalFact = Assert.Single(facts.Approvals);
        Assert.Equal(approval, approvalFact.Id);
        Assert.Equal("Approver 1", approvalFact.DecidedBy);
        Assert.Equal("Recovered", facts.Verification!.Outcome);
        Assert.Equal("Connection leak in 2.4.0", Assert.Single(facts.Hypotheses).Title);
        Assert.Contains(facts.Timeline, t => t.Kind == "Action" && t.RefId == action.ToString());
        Assert.Contains("RollbackDeployment", report.Markdown);
    }

    [Fact]
    public async Task A_restart_gives_partial_recovery_and_fails_the_incident()
    {
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync("RestartService");
        var (_, _, action) = await _h.RequestAndApproveAsync(incident);
        await _h.RunWorkerAsync(action);
        await using var db = Db();
        Assert.Equal(VerificationOutcome.PartiallyRecovered, (await db.RecoveryVerifications.SingleAsync()).Outcome);
        Assert.Equal(IncidentStatus.Failed, (await db.Incidents.SingleAsync(x => x.Id == incident)).Status);
        Assert.Equal(IncidentReportStatus.Ready, (await db.IncidentReports.SingleAsync()).Status);
    }

    [Fact]
    public async Task Scaling_gives_no_recovery()
    {
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync("ScaleDeployment");
        var (_, _, action) = await _h.RequestAndApproveAsync(incident);
        await _h.RunWorkerAsync(action);
        await using var db = Db();
        Assert.Equal(VerificationOutcome.NotRecovered, (await db.RecoveryVerifications.SingleAsync()).Outcome);
        Assert.Equal(6, (await db.ServiceStates.SingleAsync(x => x.ServiceKey == "payment-api")).Replicas);
        Assert.Equal(IncidentStatus.Failed, (await db.Incidents.SingleAsync(x => x.Id == incident)).Status);
    }

    [Fact]
    public async Task Unavailable_metrics_give_verification_unavailable()
    {
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync();
        var (_, _, action) = await _h.RequestAndApproveAsync(incident);
        await _h.ExecuteHandler().HandleAsync(Execute(action), Context, default);
        _h.Faults.MetricsUnavailable = 1;
        await _h.VerifyHandler().HandleAsync(Verify(action), Context, default);
        await using var db = Db();
        var verification = await db.RecoveryVerifications.SingleAsync();
        Assert.Equal(VerificationOutcome.VerificationUnavailable, verification.Outcome);
        Assert.Equal(IncidentStatus.Failed, (await db.Incidents.SingleAsync(x => x.Id == incident)).Status);
        Assert.Equal(0, await db.IncidentEvidenceItems.CountAsync(x => x.Kind == EvidenceKind.PostActionCheck));
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_timeout_after_applying_is_reconciled_without_applying_twice()
    {
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync();
        var (_, _, action) = await _h.RequestAndApproveAsync(incident);
        _h.Faults.TimeoutAfterApply = 1;

        Assert.IsType<OutboxHandlerResult.RetryResult>(await _h.ExecuteHandler().HandleAsync(Execute(action), Context, default));
        await using (var db = Db())
        {
            Assert.Equal(AgentActionStatus.Unknown, (await db.AgentActions.SingleAsync()).Status);
            Assert.Equal(1, await db.AppliedSimulatedActions.CountAsync());
        }

        Assert.Equal(OutboxHandlerResult.Succeeded, await _h.ExecuteHandler().HandleAsync(Execute(action, attempts: 2), Context, default));
        await using var check = Db();
        var stored = await check.AgentActions.SingleAsync();
        Assert.Equal(AgentActionStatus.Succeeded, stored.Status);
        Assert.Equal(1, stored.Attempt);
        Assert.Equal(1, await check.AppliedSimulatedActions.CountAsync());
        // Applied once: the previous version is still the original one, not 2.3.1 from a second rollback.
        Assert.Equal("2.4.0", (await check.ServiceStates.SingleAsync(x => x.ServiceKey == "payment-api")).PreviousVersion);
        Assert.Contains(await check.AuditEvents.Select(x => x.Action).ToListAsync(), a => a == "action.unknown");
        Assert.Contains(await check.AuditEvents.Select(x => x.Action).ToListAsync(), a => a == "action.reconciled");
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_timeout_before_applying_is_retried_and_applies_once()
    {
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync();
        var (_, _, action) = await _h.RequestAndApproveAsync(incident);
        _h.Faults.TimeoutBeforeApply = 1;
        Assert.IsType<OutboxHandlerResult.RetryResult>(await _h.ExecuteHandler().HandleAsync(Execute(action), Context, default));
        await using (var db = Db())
            Assert.Equal(0, await db.AppliedSimulatedActions.CountAsync());

        Assert.Equal(OutboxHandlerResult.Succeeded, await _h.ExecuteHandler().HandleAsync(Execute(action, attempts: 2), Context, default));
        await using var check = Db();
        Assert.Equal(1, await check.AppliedSimulatedActions.CountAsync());
        var stored = await check.AgentActions.SingleAsync();
        Assert.Equal(AgentActionStatus.Succeeded, stored.Status);
        Assert.Equal(2, stored.Attempt);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_timeout_on_the_final_attempt_with_nothing_applied_fails_the_action()
    {
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync();
        var (_, _, action) = await _h.RequestAndApproveAsync(incident);
        _h.Faults.TimeoutBeforeApply = 1;
        Assert.Equal(OutboxHandlerResult.Succeeded, await _h.ExecuteHandler().HandleAsync(Execute(action, attempts: 5), Context, default));
        await using var db = Db();
        Assert.Equal("executor_timeout", (await db.AgentActions.SingleAsync()).ErrorCode);
        Assert.Equal(AgentActionStatus.Failed, (await db.AgentActions.SingleAsync()).Status);
        Assert.Equal(IncidentStatus.Failed, (await db.Incidents.SingleAsync(x => x.Id == incident)).Status);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task An_executor_failure_fails_the_action_and_the_incident()
    {
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync();
        var (_, _, action) = await _h.RequestAndApproveAsync(incident);
        _h.Faults.Fail = 1;
        Assert.Equal(OutboxHandlerResult.Succeeded, await _h.ExecuteHandler().HandleAsync(Execute(action), Context, default));
        await using var db = Db();
        Assert.Equal(AgentActionStatus.Failed, (await db.AgentActions.SingleAsync()).Status);
        Assert.Equal(RemediationPlanStatus.Failed, (await db.RemediationPlans.SingleAsync()).Status);
        Assert.Equal(IncidentStatus.Failed, (await db.Incidents.SingleAsync(x => x.Id == incident)).Status);
        Assert.Equal(0, await db.AppliedSimulatedActions.CountAsync());
    }

    [Trait("Category", "FailureInjection")]
    [Theory]
    [InlineData("tampered-parameters")]
    [InlineData("rejected")]
    [InlineData("expired-before-decision")]
    [InlineData("used-by-another-action")]
    [InlineData("incident-no-longer-remediating")]
    [InlineData("approved-too-long-ago")]
    public async Task An_action_that_is_no_longer_authorized_is_refused_before_applying(string scenario)
    {
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync();
        var (_, _, action) = await _h.RequestAndApproveAsync(incident);
        await using (var db = Db())
        {
            var approval = await db.Approvals.SingleAsync();
            switch (scenario)
            {
                case "tampered-parameters":
                    var plan = await db.RemediationPlans.SingleAsync();
                    plan.ParametersJson = "{\"to_version\":\"2.4.0\"}";
                    break;
                case "rejected":
                    approval.Status = ApprovalStatus.Rejected;
                    break;
                case "expired-before-decision":
                    approval.DecidedAtUtc = approval.ExpiresAtUtc.AddSeconds(1);
                    break;
                case "used-by-another-action":
                    approval.ConsumedByActionId = Guid.NewGuid();
                    break;
                case "incident-no-longer-remediating":
                    (await db.Incidents.SingleAsync(x => x.Id == incident)).Status = IncidentStatus.Resolved;
                    break;
                case "approved-too-long-ago":
                    _h.Clock.Advance(TimeSpan.FromMinutes(61));
                    break;
            }
            await db.SaveChangesAsync();
        }

        Assert.Equal(OutboxHandlerResult.Succeeded, await _h.ExecuteHandler().HandleAsync(Execute(action), Context, default));
        await using var check = Db();
        var stored = await check.AgentActions.SingleAsync();
        Assert.Equal(AgentActionStatus.Failed, stored.Status);
        Assert.Equal("approval_invalid", stored.ErrorCode);
        Assert.Equal(0, await check.AppliedSimulatedActions.CountAsync());
        Assert.Equal("2.4.0", (await check.ServiceStates.SingleAsync(x => x.ServiceKey == "payment-api")).DeployedVersion);
        Assert.Contains(await check.AuditEvents.Select(x => x.Action).ToListAsync(), a => a == "action.refused");
    }

    [Fact]
    public async Task A_narrative_that_invents_an_action_fails_the_report_but_keeps_the_facts()
    {
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync("ScaleDeployment");
        var (_, _, action) = await _h.RequestAndApproveAsync(incident);
        _h.Narrative.Respond = facts => FakeNarrativeClient.Default(facts) with
        {
            Narrative = new ReportNarrative("The service was restarted and then recovered.", [], []),
        };
        await _h.RunWorkerAsync(action);

        await using var db = Db();
        var report = await db.IncidentReports.SingleAsync();
        Assert.Equal(IncidentReportStatus.Failed, report.Status);
        Assert.Contains("RestartService", report.ErrorMessage);
        Assert.Null(report.NarrativeJson);
        Assert.NotNull(ReportJson.Deserialize<ReportFacts>(report.FactsJson));
        Assert.Contains("## Facts", report.Markdown);
        Assert.Contains("Not available", report.Markdown);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failing_report_run_retries_then_fails_the_report_on_the_final_attempt(bool unexpectedError)
    {
        var incident = await _h.Api.SeedIncidentAsync(TenantA, IncidentStatus.Resolved);
        await using (var db = Db())
        {
            var (report, message) = RemediationLifecycle.QueueReport(TenantA, incident, 1, ReportTrigger.ManualResolution, "corr");
            db.IncidentReports.Add(report);
            db.OutboxMessages.Add(message);
            await db.SaveChangesAsync();
        }
        // An unexpected error (not an Agent Runtime error) must not leave the report Generating either.
        _h.Narrative.Exception = unexpectedError
            ? new InvalidOperationException("unexpected")
            : new AgentRuntimeException("agent_unavailable", "down", retryable: true);
        var pending = Assert.Single(await _h.MessagesAsync(RemediationMessageTypes.GenerateReport));
        Assert.IsType<OutboxHandlerResult.RetryResult>(await _h.ReportHandler().HandleAsync(pending, Context, default));
        var final = pending with { Attempts = 5 };
        Assert.Equal(OutboxHandlerResult.Succeeded, await _h.ReportHandler().HandleAsync(final, Context, default));
        await using var check = Db();
        Assert.Equal(IncidentReportStatus.Failed, (await check.IncidentReports.SingleAsync()).Status);
    }

    [Fact]
    public async Task Worker_handlers_stay_inside_the_message_tenant()
    {
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync();
        var (_, _, action) = await _h.RequestAndApproveAsync(incident);
        var foreign = RemediationHarness.ActionMessage(InvestigationApiFactory.TenantB, RemediationMessageTypes.ExecuteAction, action);
        Assert.IsType<OutboxHandlerResult.DeadLetterResult>(await _h.ExecuteHandler().HandleAsync(foreign, Context, default));
        await using var db = Db();
        Assert.Equal(AgentActionStatus.Pending, (await db.AgentActions.SingleAsync()).Status);
    }
}
