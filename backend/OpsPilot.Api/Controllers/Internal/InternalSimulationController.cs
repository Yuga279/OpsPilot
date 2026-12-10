using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Api.Authorization;
using OpsPilot.Application.Simulation;
using OpsPilot.Domain.Investigations;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Api.Controllers.Internal;

/// <summary>Simulated evidence for the Agent Runtime (ADR 0007, contract section 4).</summary>
[ApiController]
[Route("internal/v1/simulation")]
[Authorize(AuthenticationSchemes = ServiceTokenDefaults.Scheme)]
[InternalContextHeaders]
public sealed class InternalSimulationController(
    OpsPilotDbContext db,
    SimulationEngine engine,
    TimeProvider timeProvider,
    ILogger<InternalSimulationController> logger) : ControllerBase
{
    public const int DefaultWindowMinutes = 60;
    public const int MinWindowMinutes = 5;
    public const int MaxWindowMinutes = 240;
    public const int MaxQueryLength = 200;

    public sealed record EvidenceRequestBody(string? Service, string? Operation, int? WindowMinutes, string? Query);

    [HttpPost("evidence")]
    public async Task<IActionResult> Evidence(CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(Request.Headers["X-Task-Id"].ToString(), out var taskId))
            return InvestigationHttp.InternalError(400, "missing_context", "The X-Task-Id header is required.");
        var body = await InvestigationHttp.ReadSnakeBodyAsync<EvidenceRequestBody>(Request, cancellationToken);
        if (body is null || string.IsNullOrWhiteSpace(body.Service) || string.IsNullOrWhiteSpace(body.Operation))
            return InvestigationHttp.InternalError(400, "invalid_request", "service and operation are required.");

        if (!char.IsLetter(body.Operation[0]) || !Enum.TryParse<EvidenceKind>(body.Operation, ignoreCase: false, out var operation)
            || !Enum.IsDefined(operation) || operation == EvidenceKind.KnowledgeReference)
            return InvestigationHttp.InternalError(400, "unknown_operation", $"Unknown operation '{Truncate(body.Operation)}'.");
        var window = body.WindowMinutes ?? DefaultWindowMinutes;
        if (window is < MinWindowMinutes or > MaxWindowMinutes)
            return InvestigationHttp.InternalError(400, "invalid_window", $"window_minutes must be between {MinWindowMinutes} and {MaxWindowMinutes}.");
        var query = operation == EvidenceKind.Logs && !string.IsNullOrWhiteSpace(body.Query) ? body.Query.Trim() : null;
        if (query is { Length: > MaxQueryLength })
            return InvestigationHttp.InternalError(400, "invalid_query", $"query must be at most {MaxQueryLength} characters.");

        // The task, its incident and its tenant come from the stored task, never from the caller. The tenant
        // filter makes a task of another tenant look absent.
        var task = await db.InvestigationTasks.AsNoTracking().SingleOrDefaultAsync(x => x.Id == taskId, cancellationToken);
        if (task is null)
            return InvestigationHttp.InternalError(404, "task_not_found", "The task was not found.");
        if (task.Status is not (InvestigationTaskStatus.Dispatched or InvestigationTaskStatus.Running))
            return InvestigationHttp.InternalError(409, "task_not_active", "The task is not active.");

        var service = body.Service.Trim();
        var states = await db.ServiceStates.AsNoTracking().ToDictionaryAsync(x => x.ServiceKey, StringComparer.Ordinal, cancellationToken);
        if (!states.ContainsKey(service) || engine.Scenario.Find(service) is null)
            return InvestigationHttp.InternalError(404, "service_not_found", $"Unknown service '{Truncate(service)}'.");

        var requestKey = $"{operation}|{service}|{window}|{query?.ToLowerInvariant()}";
        var existing = await FindAsync(task.Id, requestKey, cancellationToken);
        if (existing is not null)
            return InvestigationHttp.SnakeJson(ToBody(existing));

        var now = timeProvider.GetUtcNow();
        var result = engine.Run(new SimulationRequest(task.TenantId, service, operation, window, query), now, states);
        var evidence = new IncidentEvidence
        {
            Id = Guid.CreateVersion7(),
            TenantId = task.TenantId,
            IncidentId = task.IncidentId,
            TaskId = task.Id,
            Kind = operation,
            ServiceKey = service,
            RequestKey = requestKey,
            Query = query,
            Summary = result.Summary.Length <= 1000 ? result.Summary : result.Summary[..1000],
            ResultJson = result.ResultJson,
            WindowStartUtc = result.WindowStartUtc,
            WindowEndUtc = result.WindowEndUtc,
            CapturedAtUtc = now,
        };
        db.IncidentEvidenceItems.Add(evidence);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (InvestigationHttp.IsUniqueViolation(exception))
        {
            // A concurrent identical request stored the row first; return it so both callers see one ID.
            db.ChangeTracker.Clear();
            var raced = await FindAsync(task.Id, requestKey, cancellationToken);
            if (raced is null)
                throw;
            logger.LogInformation("Evidence request {RequestKey} raced; returning the stored row.", requestKey);
            return InvestigationHttp.SnakeJson(ToBody(raced));
        }
        return InvestigationHttp.SnakeJson(ToBody(evidence));
    }

    private Task<IncidentEvidence?> FindAsync(Guid taskId, string requestKey, CancellationToken cancellationToken) =>
        db.IncidentEvidenceItems.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TaskId == taskId && x.RequestKey == requestKey, cancellationToken);

    private static object ToBody(IncidentEvidence item) => new
    {
        EvidenceId = item.Id,
        Kind = item.Kind.ToString(),
        Service = item.ServiceKey,
        item.WindowStartUtc,
        item.WindowEndUtc,
        item.CapturedAtUtc,
        item.Summary,
        Result = OpsPilot.Application.Investigations.InvestigationMapper.ParsePayload(item.ResultJson),
    };

    private static string Truncate(string value) => value.Length <= 60 ? value : value[..60];
}
