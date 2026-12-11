using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OpsPilot.Application.Investigations;
using OpsPilot.Application.Remediation;
using OpsPilot.Application.Reports;
using OpsPilot.Application.Simulation;
using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Investigations;
using OpsPilot.Domain.Messaging;
using OpsPilot.Infrastructure.Persistence;
using OpsPilot.Tests.Investigations;
using OpsPilot.Worker;
using OpsPilot.Worker.Knowledge;
using OpsPilot.Worker.Remediation;

namespace OpsPilot.Tests.Remediation;

public sealed class FakeNarrativeClient : IReportNarrativeClient
{
    public Func<ReportFacts, NarrativeResult>? Respond { get; set; }
    public Exception? Exception { get; set; }
    public List<ReportFacts> Calls { get; } = [];

    public Task<NarrativeResult> GenerateAsync(AgentRuntimeRequestContext context, Guid reportId, ReportFacts facts, CancellationToken cancellationToken)
    {
        Calls.Add(facts);
        if (Exception is not null)
            throw Exception;
        return Task.FromResult(Respond?.Invoke(facts) ?? Default(facts));
    }

    public static NarrativeResult Default(ReportFacts facts)
    {
        var action = facts.Remediation.LastOrDefault(p => p.Action is not null);
        var summary = action is null
            ? "The incident was closed without an automated action."
            : $"The incident was handled with a {action.ActionType} on {action.TargetService}.";
        return new NarrativeResult(
            new ReportNarrative(summary, ["The connection leak may recur in a later release."], ["Add a pool-saturation alert."]),
            action?.Action is { } a ? [a.Id.ToString("D")] : [], "openrouter", "test-model", false);
    }
}

/// <summary>Drives the API through HTTP and the worker handlers directly against the same in-memory database.</summary>
public sealed class RemediationHarness : IAsyncDisposable
{
    public InvestigationApiFactory Api { get; } = new();
    public RemediationFaults Faults { get; } = new();
    public FakeNarrativeClient Narrative { get; } = new();
    public TenantDbContextFactory Contexts { get; }
    public SimulatedActionExecutor Executor { get; }
    public RemediationOptions Options { get; } = new() { SettlePeriod = TimeSpan.Zero, ExecutorTimeout = TimeSpan.FromSeconds(5) };

    private readonly DbContextOptions<OpsPilotDbContext> _options;

    public RemediationHarness()
    {
        _options = new DbContextOptionsBuilder<OpsPilotDbContext>().UseInMemoryDatabase(Api.DatabaseName).Options;
        Contexts = new TenantDbContextFactory(_options, Api.Clock);
        Executor = new SimulatedActionExecutor(Contexts, new SimulationEngine(ScenarioCatalog.Default), Faults, Api.Clock);
    }

    public FakeClock Clock => Api.Clock;

    public ExecuteActionHandler ExecuteHandler() => new(Contexts, Executor, Options, Clock, NullLogger<ExecuteActionHandler>.Instance);
    public VerifyActionHandler VerifyHandler() => new(Contexts, Executor, Clock, NullLogger<VerifyActionHandler>.Instance);
    public GenerateReportHandler ReportHandler() => new(Contexts, Narrative, Clock, NullLogger<GenerateReportHandler>.Instance);
    public ApprovalExpiryJob ExpiryJob() => new(_options, Contexts, Options, Clock, NullLogger<ApprovalExpiryJob>.Instance);

    /// <summary>An incident in Investigating whose latest task succeeded with one hypothesis, its evidence and a proposal.</summary>
    public async Task<(Guid Incident, Guid Task)> SeedInvestigatedIncidentAsync(
        string actionType = "RollbackDeployment",
        object? parameters = null,
        Guid? tenantId = null,
        IncidentEnvironment environment = IncidentEnvironment.Production,
        string targetService = "payment-api")
    {
        var tenant = tenantId ?? InvestigationApiFactory.TenantA;
        var incidentId = await Api.SeedIncidentAsync(tenant, IncidentStatus.Investigating);
        await using var db = Api.NewContext();
        var incident = await db.Incidents.IgnoreQueryFilters().SingleAsync(x => x.Id == incidentId);
        incident.Environment = environment;
        var task = new InvestigationTask
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, IncidentId = incidentId, Status = InvestigationTaskStatus.Succeeded,
            IdempotencyKey = Guid.NewGuid().ToString("N"), CreatedByUserId = InvestigationApiFactory.EngineerA,
            DeadlineAtUtc = Clock.GetUtcNow().AddMinutes(10), CompletedAtUtc = Clock.GetUtcNow(),
        };
        var parameterJson = JsonSerializer.SerializeToElement(parameters ?? DefaultParameters(actionType));
        task.ProposalJson = JsonSerializer.Serialize(new ProposalResponse(
            actionType, targetService, environment.ToString(),
            parameterJson.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()),
            "Payment API 2.4.0 leaks connections; rolling back removes the leak.", 1), InvestigationMapper.WebJson);
        var evidence = new IncidentEvidence
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, IncidentId = incidentId, TaskId = task.Id, Kind = EvidenceKind.DbPool,
            ServiceKey = "payment-api", RequestKey = "DbPool|payment-api|60|", Summary = "Pool utilization 100% (max 100%), 42 waiting requests",
            ResultJson = "{}", CapturedAtUtc = Clock.GetUtcNow(),
        };
        db.InvestigationTasks.Add(task);
        db.IncidentEvidenceItems.Add(evidence);
        db.RootCauseHypotheses.Add(new RootCauseHypothesis
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, IncidentId = incidentId, TaskId = task.Id, Rank = 1,
            Title = "Connection leak in 2.4.0", Statement = "Payment API 2.4.0 does not return connections to the pool.",
            Confidence = 0.86, SupportingEvidenceIdsJson = $"[\"{evidence.Id}\"]", CitedChunkIdsJson = "[]", Status = HypothesisStatus.Supported,
        });
        await db.SaveChangesAsync();
        return (incidentId, task.Id);
    }

    public static object DefaultParameters(string actionType) => actionType switch
    {
        "RollbackDeployment" => new { to_version = "2.3.1", replicas = (int?)null },
        "ScaleDeployment" => new { replicas = 6, to_version = (string?)null },
        _ => new { replicas = (int?)null, to_version = (string?)null },
    };

    public async Task<HttpClient> ClientAsync(Guid userId) => await Api.SignedInClientAsync(userId);

    public static async Task<HttpResponseMessage> RequestAsync(HttpClient client, Guid incidentId, object? body = null, string? key = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/incidents/{incidentId}/remediation")
        {
            Content = JsonContent.Create(body ?? new { }),
        };
        if (key != "")
            request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        return await client.SendAsync(request);
    }

    public static async Task<HttpResponseMessage> DecideAsync(HttpClient client, Guid approvalId, string decision, string actionHash, string? comment = null, string? key = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/approvals/{approvalId}/decision")
        {
            Content = JsonContent.Create(new { decision, comment, actionHash }),
        };
        if (key != "")
            request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        return await client.SendAsync(request);
    }

    /// <summary>Requests the proposal as the Engineer and approves it as an Approver. Returns the action ID.</summary>
    public async Task<(Guid Plan, Guid Approval, Guid Action)> RequestAndApproveAsync(Guid incidentId)
    {
        var engineer = await ClientAsync(InvestigationApiFactory.EngineerA);
        var requested = await RequestAsync(engineer, incidentId, new { justification = "Customers cannot check out." });
        requested.EnsureSuccessStatusCode();
        var body = await requested.Content.ReadFromJsonAsync<JsonElement>();
        var approvalId = body.GetProperty("approval").GetProperty("id").GetGuid();
        var hash = body.GetProperty("approval").GetProperty("actionHash").GetString()!;
        var approver = await ClientAsync(InvestigationApiFactory.ApproverA);
        var decided = await DecideAsync(approver, approvalId, "Approve", hash, "Rollback is the runbook's first step.");
        decided.EnsureSuccessStatusCode();
        var decision = await decided.Content.ReadFromJsonAsync<JsonElement>();
        return (body.GetProperty("plan").GetProperty("id").GetGuid(), approvalId, decision.GetProperty("action").GetProperty("id").GetGuid());
    }

    /// <summary>The pending outbox messages of one type, as the worker would receive them.</summary>
    public async Task<List<OutboxDispatchMessage>> MessagesAsync(string type, Guid? tenantId = null, int attempts = 1)
    {
        await using var db = Api.NewContext();
        var rows = await db.OutboxMessages.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Type == type && (tenantId == null || x.TenantId == tenantId) && x.Status == OutboxStatus.Pending)
            .OrderBy(x => x.CreatedAtUtc).ToListAsync();
        return rows.Select(x => new OutboxDispatchMessage(x.Id, x.TenantId, x.Type, x.PayloadJson, x.CorrelationId, x.TraceParent, attempts)).ToList();
    }

    public static OutboxDispatchMessage ActionMessage(Guid tenantId, string type, Guid actionId, int attempts = 1) =>
        new(Guid.NewGuid(), tenantId, type, JsonSerializer.Serialize(new ActionMessagePayload(actionId), RemediationOutbox.JsonOptions),
            "corr-test", "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01", attempts);

    /// <summary>Runs execute, verify and report for an approved action, as the worker would.</summary>
    public async Task RunWorkerAsync(Guid actionId, Guid? tenantId = null)
    {
        var tenant = tenantId ?? InvestigationApiFactory.TenantA;
        var context = new OutboxHandlingContext(5);
        Assert.Equal(OutboxHandlerResult.Succeeded, await ExecuteHandler().HandleAsync(ActionMessage(tenant, RemediationMessageTypes.ExecuteAction, actionId), context, default));
        Assert.Equal(OutboxHandlerResult.Succeeded, await VerifyHandler().HandleAsync(ActionMessage(tenant, RemediationMessageTypes.VerifyAction, actionId), context, default));
        foreach (var message in await MessagesAsync(RemediationMessageTypes.GenerateReport, tenant))
            Assert.Equal(OutboxHandlerResult.Succeeded, await ReportHandler().HandleAsync(message, context, default));
    }

    public async ValueTask DisposeAsync() => await Api.DisposeAsync();
}
