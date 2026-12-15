using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Investigations;

namespace OpsPilot.Tests.Investigations;

public sealed class InternalApiTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly InvestigationApiFactory _factory = new();

    public Task InitializeAsync() => _factory.SeedAsync();

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    private static object Evidence(string service = "payment-api", string operation = "DbPool", int? window = 60, string? query = null) =>
        new { service, operation, window_minutes = window, query };

    private async Task<(Guid Incident, Guid Task)> RunningTaskAsync(InvestigationTaskStatus status = InvestigationTaskStatus.Dispatched)
    {
        var incident = await _factory.SeedIncidentAsync();
        return (incident, await _factory.SeedTaskAsync(incident, status));
    }

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Json);

    // ----- authentication -----

    [Fact]
    public async Task Internal_routes_refuse_missing_wrong_and_misattributed_credentials()
    {
        var (_, taskId) = await RunningTaskAsync();
        var path = "/internal/v1/simulation/evidence";

        var noToken = await InvestigationApiFactory.PostInternalAsync(_factory.InternalClient(token: null), path, Evidence(), taskId);
        var wrongToken = await InvestigationApiFactory.PostInternalAsync(_factory.InternalClient(token: "nope"), path, Evidence(), taskId);
        var prefix = await InvestigationApiFactory.PostInternalAsync(_factory.InternalClient(token: InvestigationApiFactory.AgentToken[..^1]), path, Evidence(), taskId);
        var wrongCaller = await InvestigationApiFactory.PostInternalAsync(_factory.InternalClient(serviceName: "dotnet-worker"), path, Evidence(), taskId);
        var good = await InvestigationApiFactory.PostInternalAsync(_factory.InternalClient(), path, Evidence(), taskId);

        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongToken.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, prefix.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongCaller.StatusCode);
        Assert.Equal(HttpStatusCode.OK, good.StatusCode);
    }

    [Fact]
    public async Task Internal_routes_are_refused_when_no_token_is_configured()
    {
        await using var unconfigured = new InvestigationApiFactory { InternalToken = null };
        await unconfigured.SeedAsync();
        var incident = await unconfigured.SeedIncidentAsync();
        var taskId = await unconfigured.SeedTaskAsync(incident);

        // Even an empty or guessed token must not pass when the secret is unset.
        foreach (var token in new[] { "", "anything" })
        {
            var client = unconfigured.InternalClient(token: token);
            var response = await InvestigationApiFactory.PostInternalAsync(client, "/internal/v1/simulation/evidence", Evidence(), taskId);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }

    [Fact]
    public async Task A_cookie_user_cannot_call_internal_routes_and_the_service_token_does_not_work_on_public_routes()
    {
        var (_, taskId) = await RunningTaskAsync();
        var admin = await _factory.SignedInClientAsync(InvestigationApiFactory.AdminA);
        admin.DefaultRequestHeaders.Add("X-Tenant-Id", InvestigationApiFactory.TenantA.ToString());
        admin.DefaultRequestHeaders.Add("X-Correlation-Id", "c");
        admin.DefaultRequestHeaders.Add("X-Request-Id", "r");

        var internalByCookie = await InvestigationApiFactory.PostInternalAsync(admin, "/internal/v1/simulation/evidence", Evidence(), taskId);
        var eventsByCookie = await InvestigationApiFactory.PostInternalAsync(admin, $"/internal/v1/tasks/{taskId}/events",
            new { sequence = 1, type = "StepStarted", step = "TRIAGE" });

        var service = _factory.InternalClient();
        var publicByToken = await service.GetAsync($"/api/tasks/{taskId}");
        var listByToken = await service.GetAsync("/api/incidents");

        Assert.Equal(HttpStatusCode.Unauthorized, internalByCookie.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, eventsByCookie.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, publicByToken.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, listByToken.StatusCode);
    }

    [Fact]
    public async Task Missing_context_headers_are_a_400()
    {
        var (_, taskId) = await RunningTaskAsync();
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", InvestigationApiFactory.AgentToken);
        client.DefaultRequestHeaders.Add("X-Service-Name", "agent-runtime");
        client.DefaultRequestHeaders.Add("X-Tenant-Id", InvestigationApiFactory.TenantA.ToString());

        var noCorrelation = await InvestigationApiFactory.PostInternalAsync(client, "/internal/v1/simulation/evidence", Evidence(), taskId);
        client.DefaultRequestHeaders.Add("X-Correlation-Id", "c");
        var noRequestId = await InvestigationApiFactory.PostInternalAsync(client, "/internal/v1/simulation/evidence", Evidence(), taskId);
        client.DefaultRequestHeaders.Add("X-Request-Id", "r");
        var noIdempotency = await client.PostAsJsonAsync("/internal/v1/simulation/evidence", Evidence());
        var badTenant = _factory.InternalClient();
        badTenant.DefaultRequestHeaders.Remove("X-Tenant-Id");
        badTenant.DefaultRequestHeaders.Add("X-Tenant-Id", "not-a-guid");
        var invalidTenant = await InvestigationApiFactory.PostInternalAsync(badTenant, "/internal/v1/simulation/evidence", Evidence(), taskId);

        Assert.Equal(HttpStatusCode.BadRequest, noCorrelation.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, noRequestId.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, noIdempotency.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, invalidTenant.StatusCode);
        Assert.Equal("missing_context", (await BodyAsync(noCorrelation)).GetProperty("error").GetProperty("code").GetString());
    }

    // ----- evidence -----

    [Fact]
    public async Task Evidence_returns_snake_case_simulation_data_and_stores_one_row_per_distinct_request()
    {
        var (incidentId, taskId) = await RunningTaskAsync();
        var client = _factory.InternalClient();

        var response = await InvestigationApiFactory.PostInternalAsync(client, "/internal/v1/simulation/evidence", Evidence(), taskId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await BodyAsync(response);
        Assert.Equal("DbPool", body.GetProperty("kind").GetString());
        Assert.Equal("payment-api", body.GetProperty("service").GetString());
        Assert.StartsWith("Pool utilization 100% (max 100%), ", body.GetProperty("summary").GetString());
        Assert.Equal(100, body.GetProperty("result").GetProperty("utilization_percent").GetDouble());
        Assert.Equal(_factory.Clock.GetUtcNow(), body.GetProperty("captured_at_utc").GetDateTimeOffset());
        Assert.True(body.TryGetProperty("window_start_utc", out _) && body.TryGetProperty("window_end_utc", out _));
        var id = body.GetProperty("evidence_id").GetGuid();

        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        var row = await db.IncidentEvidenceItems.SingleAsync();
        Assert.Equal(id, row.Id);
        // The incident and tenant come from the task row.
        Assert.Equal(incidentId, row.IncidentId);
        Assert.Equal(taskId, row.TaskId);
        Assert.Equal(InvestigationApiFactory.TenantA, row.TenantId);
        Assert.Equal(EvidenceKind.DbPool, row.Kind);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_repeated_evidence_request_returns_the_same_id_and_a_different_request_a_new_one()
    {
        var (_, taskId) = await RunningTaskAsync();
        var client = _factory.InternalClient();
        var path = "/internal/v1/simulation/evidence";

        var first = await BodyAsync(await InvestigationApiFactory.PostInternalAsync(client, path, Evidence(), taskId));
        _factory.Clock.Advance(TimeSpan.FromMinutes(3));
        var repeat = await BodyAsync(await InvestigationApiFactory.PostInternalAsync(client, path, Evidence(), taskId));
        var otherWindow = await BodyAsync(await InvestigationApiFactory.PostInternalAsync(client, path, Evidence(window: 30), taskId));
        var otherService = await BodyAsync(await InvestigationApiFactory.PostInternalAsync(client, path, Evidence("order-api"), taskId));
        var logsA = await BodyAsync(await InvestigationApiFactory.PostInternalAsync(client, path, Evidence(operation: "Logs", query: "Pool"), taskId));
        var logsB = await BodyAsync(await InvestigationApiFactory.PostInternalAsync(client, path, Evidence(operation: "Logs", query: "pool"), taskId));

        Assert.Equal(first.GetProperty("evidence_id").GetGuid(), repeat.GetProperty("evidence_id").GetGuid());
        Assert.Equal(first.GetProperty("captured_at_utc").GetDateTimeOffset(), repeat.GetProperty("captured_at_utc").GetDateTimeOffset());
        Assert.NotEqual(first.GetProperty("evidence_id").GetGuid(), otherWindow.GetProperty("evidence_id").GetGuid());
        Assert.NotEqual(first.GetProperty("evidence_id").GetGuid(), otherService.GetProperty("evidence_id").GetGuid());
        Assert.Equal(logsA.GetProperty("evidence_id").GetGuid(), logsB.GetProperty("evidence_id").GetGuid());
        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.Equal(4, await db.IncidentEvidenceItems.CountAsync());
    }

    [Fact]
    public async Task Evidence_logs_are_filtered_by_the_query_and_do_not_change_simulation_state()
    {
        var (_, taskId) = await RunningTaskAsync();
        var client = _factory.InternalClient();
        string StateJson(IEnumerable<OpsPilot.Domain.Simulation.ServiceState> rows) =>
            JsonSerializer.Serialize(rows.OrderBy(x => x.ServiceKey).Select(x => new { x.ServiceKey, x.DeployedVersion, x.Health, x.ActiveScenario, x.ScenarioStartedAtUtc }));
        string before;
        await using (var db = _factory.NewContext(InvestigationApiFactory.TenantA))
            before = StateJson(await db.ServiceStates.ToListAsync());

        var body = await BodyAsync(await InvestigationApiFactory.PostInternalAsync(client, "/internal/v1/simulation/evidence",
            Evidence(operation: "Logs", query: "waiting for a connection from the pool"), taskId));

        var result = body.GetProperty("result");
        Assert.Equal("waiting for a connection from the pool", result.GetProperty("query").GetString());
        Assert.True(result.GetProperty("total_matches").GetInt32() > 0);
        Assert.All(result.GetProperty("entries").EnumerateArray(), e => Assert.Contains("waiting for a connection from the pool", e.GetProperty("message").GetString()));
        await using var after = _factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.Equal(before, StateJson(await after.ServiceStates.ToListAsync()));
    }

    [Theory]
    [InlineData("nope-api", "DbPool", 60, 404)]
    [InlineData("payment-api", "Reboot", 60, 400)]
    [InlineData("payment-api", "KnowledgeReference", 60, 400)]
    [InlineData("payment-api", "3", 60, 400)]
    [InlineData("payment-api", "DbPool", 4, 400)]
    [InlineData("payment-api", "DbPool", 241, 400)]
    public async Task Evidence_rejects_unknown_services_operations_and_windows(string service, string operation, int window, int status)
    {
        var (_, taskId) = await RunningTaskAsync();

        var response = await InvestigationApiFactory.PostInternalAsync(_factory.InternalClient(), "/internal/v1/simulation/evidence",
            Evidence(service, operation, window), taskId);

        Assert.Equal(status, (int)response.StatusCode);
        Assert.NotNull((await BodyAsync(response)).GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Evidence_rejects_an_over_long_query_and_requires_the_task_header()
    {
        var (_, taskId) = await RunningTaskAsync();
        var client = _factory.InternalClient();

        var longQuery = await InvestigationApiFactory.PostInternalAsync(client, "/internal/v1/simulation/evidence",
            Evidence(operation: "Logs", query: new string('q', 201)), taskId);
        var noTask = await InvestigationApiFactory.PostInternalAsync(client, "/internal/v1/simulation/evidence", Evidence());
        var unknownTask = await InvestigationApiFactory.PostInternalAsync(client, "/internal/v1/simulation/evidence", Evidence(), Guid.NewGuid());

        Assert.Equal(HttpStatusCode.BadRequest, longQuery.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, noTask.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknownTask.StatusCode);
    }

    [Theory]
    [InlineData(InvestigationTaskStatus.Queued)]
    [InlineData(InvestigationTaskStatus.Succeeded)]
    [InlineData(InvestigationTaskStatus.Cancelled)]
    public async Task Evidence_is_only_stored_for_an_active_task(InvestigationTaskStatus status)
    {
        var (_, taskId) = await RunningTaskAsync(status);

        var response = await InvestigationApiFactory.PostInternalAsync(_factory.InternalClient(), "/internal/v1/simulation/evidence", Evidence(), taskId);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("task_not_active", (await BodyAsync(response)).GetProperty("error").GetProperty("code").GetString());
        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.Empty(await db.IncidentEvidenceItems.ToListAsync());
    }

    [Fact]
    public async Task The_tenant_header_must_own_the_task_on_every_internal_route()
    {
        var (_, taskId) = await RunningTaskAsync();
        var other = _factory.InternalClient(InvestigationApiFactory.TenantB);

        var evidence = await InvestigationApiFactory.PostInternalAsync(other, "/internal/v1/simulation/evidence", Evidence(), taskId);
        var events = await InvestigationApiFactory.PostInternalAsync(other, $"/internal/v1/tasks/{taskId}/events", new { sequence = 1, type = "StepStarted", step = "TRIAGE" });
        var result = await InvestigationApiFactory.PostInternalAsync(other, $"/internal/v1/tasks/{taskId}/result", new { outcome = "Failed", error_code = "internal_error" });

        Assert.Equal(HttpStatusCode.NotFound, evidence.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, events.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.Empty(await db.IncidentEvidenceItems.ToListAsync());
        Assert.Empty(await db.InvestigationEvents.ToListAsync());
        Assert.Equal(InvestigationTaskStatus.Dispatched, (await db.InvestigationTasks.SingleAsync()).Status);
    }

    // ----- events -----

    [Fact]
    public async Task The_first_event_starts_the_task_and_events_set_the_step_and_last_event_time()
    {
        var (_, taskId) = await RunningTaskAsync();
        var client = _factory.InternalClient();

        var response = await InvestigationApiFactory.PostInternalAsync(client, $"/internal/v1/tasks/{taskId}/events", new
        {
            sequence = 1, type = "StepStarted", step = "TRIAGE", occurred_at_utc = _factory.Clock.GetUtcNow(),
            payload = new { provider = "openrouter", model = "m", message = "go" }
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await BodyAsync(response);
        Assert.True(body.GetProperty("stored").GetBoolean());
        Assert.False(body.GetProperty("cancellation_requested").GetBoolean());
        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        var task = await db.InvestigationTasks.SingleAsync();
        Assert.Equal(InvestigationTaskStatus.Running, task.Status);
        Assert.Equal("TRIAGE", task.CurrentStep);
        Assert.Equal(_factory.Clock.GetUtcNow(), task.LastEventAtUtc);
        Assert.Equal(_factory.Clock.GetUtcNow(), task.StartedAtUtc);
        var stored = await db.InvestigationEvents.SingleAsync();
        Assert.Equal("StepStarted", stored.Type);
        Assert.Contains("openrouter", stored.PayloadJson);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_duplicate_sequence_is_stored_once()
    {
        var (_, taskId) = await RunningTaskAsync();
        var client = _factory.InternalClient();
        var path = $"/internal/v1/tasks/{taskId}/events";

        var first = await BodyAsync(await InvestigationApiFactory.PostInternalAsync(client, path, new { sequence = 1, type = "StepStarted", step = "TRIAGE" }));
        var again = await BodyAsync(await InvestigationApiFactory.PostInternalAsync(client, path, new { sequence = 1, type = "StepStarted", step = "TRIAGE" }));
        var next = await BodyAsync(await InvestigationApiFactory.PostInternalAsync(client, path, new { sequence = 2, type = "StepCompleted", step = "TRIAGE" }));

        Assert.True(first.GetProperty("stored").GetBoolean());
        Assert.False(again.GetProperty("stored").GetBoolean());
        Assert.True(next.GetProperty("stored").GetBoolean());
        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.Equal([1, 2], (await db.InvestigationEvents.OrderBy(x => x.Sequence).ToListAsync()).Select(x => x.Sequence));
    }

    [Fact]
    public async Task The_events_response_tells_the_runtime_when_cancellation_was_requested()
    {
        var (_, taskId) = await RunningTaskAsync(InvestigationTaskStatus.Running);
        var user = await _factory.SignedInClientAsync(InvestigationApiFactory.EngineerA);
        Assert.Equal(HttpStatusCode.Accepted, (await user.PostAsync($"/api/tasks/{taskId}/cancel", null)).StatusCode);

        var response = await InvestigationApiFactory.PostInternalAsync(_factory.InternalClient(), $"/internal/v1/tasks/{taskId}/events",
            new { sequence = 1, type = "StepStarted", step = "COLLECT_EVIDENCE" });

        Assert.True((await BodyAsync(response)).GetProperty("cancellation_requested").GetBoolean());
    }

    [Theory]
    [InlineData(0, "StepStarted", "TRIAGE")]
    [InlineData(1, "Bogus", "TRIAGE")]
    [InlineData(1, "StepStarted", "EVALUATE_POLICY")]
    public async Task Invalid_events_are_a_400(int sequence, string type, string step)
    {
        var (_, taskId) = await RunningTaskAsync();

        var response = await InvestigationApiFactory.PostInternalAsync(_factory.InternalClient(), $"/internal/v1/tasks/{taskId}/events", new { sequence, type, step });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Oversized_payloads_are_rejected_and_prompt_like_keys_are_dropped()
    {
        var (_, taskId) = await RunningTaskAsync();
        var client = _factory.InternalClient();
        var path = $"/internal/v1/tasks/{taskId}/events";

        var big = await InvestigationApiFactory.PostInternalAsync(client, path,
            new { sequence = 1, type = "StepStarted", step = "TRIAGE", payload = new { message = new string('x', 17 * 1024) } });
        var dropped = await InvestigationApiFactory.PostInternalAsync(client, path,
            new { sequence = 1, type = "StepStarted", step = "TRIAGE", payload = new { message = "ok", prompt = "SECRET PROMPT", api_key = "k" } });

        Assert.Equal(HttpStatusCode.BadRequest, big.StatusCode);
        Assert.Equal(HttpStatusCode.OK, dropped.StatusCode);
        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        var payload = (await db.InvestigationEvents.SingleAsync()).PayloadJson;
        Assert.Contains("ok", payload);
        Assert.DoesNotContain("SECRET PROMPT", payload);
        Assert.DoesNotContain("api_key", payload);
    }

    [Fact]
    public async Task Events_for_a_queued_or_finished_task_are_a_409()
    {
        var (_, queued) = await RunningTaskAsync(InvestigationTaskStatus.Queued);
        var (_, done) = await RunningTaskAsync(InvestigationTaskStatus.Succeeded);
        var client = _factory.InternalClient();

        foreach (var id in new[] { queued, done })
        {
            var response = await InvestigationApiFactory.PostInternalAsync(client, $"/internal/v1/tasks/{id}/events", new { sequence = 1, type = "StepStarted", step = "TRIAGE" });
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        }
    }

    // ----- result -----

    private async Task<Guid> IssueEvidenceAsync(HttpClient client, Guid taskId, string service = "payment-api", string operation = "DbPool")
    {
        var body = await BodyAsync(await InvestigationApiFactory.PostInternalAsync(client, "/internal/v1/simulation/evidence", Evidence(service, operation), taskId));
        return body.GetProperty("evidence_id").GetGuid();
    }

    [Fact]
    public async Task A_succeeded_result_is_revalidated_and_stored()
    {
        var (incidentId, taskId) = await RunningTaskAsync(InvestigationTaskStatus.Running);
        var documentId = await _factory.SeedKnowledgeChunkAsync(InvestigationApiFactory.TenantA);
        var chunkId = $"{documentId:D}:1:0";
        var client = _factory.InternalClient();
        var poolEvidence = await IssueEvidenceAsync(client, taskId);
        var latencyEvidence = await IssueEvidenceAsync(client, taskId, operation: "Latency");
        var invented = Guid.NewGuid();

        var response = await InvestigationApiFactory.PostInternalAsync(client, $"/internal/v1/tasks/{taskId}/result", new
        {
            outcome = "Succeeded",
            triage = new { category = "Database", suspected_services = new[] { "payment-api" }, severity_assessment = "High", summary = "Pool exhausted" },
            hypotheses = new object[]
            {
                new { rank = 1, title = "Connection leak in 2.4.0", statement = "The pool is exhausted.", confidence = 0.82,
                      supporting_evidence_ids = new[] { poolEvidence, latencyEvidence, invented }, cited_chunk_ids = new[] { chunkId, "invented:1:9" } },
                new { rank = 2, title = "Order API is the cause", statement = "Order timeouts.", confidence = 0.3,
                      supporting_evidence_ids = new[] { invented }, cited_chunk_ids = new[] { "also:1:1" } },
            },
            proposal = new { action_type = "RollbackDeployment", target_service = "payment-api", environment = "Production",
                             parameters = new { to_version = "2.3.1" }, rationale = "Rollback fixes the leak.", addresses_hypothesis_rank = 1 },
            model_usage = new[] { new { step = "TRIAGE", provider = "openrouter", model = "m", fallback = true } },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Succeeded", (await BodyAsync(response)).GetProperty("status").GetString());

        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        var task = await db.InvestigationTasks.SingleAsync();
        Assert.Equal(InvestigationTaskStatus.Succeeded, task.Status);
        Assert.False(task.ProposalRejected);
        Assert.NotNull(task.CompletedAtUtc);
        Assert.Equal(IncidentStatus.Investigating, (await db.Incidents.SingleAsync(x => x.Id == incidentId)).Status);

        var hypotheses = await db.RootCauseHypotheses.OrderBy(x => x.Rank).ToListAsync();
        Assert.Equal(2, hypotheses.Count);
        Assert.Equal(HypothesisStatus.Supported, hypotheses[0].Status);
        Assert.Equal(JsonSerializer.Serialize(new[] { poolEvidence, latencyEvidence }), hypotheses[0].SupportingEvidenceIdsJson);
        Assert.Equal(JsonSerializer.Serialize(new[] { chunkId }), hypotheses[0].CitedChunkIdsJson);
        Assert.Equal(HypothesisStatus.Unverified, hypotheses[1].Status);
        Assert.Equal("[]", hypotheses[1].SupportingEvidenceIdsJson);
        Assert.Equal("[]", hypotheses[1].CitedChunkIdsJson);

        var knowledge = await db.IncidentEvidenceItems.Where(x => x.Kind == EvidenceKind.KnowledgeReference).ToListAsync();
        var reference = Assert.Single(knowledge);
        Assert.Contains("Payment DB pool runbook", reference.Summary);
        Assert.Contains(chunkId, reference.ResultJson);
        Assert.Equal(taskId, reference.TaskId);
        Assert.Contains(await db.AuditEvents.ToListAsync(), a => a.Action == "investigation.succeeded");

        // The public API shows the stored result.
        var viewer = await _factory.SignedInClientAsync(InvestigationApiFactory.ViewerA);
        var taskBody = await viewer.GetFromJsonAsync<JsonElement>($"/api/tasks/{taskId}", Json);
        Assert.Equal("Database", taskBody.GetProperty("triage").GetProperty("category").GetString());
        Assert.Equal("RollbackDeployment", taskBody.GetProperty("proposal").GetProperty("actionType").GetString());
        Assert.Equal("2.3.1", taskBody.GetProperty("proposal").GetProperty("parameters").GetProperty("to_version").GetString());
        Assert.True(taskBody.GetProperty("fallbackUsed").GetBoolean());
        var hypothesisBody = await viewer.GetFromJsonAsync<JsonElement>($"/api/incidents/{incidentId}/hypotheses", Json);
        var first = hypothesisBody.GetProperty("items")[0];
        Assert.Equal(2, first.GetProperty("supportingEvidenceIds").GetArrayLength());
        Assert.Equal("Payment DB pool runbook", first.GetProperty("citations")[0].GetProperty("documentTitle").GetString());
        Assert.Equal("Unverified", hypothesisBody.GetProperty("items")[1].GetProperty("status").GetString());
        var evidenceBody = await viewer.GetFromJsonAsync<JsonElement>($"/api/incidents/{incidentId}/evidence", Json);
        Assert.Equal(3, evidenceBody.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task A_chunk_of_another_tenant_is_not_accepted_as_a_citation()
    {
        var (_, taskId) = await RunningTaskAsync(InvestigationTaskStatus.Running);
        var foreignDocument = await _factory.SeedKnowledgeChunkAsync(InvestigationApiFactory.TenantB);
        var client = _factory.InternalClient();
        var evidence = await IssueEvidenceAsync(client, taskId);

        var response = await InvestigationApiFactory.PostInternalAsync(client, $"/internal/v1/tasks/{taskId}/result", new
        {
            outcome = "Succeeded",
            triage = new { category = "c", suspected_services = Array.Empty<string>(), severity_assessment = "High", summary = "s" },
            hypotheses = new[] { new { rank = 1, title = "t", statement = "s", confidence = 0.5, supporting_evidence_ids = new[] { evidence }, cited_chunk_ids = new[] { $"{foreignDocument:D}:1:0" } } },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.Equal("[]", (await db.RootCauseHypotheses.SingleAsync()).CitedChunkIdsJson);
        Assert.DoesNotContain(await db.IncidentEvidenceItems.ToListAsync(), x => x.Kind == EvidenceKind.KnowledgeReference);
    }

    [Theory]
    [InlineData("DeleteDatabase", "payment-api")]
    [InlineData("RestartService", "not-a-service")]
    [InlineData("restartservice", "payment-api")]
    public async Task A_proposal_with_an_unknown_action_or_service_is_dropped_but_the_result_is_stored(string action, string target)
    {
        var (_, taskId) = await RunningTaskAsync(InvestigationTaskStatus.Running);
        var client = _factory.InternalClient();
        var evidence = await IssueEvidenceAsync(client, taskId);

        var response = await InvestigationApiFactory.PostInternalAsync(client, $"/internal/v1/tasks/{taskId}/result", new
        {
            outcome = "Succeeded",
            triage = new { category = "c", suspected_services = new[] { "payment-api" }, severity_assessment = "High", summary = "s" },
            hypotheses = new[] { new { rank = 1, title = "t", statement = "s", confidence = 0.5, supporting_evidence_ids = new[] { evidence }, cited_chunk_ids = Array.Empty<string>() } },
            proposal = new { action_type = action, target_service = target, environment = "Production", parameters = new { }, rationale = "r", addresses_hypothesis_rank = 1 },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        var task = await db.InvestigationTasks.SingleAsync();
        Assert.Equal(InvestigationTaskStatus.Succeeded, task.Status);
        Assert.True(task.ProposalRejected);
        Assert.Null(task.ProposalJson);
        Assert.Null(task.ErrorCode);
        Assert.Single(await db.RootCauseHypotheses.ToListAsync());
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_repeated_result_for_a_finished_task_changes_nothing()
    {
        var (_, taskId) = await RunningTaskAsync(InvestigationTaskStatus.Running);
        var client = _factory.InternalClient();
        var evidence = await IssueEvidenceAsync(client, taskId);
        object Body(string title) => new
        {
            outcome = "Succeeded",
            triage = new { category = "c", suspected_services = Array.Empty<string>(), severity_assessment = "High", summary = "s" },
            hypotheses = new[] { new { rank = 1, title, statement = "s", confidence = 0.5, supporting_evidence_ids = new[] { evidence }, cited_chunk_ids = Array.Empty<string>() } },
        };
        await InvestigationApiFactory.PostInternalAsync(client, $"/internal/v1/tasks/{taskId}/result", Body("first"));

        var second = await InvestigationApiFactory.PostInternalAsync(client, $"/internal/v1/tasks/{taskId}/result", Body("second"));
        var failedAfter = await InvestigationApiFactory.PostInternalAsync(client, $"/internal/v1/tasks/{taskId}/result", new { outcome = "Failed", error_code = "internal_error" });

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("Succeeded", (await BodyAsync(second)).GetProperty("status").GetString());
        Assert.Equal("Succeeded", (await BodyAsync(failedAfter)).GetProperty("status").GetString());
        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.Equal("first", (await db.RootCauseHypotheses.SingleAsync()).Title);
        Assert.Equal(InvestigationTaskStatus.Succeeded, (await db.InvestigationTasks.SingleAsync()).Status);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_failed_result_fails_the_task_and_the_incident()
    {
        var (incidentId, taskId) = await RunningTaskAsync(InvestigationTaskStatus.Running);

        var response = await InvestigationApiFactory.PostInternalAsync(_factory.InternalClient(), $"/internal/v1/tasks/{taskId}/result",
            new { outcome = "Failed", error_code = "model_unavailable", error_message = "All models failed." });

        Assert.Equal("Failed", (await BodyAsync(response)).GetProperty("status").GetString());
        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        var task = await db.InvestigationTasks.SingleAsync();
        Assert.Equal("model_unavailable", task.ErrorCode);
        Assert.Equal("All models failed.", task.ErrorMessage);
        Assert.Equal(IncidentStatus.Failed, (await db.Incidents.SingleAsync(x => x.Id == incidentId)).Status);
        Assert.Contains(await db.IncidentEvents.ToListAsync(), e => e.ToValue == "Failed" && e.ActorId == "system:investigation");
    }

    [Fact]
    public async Task An_unknown_error_code_is_stored_as_internal_error()
    {
        var (_, taskId) = await RunningTaskAsync(InvestigationTaskStatus.Running);

        await InvestigationApiFactory.PostInternalAsync(_factory.InternalClient(), $"/internal/v1/tasks/{taskId}/result",
            new { outcome = "Failed", error_code = "<script>", error_message = "x" });

        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.Equal("internal_error", (await db.InvestigationTasks.SingleAsync()).ErrorCode);
    }

    [Fact]
    public async Task A_cancelled_result_returns_the_incident_to_triaging()
    {
        var (incidentId, taskId) = await RunningTaskAsync(InvestigationTaskStatus.Running);

        await InvestigationApiFactory.PostInternalAsync(_factory.InternalClient(), $"/internal/v1/tasks/{taskId}/result", new { outcome = "Cancelled" });

        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.Equal(InvestigationTaskStatus.Cancelled, (await db.InvestigationTasks.SingleAsync()).Status);
        Assert.Equal(IncidentStatus.Triaging, (await db.Incidents.SingleAsync(x => x.Id == incidentId)).Status);
    }

    [Fact]
    public async Task A_succeeded_result_without_usable_content_is_rejected_as_a_failure()
    {
        var (incidentId, taskId) = await RunningTaskAsync(InvestigationTaskStatus.Running);

        await InvestigationApiFactory.PostInternalAsync(_factory.InternalClient(), $"/internal/v1/tasks/{taskId}/result", new { outcome = "Succeeded" });

        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        var task = await db.InvestigationTasks.SingleAsync();
        Assert.Equal(InvestigationTaskStatus.Failed, task.Status);
        Assert.Equal("result_rejected", task.ErrorCode);
        Assert.Equal(IncidentStatus.Failed, (await db.Incidents.SingleAsync(x => x.Id == incidentId)).Status);
    }

    [Theory]
    [InlineData("""{"outcome":"Maybe"}""")]
    [InlineData("""not json""")]
    public async Task An_invalid_result_body_is_a_400(string raw)
    {
        var (_, taskId) = await RunningTaskAsync(InvestigationTaskStatus.Running);
        var request = new HttpRequestMessage(HttpMethod.Post, $"/internal/v1/tasks/{taskId}/result")
        {
            Content = new StringContent(raw, System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Idempotency-Key", "k");

        Assert.Equal(HttpStatusCode.BadRequest, (await _factory.InternalClient().SendAsync(request)).StatusCode);
    }

    // ----- concurrency and proposal flags -----

    private static object SucceededBody(Guid evidence, object? extra = null) => new
    {
        outcome = "Succeeded",
        triage = new { category = "c", suspected_services = Array.Empty<string>(), severity_assessment = "High", summary = "s" },
        hypotheses = new[] { new { rank = 1, title = "t", statement = "s", confidence = 0.5, supporting_evidence_ids = new[] { evidence }, cited_chunk_ids = Array.Empty<string>() } },
    };

    private void RaceWith(Guid taskId, Action<OpsPilot.Domain.Investigations.InvestigationTask> change)
    {
        _factory.Fault.BeforeFault = () =>
        {
            using var other = _factory.NewContext(InvestigationApiFactory.TenantA);
            change(other.InvestigationTasks.Single(x => x.Id == taskId));
            other.SaveChanges();
        };
    }

    [Fact]
    public async Task A_result_that_races_a_cancel_request_is_stored_not_dropped()
    {
        var (_, taskId) = await RunningTaskAsync(InvestigationTaskStatus.Running);
        var client = _factory.InternalClient();
        var evidence = await IssueEvidenceAsync(client, taskId);
        _factory.Fault.FailTimes = 1;
        RaceWith(taskId, task => task.CancellationRequested = true);

        var response = await InvestigationApiFactory.PostInternalAsync(client, $"/internal/v1/tasks/{taskId}/result", SucceededBody(evidence));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Succeeded", (await BodyAsync(response)).GetProperty("status").GetString());
        Assert.Equal(1, _factory.Fault.Hits);
        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        var task = await db.InvestigationTasks.SingleAsync();
        Assert.Equal(InvestigationTaskStatus.Succeeded, task.Status);
        Assert.True(task.CancellationRequested);
        Assert.NotNull(task.TriageJson);
        Assert.Single(await db.RootCauseHypotheses.ToListAsync());
    }

    [Fact]
    public async Task A_result_gives_up_with_concurrency_conflict_after_three_attempts()
    {
        var (_, taskId) = await RunningTaskAsync(InvestigationTaskStatus.Running);
        var client = _factory.InternalClient();
        var evidence = await IssueEvidenceAsync(client, taskId);
        _factory.Fault.FailTimes = 10;

        var response = await InvestigationApiFactory.PostInternalAsync(client, $"/internal/v1/tasks/{taskId}/result", SucceededBody(evidence));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("concurrency_conflict", (await BodyAsync(response)).GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(3, _factory.Fault.Hits);
        _factory.Fault.FailTimes = 0;
        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.Equal(InvestigationTaskStatus.Running, (await db.InvestigationTasks.SingleAsync()).Status);
        Assert.Empty(await db.RootCauseHypotheses.ToListAsync());
    }

    [Fact]
    public async Task A_result_racing_a_change_that_makes_the_task_inactive_is_a_task_not_active_409()
    {
        var (_, taskId) = await RunningTaskAsync(InvestigationTaskStatus.Running);
        var client = _factory.InternalClient();
        var evidence = await IssueEvidenceAsync(client, taskId);
        _factory.Fault.FailTimes = 1;
        RaceWith(taskId, task => task.Status = InvestigationTaskStatus.Queued);

        var response = await InvestigationApiFactory.PostInternalAsync(client, $"/internal/v1/tasks/{taskId}/result", SucceededBody(evidence));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("task_not_active", (await BodyAsync(response)).GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_result_racing_a_terminal_change_returns_the_stored_status()
    {
        var (_, taskId) = await RunningTaskAsync(InvestigationTaskStatus.Running);
        var client = _factory.InternalClient();
        var evidence = await IssueEvidenceAsync(client, taskId);
        _factory.Fault.FailTimes = 1;
        RaceWith(taskId, task => task.Complete(InvestigationTaskStatus.TimedOut, DateTimeOffset.UtcNow, "watchdog_timeout"));

        var response = await InvestigationApiFactory.PostInternalAsync(client, $"/internal/v1/tasks/{taskId}/result", SucceededBody(evidence));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("TimedOut", (await BodyAsync(response)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task An_event_that_races_a_cancel_request_is_retried_and_stored()
    {
        var (_, taskId) = await RunningTaskAsync();
        _factory.Fault.FailTimes = 1;
        RaceWith(taskId, task => task.CancellationRequested = true);

        var response = await InvestigationApiFactory.PostInternalAsync(_factory.InternalClient(), $"/internal/v1/tasks/{taskId}/events",
            new { sequence = 1, type = "StepStarted", step = "TRIAGE" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await BodyAsync(response);
        Assert.True(body.GetProperty("stored").GetBoolean());
        Assert.True(body.GetProperty("cancellation_requested").GetBoolean());
        Assert.Equal(1, _factory.Fault.Hits);
        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.Single(await db.InvestigationEvents.ToListAsync());
        Assert.Equal(InvestigationTaskStatus.Running, (await db.InvestigationTasks.SingleAsync()).Status);
    }

    [Fact]
    public async Task An_event_gives_up_with_concurrency_conflict_after_three_attempts()
    {
        var (_, taskId) = await RunningTaskAsync();
        _factory.Fault.FailTimes = 10;

        var response = await InvestigationApiFactory.PostInternalAsync(_factory.InternalClient(), $"/internal/v1/tasks/{taskId}/events",
            new { sequence = 1, type = "StepStarted", step = "TRIAGE" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("concurrency_conflict", (await BodyAsync(response)).GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(3, _factory.Fault.Hits);
    }

    [Fact]
    public async Task A_runtime_side_proposal_rejection_is_recorded_with_its_reason()
    {
        var (_, taskId) = await RunningTaskAsync(InvestigationTaskStatus.Running);
        var client = _factory.InternalClient();
        var evidence = await IssueEvidenceAsync(client, taskId);

        var response = await InvestigationApiFactory.PostInternalAsync(client, $"/internal/v1/tasks/{taskId}/result", new
        {
            outcome = "Succeeded",
            triage = new { category = "c", suspected_services = Array.Empty<string>(), severity_assessment = "High", summary = "s" },
            hypotheses = new[] { new { rank = 1, title = "t", statement = "s", confidence = 0.5, supporting_evidence_ids = new[] { evidence }, cited_chunk_ids = Array.Empty<string>() } },
            proposal = (object?)null,
            proposal_rejected = true,
            proposal_rejection_reason = "Parameters were invalid.",
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        var task = await db.InvestigationTasks.SingleAsync();
        Assert.Equal(InvestigationTaskStatus.Succeeded, task.Status);
        Assert.True(task.ProposalRejected);
        Assert.Null(task.ProposalJson);
        Assert.Contains("Parameters were invalid.", (await db.AuditEvents.SingleAsync(a => a.Action == "investigation.succeeded")).DetailsJson);
    }

    [Fact]
    public async Task The_rejection_reason_is_capped_and_our_own_rejection_still_counts()
    {
        var (_, taskId) = await RunningTaskAsync(InvestigationTaskStatus.Running);
        var client = _factory.InternalClient();
        var evidence = await IssueEvidenceAsync(client, taskId);

        await InvestigationApiFactory.PostInternalAsync(client, $"/internal/v1/tasks/{taskId}/result", new
        {
            outcome = "Succeeded",
            triage = new { category = "c", suspected_services = Array.Empty<string>(), severity_assessment = "High", summary = "s" },
            hypotheses = new[] { new { rank = 1, title = "t", statement = "s", confidence = 0.5, supporting_evidence_ids = new[] { evidence }, cited_chunk_ids = Array.Empty<string>() } },
            proposal = new { action_type = "Nope", target_service = "payment-api", environment = "Production", parameters = new { }, rationale = "r", addresses_hypothesis_rank = 1 },
            proposal_rejected = false,
            proposal_rejection_reason = new string('x', 900),
        });

        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.True((await db.InvestigationTasks.SingleAsync()).ProposalRejected);
        Assert.DoesNotContain(new string('x', 501), (await db.AuditEvents.SingleAsync(a => a.Action == "investigation.succeeded")).DetailsJson);
    }
}
