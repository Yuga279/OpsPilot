using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using OpsPilot.Api.Controllers;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Messaging;
using OpsPilot.Domain.Tenancy;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Tests;

public sealed class TenantIsolationTests
{
    [Fact]
    public async Task Tenant_owned_rows_are_isolated_and_missing_context_fails_closed()
    {
        var options = new DbContextOptionsBuilder<OpsPilotDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var tenantA = Guid.CreateVersion7();
        var tenantB = Guid.CreateVersion7();
        await using (var seed = new OpsPilotDbContext(options))
        {
            seed.Tenants.AddRange(
                        new Tenant { Id = tenantA, Name = "Tenant A" },
                        new Tenant { Id = tenantB, Name = "Tenant B" });
            seed.Users.AddRange(
                        new User { Id = Guid.CreateVersion7(), TenantId = tenantA, Email = "a@example.test" },
                        new User { Id = Guid.CreateVersion7(), TenantId = tenantB, Email = "b@example.test" });
            seed.AuditEvents.AddRange(
                NewAuditEvent(tenantA, "tenant-a"),
                NewAuditEvent(tenantB, "tenant-b"));
            seed.OutboxMessages.AddRange(
                NewOutboxMessage(tenantA, "tenant-a"),
                NewOutboxMessage(tenantB, "tenant-b"));
            await seed.SaveChangesAsync();
        }

        await using var tenantContext = new OpsPilotDbContext(options, tenantA);
        Assert.Single(await tenantContext.Users.ToListAsync());
        Assert.Equal("tenant-a", Assert.Single(await tenantContext.AuditEvents.ToListAsync()).ActorId);
        Assert.Equal("tenant-a", Assert.Single(await tenantContext.OutboxMessages.ToListAsync()).CorrelationId);

        await using var missingContext = new OpsPilotDbContext(options);
        Assert.Empty(await missingContext.Users.ToListAsync());
        Assert.Empty(await missingContext.AuditEvents.ToListAsync());
        Assert.Empty(await missingContext.OutboxMessages.ToListAsync());
    }

    [Fact]
    public async Task Cross_tenant_user_update_returns_not_found()
    {
        var options = new DbContextOptionsBuilder<OpsPilotDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var tenantA = Guid.CreateVersion7();
        var tenantB = Guid.CreateVersion7();
        var tenantBUserId = Guid.CreateVersion7();

        await using (var seed = new OpsPilotDbContext(options))
        {
            seed.Users.AddRange(
                new User
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantA,
                    DisplayName = "Tenant A Admin",
                    Email = "admin-a@example.test",
                    Role = Role.Admin,
                    Active = true
                },
                new User
                {
                    Id = tenantBUserId,
                    TenantId = tenantB,
                    DisplayName = "Tenant B Engineer",
                    Email = "engineer-b@example.test",
                    Role = Role.Engineer,
                    Active = true
                });
            await seed.SaveChangesAsync();
        }

        await using var tenantContext = new OpsPilotDbContext(options, tenantA);
        var controller = new UsersController(tenantContext, new AuditWriter(tenantContext))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [
                            new Claim(ClaimTypes.NameIdentifier, "admin-a"),
                            new Claim(ClaimTypes.Role, nameof(Role.Admin)),
                            new Claim("tenant_id", tenantA.ToString())
                        ],
                        "test"))
                }
            }
        };

        var result = await controller.Update(
            tenantBUserId,
            new UsersController.UpdateUserRequest(Role.Viewer, null),
            CancellationToken.None);

        Assert.IsType<NotFoundResult>(result.Result);
    }

    private static AuditEvent NewAuditEvent(Guid tenantId, string actorId) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ActorType = AuditActorType.System,
        ActorId = actorId,
        Action = "test",
        ResourceType = "test",
        ResourceId = "test",
        CorrelationId = "test",
        DetailsJson = "{}"
    };

    private static OutboxMessage NewOutboxMessage(Guid tenantId, string correlationId) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        Type = "test",
        PayloadJson = "{}",
        CorrelationId = correlationId,
        TraceParent = "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01"
    };
}
