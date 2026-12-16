using System.Diagnostics;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpsPilot.Api.Authorization;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Messaging;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Api.Controllers;

[ApiController]
[Route("api/diagnostics")]
[Authorize(Policy = AuthorizationPolicies.Engineer)]
public sealed class DiagnosticsController(OpsPilotDbContext db, IAuditWriter audit) : ControllerBase
{
    public sealed record PingResponse(Guid MessageId);

    [HttpPost("ping")]
    public async Task<ActionResult<PingResponse>> Ping(CancellationToken cancellationToken)
    {
        var tenantValue = User.FindFirstValue("tenant_id");
        if (!Guid.TryParse(tenantValue, out var tenantId))
            return Unauthorized();

        var correlationId = Request.Headers.TryGetValue("X-Correlation-Id", out var correlation)
            ? correlation.ToString()
            : HttpContext.TraceIdentifier;
        var actorId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown";
        var messageId = Guid.CreateVersion7();
        var traceParent = Activity.Current?.Id ?? CreateTraceParent();

        audit.Write(tenantId, AuditActorType.User, actorId, "diagnostics.ping",
            "Diagnostics", messageId.ToString(), correlationId, new { messageId });
        db.OutboxMessages.Add(new OutboxMessage
        {
            Id = messageId,
            TenantId = tenantId,
            Type = "Diagnostics.Ping",
            PayloadJson = """{"status":"ping"}""",
            CorrelationId = correlationId,
            TraceParent = traceParent,
            Status = OutboxStatus.Pending
        });
        await db.SaveChangesAsync(cancellationToken);
        return Ok(new PingResponse(messageId));
    }

    private static string CreateTraceParent()
    {
        var traceId = Guid.CreateVersion7().ToString("N");
        var spanId = Guid.CreateVersion7().ToString("N")[..16];
        return $"00-{traceId}-{spanId}-01";
    }
}
