using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Application.Remediation;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Remediation;
using OpsPilot.Tests.Investigations;

namespace OpsPilot.Tests.Remediation;

public sealed class RemediationApiTests : IAsyncLifetime
{
    private readonly RemediationHarness _h = new();
    private static readonly Guid TenantA = InvestigationApiFactory.TenantA;

    public async Task InitializeAsync() => await _h.Api.SeedAsync();

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task AssertProblem(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"Expected {status}, got {response.StatusCode}: {body}");
        Assert.Contains($"/problems/{code}", body);
    }

    private async Task<(JsonElement Body, Guid ApprovalId, string Hash)> RequestAsync(Guid incident, object? body = null, Guid? user = null)
    {
        var client = await _h.ClientAsync(user ?? InvestigationApiFactory.EngineerA);
        var response = await RemediationHarness.RequestAsync(client, incident, body);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = await Json(response);
        var approval = json.GetProperty("approval");
        return (json, approval.GetProperty("id").GetGuid(), approval.GetProperty("actionHash").GetString()!);
    }

    private async Task<Incident> IncidentAsync(Guid id)
    {
        await using var db = _h.Api.NewContext(TenantA);
        return await db.Incidents.AsNoTracking().SingleAsync(x => x.Id == id);
    }

    [Fact]
    public async Task An_engineer_requests_a_rollback_and_gets_an_R4_plan_bound_by_hash_awaiting_approval()
    {
        var (incident, task) = await _h.SeedInvestigatedIncidentAsync();
        var (body, approvalId, hash) = await RequestAsync(incident, new { justification = "Checkout is down." });

        var plan = body.GetProperty("plan");
        Assert.Equal(1, plan.GetProperty("version").GetInt32());
        Assert.Equal("R4", plan.GetProperty("riskLevel").GetString());
        Assert.Equal("2.3.1", plan.GetProperty("parameters").GetProperty("to_version").GetString());
        Assert.Equal(task, plan.GetProperty("sourceTaskId").GetGuid());
        Assert.Equal("Requested", plan.GetProperty("status").GetString());
        Assert.Equal(hash, plan.GetProperty("actionHash").GetString());
        Assert.True(body.GetProperty("policy").GetProperty("justificationRequired").GetBoolean());
        var approval = body.GetProperty("approval");
        Assert.Equal("Pending", approval.GetProperty("status").GetString());
        Assert.False(approval.GetProperty("canDecide").GetBoolean());
        Assert.Equal(_h.Clock.GetUtcNow().AddMinutes(30), approval.GetProperty("expiresAtUtc").GetDateTimeOffset());
        Assert.Equal(IncidentStatus.AwaitingApproval, (await IncidentAsync(incident)).Status);

        var expected = ActionHash.Compute(incident, "RollbackDeployment", "payment-api", IncidentEnvironment.Production,
            new Dictionary<string, object> { ["to_version"] = "2.3.1" }, 1);
        Assert.Equal(expected, hash);
        Assert.NotEqual(Guid.Empty, approvalId);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task Request_validation_roles_isolation_and_idempotency()
    {
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync();
        var engineer = await _h.ClientAsync(InvestigationApiFactory.EngineerA);
        await AssertProblem(await RemediationHarness.RequestAsync(engineer, incident, key: ""), HttpStatusCode.BadRequest, "idempotency-key-required");
        var viewer = await _h.ClientAsync(InvestigationApiFactory.ViewerA);
        Assert.Equal(HttpStatusCode.Forbidden, (await RemediationHarness.RequestAsync(viewer, incident)).StatusCode);
        var other = await _h.ClientAsync(InvestigationApiFactory.EngineerB);
        Assert.Equal(HttpStatusCode.NotFound, (await RemediationHarness.RequestAsync(other, incident)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/incidents/{incident}/remediation")).StatusCode);

        var first = await RemediationHarness.RequestAsync(engineer, incident, key: "same-key");
        var replay = await RemediationHarness.RequestAsync(engineer, incident, key: "same-key");
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal((await Json(first)).GetProperty("plan").GetProperty("id").GetGuid(), (await Json(replay)).GetProperty("plan").GetProperty("id").GetGuid());
        await using var db = _h.Api.NewContext(TenantA);
        Assert.Equal(1, await db.RemediationPlans.CountAsync());
        Assert.Equal(1, await db.Approvals.CountAsync());
    }

    [Fact]
    public async Task Policy_violations_and_missing_proposals_are_refused()
    {
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync("ScaleDeployment");
        var engineer = await _h.ClientAsync(InvestigationApiFactory.EngineerA);
        var refused = await RemediationHarness.RequestAsync(engineer, incident, new { parameters = new { replicas = 25 } });
        await AssertProblem(refused, HttpStatusCode.UnprocessableEntity, "policy-violation");
        Assert.Contains("from 1 to 10", await refused.Content.ReadAsStringAsync());
        Assert.Equal(IncidentStatus.Investigating, (await IncidentAsync(incident)).Status);

        var bare = await _h.Api.SeedIncidentAsync(TenantA, IncidentStatus.Investigating);
        await AssertProblem(await RemediationHarness.RequestAsync(engineer, bare), HttpStatusCode.Conflict, "no-proposal");
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task Parameter_edits_create_a_new_version_that_supersedes_the_open_approval()
    {
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync("ScaleDeployment");
        var (_, firstApproval, firstHash) = await RequestAsync(incident);
        var (second, secondApproval, secondHash) = await RequestAsync(incident, new { parameters = new { replicas = 8 } });

        Assert.Equal(2, second.GetProperty("plan").GetProperty("version").GetInt32());
        Assert.Equal(8, second.GetProperty("plan").GetProperty("parameters").GetProperty("replicas").GetInt32());
        Assert.Equal(6, second.GetProperty("plan").GetProperty("proposedParameters").GetProperty("replicas").GetInt32());
        Assert.NotEqual(firstHash, secondHash);

        var approver = await _h.ClientAsync(InvestigationApiFactory.ApproverA);
        await AssertProblem(await RemediationHarness.DecideAsync(approver, firstApproval, "Approve", firstHash), HttpStatusCode.Conflict, "approval-invalidated");
        // Reviewing the old action against the new approval is a hash mismatch.
        await AssertProblem(await RemediationHarness.DecideAsync(approver, secondApproval, "Approve", firstHash), HttpStatusCode.Conflict, "hash-mismatch");

        var overview = await Json(await approver.GetAsync($"/api/incidents/{incident}/remediation"));
        var items = overview.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["Requested", "Superseded"], items.Select(i => i.GetProperty("plan").GetProperty("status").GetString()!).ToArray());
        Assert.Equal("Invalidated", items[1].GetProperty("approval").GetProperty("status").GetString());
        Assert.True(items[0].GetProperty("approval").GetProperty("canDecide").GetBoolean());
        Assert.Equal("R3", overview.GetProperty("proposal").GetProperty("policy").GetProperty("riskLevel").GetString());
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task Separation_of_duties_roles_justification_and_one_execution_per_approval()
    {
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync();
        // An Approver who requests cannot approve their own request.
        var (_, approvalId, hash) = await RequestAsync(incident, user: InvestigationApiFactory.ApproverA);
        var requester = await _h.ClientAsync(InvestigationApiFactory.ApproverA);
        await AssertProblem(await RemediationHarness.DecideAsync(requester, approvalId, "Approve", hash, "ok"), HttpStatusCode.Forbidden, "requester-cannot-decide");
        Assert.Equal(HttpStatusCode.Forbidden, (await RemediationHarness.DecideAsync(await _h.ClientAsync(InvestigationApiFactory.EngineerA), approvalId, "Approve", hash, "ok")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await RemediationHarness.DecideAsync(await _h.ClientAsync(InvestigationApiFactory.ViewerA), approvalId, "Approve", hash, "ok")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await RemediationHarness.DecideAsync(await _h.ClientAsync(InvestigationApiFactory.ApproverB), approvalId, "Approve", hash, "ok")).StatusCode);

        var approver = await _h.ClientAsync(InvestigationApiFactory.ApproverA2);
        await AssertProblem(await RemediationHarness.DecideAsync(approver, approvalId, "Approve", hash), HttpStatusCode.UnprocessableEntity, "justification-required");

        var approved = await RemediationHarness.DecideAsync(approver, approvalId, "Approve", hash, "Runbook step 1.");
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var again = await RemediationHarness.DecideAsync(approver, approvalId, "Approve", hash, "Runbook step 1.");
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal((await Json(approved)).GetProperty("action").GetProperty("id").GetGuid(), (await Json(again)).GetProperty("action").GetProperty("id").GetGuid());
        await AssertProblem(await RemediationHarness.DecideAsync(approver, approvalId, "Reject", hash), HttpStatusCode.Conflict, "approval-decided");

        await using var db = _h.Api.NewContext(TenantA);
        var action = await db.AgentActions.SingleAsync();
        Assert.Equal($"approval:{approvalId:D}", action.IdempotencyKey);
        Assert.Equal(AgentActionStatus.Pending, action.Status);
        Assert.Equal(1, await db.OutboxMessages.CountAsync(x => x.Type == RemediationMessageTypes.ExecuteAction));
        Assert.Equal(IncidentStatus.Remediating, (await db.Incidents.SingleAsync(x => x.Id == incident)).Status);
        Assert.Equal(RemediationPlanStatus.Approved, (await db.RemediationPlans.SingleAsync()).Status);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_rejection_returns_the_incident_to_triaging_and_nothing_executes()
    {
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync();
        var (_, approvalId, hash) = await RequestAsync(incident);
        var approver = await _h.ClientAsync(InvestigationApiFactory.ApproverA);
        var rejected = await RemediationHarness.DecideAsync(approver, approvalId, "Reject", hash, "Try a restart first.");
        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        Assert.Equal("Rejected", (await Json(rejected)).GetProperty("approval").GetProperty("status").GetString());

        await using var db = _h.Api.NewContext(TenantA);
        Assert.Empty(await db.AgentActions.ToListAsync());
        Assert.Equal(IncidentStatus.Triaging, (await db.Incidents.SingleAsync(x => x.Id == incident)).Status);
        // The Engineer may request again from Triaging.
        await RequestAsync(incident);
        Assert.Equal(IncidentStatus.AwaitingApproval, (await IncidentAsync(incident)).Status);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_plan_changed_after_the_request_invalidates_its_approval()
    {
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync("ScaleDeployment");
        var (_, approvalId, hash) = await RequestAsync(incident);
        await using (var db = _h.Api.NewContext(TenantA))
        {
            var plan = await db.RemediationPlans.SingleAsync();
            plan.ParametersJson = "{\"replicas\":10}";
            await db.SaveChangesAsync();
        }
        var approver = await _h.ClientAsync(InvestigationApiFactory.ApproverA);
        await AssertProblem(await RemediationHarness.DecideAsync(approver, approvalId, "Approve", hash), HttpStatusCode.Conflict, "approval-invalidated");
        await using var check = _h.Api.NewContext(TenantA);
        Assert.Equal(ApprovalStatus.Invalidated, (await check.Approvals.SingleAsync()).Status);
        Assert.Empty(await check.AgentActions.ToListAsync());
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task Pending_approvals_expire_after_30_minutes()
    {
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync();
        var (_, approvalId, hash) = await RequestAsync(incident);
        var (incident2, _) = await _h.SeedInvestigatedIncidentAsync();
        await RequestAsync(incident2);
        var approver = await _h.ClientAsync(InvestigationApiFactory.ApproverA);
        Assert.Equal(2, (await Json(await approver.GetAsync("/api/approvals"))).GetProperty("items").GetArrayLength());

        _h.Clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(0, (await Json(await approver.GetAsync("/api/approvals"))).GetProperty("items").GetArrayLength());
        // Before the expiry job runs, the overview already shows the plan and its approval as Expired.
        var lapsed = (await Json(await approver.GetAsync($"/api/incidents/{incident2}/remediation"))).GetProperty("items")[0];
        Assert.Equal("Expired", lapsed.GetProperty("plan").GetProperty("status").GetString());
        Assert.Equal("Expired", lapsed.GetProperty("approval").GetProperty("status").GetString());
        await AssertProblem(await RemediationHarness.DecideAsync(approver, approvalId, "Approve", hash, "late"), HttpStatusCode.Conflict, "approval-expired");
        Assert.Equal(IncidentStatus.Triaging, (await IncidentAsync(incident)).Status);

        Assert.Equal(1, await _h.ExpiryJob().ScanOnceAsync(default));
        Assert.Equal(IncidentStatus.Triaging, (await IncidentAsync(incident2)).Status);
        Assert.Equal(0, await _h.ExpiryJob().ScanOnceAsync(default));
        await using var db = _h.Api.NewContext(TenantA);
        Assert.All(await db.Approvals.ToListAsync(), a => Assert.Equal(ApprovalStatus.Expired, a.Status));
        Assert.All(await db.RemediationPlans.ToListAsync(), p => Assert.Equal(RemediationPlanStatus.Expired, p.Status));
        Assert.Equal(2, await db.AuditEvents.CountAsync(x => x.Action == "approval.expire"));
    }

    [Fact]
    public async Task The_inbox_is_for_approvers_and_details_are_tenant_scoped()
    {
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync();
        var (_, approvalId, _) = await RequestAsync(incident);
        Assert.Equal(HttpStatusCode.Forbidden, (await (await _h.ClientAsync(InvestigationApiFactory.EngineerA)).GetAsync("/api/approvals")).StatusCode);
        Assert.Equal(0, (await Json(await (await _h.ClientAsync(InvestigationApiFactory.ApproverB)).GetAsync("/api/approvals"))).GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, (await (await _h.ClientAsync(InvestigationApiFactory.ApproverB)).GetAsync($"/api/approvals/{approvalId}")).StatusCode);

        var detail = await Json(await (await _h.ClientAsync(InvestigationApiFactory.ViewerA)).GetAsync($"/api/approvals/{approvalId}"));
        Assert.Equal("Connection leak in 2.4.0", detail.GetProperty("hypothesis").GetProperty("title").GetString());
        Assert.Equal("DbPool", Assert.Single(detail.GetProperty("evidence").EnumerateArray()).GetProperty("kind").GetString());
        Assert.False(detail.GetProperty("approval").GetProperty("canDecide").GetBoolean());
        Assert.Equal("RollbackDeployment", detail.GetProperty("plan").GetProperty("actionType").GetString());
    }

    [Fact]
    public async Task The_audit_trail_is_engineer_only_covers_the_flow_and_is_append_only()
    {
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync();
        var (_, _, action) = await _h.RequestAndApproveAsync(incident);
        await _h.RunWorkerAsync(action);

        Assert.Equal(HttpStatusCode.Forbidden, (await (await _h.ClientAsync(InvestigationApiFactory.ViewerA)).GetAsync($"/api/incidents/{incident}/audit")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await (await _h.ClientAsync(InvestigationApiFactory.EngineerB)).GetAsync($"/api/incidents/{incident}/audit")).StatusCode);
        var audit = await Json(await (await _h.ClientAsync(InvestigationApiFactory.EngineerA)).GetAsync($"/api/incidents/{incident}/audit"));
        var actions = audit.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("action").GetString()).ToList();
        foreach (var step in new[] { "remediation.request", "approval.approve", "action.execute", "action.succeeded", "verification.completed", "report.requested", "report.ready" })
            Assert.Contains(step, actions);
        Assert.Equal("Engineer 1", audit.GetProperty("items")[0].GetProperty("actorName").GetString());

        await using var db = _h.Api.NewContext(TenantA);
        var row = await db.AuditEvents.FirstAsync(x => x.Action == "approval.approve");
        row.Action = "approval.reject";
        Assert.Throws<InvalidOperationException>(() => db.SaveChanges());
        db.ChangeTracker.Clear();
        db.AuditEvents.Remove(await db.AuditEvents.FirstAsync(x => x.Action == "approval.approve"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task At_most_three_attempts_per_incident()
    {
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync("RestartService");
        await using (var db = _h.Api.NewContext(TenantA))
        {
            for (var i = 0; i < 3; i++)
            {
                var planId = Guid.CreateVersion7();
                var approvalId = Guid.CreateVersion7();
                var task = await db.InvestigationTasks.FirstAsync();
                db.RemediationPlans.Add(new RemediationPlan { Id = planId, TenantId = TenantA, IncidentId = incident, SourceTaskId = task.Id, Version = i + 1,
                    ActionType = "RestartService", TargetService = "payment-api", ActionHash = new string('a', 64), Status = RemediationPlanStatus.Failed, IdempotencyKey = $"k{i}" });
                db.Approvals.Add(new Approval { Id = approvalId, TenantId = TenantA, IncidentId = incident, PlanId = planId, PlanVersion = i + 1,
                    ActionHash = new string('a', 64), Status = ApprovalStatus.Approved });
                db.AgentActions.Add(new AgentAction { Id = Guid.CreateVersion7(), TenantId = TenantA, IncidentId = incident, PlanId = planId,
                    ApprovalId = approvalId, IdempotencyKey = AgentAction.KeyFor(approvalId), Status = AgentActionStatus.Failed });
            }
            await db.SaveChangesAsync();
        }
        var engineer = await _h.ClientAsync(InvestigationApiFactory.EngineerA);
        await AssertProblem(await RemediationHarness.RequestAsync(engineer, incident), HttpStatusCode.Conflict, "attempts-exhausted");
        var overview = await Json(await engineer.GetAsync($"/api/incidents/{incident}/remediation"));
        Assert.Equal(3, overview.GetProperty("attemptsUsed").GetInt32());
        Assert.Equal(3, overview.GetProperty("maxAttempts").GetInt32());
    }

    [Fact]
    public async Task The_report_route_returns_404_then_202_while_generating_then_the_report()
    {
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync();
        var viewer = await _h.ClientAsync(InvestigationApiFactory.ViewerA);
        await AssertProblem(await viewer.GetAsync($"/api/incidents/{incident}/report"), HttpStatusCode.NotFound, "report-not-found");

        var (_, _, action) = await _h.RequestAndApproveAsync(incident);
        var context = new Worker.OutboxHandlingContext(5);
        await _h.ExecuteHandler().HandleAsync(RemediationHarness.ActionMessage(TenantA, RemediationMessageTypes.ExecuteAction, action), context, default);
        await _h.VerifyHandler().HandleAsync(RemediationHarness.ActionMessage(TenantA, RemediationMessageTypes.VerifyAction, action), context, default);
        var generating = await viewer.GetAsync($"/api/incidents/{incident}/report");
        Assert.Equal(HttpStatusCode.Accepted, generating.StatusCode);
        Assert.Equal("Generating", (await Json(generating)).GetProperty("status").GetString());

        foreach (var message in await _h.MessagesAsync(RemediationMessageTypes.GenerateReport))
            await _h.ReportHandler().HandleAsync(message, context, default);
        var ready = await viewer.GetAsync($"/api/incidents/{incident}/report");
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        var report = await Json(ready);
        Assert.Equal("Ready", report.GetProperty("status").GetString());
        Assert.Equal("Verification", report.GetProperty("trigger").GetString());
        Assert.Equal("Recovered", report.GetProperty("facts").GetProperty("verification").GetProperty("outcome").GetString());
        Assert.Contains("## Narrative (model-written)", report.GetProperty("markdown").GetString());
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_decision_that_loses_a_race_answers_from_the_recorded_state()
    {
        var approver = await _h.ClientAsync(InvestigationApiFactory.ApproverA2);
        _h.Api.Fault.Applies = context => context.ChangeTracker.Entries<Approval>().Any(entry => entry.State == EntityState.Modified);

        // A new plan version invalidated the approval while the decision was being saved.
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync();
        var (_, approvalId, hash) = await RequestAsync(incident);
        _h.Api.Fault.BeforeFault = () => RecordElsewhere(approvalId, approval => approval.Status = ApprovalStatus.Invalidated);
        _h.Api.Fault.FailTimes = 1;
        await AssertProblem(await RemediationHarness.DecideAsync(approver, approvalId, "Approve", hash, "ok"), HttpStatusCode.Conflict, "approval-invalidated");

        // The expiry job expired it first.
        var (incident2, _) = await _h.SeedInvestigatedIncidentAsync();
        var (_, approvalId2, hash2) = await RequestAsync(incident2);
        _h.Api.Fault.BeforeFault = () => RecordElsewhere(approvalId2, approval => approval.Status = ApprovalStatus.Expired);
        _h.Api.Fault.FailTimes = 1;
        await AssertProblem(await RemediationHarness.DecideAsync(approver, approvalId2, "Reject", hash2), HttpStatusCode.Conflict, "approval-expired");

        // The same approver's identical decision (a retried request) was saved first: answer 200 with what was recorded.
        var (incident3, _) = await _h.SeedInvestigatedIncidentAsync();
        var (_, approvalId3, hash3) = await RequestAsync(incident3);
        _h.Api.Fault.BeforeFault = () => RecordElsewhere(approvalId3, approval =>
        {
            approval.Status = ApprovalStatus.Rejected;
            approval.DecidedByUserId = InvestigationApiFactory.ApproverA2;
            approval.DecidedAtUtc = _h.Clock.GetUtcNow();
        });
        _h.Api.Fault.FailTimes = 1;
        var replay = await RemediationHarness.DecideAsync(approver, approvalId3, "Reject", hash3);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal("Rejected", (await Json(replay)).GetProperty("approval").GetProperty("status").GetString());
        Assert.Equal(3, _h.Api.Fault.Hits);
    }

    private void RecordElsewhere(Guid approvalId, Action<Approval> change)
    {
        using var db = _h.Api.NewContext(TenantA);
        change(db.Approvals.Single(x => x.Id == approvalId));
        db.SaveChanges();
    }

    [Fact]
    public async Task An_incident_that_was_in_production_keeps_the_production_risk_level()
    {
        // The environment was switched from Production to Staging before the investigation ran.
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync("ScaleDeployment", environment: IncidentEnvironment.Staging);
        await using (var db = _h.Api.NewContext(TenantA))
        {
            db.IncidentEvents.Add(new IncidentEvent
            {
                Id = Guid.CreateVersion7(), TenantId = TenantA, IncidentId = incident, Type = IncidentEventType.FieldChanged,
                ActorId = InvestigationApiFactory.EngineerA.ToString(), FieldName = "Environment",
                FromValue = "Production", ToValue = "Staging", OccurredAtUtc = _h.Clock.GetUtcNow(),
            });
            await db.SaveChangesAsync();
        }
        var engineer = await _h.ClientAsync(InvestigationApiFactory.EngineerA);
        var created = await RemediationHarness.RequestAsync(engineer, incident);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("R3", (await Json(created)).GetProperty("plan").GetProperty("riskLevel").GetString());

        // Without that history a Staging scale stays R2.
        var (other, _) = await _h.SeedInvestigatedIncidentAsync("ScaleDeployment", environment: IncidentEnvironment.Staging);
        var plain = await RemediationHarness.RequestAsync(engineer, other);
        Assert.Equal("R2", (await Json(plain)).GetProperty("plan").GetProperty("riskLevel").GetString());
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task The_environment_cannot_change_while_a_remediation_awaits_approval()
    {
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync();
        var engineer = await _h.ClientAsync(InvestigationApiFactory.EngineerA);
        Assert.Equal(HttpStatusCode.Created, (await RemediationHarness.RequestAsync(engineer, incident)).StatusCode);

        var current = await engineer.GetAsync($"/api/incidents/{incident}");
        var request = new HttpRequestMessage(HttpMethod.Patch, $"/api/incidents/{incident}")
        {
            Content = JsonContent.Create(new { environment = "Staging" }),
        };
        request.Headers.TryAddWithoutValidation("If-Match", current.Headers.ETag!.Tag);
        await AssertProblem(await engineer.SendAsync(request), HttpStatusCode.Conflict, "remediation-in-progress");
        await using var db = _h.Api.NewContext(TenantA);
        Assert.Equal(IncidentEnvironment.Production, (await db.Incidents.SingleAsync(x => x.Id == incident)).Environment);
    }

    [Fact]
    public async Task A_manual_resolution_queues_a_report()
    {
        var incident = await _h.Api.SeedIncidentAsync(TenantA, IncidentStatus.Triaging);
        var engineer = await _h.ClientAsync(InvestigationApiFactory.EngineerA);
        var current = await engineer.GetAsync($"/api/incidents/{incident}");
        var request = new HttpRequestMessage(HttpMethod.Patch, $"/api/incidents/{incident}")
        {
            Content = JsonContent.Create(new { status = "Resolved", resolutionNote = "Fixed by hand." }),
        };
        request.Headers.TryAddWithoutValidation("If-Match", current.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.OK, (await engineer.SendAsync(request)).StatusCode);

        var messages = await _h.MessagesAsync(RemediationMessageTypes.GenerateReport);
        Assert.Single(messages);
        await _h.ReportHandler().HandleAsync(messages[0], new Worker.OutboxHandlingContext(5), default);
        var report = await Json(await engineer.GetAsync($"/api/incidents/{incident}/report"));
        Assert.Equal("ManualResolution", report.GetProperty("trigger").GetString());
        Assert.Equal("Ready", report.GetProperty("status").GetString());
        Assert.True(report.GetProperty("facts").GetProperty("incident").GetProperty("manualResolution").GetBoolean());
    }

    [Fact]
    public async Task A_manual_resolution_that_loses_a_race_returns_412_and_stores_nothing()
    {
        var incident = await _h.Api.SeedIncidentAsync(TenantA, IncidentStatus.Triaging);
        var engineer = await _h.ClientAsync(InvestigationApiFactory.EngineerA);
        var current = await engineer.GetAsync($"/api/incidents/{incident}");
        _h.Api.Fault.Applies = context => context.ChangeTracker.Entries<Incident>().Any(entry => entry.State == EntityState.Modified);
        _h.Api.Fault.FailTimes = 1;
        var request = new HttpRequestMessage(HttpMethod.Patch, $"/api/incidents/{incident}")
        {
            Content = JsonContent.Create(new { status = "Resolved", resolutionNote = "Fixed by hand." }),
        };
        request.Headers.TryAddWithoutValidation("If-Match", current.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await engineer.SendAsync(request)).StatusCode);

        await using var db = _h.Api.NewContext(TenantA);
        Assert.Equal(IncidentStatus.Triaging, (await db.Incidents.SingleAsync(x => x.Id == incident)).Status);
        Assert.Equal(0, await db.IncidentReports.CountAsync());
    }
}
