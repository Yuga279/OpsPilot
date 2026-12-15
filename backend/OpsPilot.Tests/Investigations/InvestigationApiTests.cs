using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Application.Investigations;
using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Investigations;
using OpsPilot.Domain.Messaging;

namespace OpsPilot.Tests.Investigations;

public sealed class InvestigationApiTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly InvestigationApiFactory _factory = new();

    public Task InitializeAsync() => _factory.SeedAsync();

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    private static Task<HttpResponseMessage> StartAsync(HttpClient client, Guid incidentId, string? key = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/incidents/{incidentId}/investigations");
        if (key is not null)
            request.Headers.Add("Idempotency-Key", key);
        return client.SendAsync(request);
    }

    private static async Task<string> ProblemTypeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("type").GetString()!;

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task Start_commits_task_outbox_incident_change_event_and_audit_together()
    {
        var incidentId = await _factory.SeedIncidentAsync();
        var client = await _factory.SignedInClientAsync(InvestigationApiFactory.EngineerA);

        var response = await StartAsync(client, incidentId, "key-1");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        var taskId = body.GetProperty("id").GetGuid();
        Assert.Equal($"/api/tasks/{taskId}", response.Headers.Location?.ToString());
        Assert.Equal("Queued", body.GetProperty("status").GetString());
        Assert.Equal("Investigate", body.GetProperty("kind").GetString());
        Assert.Equal(1, body.GetProperty("attempt").GetInt32());
        Assert.False(body.GetProperty("cancellationRequested").GetBoolean());
        Assert.False(body.GetProperty("proposalRejected").GetBoolean());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("triage").ValueKind);
        Assert.Equal(JsonValueKind.Array, body.GetProperty("modelUsage").ValueKind);
        Assert.Equal(InvestigationApiFactory.EngineerA, body.GetProperty("createdByUserId").GetGuid());
        Assert.Equal(_factory.Clock.GetUtcNow().AddMinutes(10), body.GetProperty("deadlineAtUtc").GetDateTimeOffset());

        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        var task = await db.InvestigationTasks.SingleAsync();
        var message = await db.OutboxMessages.SingleAsync();
        var incident = await db.Incidents.SingleAsync();
        var incidentEvent = await db.IncidentEvents.SingleAsync();
        var audit = await db.AuditEvents.SingleAsync(x => x.Action == "investigation.start");
        Assert.Equal(InvestigationTaskStatus.Queued, task.Status);
        Assert.Equal("key-1", task.IdempotencyKey);
        Assert.Equal(InvestigationMessageTypes.Start, message.Type);
        Assert.Equal(OutboxStatus.Pending, message.Status);
        Assert.Equal(new StartInvestigationPayload(taskId), InvestigationOutbox.Read<StartInvestigationPayload>(message.PayloadJson));
        Assert.Equal(IncidentStatus.Investigating, incident.Status);
        Assert.Equal(IncidentEventType.StatusChanged, incidentEvent.Type);
        Assert.Equal("New", incidentEvent.FromValue);
        Assert.Equal("Investigating", incidentEvent.ToValue);
        Assert.Equal(taskId.ToString(), audit.ResourceId);
        Assert.Equal(message.CorrelationId, audit.CorrelationId);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task The_same_idempotency_key_returns_the_same_task_without_a_second_message()
    {
        var incidentId = await _factory.SeedIncidentAsync();
        var client = await _factory.SignedInClientAsync(InvestigationApiFactory.EngineerA);
        var first = await (await StartAsync(client, incidentId, "same")).Content.ReadFromJsonAsync<JsonElement>(Json);

        var replay = await StartAsync(client, incidentId, "same");

        Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
        Assert.Equal(first.GetProperty("id").GetGuid(), (await replay.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("id").GetGuid());
        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.Single(await db.InvestigationTasks.ToListAsync());
        Assert.Single(await db.OutboxMessages.ToListAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Start_requires_an_idempotency_key(string? key)
    {
        var incidentId = await _factory.SeedIncidentAsync();
        var client = await _factory.SignedInClientAsync(InvestigationApiFactory.EngineerA);

        var response = await StartAsync(client, incidentId, key);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await StartAsync(client, incidentId, new string('k', 101))).StatusCode);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_second_start_while_a_task_is_active_is_a_409_investigation_active()
    {
        var incidentId = await _factory.SeedIncidentAsync();
        var client = await _factory.SignedInClientAsync(InvestigationApiFactory.EngineerA);
        await StartAsync(client, incidentId, "one");

        var second = await StartAsync(client, incidentId, "two");

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.EndsWith("investigation-active", await ProblemTypeAsync(second));
        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.Single(await db.InvestigationTasks.ToListAsync());
    }

    [Theory]
    [InlineData(IncidentStatus.Resolved)]
    [InlineData(IncidentStatus.AwaitingApproval)]
    [InlineData(IncidentStatus.Remediating)]
    [InlineData(IncidentStatus.Verifying)]
    public async Task Start_from_other_incident_statuses_is_a_409_invalid_transition(IncidentStatus status)
    {
        var incidentId = await _factory.SeedIncidentAsync(status: status);
        var client = await _factory.SignedInClientAsync(InvestigationApiFactory.EngineerA);

        var response = await StartAsync(client, incidentId, "k");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.EndsWith("invalid-transition", await ProblemTypeAsync(response));
        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.Empty(await db.InvestigationTasks.ToListAsync());
        Assert.Empty(await db.OutboxMessages.ToListAsync());
        Assert.Equal(status, (await db.Incidents.SingleAsync()).Status);
    }

    [Theory]
    [InlineData(IncidentStatus.Triaging)]
    [InlineData(IncidentStatus.Failed)]
    [InlineData(IncidentStatus.Investigating)]
    public async Task Start_is_allowed_from_triaging_failed_and_after_a_finished_investigation(IncidentStatus status)
    {
        var incidentId = await _factory.SeedIncidentAsync(status: status);
        var client = await _factory.SignedInClientAsync(InvestigationApiFactory.EngineerA);

        Assert.Equal(HttpStatusCode.Accepted, (await StartAsync(client, incidentId, "k")).StatusCode);

        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.Equal(IncidentStatus.Investigating, (await db.Incidents.SingleAsync()).Status);
    }

    [Fact]
    public async Task A_new_investigation_can_start_after_the_previous_one_finished()
    {
        var incidentId = await _factory.SeedIncidentAsync();
        await _factory.SeedTaskAsync(incidentId, InvestigationTaskStatus.Failed);
        var client = await _factory.SignedInClientAsync(InvestigationApiFactory.EngineerA);

        Assert.Equal(HttpStatusCode.Accepted, (await StartAsync(client, incidentId, "again")).StatusCode);
        var list = await client.GetFromJsonAsync<JsonElement>($"/api/incidents/{incidentId}/investigations", Json);
        Assert.Equal(2, list.GetProperty("items").GetArrayLength());
        Assert.Equal("Queued", list.GetProperty("items")[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task Viewers_can_read_but_cannot_start_or_cancel()
    {
        var incidentId = await _factory.SeedIncidentAsync();
        var taskId = await _factory.SeedTaskAsync(incidentId, InvestigationTaskStatus.Running);
        var viewer = await _factory.SignedInClientAsync(InvestigationApiFactory.ViewerA);

        Assert.Equal(HttpStatusCode.Forbidden, (await StartAsync(viewer, await _factory.SeedIncidentAsync(title: "Other"), "k")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync($"/api/tasks/{taskId}/cancel", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"/api/tasks/{taskId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"/api/incidents/{incidentId}/investigations")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"/api/incidents/{incidentId}/evidence")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"/api/incidents/{incidentId}/hypotheses")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"/api/tasks/{taskId}/events/list")).StatusCode);

        var anonymous = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"/api/tasks/{taskId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await StartAsync(anonymous, incidentId, "k")).StatusCode);
    }

    [Fact]
    public async Task Start_is_rate_limited_per_user()
    {
        await using var limited = new InvestigationApiFactory { StartPermitsPerMinute = 2 };
        await limited.SeedAsync();
        var client = await limited.SignedInClientAsync(InvestigationApiFactory.EngineerA);
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
            statuses.Add((await StartAsync(client, await limited.SeedIncidentAsync(title: $"I{i}"), $"k{i}")).StatusCode);

        Assert.Equal([HttpStatusCode.Accepted, HttpStatusCode.Accepted, HttpStatusCode.TooManyRequests], statuses);
    }

    [Fact]
    public async Task Cancelling_a_queued_task_cancels_it_at_once_and_returns_the_incident_to_triaging()
    {
        var incidentId = await _factory.SeedIncidentAsync();
        var client = await _factory.SignedInClientAsync(InvestigationApiFactory.EngineerA);
        var taskId = (await (await StartAsync(client, incidentId, "k")).Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("id").GetGuid();

        var response = await client.PostAsync($"/api/tasks/{taskId}/cancel", null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.Equal("Cancelled", body.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, body.GetProperty("completedAtUtc").ValueKind);
        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.Equal(IncidentStatus.Triaging, (await db.Incidents.SingleAsync()).Status);
        Assert.Contains(await db.IncidentEvents.ToListAsync(), e => e.ToValue == "Triaging" && e.Type == IncidentEventType.StatusChanged);
        Assert.Contains(await db.AuditEvents.ToListAsync(), a => a.Action == "investigation.cancelled");
        // The queued outbox message stays; the worker handler turns it into a no-op.
        Assert.Single(await db.OutboxMessages.ToListAsync());

        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/api/tasks/{taskId}/cancel", null)).StatusCode);
    }

    [Theory]
    [InlineData(InvestigationTaskStatus.Dispatched)]
    [InlineData(InvestigationTaskStatus.Running)]
    public async Task Cancelling_an_started_task_sets_the_cancellation_flag_only(InvestigationTaskStatus status)
    {
        var incidentId = await _factory.SeedIncidentAsync();
        var taskId = await _factory.SeedTaskAsync(incidentId, status);
        var client = await _factory.SignedInClientAsync(InvestigationApiFactory.EngineerA);

        var response = await client.PostAsync($"/api/tasks/{taskId}/cancel", null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.True(body.GetProperty("cancellationRequested").GetBoolean());
        Assert.Equal(status.ToString(), body.GetProperty("status").GetString());
        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.Equal(IncidentStatus.Investigating, (await db.Incidents.SingleAsync()).Status);
    }

    [Theory]
    [InlineData(InvestigationTaskStatus.Succeeded)]
    [InlineData(InvestigationTaskStatus.Failed)]
    [InlineData(InvestigationTaskStatus.TimedOut)]
    public async Task Cancelling_a_terminal_task_is_a_409(InvestigationTaskStatus status)
    {
        var incidentId = await _factory.SeedIncidentAsync();
        var taskId = await _factory.SeedTaskAsync(incidentId, status);
        var client = await _factory.SignedInClientAsync(InvestigationApiFactory.EngineerA);

        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/api/tasks/{taskId}/cancel", null)).StatusCode);
    }

    [Fact]
    public async Task Manual_transitions_use_the_active_investigation_flag()
    {
        var incidentId = await _factory.SeedIncidentAsync();
        var client = await _factory.SignedInClientAsync(InvestigationApiFactory.EngineerA);
        await StartAsync(client, incidentId, "k");

        var active = await client.GetFromJsonAsync<JsonElement>($"/api/incidents/{incidentId}", Json);
        var activeTransitions = active.GetProperty("manualTransitions").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.DoesNotContain("Resolved", activeTransitions);
        Assert.DoesNotContain("Triaging", activeTransitions);

        var etag = (await client.GetAsync($"/api/incidents/{incidentId}")).Headers.ETag!.Tag;
        var patch = new HttpRequestMessage(HttpMethod.Patch, $"/api/incidents/{incidentId}")
        {
            Content = JsonContent.Create(new { status = "Resolved", resolutionNote = "done" })
        };
        patch.Headers.TryAddWithoutValidation("If-Match", etag);
        Assert.Equal(HttpStatusCode.Conflict, (await client.SendAsync(patch)).StatusCode);

        await using (var db = _factory.NewContext(InvestigationApiFactory.TenantA))
        {
            var task = await db.InvestigationTasks.SingleAsync();
            task.Complete(InvestigationTaskStatus.Succeeded, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync();
        }
        var finished = await client.GetFromJsonAsync<JsonElement>($"/api/incidents/{incidentId}", Json);
        var finishedTransitions = finished.GetProperty("manualTransitions").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Contains("Resolved", finishedTransitions);
        Assert.Contains("Triaging", finishedTransitions);
    }

    [Fact]
    public async Task Events_stream_replays_after_last_event_id_and_ends_with_the_task()
    {
        var incidentId = await _factory.SeedIncidentAsync();
        var taskId = await _factory.SeedTaskAsync(incidentId, InvestigationTaskStatus.Succeeded);
        await SeedEventsAsync(taskId, 3);
        var client = await _factory.SignedInClientAsync(InvestigationApiFactory.ViewerA);

        var all = await ReadStreamAsync(client, $"/api/tasks/{taskId}/events");
        var afterHeader = await ReadStreamAsync(client, $"/api/tasks/{taskId}/events", lastEventId: "1");
        var afterQuery = await ReadStreamAsync(client, $"/api/tasks/{taskId}/events?lastEventId=2");

        Assert.Contains("id: 1\nevent: StepStarted\n", all);
        Assert.Contains("id: 3\nevent: StepStarted\n", all);
        Assert.DoesNotContain("id: 1\n", afterHeader);
        Assert.Contains("id: 2\n", afterHeader);
        Assert.Contains("id: 3\n", afterHeader);
        Assert.DoesNotContain("id: 2\n", afterQuery);
        Assert.Contains("id: 3\n", afterQuery);
        Assert.EndsWith("\n\n", all);
        var end = all[(all.IndexOf("event: end\n", StringComparison.Ordinal))..];
        var data = JsonSerializer.Deserialize<JsonElement>(end["event: end\ndata: ".Length..].Trim(), Json);
        Assert.Equal(taskId, data.GetProperty("id").GetGuid());
        Assert.Equal("Succeeded", data.GetProperty("status").GetString());
        Assert.Contains("\"sequence\":3", all);
        Assert.Contains("\"step\":\"TRIAGE\"", all);
    }

    [Fact]
    public async Task Events_stream_picks_up_events_stored_while_it_is_open_and_stops_when_the_task_ends()
    {
        var incidentId = await _factory.SeedIncidentAsync();
        var taskId = await _factory.SeedTaskAsync(incidentId, InvestigationTaskStatus.Running);
        var client = await _factory.SignedInClientAsync(InvestigationApiFactory.ViewerA);

        var reading = ReadStreamAsync(client, $"/api/tasks/{taskId}/events");
        await Task.Delay(100);
        await SeedEventsAsync(taskId, 2);
        await Task.Delay(100);
        await using (var db = _factory.NewContext(InvestigationApiFactory.TenantA))
        {
            (await db.InvestigationTasks.SingleAsync()).Complete(InvestigationTaskStatus.Failed, DateTimeOffset.UtcNow, "internal_error", "boom");
            await db.SaveChangesAsync();
        }

        var stream = await reading;
        Assert.Contains("id: 2\n", stream);
        Assert.Contains("event: end\n", stream);
        Assert.Contains("\"errorCode\":\"internal_error\"", stream);
    }

    [Fact]
    public async Task The_polling_fallback_lists_events_after_a_sequence()
    {
        var incidentId = await _factory.SeedIncidentAsync();
        var taskId = await _factory.SeedTaskAsync(incidentId, InvestigationTaskStatus.Running);
        await SeedEventsAsync(taskId, 3);
        var client = await _factory.SignedInClientAsync(InvestigationApiFactory.ViewerA);

        var list = await client.GetFromJsonAsync<JsonElement>($"/api/tasks/{taskId}/events/list?after=1", Json);

        Assert.Equal([2, 3], list.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("sequence").GetInt32()));
        Assert.Equal("TRIAGE", list.GetProperty("items")[0].GetProperty("step").GetString());
        Assert.Equal("hello", list.GetProperty("items")[0].GetProperty("payload").GetProperty("message").GetString());
    }

    [Fact]
    public async Task Every_public_endpoint_is_tenant_isolated()
    {
        var incidentId = await _factory.SeedIncidentAsync();
        var taskId = await _factory.SeedTaskAsync(incidentId, InvestigationTaskStatus.Running);
        await SeedEventsAsync(taskId, 1);
        var other = await _factory.SignedInClientAsync(InvestigationApiFactory.AdminB);

        Assert.Equal(HttpStatusCode.NotFound, (await StartAsync(other, incidentId, "k")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/incidents/{incidentId}/investigations")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/incidents/{incidentId}/evidence")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/incidents/{incidentId}/hypotheses")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/tasks/{taskId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/tasks/{taskId}/events")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/tasks/{taskId}/events/list")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync($"/api/tasks/{taskId}/cancel", null)).StatusCode);

        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.False((await db.InvestigationTasks.SingleAsync()).CancellationRequested);
    }

    [Fact]
    public async Task Evidence_and_hypotheses_default_to_the_latest_task_and_filter_by_task_id()
    {
        var incidentId = await _factory.SeedIncidentAsync();
        var first = await _factory.SeedTaskAsync(incidentId, InvestigationTaskStatus.Succeeded);
        _factory.Clock.Advance(TimeSpan.FromMinutes(1));
        var second = await _factory.SeedTaskAsync(incidentId, InvestigationTaskStatus.Succeeded);
        await using (var db = _factory.NewContext(InvestigationApiFactory.TenantA))
        {
            foreach (var (task, rank) in new[] { (first, 1), (second, 1) })
            {
                var evidence = new IncidentEvidence
                {
                    Id = Guid.CreateVersion7(), TenantId = InvestigationApiFactory.TenantA, IncidentId = incidentId, TaskId = task,
                    Kind = EvidenceKind.DbPool, ServiceKey = "payment-api", RequestKey = "k", Summary = $"s-{task}", ResultJson = "{\"max_connections\":100}",
                    CapturedAtUtc = _factory.Clock.GetUtcNow(),
                };
                db.IncidentEvidenceItems.Add(evidence);
                db.RootCauseHypotheses.Add(new RootCauseHypothesis
                {
                    Id = Guid.CreateVersion7(), TenantId = InvestigationApiFactory.TenantA, IncidentId = incidentId, TaskId = task, Rank = rank,
                    Title = $"t-{task}", Statement = "st", Confidence = 0.8, SupportingEvidenceIdsJson = $"[\"{evidence.Id}\"]",
                    CitedChunkIdsJson = "[]", Status = HypothesisStatus.Supported,
                });
            }
            await db.SaveChangesAsync();
        }
        var client = await _factory.SignedInClientAsync(InvestigationApiFactory.ViewerA);

        var latestEvidence = await client.GetFromJsonAsync<JsonElement>($"/api/incidents/{incidentId}/evidence", Json);
        var firstEvidence = await client.GetFromJsonAsync<JsonElement>($"/api/incidents/{incidentId}/evidence?taskId={first}", Json);
        var latestHypotheses = await client.GetFromJsonAsync<JsonElement>($"/api/incidents/{incidentId}/hypotheses", Json);

        Assert.Equal($"s-{second}", latestEvidence.GetProperty("items")[0].GetProperty("summary").GetString());
        Assert.Equal(100, latestEvidence.GetProperty("items")[0].GetProperty("result").GetProperty("max_connections").GetInt32());
        Assert.Equal($"s-{first}", firstEvidence.GetProperty("items")[0].GetProperty("summary").GetString());
        Assert.Equal(second, latestHypotheses.GetProperty("taskId").GetGuid());
        Assert.Equal("Supported", latestHypotheses.GetProperty("items")[0].GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/incidents/{incidentId}/evidence?taskId={Guid.NewGuid()}")).StatusCode);
    }

    [Fact]
    public async Task The_dev_reset_restores_the_scenario_for_admins_in_development_only()
    {
        var admin = await _factory.SignedInClientAsync(InvestigationApiFactory.AdminA);
        var engineer = await _factory.SignedInClientAsync(InvestigationApiFactory.EngineerA);
        await using (var db = _factory.NewContext(InvestigationApiFactory.TenantA))
        {
            var payment = await db.ServiceStates.SingleAsync(x => x.ServiceKey == "payment-api");
            payment.DeployedVersion = "2.3.1";
            payment.ActiveScenario = null;
            await db.SaveChangesAsync();
        }
        _factory.Clock.Advance(TimeSpan.FromHours(1));

        Assert.Equal(HttpStatusCode.Forbidden, (await engineer.PostAsync("/api/dev/simulation/reset", null)).StatusCode);
        var response = await admin.PostAsync("/api/dev/simulation/reset", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.Equal("payment-db-pool-exhaustion", body.GetProperty("scenario").GetString());
        Assert.Equal(4, body.GetProperty("services").GetArrayLength());
        var payment2 = body.GetProperty("services").EnumerateArray().Single(x => x.GetProperty("serviceKey").GetString() == "payment-api");
        Assert.Equal("2.4.0", payment2.GetProperty("deployedVersion").GetString());
        Assert.Equal("payment-db-pool-exhaustion", payment2.GetProperty("activeScenario").GetString());
        Assert.Equal(_factory.Clock.GetUtcNow().AddMinutes(-5), payment2.GetProperty("scenarioStartedAtUtc").GetDateTimeOffset());
        await using var verify = _factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.Equal("2.4.0", (await verify.ServiceStates.SingleAsync(x => x.ServiceKey == "payment-api")).DeployedVersion);
        // The other tenant's rows are untouched by this reset.
        Assert.Equal(4, await verify.ServiceStates.IgnoreQueryFilters().CountAsync(x => x.TenantId == InvestigationApiFactory.TenantB));
    }

    private async Task SeedEventsAsync(Guid taskId, int count)
    {
        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        var existing = await db.InvestigationEvents.CountAsync(x => x.TaskId == taskId);
        for (var i = 1; i <= count; i++)
        {
            db.InvestigationEvents.Add(new InvestigationEvent
            {
                Id = Guid.CreateVersion7(), TenantId = InvestigationApiFactory.TenantA, TaskId = taskId, Sequence = existing + i,
                Type = "StepStarted", Step = "TRIAGE", PayloadJson = "{\"message\":\"hello\"}", OccurredAtUtc = _factory.Clock.GetUtcNow(),
            });
        }
        await db.SaveChangesAsync();
    }

    private static async Task<string> ReadStreamAsync(HttpClient client, string url, string? lastEventId = null)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (lastEventId is not null)
            request.Headers.Add("Last-Event-ID", lastEventId);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        return await response.Content.ReadAsStringAsync(cts.Token);
    }

    // ----- cancel concurrency and stream limits -----

    [Fact]
    public async Task Cancel_retries_a_lost_race_and_gives_up_with_a_409_after_three_attempts()
    {
        var incidentId = await _factory.SeedIncidentAsync();
        var taskId = await _factory.SeedTaskAsync(incidentId, InvestigationTaskStatus.Running);
        var client = await _factory.SignedInClientAsync(InvestigationApiFactory.EngineerA);

        _factory.Fault.FailTimes = 1;
        var retried = await client.PostAsync($"/api/tasks/{taskId}/cancel", null);
        Assert.Equal(HttpStatusCode.Accepted, retried.StatusCode);
        Assert.True((await retried.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("cancellationRequested").GetBoolean());
        Assert.Equal(1, _factory.Fault.Hits);

        await using (var db = _factory.NewContext(InvestigationApiFactory.TenantA))
        {
            (await db.InvestigationTasks.SingleAsync()).CancellationRequested = false;
            await db.SaveChangesAsync();
        }
        _factory.Fault.FailTimes = 10;
        var failed = await client.PostAsync($"/api/tasks/{taskId}/cancel", null);

        Assert.Equal(HttpStatusCode.Conflict, failed.StatusCode);
        Assert.EndsWith("concurrency-conflict", await ProblemTypeAsync(failed));
        Assert.Equal(1 + 3, _factory.Fault.Hits);
    }

    [Fact]
    public async Task Event_streams_are_capped_per_user_and_the_slot_is_released_on_disconnect()
    {
        await using var limited = new InvestigationApiFactory { MaxStreamsPerUser = 2 };
        await limited.SeedAsync();
        var incidentId = await limited.SeedIncidentAsync();
        var taskId = await limited.SeedTaskAsync(incidentId, InvestigationTaskStatus.Running);
        var viewer = await limited.SignedInClientAsync(InvestigationApiFactory.ViewerA);
        var engineer = await limited.SignedInClientAsync(InvestigationApiFactory.EngineerA);

        async Task<(HttpResponseMessage Response, CancellationTokenSource Cts)> OpenAsync(HttpClient client)
        {
            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var response = await client.GetAsync($"/api/tasks/{taskId}/events", HttpCompletionOption.ResponseHeadersRead, cts.Token);
            return (response, cts);
        }

        var first = await OpenAsync(viewer);
        var second = await OpenAsync(viewer);
        var third = await OpenAsync(viewer);

        Assert.Equal(HttpStatusCode.OK, first.Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.Response.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, third.Response.StatusCode);
        Assert.EndsWith("too-many-streams", await ProblemTypeAsync(third.Response));
        // Another user is not affected.
        var other = await OpenAsync(engineer);
        Assert.Equal(HttpStatusCode.OK, other.Response.StatusCode);

        first.Cts.Cancel();
        first.Response.Dispose();
        var released = false;
        for (var i = 0; i < 100 && !released; i++)
        {
            var retry = await OpenAsync(viewer);
            released = retry.Response.StatusCode == HttpStatusCode.OK;
            retry.Cts.Cancel();
            retry.Response.Dispose();
            if (!released)
                await Task.Delay(50);
        }
        Assert.True(released);

        second.Cts.Cancel();
        other.Cts.Cancel();
        second.Response.Dispose();
        other.Response.Dispose();
    }
}
