using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpsPilot.Application.Investigations;

namespace OpsPilot.Integrations.AgentRuntime;

public sealed class AgentRuntimeClientOptions
{
    /// <summary>Agent Runtime base URL, for example <c>http://127.0.0.1:8002</c>.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>The worker's bearer token for the runtime (ADR 0016).</summary>
    public string? Token { get; set; }

    /// <summary>The caller name sent as <c>X-Service-Name</c>.</summary>
    public string ServiceName { get; set; } = "dotnet-worker";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(Token);
}

/// <summary>Typed client for the Agent Runtime (<c>docs/api-contracts/investigation-v1.md</c> section 3).</summary>
public sealed class AgentRuntimeClient(HttpClient httpClient, AgentRuntimeClientOptions options) : IAgentRuntimeClient
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public async Task<StartInvestigationResult> StartInvestigationAsync(
        AgentRuntimeRequestContext context,
        StartInvestigationRequest request,
        CancellationToken cancellationToken)
    {
        if (!options.IsConfigured)
            throw new AgentRuntimeException("agent_not_configured", "The Agent Runtime URL or caller token is not configured.", retryable: true);

        var body = new StartBody(
            request.TaskId.ToString("D"),
            request.Attempt,
            request.NextSequence,
            request.DeadlineUtc,
            new IncidentBody(
                request.Incident.Id.ToString("D"), request.Incident.Number, request.Incident.Title,
                request.Incident.Description, request.Incident.Severity, request.Incident.Environment,
                request.Incident.ServiceKey, request.Incident.CreatedAtUtc),
            request.Services.Select(service => new ServiceBody(service.Key, service.Name)).ToList(),
            new LimitsBody(
                request.Limits.RecursionLimit, request.Limits.MaxEvidenceLoops, request.Limits.LlmNodeTimeoutSeconds,
                request.Limits.EvidenceCallTimeoutSeconds, request.Limits.MaxLlmCalls));

        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(options.BaseUrl!.TrimEnd('/') + "/"), "v1/investigations"));
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);
        message.Headers.Add("X-Service-Name", options.ServiceName);
        message.Headers.Add("X-Correlation-Id", context.CorrelationId);
        message.Headers.Add("X-Request-Id", context.RequestId);
        message.Headers.Add("X-Tenant-Id", context.TenantId.ToString("D"));
        message.Headers.TryAddWithoutValidation("traceparent", context.TraceParent ?? NewTraceParent());
        message.Headers.Add("Idempotency-Key", context.IdempotencyKey);
        message.Content = JsonContent.Create(body, options: Json);

        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(message, cancellationToken);
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AgentRuntimeException("agent_timeout", "The Agent Runtime did not respond in time.", retryable: true, innerException: exception);
        }
        catch (HttpRequestException exception)
        {
            throw new AgentRuntimeException("agent_unavailable", "The Agent Runtime could not be reached.", retryable: true, innerException: exception);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                var transient = response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || status >= 500;
                throw new AgentRuntimeException($"agent_http_{status}", $"The Agent Runtime returned HTTP {status}.", transient, status);
            }

            try
            {
                // A 2xx means the runtime accepted the run; re-dispatch is idempotent by task id, so an unreadable
                // answer is retried rather than failing the task.
                var value = await response.Content.ReadFromJsonAsync<StartResponseBody>(Json, cancellationToken);
                if (value is null || !Guid.TryParse(value.TaskId, out var taskId) || taskId != request.TaskId)
                    throw new AgentRuntimeException("invalid_agent_response", "The Agent Runtime returned a response that does not match the request.", retryable: true);
                return new StartInvestigationResult(taskId, value.State ?? "accepted");
            }
            catch (Exception exception) when (exception is JsonException or NotSupportedException)
            {
                throw new AgentRuntimeException("invalid_agent_response", "The Agent Runtime returned invalid JSON.", retryable: true, innerException: exception);
            }
        }
    }

    private static string NewTraceParent() =>
        $"00-{System.Diagnostics.ActivityTraceId.CreateRandom().ToHexString()}-{System.Diagnostics.ActivitySpanId.CreateRandom().ToHexString()}-01";

    private sealed record StartBody(string TaskId, int Attempt, int NextSequence, DateTimeOffset DeadlineUtc, IncidentBody Incident, IReadOnlyList<ServiceBody> Services, LimitsBody Limits);
    private sealed record IncidentBody(string Id, string Number, string Title, string? Description, string Severity, string Environment, string? ServiceKey, DateTimeOffset CreatedAtUtc);
    private sealed record ServiceBody(string Key, string Name);
    private sealed record LimitsBody(int RecursionLimit, int MaxEvidenceLoops, int LlmNodeTimeoutSeconds, int EvidenceCallTimeoutSeconds, int MaxLlmCalls);
    private sealed record StartResponseBody(string? TaskId, string? State);
}
