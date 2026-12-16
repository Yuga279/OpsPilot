using System.Diagnostics;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Api.Controllers;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Messaging;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Tests;

public sealed class DiagnosticsOutboxTests
{
    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task Ping_persists_audit_and_outbox_with_the_same_context()
    {
        var options = new DbContextOptionsBuilder<OpsPilotDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var tenantId = Guid.CreateVersion7();
        var occurredAt = new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);
        await using var db = new OpsPilotDbContext(options, tenantId, new FixedTimeProvider(occurredAt));
        var controller = new DiagnosticsController(db, new AuditWriter(db))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.NameIdentifier, "engineer-1"),
                        new Claim("tenant_id", tenantId.ToString()),
                        new Claim(ClaimTypes.Role, "Engineer")
                    ], "test"))
                }
            }
        };
        controller.Request.Headers["X-Correlation-Id"] = "correlation-123";
        using var requestActivity = new Activity("api.diagnostics")
            .SetIdFormat(ActivityIdFormat.W3C);
        requestActivity.Start();

        var action = await controller.Ping(CancellationToken.None);

        Assert.IsType<OkObjectResult>(action.Result);
        var audit = Assert.Single(await db.AuditEvents.ToListAsync());
        var message = Assert.Single(await db.OutboxMessages.ToListAsync());
        Assert.Equal("diagnostics.ping", audit.Action);
        Assert.Equal("correlation-123", audit.CorrelationId);
        Assert.Equal(occurredAt, audit.OccurredAtUtc);
        Assert.Equal("Diagnostics.Ping", message.Type);
        Assert.Equal(OutboxStatus.Pending, message.Status);
        Assert.Equal(audit.ResourceId, message.Id.ToString());
        Assert.Equal("correlation-123", message.CorrelationId);
        Assert.Equal(requestActivity.Id, message.TraceParent);
        Assert.Equal(occurredAt, message.CreatedAtUtc);
        Assert.Equal(occurredAt, message.AvailableAtUtc);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
