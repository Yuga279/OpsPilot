using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Api.Authorization;
using OpsPilot.Application.Alerting;
using OpsPilot.Application.Observability;
using OpsPilot.Domain.Alerting;
using OpsPilot.Infrastructure.Alerting;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Api.Controllers;

/// <summary>
/// Receives alert notifications from monitoring tools (ADR 0035). Authenticated by an ingestion key only; the tenant
/// and integration come from the key. A malformed body gets 400, so senders do not retry it; a 5xx means retry.
/// </summary>
[ApiController]
[Route("ingest/v1/alerts")]
[Authorize(AuthenticationSchemes = AlertIngestionDefaults.Scheme)]
[EnableRateLimiting(AlertIngestionDefaults.RateLimitPolicy)]
public sealed class AlertIngestionController(OpsPilotDbContext db, AlertIngestionService ingestion) : ControllerBase
{
    public sealed record IngestGroupResult(Guid? IncidentId, string? IncidentNumber, bool Created);

    public sealed record IngestResponse(IReadOnlyList<IngestGroupResult> Groups);

    /// <summary>Alertmanager webhook payload (version 4), also sent by Grafana's webhook contact point.</summary>
    [HttpPost("alertmanager")]
    [RequestSizeLimit(AlertPayloadParser.MaxBodyBytes)]
    [Consumes("application/json")]
    [ProducesResponseType<IngestResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public Task<IActionResult> Alertmanager(CancellationToken cancellationToken) =>
        IngestAsync(AlertIntegrationFormat.Alertmanager, cancellationToken);

    /// <summary>Generic format: { groupKey?, alerts: [ { key, status, title, description?, severity?, environment?, service?, labels?, startsAt?, url? } ] }.</summary>
    [HttpPost("generic")]
    [RequestSizeLimit(AlertPayloadParser.MaxBodyBytes)]
    [Consumes("application/json")]
    [ProducesResponseType<IngestResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public Task<IActionResult> Generic(CancellationToken cancellationToken) =>
        IngestAsync(AlertIntegrationFormat.Generic, cancellationToken);

    private async Task<IActionResult> IngestAsync(AlertIntegrationFormat routeFormat, CancellationToken cancellationToken)
    {
        var format = OpsPilotMetrics.Label(routeFormat);
        if (!Guid.TryParse(User.FindFirst(AlertIngestionDefaults.IntegrationClaim)?.Value, out var integrationId)
            || !Guid.TryParse(User.FindFirst("tenant_id")?.Value, out var tenantId))
            return Unauthorized();
        var integration = await db.AlertIntegrations.AsNoTracking().SingleOrDefaultAsync(x => x.Id == integrationId, cancellationToken);
        if (integration is null)
            return Unauthorized();
        if (integration.Format != routeFormat)
        {
            OpsPilotMetrics.AlertNotificationHandled(format, "invalid");
            var expected = integration.Format == AlertIntegrationFormat.Alertmanager ? "alertmanager" : "generic";
            return ProblemResult(StatusCodes.Status400BadRequest, "Wrong route for this key",
                $"This key belongs to a {integration.Format} integration; send to /ingest/v1/alerts/{expected}.");
        }

        var (document, error) = await ReadBodyAsync(cancellationToken);
        if (error is not null)
        {
            OpsPilotMetrics.AlertNotificationHandled(format, error.StatusCode == StatusCodes.Status413PayloadTooLarge ? "too_large" : "invalid");
            return error;
        }

        using (document)
        {
            var parsed = AlertPayloadParser.Parse(routeFormat, document!.RootElement, integration.ServiceLabel);
            if (!parsed.IsValid)
            {
                OpsPilotMetrics.AlertNotificationHandled(format, "invalid");
                return ProblemResult(StatusCodes.Status400BadRequest, "Invalid alert payload", parsed.Error!);
            }

            var caller = new AlertIngestionCaller(tenantId, integration.Id, integration.Name, integration.Format,
                integration.DefaultSeverity, integration.DefaultEnvironment, integration.ServiceLabel);
            IReadOnlyList<AlertGroupOutcome> outcomes;
            try
            {
                outcomes = await ingestion.IngestAsync(caller, parsed.Groups, CorrelationId(), cancellationToken);
            }
            catch
            {
                OpsPilotMetrics.AlertNotificationHandled(format, "failed");
                throw;
            }

            OpsPilotMetrics.AlertNotificationHandled(format, "accepted");
            return Ok(new IngestResponse(outcomes.Select(x => new IngestGroupResult(x.IncidentId, x.IncidentNumber, x.Created)).ToList()));
        }
    }

    /// <summary>Reads at most <see cref="AlertPayloadParser.MaxBodyBytes"/>, whatever the transport enforces.</summary>
    private async Task<(JsonDocument? Document, ObjectResult? Error)> ReadBodyAsync(CancellationToken cancellationToken)
    {
        var tooLarge = ProblemResult(StatusCodes.Status413PayloadTooLarge, "Payload too large",
            $"Alert notifications are limited to {AlertPayloadParser.MaxBodyBytes} bytes.");
        if (Request.ContentLength > AlertPayloadParser.MaxBodyBytes)
            return (null, tooLarge);
        try
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await Request.Body.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > AlertPayloadParser.MaxBodyBytes)
                    return (null, tooLarge);
                buffer.Write(chunk, 0, read);
            }
            return (JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 32 }), null);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (null, tooLarge);
        }
        catch (JsonException)
        {
            return (null, ProblemResult(StatusCodes.Status400BadRequest, "Invalid alert payload", "The body is not valid JSON."));
        }
    }

    private static ObjectResult ProblemResult(int status, string title, string detail) =>
        new(new ProblemDetails { Status = status, Title = title, Detail = detail }) { StatusCode = status };

    private string CorrelationId() =>
        Request.Headers.TryGetValue("X-Correlation-Id", out var value) && !string.IsNullOrWhiteSpace(value) ? value.ToString()[..Math.Min(value.ToString().Length, 200)] : HttpContext.TraceIdentifier;
}
