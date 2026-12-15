using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OpsPilot.Application.Investigations;
using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Investigations;
using OpsPilot.Domain.Messaging;
using OpsPilot.Domain.Tenancy;
using OpsPilot.Infrastructure.Persistence;
using OpsPilot.Integrations.AgentRuntime;
using OpsPilot.Worker;
using OpsPilot.Worker.Investigations;
using OpsPilot.Worker.Knowledge;

namespace OpsPilot.Tests.Investigations;

public sealed class InvestigationWorkerTests
{
    private static readonly Guid TenantA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TenantB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly OutboxHandlingContext Context = new(MaxAttempts: 5);

    private readonly DbContextOptions<OpsPilotDbContext> _options =
        new DbContextOptionsBuilder<OpsPilotDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeAgentRuntimeClient _agent = new();
    private readonly TenantDbContextFactory _contexts;

    public InvestigationWorkerTests() => _contexts = new TenantDbContextFactory(_options, _clock);

    private StartInvestigationHandler Handler() => new(_contexts, _agent, _clock, NullLogger<StartInvestigationHandler>.Instance);

    private InvestigationWatchdog Watchdog(int silenceSeconds = 120) => new(
        _options, _contexts, new InvestigationWatchdogOptions { Silence = TimeSpan.FromSeconds(silenceSeconds) }, _clock,
        NullLogger<InvestigationWatchdog>.Instance);

    private async Task<(Guid Incident, Guid Task)> SeedAsync(
        Guid tenant, InvestigationTaskStatus status, int attempt = 1, TimeSpan? deadlineIn = null,
        bool cancellationRequested = false, DateTimeOffset? lastEvent = null, DateTimeOffset? dispatched = null)
    {
        await using var db = _contexts.Create(tenant);
        if (!await db.IncidentServices.AnyAsync())
        {
            db.IncidentServices.Add(new Service { Id = Guid.CreateVersion7(), TenantId = tenant, Key = "payment-api", Name = "Payment API" });
            db.IncidentServices.Add(new Service { Id = Guid.CreateVersion7(), TenantId = tenant, Key = "order-api", Name = "Order API" });
            await db.SaveChangesAsync();
        }
        var service = await db.IncidentServices.FirstAsync(x => x.Key == "payment-api");
        var incident = new Incident
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, Number = $"INC-{Random.Shared.Next(1, 999999):000000}", Title = "Payment API checkout failures",
            Description = "details", Severity = IncidentSeverity.High, Status = IncidentStatus.Investigating, ServiceId = service.Id,
        };
        var task = new InvestigationTask
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, IncidentId = incident.Id, Status = status, Attempt = attempt,
            IdempotencyKey = Guid.NewGuid().ToString("N"), CreatedByUserId = Guid.NewGuid(), CancellationRequested = cancellationRequested,
            DeadlineAtUtc = _clock.GetUtcNow() + (deadlineIn ?? TimeSpan.FromMinutes(10)),
            DispatchedAtUtc = dispatched ?? (status == InvestigationTaskStatus.Queued ? null : _clock.GetUtcNow()),
            LastEventAtUtc = lastEvent,
        };
        db.Incidents.Add(incident);
        db.InvestigationTasks.Add(task);
        await db.SaveChangesAsync();
        return (incident.Id, task.Id);
    }

    private static OutboxDispatchMessage Message(Guid tenant, Guid taskId, int attempts = 1) =>
        new(Guid.NewGuid(), tenant, InvestigationMessageTypes.Start,
            JsonSerializer.Serialize(new StartInvestigationPayload(taskId), InvestigationOutbox.JsonOptions),
            "correlation", "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01", attempts);

    private async Task<(InvestigationTask Task, Incident Incident)> ReadAsync(Guid tenant, Guid incidentId, Guid taskId)
    {
        await using var db = _contexts.Create(tenant);
        return (await db.InvestigationTasks.AsNoTracking().SingleAsync(x => x.Id == taskId),
            await db.Incidents.AsNoTracking().SingleAsync(x => x.Id == incidentId));
    }

    // ----- Investigation.Start handler -----

    [Fact]
    public async Task A_queued_task_is_sent_to_the_runtime_and_marked_dispatched()
    {
        var (incidentId, taskId) = await SeedAsync(TenantA, InvestigationTaskStatus.Queued);
        await using (var db = _contexts.Create(TenantA))
        {
            db.InvestigationEvents.Add(new InvestigationEvent { Id = Guid.CreateVersion7(), TenantId = TenantA, TaskId = taskId, Sequence = 4, Type = "StepStarted", OccurredAtUtc = _clock.GetUtcNow() });
            await db.SaveChangesAsync();
        }
        _clock.Advance(TimeSpan.FromSeconds(3));
        var message = Message(TenantA, taskId);

        var result = await Handler().HandleAsync(message, Context, CancellationToken.None);

        Assert.IsType<OutboxHandlerResult.SucceededResult>(result);
        var (context, request) = Assert.Single(_agent.Calls);
        Assert.Equal(TenantA, context.TenantId);
        Assert.Equal("correlation", context.CorrelationId);
        Assert.Equal($"{taskId:D}:1", context.IdempotencyKey);
        Assert.Equal(taskId, request.TaskId);
        Assert.Equal(1, request.Attempt);
        Assert.Equal(5, request.NextSequence);
        Assert.Equal(incidentId, request.Incident.Id);
        Assert.Equal("payment-api", request.Incident.ServiceKey);
        Assert.Equal("High", request.Incident.Severity);
        Assert.Equal(["order-api", "payment-api"], request.Services.Select(x => x.Key));
        Assert.Equal(25, request.Limits.RecursionLimit);
        var (task, incident) = await ReadAsync(TenantA, incidentId, taskId);
        Assert.Equal(InvestigationTaskStatus.Dispatched, task.Status);
        Assert.Equal(_clock.GetUtcNow(), task.DispatchedAtUtc);
        Assert.Equal(IncidentStatus.Investigating, incident.Status);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task The_task_is_saved_as_dispatched_before_the_runtime_is_called()
    {
        // The runtime posts its first event before it answers 202; the internal API accepts events only for a
        // dispatched or running task, so the task must already be stored as Dispatched during the call.
        var (_, taskId) = await SeedAsync(TenantA, InvestigationTaskStatus.Queued);
        InvestigationTaskStatus? statusDuringCall = null;
        _agent.OnStart = async request =>
        {
            await using var db = _contexts.Create(TenantA);
            statusDuringCall = (await db.InvestigationTasks.AsNoTracking().SingleAsync(x => x.Id == request.TaskId)).Status;
        };

        var result = await Handler().HandleAsync(Message(TenantA, taskId), Context, CancellationToken.None);

        Assert.IsType<OutboxHandlerResult.SucceededResult>(result);
        Assert.Equal(InvestigationTaskStatus.Dispatched, statusDuringCall);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task Redelivery_and_cancelled_or_missing_tasks_do_not_call_the_runtime()
    {
        var (_, queued) = await SeedAsync(TenantA, InvestigationTaskStatus.Queued);
        var (_, cancelled) = await SeedAsync(TenantA, InvestigationTaskStatus.Cancelled);
        await Handler().HandleAsync(Message(TenantA, queued), Context, CancellationToken.None);

        var again = await Handler().HandleAsync(Message(TenantA, queued), Context, CancellationToken.None);
        var cancelledResult = await Handler().HandleAsync(Message(TenantA, cancelled), Context, CancellationToken.None);
        var missing = await Handler().HandleAsync(Message(TenantA, Guid.NewGuid()), Context, CancellationToken.None);
        var foreign = await Handler().HandleAsync(Message(TenantB, queued), Context, CancellationToken.None);

        Assert.All([again, cancelledResult, missing, foreign], r => Assert.IsType<OutboxHandlerResult.SucceededResult>(r));
        Assert.Single(_agent.Calls);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_transient_runtime_failure_retries_and_leaves_the_task_queued()
    {
        var (incidentId, taskId) = await SeedAsync(TenantA, InvestigationTaskStatus.Queued);
        _agent.Exception = new AgentRuntimeException("agent_http_503", "unavailable", retryable: true, 503);

        var result = await Handler().HandleAsync(Message(TenantA, taskId, attempts: 2), Context, CancellationToken.None);

        Assert.Equal(OutboxHandlerResult.Retry("agent_http_503"), result);
        var (task, incident) = await ReadAsync(TenantA, incidentId, taskId);
        Assert.Equal(InvestigationTaskStatus.Queued, task.Status);
        Assert.Equal(IncidentStatus.Investigating, incident.Status);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_task_past_its_deadline_is_timed_out_without_calling_the_runtime()
    {
        var (incidentId, taskId) = await SeedAsync(TenantA, InvestigationTaskStatus.Queued, deadlineIn: TimeSpan.FromMinutes(1));
        _clock.Advance(TimeSpan.FromMinutes(1));

        var result = await Handler().HandleAsync(Message(TenantA, taskId, attempts: 4), Context, CancellationToken.None);

        Assert.IsType<OutboxHandlerResult.SucceededResult>(result);
        Assert.Empty(_agent.Calls);
        var (task, incident) = await ReadAsync(TenantA, incidentId, taskId);
        Assert.Equal(InvestigationTaskStatus.TimedOut, task.Status);
        Assert.Equal("deadline_exceeded", task.ErrorCode);
        Assert.Null(task.DispatchedAtUtc);
        Assert.Equal(IncidentStatus.Failed, incident.Status);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_rejection_fails_the_task_with_agent_rejected_and_the_incident()
    {
        var (incidentId, taskId) = await SeedAsync(TenantA, InvestigationTaskStatus.Queued);
        _agent.Exception = new AgentRuntimeException("agent_http_400", "bad request", retryable: false, 400);

        var result = await Handler().HandleAsync(Message(TenantA, taskId), Context, CancellationToken.None);

        Assert.IsType<OutboxHandlerResult.SucceededResult>(result);
        var (task, incident) = await ReadAsync(TenantA, incidentId, taskId);
        Assert.Equal(InvestigationTaskStatus.Failed, task.Status);
        Assert.Equal("agent_rejected", task.ErrorCode);
        Assert.Equal(IncidentStatus.Failed, incident.Status);
        await using var db = _contexts.Create(TenantA);
        Assert.Contains(await db.AuditEvents.ToListAsync(), a => a.Action == "investigation.failed");
        Assert.Contains(await db.IncidentEvents.ToListAsync(), e => e.ToValue == "Failed");
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_transient_failure_on_the_final_attempt_fails_the_task_with_agent_unreachable()
    {
        var (incidentId, taskId) = await SeedAsync(TenantA, InvestigationTaskStatus.Queued);
        _agent.Exception = new AgentRuntimeException("agent_unavailable", "down", retryable: true);

        var result = await Handler().HandleAsync(Message(TenantA, taskId, attempts: 5), Context, CancellationToken.None);

        Assert.Equal(OutboxHandlerResult.DeadLetter("agent_unavailable"), result);
        var (task, incident) = await ReadAsync(TenantA, incidentId, taskId);
        Assert.Equal(InvestigationTaskStatus.Failed, task.Status);
        Assert.Equal("agent_unreachable", task.ErrorCode);
        Assert.Equal(IncidentStatus.Failed, incident.Status);
    }

    [Fact]
    public async Task An_invalid_payload_is_dead_lettered()
    {
        var message = Message(TenantA, Guid.NewGuid()) with { Payload = "not json" };

        Assert.IsType<OutboxHandlerResult.DeadLetterResult>(await Handler().HandleAsync(message, Context, CancellationToken.None));
    }

    // ----- watchdog -----

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_silent_task_is_requeued_once_then_timed_out()
    {
        var (incidentId, taskId) = await SeedAsync(TenantA, InvestigationTaskStatus.Running, lastEvent: _clock.GetUtcNow());
        _clock.Advance(TimeSpan.FromSeconds(119));
        Assert.Equal(0, await Watchdog().ScanOnceAsync(CancellationToken.None));
        Assert.Equal(InvestigationTaskStatus.Running, (await ReadAsync(TenantA, incidentId, taskId)).Task.Status);

        _clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(1, await Watchdog().ScanOnceAsync(CancellationToken.None));

        var (requeued, incident) = await ReadAsync(TenantA, incidentId, taskId);
        Assert.Equal(InvestigationTaskStatus.Queued, requeued.Status);
        Assert.Equal(2, requeued.Attempt);
        Assert.Null(requeued.LastEventAtUtc);
        Assert.Null(requeued.DispatchedAtUtc);
        Assert.Equal(IncidentStatus.Investigating, incident.Status);
        await using (var db = _contexts.Create(TenantA))
        {
            var message = await db.OutboxMessages.SingleAsync();
            Assert.Equal(new StartInvestigationPayload(taskId), InvestigationOutbox.Read<StartInvestigationPayload>(message.PayloadJson));
            Assert.Equal(OutboxStatus.Pending, message.Status);
            Assert.Contains(await db.AuditEvents.ToListAsync(), a => a.Action == "investigation.requeued");
            Assert.Contains(await db.IncidentEvents.ToListAsync(), e => e.FieldName == "Investigation" && e.ToValue!.Contains("Attempt 2"));
        }

        // The worker dispatches attempt 2; silence is then measured from the new dispatch time.
        await Handler().HandleAsync(Message(TenantA, taskId), Context, CancellationToken.None);
        Assert.Equal(2, _agent.Calls.Single().Request.Attempt);
        _clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(0, await Watchdog().ScanOnceAsync(CancellationToken.None));
        _clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(1, await Watchdog().ScanOnceAsync(CancellationToken.None));

        var (timedOut, failedIncident) = await ReadAsync(TenantA, incidentId, taskId);
        Assert.Equal(InvestigationTaskStatus.TimedOut, timedOut.Status);
        Assert.Equal("watchdog_timeout", timedOut.ErrorCode);
        Assert.Equal(IncidentStatus.Failed, failedIncident.Status);
        await using var verify = _contexts.Create(TenantA);
        Assert.Contains(await verify.AuditEvents.ToListAsync(), a => a.Action == "investigation.timed_out");
        Assert.Contains(await verify.IncidentEvents.ToListAsync(), e => e.ToValue == "Failed" && e.ActorId == "system:investigation");
        Assert.Single(await verify.OutboxMessages.ToListAsync());
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_dispatched_task_that_never_reported_is_measured_from_its_dispatch_time()
    {
        var (incidentId, taskId) = await SeedAsync(TenantA, InvestigationTaskStatus.Dispatched);
        _clock.Advance(TimeSpan.FromSeconds(121));

        await Watchdog().ScanOnceAsync(CancellationToken.None);

        Assert.Equal(InvestigationTaskStatus.Queued, (await ReadAsync(TenantA, incidentId, taskId)).Task.Status);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_task_past_its_deadline_is_timed_out_even_when_it_is_still_reporting()
    {
        var (incidentId, taskId) = await SeedAsync(TenantA, InvestigationTaskStatus.Running, deadlineIn: TimeSpan.FromMinutes(5));
        _clock.Advance(TimeSpan.FromMinutes(5));
        await using (var db = _contexts.Create(TenantA))
        {
            (await db.InvestigationTasks.SingleAsync()).LastEventAtUtc = _clock.GetUtcNow();
            await db.SaveChangesAsync();
        }

        await Watchdog().ScanOnceAsync(CancellationToken.None);

        var (task, incident) = await ReadAsync(TenantA, incidentId, taskId);
        Assert.Equal(InvestigationTaskStatus.TimedOut, task.Status);
        Assert.Equal("deadline_exceeded", task.ErrorCode);
        Assert.Equal(IncidentStatus.Failed, incident.Status);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_queued_task_past_its_deadline_is_timed_out_but_a_fresh_queued_task_is_left_alone()
    {
        var (_, stale) = await SeedAsync(TenantA, InvestigationTaskStatus.Queued, deadlineIn: TimeSpan.FromMinutes(1));
        var (_, fresh) = await SeedAsync(TenantA, InvestigationTaskStatus.Queued, deadlineIn: TimeSpan.FromMinutes(10));
        _clock.Advance(TimeSpan.FromMinutes(2));

        Assert.Equal(1, await Watchdog().ScanOnceAsync(CancellationToken.None));

        await using var db = _contexts.Create(TenantA);
        Assert.Equal(InvestigationTaskStatus.TimedOut, (await db.InvestigationTasks.SingleAsync(x => x.Id == stale)).Status);
        Assert.Equal(InvestigationTaskStatus.Queued, (await db.InvestigationTasks.SingleAsync(x => x.Id == fresh)).Status);
    }

    [Fact]
    public async Task A_silent_task_with_a_cancellation_request_is_cancelled_and_the_incident_returns_to_triaging()
    {
        var (incidentId, taskId) = await SeedAsync(TenantA, InvestigationTaskStatus.Running, cancellationRequested: true, lastEvent: _clock.GetUtcNow());
        _clock.Advance(TimeSpan.FromSeconds(130));

        await Watchdog().ScanOnceAsync(CancellationToken.None);

        var (task, incident) = await ReadAsync(TenantA, incidentId, taskId);
        Assert.Equal(InvestigationTaskStatus.Cancelled, task.Status);
        Assert.Equal(IncidentStatus.Triaging, incident.Status);
        await using var db = _contexts.Create(TenantA);
        Assert.Empty(await db.OutboxMessages.ToListAsync());
    }

    [Fact]
    public async Task The_watchdog_covers_all_tenants_and_writes_through_each_tenants_context()
    {
        var (incidentA, taskA) = await SeedAsync(TenantA, InvestigationTaskStatus.Running, attempt: 2);
        var (incidentB, taskB) = await SeedAsync(TenantB, InvestigationTaskStatus.Running, attempt: 2);
        _clock.Advance(TimeSpan.FromSeconds(200));

        Assert.Equal(2, await Watchdog().ScanOnceAsync(CancellationToken.None));

        var a = await ReadAsync(TenantA, incidentA, taskA);
        var b = await ReadAsync(TenantB, incidentB, taskB);
        Assert.Equal([InvestigationTaskStatus.TimedOut, InvestigationTaskStatus.TimedOut], [a.Task.Status, b.Task.Status]);
        await using (var dbA = _contexts.Create(TenantA))
            Assert.All(await dbA.AuditEvents.ToListAsync(), audit => Assert.Equal(TenantA, audit.TenantId));
        await using (var dbB = _contexts.Create(TenantB))
            Assert.All(await dbB.AuditEvents.ToListAsync(), audit => Assert.Equal(TenantB, audit.TenantId));
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task Finished_tasks_are_ignored_by_the_watchdog()
    {
        var (_, taskId) = await SeedAsync(TenantA, InvestigationTaskStatus.Succeeded, deadlineIn: TimeSpan.FromMinutes(1));
        _clock.Advance(TimeSpan.FromHours(1));

        Assert.Equal(0, await Watchdog().ScanOnceAsync(CancellationToken.None));

        await using var db = _contexts.Create(TenantA);
        Assert.Equal(InvestigationTaskStatus.Succeeded, (await db.InvestigationTasks.SingleAsync(x => x.Id == taskId)).Status);
    }
}

public sealed class AgentRuntimeClientTests
{
    private static readonly Guid Tenant = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TaskId = Guid.Parse("0198c3a0-1111-7000-8000-000000000001");
    private static readonly AgentRuntimeRequestContext Context = new(Tenant, "correlation-1", "request-1", "idem-1",
        "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01");

    private static StartInvestigationRequest Request() => new(
        TaskId, 1, 7, new DateTimeOffset(2026, 12, 10, 12, 10, 0, TimeSpan.Zero),
        new AgentIncident(Guid.NewGuid(), "INC-000001", "Title", "Desc", "High", "Production", "payment-api",
            new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero)),
        [new AgentService("payment-api", "Payment API")], AgentLimits.Default);

    [Fact]
    public async Task Start_sends_the_contract_headers_and_snake_case_body()
    {
        var handler = new StubHandler(_ => Json(202, new { task_id = TaskId.ToString(), state = "running" }));
        var client = Client(handler);

        var result = await client.StartInvestigationAsync(Context, Request(), CancellationToken.None);

        Assert.Equal("running", result.State);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("http://agent.test/v1/investigations", request.Uri);
        Assert.Equal("Bearer worker-token", request.Headers["Authorization"]);
        Assert.Equal("dotnet-worker", request.Headers["X-Service-Name"]);
        Assert.Equal(Tenant.ToString(), request.Headers["X-Tenant-Id"]);
        Assert.Equal("idem-1", request.Headers["Idempotency-Key"]);
        Assert.Equal(Context.TraceParent, request.Headers["traceparent"]);
        var body = JsonDocument.Parse(request.Body).RootElement;
        Assert.Equal(TaskId.ToString(), body.GetProperty("task_id").GetString());
        Assert.Equal(1, body.GetProperty("attempt").GetInt32());
        Assert.Equal(7, body.GetProperty("next_sequence").GetInt32());
        Assert.Equal("2026-12-10T12:10:00+00:00", body.GetProperty("deadline_utc").GetDateTimeOffset().ToString("yyyy-MM-ddTHH:mm:sszzz"));
        Assert.Equal("payment-api", body.GetProperty("incident").GetProperty("service_key").GetString());
        Assert.Equal("INC-000001", body.GetProperty("incident").GetProperty("number").GetString());
        Assert.True(body.GetProperty("incident").TryGetProperty("created_at_utc", out _));
        Assert.Equal("Payment API", body.GetProperty("services")[0].GetProperty("name").GetString());
        Assert.Equal(25, body.GetProperty("limits").GetProperty("recursion_limit").GetInt32());
        Assert.Equal(8, body.GetProperty("limits").GetProperty("max_llm_calls").GetInt32());
        Assert.Equal(10, body.GetProperty("limits").GetProperty("evidence_call_timeout_seconds").GetInt32());
    }

    [Trait("Category", "FailureInjection")]
    [Theory]
    [InlineData(408, true)]
    [InlineData(429, true)]
    [InlineData(500, true)]
    [InlineData(502, true)]
    [InlineData(503, true)]
    [InlineData(400, false)]
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(404, false)]
    public async Task Http_errors_are_classified_as_retryable_or_terminal(int status, bool retryable)
    {
        var client = Client(new StubHandler(_ => Json(status, new { error = new { code = "x" } })));

        var exception = await Assert.ThrowsAsync<AgentRuntimeException>(() => client.StartInvestigationAsync(Context, Request(), CancellationToken.None));

        Assert.Equal(retryable, exception.Retryable);
        Assert.Equal(status, exception.StatusCode);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task Transport_errors_and_missing_configuration_are_retryable()
    {
        var down = Client(new StubHandler(_ => throw new HttpRequestException("refused")));
        var unconfigured = new AgentRuntimeClient(new HttpClient(new StubHandler(_ => Json(202, new { }))), new AgentRuntimeClientOptions());

        Assert.True((await Assert.ThrowsAsync<AgentRuntimeException>(() => down.StartInvestigationAsync(Context, Request(), CancellationToken.None))).Retryable);
        Assert.True((await Assert.ThrowsAsync<AgentRuntimeException>(() => unconfigured.StartInvestigationAsync(Context, Request(), CancellationToken.None))).Retryable);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_response_for_another_task_is_retryable_because_redispatch_is_idempotent()
    {
        var client = Client(new StubHandler(_ => Json(202, new { task_id = Guid.NewGuid().ToString(), state = "accepted" })));

        var exception = await Assert.ThrowsAsync<AgentRuntimeException>(() => client.StartInvestigationAsync(Context, Request(), CancellationToken.None));

        Assert.True(exception.Retryable);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_2xx_with_an_unreadable_body_is_retryable_because_the_run_has_started()
    {
        var notJson = Client(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent("ok", Encoding.UTF8, "text/plain") }));
        var badJson = Client(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent("{", Encoding.UTF8, "application/json") }));
        var empty = Client(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Accepted)));

        foreach (var client in new[] { notJson, badJson, empty })
        {
            var exception = await Assert.ThrowsAsync<AgentRuntimeException>(() => client.StartInvestigationAsync(Context, Request(), CancellationToken.None));
            Assert.True(exception.Retryable);
            Assert.Equal("invalid_agent_response", exception.Code);
        }
    }

    [Fact]
    public async Task Null_incident_fields_are_sent_as_json_null_not_omitted()
    {
        var handler = new StubHandler(_ => Json(202, new { task_id = TaskId.ToString(), state = "accepted" }));
        var request = Request() with
        {
            Incident = new AgentIncident(Guid.NewGuid(), "INC-000002", "Title", null, "High", "Production", null, DateTimeOffset.UtcNow)
        };

        await Client(handler).StartInvestigationAsync(Context, request, CancellationToken.None);

        var incident = JsonDocument.Parse(Assert.Single(handler.Requests).Body).RootElement.GetProperty("incident");
        Assert.Equal(JsonValueKind.Null, incident.GetProperty("description").ValueKind);
        Assert.Equal(JsonValueKind.Null, incident.GetProperty("service_key").ValueKind);
    }

    private static AgentRuntimeClient Client(StubHandler handler) =>
        new(new HttpClient(handler), new AgentRuntimeClientOptions { BaseUrl = "http://agent.test/", Token = "worker-token" });

    private static HttpResponseMessage Json(int status, object body) => new((HttpStatusCode)status)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
    };

    private sealed record CapturedRequest(string Uri, Dictionary<string, string> Headers, string Body);

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.ToDictionary(header => header.Key, header => string.Join(",", header.Value), StringComparer.OrdinalIgnoreCase);
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new CapturedRequest(request.RequestUri!.ToString(), headers, body));
            return respond(request);
        }
    }
}
