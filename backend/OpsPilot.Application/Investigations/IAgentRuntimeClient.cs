namespace OpsPilot.Application.Investigations;

/// <summary>Context sent on every worker-to-runtime call (ADR 0016).</summary>
public sealed record AgentRuntimeRequestContext(
    Guid TenantId,
    string CorrelationId,
    string RequestId,
    string IdempotencyKey,
    string? TraceParent);

public sealed record AgentIncident(
    Guid Id,
    string Number,
    string Title,
    string? Description,
    string Severity,
    string Environment,
    string? ServiceKey,
    DateTimeOffset CreatedAtUtc);

public sealed record AgentService(string Key, string Name);

public sealed record AgentLimits(
    int RecursionLimit,
    int MaxEvidenceLoops,
    int LlmNodeTimeoutSeconds,
    int EvidenceCallTimeoutSeconds,
    int MaxLlmCalls)
{
    public static AgentLimits Default { get; } = new(25, 1, 60, 10, 8);
}

public sealed record StartInvestigationRequest(
    Guid TaskId,
    int Attempt,
    int NextSequence,
    DateTimeOffset DeadlineUtc,
    AgentIncident Incident,
    IReadOnlyList<AgentService> Services,
    AgentLimits Limits);

/// <param name="State"><c>accepted</c>, <c>running</c> or <c>completed</c>.</param>
public sealed record StartInvestigationResult(Guid TaskId, string State);

/// <summary>Port for the Agent Runtime's internal API; implemented in OpsPilot.Integrations.</summary>
public interface IAgentRuntimeClient
{
    Task<StartInvestigationResult> StartInvestigationAsync(
        AgentRuntimeRequestContext context,
        StartInvestigationRequest request,
        CancellationToken cancellationToken);
}

/// <summary>A failed Agent Runtime call, classified as retryable or terminal.</summary>
public sealed class AgentRuntimeException(
    string code,
    string message,
    bool retryable,
    int? statusCode = null,
    Exception? innerException = null) : Exception(message, innerException)
{
    public string Code { get; } = code;
    public bool Retryable { get; } = retryable;
    public int? StatusCode { get; } = statusCode;
}
