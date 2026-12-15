using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpsPilot.Application.Investigations;
using OpsPilot.Application.Reports;

namespace OpsPilot.Integrations.AgentRuntime;

/// <summary>
/// Typed client for the Agent Runtime's synchronous report run (<c>docs/api-contracts/remediation-v1.md</c> section 4).
/// Registered with its own timeout, longer than the investigation start call, because it waits for a model.
/// </summary>
public sealed class ReportNarrativeClient(HttpClient httpClient, AgentRuntimeClientOptions options) : IReportNarrativeClient
{
    // List limits match the runtime's request model; the facts are already complete in SQL.
    private const int MaxHypotheses = 50;
    private const int MaxEvidence = 200;
    private const int MaxActions = 20;
    private const int MaxApprovals = 20;
    private const int MaxTimeline = 200;
    private const int MaxReferences = 50;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        PropertyNameCaseInsensitive = true,
    };

    public int LlmTimeoutSeconds { get; init; } = 60;

    public async Task<NarrativeResult> GenerateAsync(
        AgentRuntimeRequestContext context, Guid reportId, ReportFacts facts, CancellationToken cancellationToken)
    {
        if (!options.IsConfigured)
            throw new AgentRuntimeException("agent_not_configured", "The Agent Runtime URL or caller token is not configured.", retryable: true);

        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(options.BaseUrl!.TrimEnd('/') + "/"), "v1/reports"));
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);
        message.Headers.Add("X-Service-Name", options.ServiceName);
        message.Headers.Add("X-Correlation-Id", context.CorrelationId);
        message.Headers.Add("X-Request-Id", context.RequestId);
        message.Headers.Add("X-Tenant-Id", context.TenantId.ToString("D"));
        message.Headers.TryAddWithoutValidation("traceparent", context.TraceParent
            ?? $"00-{System.Diagnostics.ActivityTraceId.CreateRandom().ToHexString()}-{System.Diagnostics.ActivitySpanId.CreateRandom().ToHexString()}-01");
        message.Headers.Add("Idempotency-Key", context.IdempotencyKey);
        message.Content = JsonContent.Create(BuildBody(reportId, facts, LlmTimeoutSeconds), options: Json);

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
                // 502 carries the run's own failure (invalid output or no model answered); another attempt may succeed.
                var transient = response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || status >= 500;
                throw new AgentRuntimeException($"agent_http_{status}", $"The Agent Runtime returned HTTP {status} for the report run.", transient, status);
            }

            ResponseBody? value;
            try
            {
                value = await response.Content.ReadFromJsonAsync<ResponseBody>(Json, cancellationToken);
            }
            catch (Exception exception) when (exception is JsonException or NotSupportedException)
            {
                throw new AgentRuntimeException("invalid_agent_response", "The Agent Runtime returned invalid JSON.", retryable: true, innerException: exception);
            }
            if (value?.Narrative is not { } narrative || value.ModelUsage is not { } usage
                || !Guid.TryParse(value.ReportId, out var returned) || returned != reportId)
                throw new AgentRuntimeException("invalid_agent_response", "The Agent Runtime returned a report that does not match the request.", retryable: true);

            return new NarrativeResult(
                new ReportNarrative(narrative.Summary ?? string.Empty, narrative.OutstandingRisks ?? [], narrative.FollowUpRecommendations ?? []),
                narrative.ReferencedIds ?? [], usage.Provider ?? "unknown", usage.Model ?? "unknown", usage.Fallback);
        }
    }

    internal static object BuildBody(Guid reportId, ReportFacts facts, int llmTimeoutSeconds)
    {
        var incident = facts.Incident;
        var evidence = facts.Hypotheses.SelectMany(h => h.Evidence).DistinctBy(e => e.Id).Take(MaxEvidence)
            .Select(e => new { id = e.Id.ToString("D"), kind = e.Kind, summary = Clip(e.Summary, 4000) }).ToList();
        return new
        {
            report_id = reportId.ToString("D"),
            incident = new
            {
                id = incident.Id.ToString("D"), number = incident.Number, title = Clip(incident.Title, 500),
                severity = incident.Severity, environment = incident.Environment, status = incident.Status, service_key = incident.Service,
            },
            facts = new
            {
                hypotheses = facts.Hypotheses.Take(MaxHypotheses).Select(h => new
                {
                    id = h.Id.ToString("D"), rank = h.Rank, title = Clip(h.Title, 500), statement = Clip(h.Statement, 4000),
                    confidence = Math.Clamp(h.Confidence, 0, 1),
                }).ToList(),
                evidence,
                actions = facts.Remediation.Where(p => p.Action is not null).Take(MaxActions).Select(p => new
                {
                    id = p.Action!.Id.ToString("D"), action_type = p.ActionType, target_service = p.TargetService,
                    status = p.Action.Status, parameters = p.Parameters,
                }).ToList(),
                approvals = facts.Approvals.Take(MaxApprovals).Select(a => new
                {
                    id = a.Id.ToString("D"), status = a.Status, comment = a.Comment is null ? null : Clip(a.Comment, 4000),
                }).ToList(),
                verification = facts.Verification is { } v
                    ? new { action_id = v.ActionId.ToString("D"), outcome = v.Outcome, reason = Clip(v.Reason, 4000) }
                    : null,
                timeline = facts.Timeline.TakeLast(MaxTimeline).Select(t => new { at_utc = t.AtUtc.ToString("O"), summary = Clip(t.Summary, 2000) }).ToList(),
                runbook_references = facts.RunbookReferences.Take(MaxReferences).Select(r => new
                {
                    chunk_id = r.ChunkId, document_title = Clip(r.DocumentTitle, 500), heading_path = r.HeadingPath is null ? null : Clip(r.HeadingPath, 1000),
                }).ToList(),
            },
            limits = new { llm_timeout_seconds = Math.Clamp(llmTimeoutSeconds, 1, 600) },
        };
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];

    private sealed record ResponseBody(string? ReportId, NarrativeBody? Narrative, UsageBody? ModelUsage);
    private sealed record NarrativeBody(string? Summary, List<string>? OutstandingRisks, List<string>? FollowUpRecommendations, List<string>? ReferencedIds);
    private sealed record UsageBody(string? Provider, string? Model, bool Fallback);
}
