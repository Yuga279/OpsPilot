using System.Text.Json;
using OpsPilot.Application.Remediation;
using OpsPilot.Application.Reports;
using OpsPilot.Application.Simulation;
using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Remediation;
using OpsPilot.Domain.Simulation;

namespace OpsPilot.Tests.Remediation;

public sealed class RemediationPolicyTests
{
    private static readonly PolicyTarget Payment = new("payment-api", "2.4.0", ["2.3.1", "2.4.0"]);

    private static Dictionary<string, JsonElement> Params(object value) =>
        JsonSerializer.SerializeToElement(value).EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());

    private static PolicyDecision Evaluate(string action, object parameters, IncidentEnvironment environment = IncidentEnvironment.Production,
        string? requestedEnvironment = null, PolicyTarget? target = null, bool noTarget = false) =>
        RemediationPolicy.Evaluate(new PolicyInput(action, "payment-api", environment, requestedEnvironment, Params(parameters), noTarget ? null : target ?? Payment));

    [Theory]
    [InlineData("ReadOnlyInvestigation", IncidentEnvironment.Staging, RiskLevel.R0)]
    [InlineData("ReadOnlyInvestigation", IncidentEnvironment.Production, RiskLevel.R0)]
    [InlineData("InvestigationNote", IncidentEnvironment.Development, RiskLevel.R1)]
    [InlineData("InvestigationNote", IncidentEnvironment.Production, RiskLevel.R1)]
    [InlineData("RestartService", IncidentEnvironment.Staging, RiskLevel.R2)]
    [InlineData("RestartService", IncidentEnvironment.Development, RiskLevel.R2)]
    [InlineData("RestartService", IncidentEnvironment.Production, RiskLevel.R3)]
    [InlineData("ScaleDeployment", IncidentEnvironment.Staging, RiskLevel.R2)]
    [InlineData("ScaleDeployment", IncidentEnvironment.Production, RiskLevel.R3)]
    [InlineData("RollbackDeployment", IncidentEnvironment.Staging, RiskLevel.R4)]
    [InlineData("RollbackDeployment", IncidentEnvironment.Production, RiskLevel.R4)]
    public void Every_action_and_environment_pair_has_the_matrix_risk(string action, IncidentEnvironment environment, RiskLevel expected)
    {
        Assert.Equal(expected, RemediationPolicy.RiskFor(action, environment));
        Assert.Equal(expected >= RiskLevel.R2, RemediationPolicy.RequiresApproval(expected));
        Assert.Equal(expected == RiskLevel.R4, RemediationPolicy.RequiresJustification(expected));
    }

    [Theory]
    [InlineData(IncidentEnvironment.Production, "R3")]
    [InlineData(IncidentEnvironment.Staging, "R2")]
    public void An_allowed_restart_gets_its_risk_and_needs_approval(IncidentEnvironment environment, string risk)
    {
        var decision = Evaluate("RestartService", new { replicas = (int?)null, to_version = (string?)null }, environment);
        Assert.True(decision.Allowed);
        Assert.Equal(risk, decision.RiskLevel.ToString());
        Assert.True(decision.RequiresApproval);
        Assert.False(decision.JustificationRequired);
        Assert.Empty(decision.Parameters);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(10, true)]
    [InlineData(11, false)]
    public void Replicas_are_bounded_from_1_to_10(int replicas, bool allowed)
    {
        var decision = Evaluate("ScaleDeployment", new { replicas });
        Assert.Equal(allowed, decision.Allowed);
        if (allowed)
            Assert.Equal((long)replicas, decision.Parameters["replicas"]);
    }

    [Theory]
    [InlineData("{\"replicas\": 2.5}")]
    [InlineData("{\"replicas\": \"4\"}")]
    [InlineData("{}")]
    public void Replicas_must_be_a_whole_number(string json)
    {
        var parameters = JsonDocument.Parse(json).RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
        var decision = RemediationPolicy.Evaluate(new PolicyInput("ScaleDeployment", "payment-api", IncidentEnvironment.Production, null, parameters, Payment));
        Assert.False(decision.Allowed);
    }

    [Fact]
    public void A_rollback_needs_a_version_from_the_history_that_is_not_deployed()
    {
        var allowed = Evaluate("RollbackDeployment", new { to_version = "2.3.1" });
        Assert.True(allowed.Allowed);
        Assert.Equal("R4", allowed.RiskLevel.ToString());
        Assert.True(allowed.JustificationRequired);

        Assert.Contains("not in", Assert.Single(Evaluate("RollbackDeployment", new { to_version = "1.0.0" }).Violations));
        Assert.Contains("already deployed", Assert.Single(Evaluate("RollbackDeployment", new { to_version = "2.4.0" }).Violations));
        Assert.False(Evaluate("RollbackDeployment", new { to_version = "2.3.1; rm -rf /" }).Allowed);
        Assert.False(Evaluate("RollbackDeployment", new { }).Allowed);
    }

    [Fact]
    public void Non_allowlisted_actions_unknown_targets_parameters_and_environments_are_refused()
    {
        Assert.Contains("not allowlisted", Assert.Single(Evaluate("DeleteDatabase", new { }).Violations));
        Assert.Null(Evaluate("DeleteDatabase", new { }).RiskLevel);
        Assert.False(Evaluate("ReadOnlyInvestigation", new { }).Allowed);
        Assert.Contains("does not exist", Assert.Single(Evaluate("RestartService", new { }, noTarget: true).Violations));
        Assert.Contains("not accepted", Assert.Single(Evaluate("RestartService", new { replicas = 3 }).Violations));
        Assert.Contains("does not match", Assert.Single(Evaluate("RestartService", new { }, requestedEnvironment: "Staging").Violations));
        // Null values are the runtime's way of saying "unused" and are dropped before checking.
        Assert.True(Evaluate("ScaleDeployment", new { replicas = 4, to_version = (string?)null }).Allowed);
    }
}

public sealed class ActionHashTests
{
    private static readonly Guid Incident = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static string Hash(string action = "RollbackDeployment", string target = "payment-api", object? version = null, int planVersion = 1,
        IncidentEnvironment environment = IncidentEnvironment.Production) =>
        ActionHash.Compute(Incident, action, target, environment,
            new Dictionary<string, object> { ["to_version"] = version ?? "2.3.1" }, planVersion);

    [Fact]
    public void The_hash_is_stable_and_changes_with_every_bound_field()
    {
        var hash = Hash();
        Assert.Equal(64, hash.Length);
        Assert.Equal(hash, Hash());
        Assert.NotEqual(hash, Hash(version: "2.3.0"));
        Assert.NotEqual(hash, Hash(target: "order-api"));
        Assert.NotEqual(hash, Hash(action: "RestartService"));
        Assert.NotEqual(hash, Hash(planVersion: 2));
        Assert.NotEqual(hash, Hash(environment: IncidentEnvironment.Staging));
    }

    [Fact]
    public void Canonical_json_sorts_keys_and_uses_ecmascript_escaping()
    {
        var json = ActionHash.Canonicalize(new Dictionary<string, object>
        {
            ["b"] = 2L,
            ["a"] = "x\"y\n\u0001é<",
            ["c"] = new Dictionary<string, object> { ["z"] = 1L, ["y"] = "v" },
        });
        Assert.Equal("{\"a\":\"x\\\"y\\n\\u0001é<\",\"b\":2,\"c\":{\"y\":\"v\",\"z\":1}}", json);
    }
}

public sealed class RecoveryEvaluatorTests
{
    // payment-api's healthy levels: error 0.3 %, p95 180 ms (threshold 216 ms), pool 35 %.
    private static readonly MetricSnapshot Healthy = new(0.3, 180, 35, "Healthy");
    private static readonly MetricSnapshot Incident = new(18, 2400, 100, "Unhealthy");

    [Theory]
    [InlineData(1.0, 216, 80, VerificationOutcome.Recovered)]
    [InlineData(1.01, 216, 80, VerificationOutcome.PartiallyRecovered)]
    [InlineData(1.0, 216.1, 80, VerificationOutcome.PartiallyRecovered)]
    [InlineData(1.0, 216, 80.1, VerificationOutcome.PartiallyRecovered)]
    public void Each_recovered_threshold_is_inclusive_at_its_boundary(double error, double p95, double pool, VerificationOutcome expected)
    {
        var result = RecoveryEvaluator.Evaluate(Incident, new MetricSnapshot(error, p95, pool, "Healthy"), Healthy);
        Assert.Equal(expected, result.Outcome);
    }

    [Fact]
    public void Halfway_back_is_inclusive_and_measured_from_the_pre_action_value()
    {
        // Pool: before 100, healthy 35 -> halfway is 67.5. Other metrics barely move.
        var atHalfway = RecoveryEvaluator.Evaluate(Incident, new MetricSnapshot(17, 2300, 67.5, "Unhealthy"), Healthy);
        Assert.Equal(VerificationOutcome.PartiallyRecovered, atHalfway.Outcome);
        Assert.True(atHalfway.Criteria.Single(c => c.Metric == "poolUtilizationPercent").MovedHalfway);

        var short_ = RecoveryEvaluator.Evaluate(Incident, new MetricSnapshot(17, 2300, 67.6, "Unhealthy"), Healthy);
        Assert.Equal(VerificationOutcome.NotRecovered, short_.Outcome);
        Assert.All(short_.Criteria, c => Assert.False(c.MovedHalfway));
    }

    [Fact]
    public void A_missing_metric_or_post_check_makes_verification_unavailable()
    {
        Assert.Equal(VerificationOutcome.VerificationUnavailable, RecoveryEvaluator.Evaluate(Incident, null, Healthy).Outcome);
        var partial = RecoveryEvaluator.Evaluate(Incident, new MetricSnapshot(0.2, null, 30, "Healthy"), Healthy);
        Assert.Equal(VerificationOutcome.VerificationUnavailable, partial.Outcome);
        Assert.Contains("p95Ms", partial.Reason);
    }

    [Fact]
    public void Without_a_baseline_recovery_is_still_decided_but_nothing_counts_as_halfway()
    {
        Assert.Equal(VerificationOutcome.Recovered, RecoveryEvaluator.Evaluate(null, new MetricSnapshot(0.3, 180, 35, "Healthy"), Healthy).Outcome);
        Assert.Equal(VerificationOutcome.NotRecovered, RecoveryEvaluator.Evaluate(null, new MetricSnapshot(7, 1000, 60, "Degraded"), Healthy).Outcome);
    }
}

public sealed class SimulatedActionEffectsTests
{
    private static readonly Guid Tenant = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 30, TimeSpan.Zero);
    private readonly SimulationEngine _engine = new(ScenarioCatalog.Default);

    private Dictionary<string, ServiceState> States() =>
        ScenarioCatalog.Default.CreateInitialStates(Tenant, Now).ToDictionary(x => x.ServiceKey, StringComparer.Ordinal);

    private VerificationResult Verify(string action, IReadOnlyDictionary<string, object> parameters)
    {
        var states = States();
        var before = RecoveryMetrics.Collect(_engine, Tenant, "payment-api", states, Now).Snapshot;
        SimulatedActionEffects.Apply(_engine.Scenario, action, "payment-api", parameters, states, Now);
        var after = RecoveryMetrics.Collect(_engine, Tenant, "payment-api", states, Now.AddSeconds(30)).Snapshot;
        return RecoveryEvaluator.Evaluate(before, after, RecoveryMetrics.Healthy(_engine.Scenario, "payment-api"));
    }

    [Fact]
    public void Rolling_back_the_faulty_version_recovers()
    {
        var result = Verify("RollbackDeployment", new Dictionary<string, object> { ["to_version"] = "2.3.1" });
        Assert.Equal(VerificationOutcome.Recovered, result.Outcome);
        Assert.All(result.Criteria, c => Assert.True(c.Met));
    }

    [Fact]
    public void A_restart_partially_recovers_and_the_leak_returns()
    {
        var result = Verify("RestartService", new Dictionary<string, object>());
        Assert.Equal(VerificationOutcome.PartiallyRecovered, result.Outcome);

        var states = States();
        SimulatedActionEffects.Apply(_engine.Scenario, "RestartService", "payment-api", new Dictionary<string, object>(), states, Now);
        var soon = RecoveryMetrics.Collect(_engine, Tenant, "payment-api", states, Now).Snapshot;
        var later = RecoveryMetrics.Collect(_engine, Tenant, "payment-api", states, Now.AddMinutes(20)).Snapshot;
        Assert.True(later.PoolUtilizationPercent > soon.PoolUtilizationPercent);
        Assert.Equal(100, later.PoolUtilizationPercent);
    }

    [Fact]
    public void Scaling_adds_capacity_but_the_leak_continues()
    {
        var states = States();
        var outcome = SimulatedActionEffects.Apply(_engine.Scenario, "ScaleDeployment", "payment-api",
            new Dictionary<string, object> { ["replicas"] = 6L }, states, Now);
        Assert.Equal(6, states["payment-api"].Replicas);
        Assert.Equal(SimulatedActionEffects.CapacityAddedLeakContinues, outcome.Effect);
        Assert.Equal(VerificationOutcome.NotRecovered, Verify("ScaleDeployment", new Dictionary<string, object> { ["replicas"] = 6L }).Outcome);
    }

    [Fact]
    public void Rolling_back_to_the_faulty_version_keeps_the_fault()
    {
        var states = States();
        states["payment-api"].DeployedVersion = "2.3.1";
        var outcome = SimulatedActionEffects.Apply(_engine.Scenario, "RollbackDeployment", "payment-api",
            new Dictionary<string, object> { ["to_version"] = "2.4.0" }, states, Now);
        Assert.Equal(SimulatedActionEffects.StateChangedOnly, outcome.Effect);
        Assert.Equal("payment-db-pool-exhaustion", states["payment-api"].ActiveScenario);
    }
}

public sealed class ReportNarrativeValidatorTests
{
    private static readonly Guid ActionId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid ApprovalId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");

    private static ReportFacts Facts(bool withAction = true) => new(
        new ReportIncidentFacts(Guid.Parse("33333333-3333-3333-3333-333333333333"), "INC-000001", "Payment failures", "High", "Production",
            "Resolved", "payment-api", DateTimeOffset.UnixEpoch, null, null, false),
        [], [], [],
        withAction
            ? [new ReportRemediationFact(Guid.NewGuid(), 1, "RollbackDeployment", "payment-api", "Production",
                new Dictionary<string, object> { ["to_version"] = "2.3.1" }, "R4", "Executed", new ReportActionFact(ActionId, "Succeeded", 1))]
            : [],
        withAction ? [new ReportApprovalFact(ApprovalId, 1, "Approved", "Engineer", "Approver", "ok", DateTimeOffset.UnixEpoch)] : [],
        null);

    private static ReportNarrative Narrative(string summary) => new(summary, ["Risk."], ["Follow up."]);

    [Fact]
    public void A_narrative_about_records_that_exist_is_accepted()
    {
        Assert.Null(ReportNarrativeValidator.Validate(Narrative($"Rolled back after approval {ApprovalId}."), [ActionId.ToString()], Facts()));
    }

    [Fact]
    public void Unknown_references_and_ids_in_text_are_rejected()
    {
        var stranger = Guid.NewGuid().ToString();
        Assert.Contains("not a record", ReportNarrativeValidator.Validate(Narrative("Fine."), [stranger], Facts()));
        Assert.Contains("not a record", ReportNarrativeValidator.Validate(Narrative($"Action {stranger} ran."), [], Facts()));
        Assert.Contains("not a record", ReportNarrativeValidator.Validate(new ReportNarrative("Fine.", [$"See {stranger}"], []), [], Facts()));
    }

    [Fact]
    public void The_summary_cannot_introduce_actions_or_approvals_that_do_not_exist()
    {
        Assert.Contains("RestartService", ReportNarrativeValidator.Validate(Narrative("The service was restarted and recovered."), [], Facts()));
        Assert.Contains("RollbackDeployment", ReportNarrativeValidator.Validate(Narrative("A rollback fixed it."), [], Facts(withAction: false)));
        Assert.Contains("approval", ReportNarrativeValidator.Validate(Narrative("It was approved by the on-call lead."), [], Facts(withAction: false)));
        Assert.Contains("ScaleDeployment", ReportNarrativeValidator.Validate(Narrative("The deployment was scaled to 6 replicas."), [], Facts()));
        // Describing behaviour or giving advice is not a claim that the action happened.
        Assert.Null(ReportNarrativeValidator.Validate(Narrative("After the rollback the service restarts cleanly; scale up if load grows."), [], Facts()));
        // Recommending an action that did not happen is allowed outside the summary.
        Assert.Null(ReportNarrativeValidator.Validate(new ReportNarrative("Resolved manually.", ["Consider a restart."], ["Roll back if it recurs."]), [], Facts(withAction: false)));
    }

    [Theory]
    [InlineData("See https://evil.example/?d=facts for details.")]
    [InlineData("Details at www.evil.example.")]
    [InlineData("Rolled back. ![x](/pixel.png)")]
    [InlineData("Rolled back. [click here] (somewhere)")]
    [InlineData("Write to mailto:someone")]
    public void A_narrative_with_a_link_is_rejected_without_echoing_it(string summary)
    {
        var reason = ReportNarrativeValidator.Validate(Narrative(summary), [], Facts());
        Assert.Equal("The narrative contains a link or URL, which is not allowed.", reason);
        Assert.Null(ReportNarrativeValidator.Validate(Narrative("Rolled back at 10:30; p95 fell to 180 ms."), [], Facts()));
    }

    [Fact]
    public void Length_limits_are_enforced()
    {
        Assert.NotNull(ReportNarrativeValidator.Validate(Narrative(new string('a', 2001)), [], Facts()));
        Assert.NotNull(ReportNarrativeValidator.Validate(new ReportNarrative("ok", ["1", "2", "3", "4", "5", "6"], []), [], Facts()));
    }

    [Fact]
    public void The_markdown_keeps_facts_and_narrative_apart_and_escapes_untrusted_text()
    {
        var facts = Facts() with { Incident = Facts().Incident with { Title = "<script>alert(1)</script>\n# injected" } };
        var markdown = ReportMarkdownRenderer.Render(facts, Narrative("Rolled back."), "openrouter", "m", 1, DateTimeOffset.UnixEpoch);
        Assert.True(markdown.IndexOf("## Facts", StringComparison.Ordinal) < markdown.IndexOf("## Narrative (model-written)", StringComparison.Ordinal));
        Assert.Contains("Written by openrouter/m", markdown);
        Assert.DoesNotContain("<script>", markdown);
        Assert.DoesNotContain("\n# injected", markdown);
        var factsOnly = ReportMarkdownRenderer.Render(facts, null, null, null, 1, DateTimeOffset.UnixEpoch);
        Assert.Contains("Not available", factsOnly);
    }

    [Fact]
    public void Untrusted_text_cannot_form_links_images_emphasis_or_blocks()
    {
        var narrative = new ReportNarrative("![x](https://evil.example/?d=1) **bold** `code` [a](b) &amp; ~~gone~~", ["- nested", "1. numbered"], ["> quoted"]);
        var markdown = ReportMarkdownRenderer.Render(Facts(), narrative, "openrouter", "m", 1, DateTimeOffset.UnixEpoch);
        Assert.Contains(@"\!\[x\]\(https://evil.example/?d=1\)", markdown);
        Assert.Contains(@"\*\*bold\*\*", markdown);
        Assert.Contains(@"\`code\`", markdown);
        Assert.Contains(@"&amp;amp;", markdown);
        Assert.Contains(@"\~\~gone\~\~", markdown);
        Assert.Contains(@"- \- nested", markdown);
        Assert.Contains(@"- 1\. numbered", markdown);
        Assert.Contains("- &gt; quoted", markdown);
        Assert.DoesNotContain("](", markdown.Replace(@"\](", string.Empty, StringComparison.Ordinal));
    }
}
