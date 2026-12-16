extern alias ApiAssembly;

using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpsPilot.Application.Investigations;
using OpsPilot.Application.Simulation;
using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Investigations;
using OpsPilot.Domain.Knowledge;
using OpsPilot.Domain.Tenancy;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Tests.Investigations;

/// <summary>A controllable clock; the real <c>FakeTimeProvider</c> package is not referenced by this solution.</summary>
public sealed class FakeClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>
/// Makes saves of a modified investigation task fail with a concurrency exception, optionally after changing the
/// row from outside (a racing writer). The in-memory provider never detects such conflicts by itself.
/// </summary>
public sealed class ConcurrencyFault : SaveChangesInterceptor
{
    public int FailTimes { get; set; }
    public int Hits { get; private set; }
    public Action? BeforeFault { get; set; }

    /// <summary>Which saves fail; by default those that modify an investigation task.</summary>
    public Func<DbContext, bool>? Applies { get; set; }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        var applies = Applies ?? (context => context.ChangeTracker.Entries<OpsPilot.Domain.Investigations.InvestigationTask>()
            .Any(entry => entry.State == EntityState.Modified));
        if (FailTimes > 0 && applies(eventData.Context!))
        {
            FailTimes--;
            Hits++;
            BeforeFault?.Invoke();
            throw new DbUpdateConcurrencyException("Simulated concurrency conflict.");
        }
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }
}

public sealed class FakeAgentRuntimeClient : IAgentRuntimeClient
{
    public ConcurrentQueue<(AgentRuntimeRequestContext Context, StartInvestigationRequest Request)> Calls { get; } = new();
    public Exception? Exception { get; set; }
    public string State { get; set; } = "accepted";

    /// <summary>Runs inside the call, standing in for the runtime's first callbacks.</summary>
    public Func<StartInvestigationRequest, Task>? OnStart { get; set; }

    public async Task<StartInvestigationResult> StartInvestigationAsync(
        AgentRuntimeRequestContext context,
        StartInvestigationRequest request,
        CancellationToken cancellationToken)
    {
        Calls.Enqueue((context, request));
        if (OnStart is not null)
            await OnStart(request);
        if (Exception is not null)
            throw Exception;
        return new StartInvestigationResult(request.TaskId, State);
    }
}

public sealed class InvestigationApiFactory : WebApplicationFactory<ApiAssembly::Program>
{
    public const string AgentToken = "test-agent-to-api-token";
    public static readonly Guid TenantA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public static readonly Guid TenantB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    public static readonly Guid ViewerA = Guid.Parse("10000000-0000-0000-0000-000000000001");
    public static readonly Guid EngineerA = Guid.Parse("10000000-0000-0000-0000-000000000002");
    public static readonly Guid AdminA = Guid.Parse("10000000-0000-0000-0000-000000000004");
    public static readonly Guid ApproverA = Guid.Parse("10000000-0000-0000-0000-000000000003");
    public static readonly Guid ApproverA2 = Guid.Parse("10000000-0000-0000-0000-000000000006");
    public static readonly Guid EngineerB = Guid.Parse("20000000-0000-0000-0000-000000000001");
    public static readonly Guid ApproverB = Guid.Parse("20000000-0000-0000-0000-000000000003");
    public static readonly Guid AdminB = Guid.Parse("20000000-0000-0000-0000-000000000004");
    public static readonly string[] ServiceKeys = ["payment-api", "order-api", "inventory-api", "notification-api"];

    private readonly string _databaseName = Guid.NewGuid().ToString();

    public string DatabaseName => _databaseName;

    public FakeClock Clock { get; } = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
    public string? InternalToken { get; init; } = AgentToken;
    public int StartPermitsPerMinute { get; init; } = 100;
    public int MaxStreamsPerUser { get; init; } = 5;
    public ConcurrencyFault Fault { get; } = new();
    /// <summary>Extra configuration applied after the defaults (Phase 6 metrics, faults and environment tests).</summary>
    public Dictionary<string, string?> ExtraSettings { get; init; } = [];
    public string Environment { get; init; } = "Development";
    /// <summary>When set, the API runs against this real PostgreSQL database instead of the in-memory provider.</summary>
    public string? DatabaseConnectionString { get; init; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(Environment);
        builder.UseSetting("ConnectionStrings:Default", DatabaseConnectionString ?? "Server=unused.invalid;Database=unused");
        builder.UseSetting("Frontend:Origin", "http://localhost:5173");
        builder.UseSetting("DevAuth:Enabled", "true");
        builder.UseSetting("InvestigationStart:PermitsPerMinute", StartPermitsPerMinute.ToString());
        builder.UseSetting("Investigations:SsePollMilliseconds", "20");
        // The test server only notices a client disconnect when the server writes, so heartbeat often.
        builder.UseSetting("Investigations:SseHeartbeatSeconds", "1");
        builder.UseSetting("Investigations:MaxStreamsPerUser", MaxStreamsPerUser.ToString());
        if (InternalToken is not null)
            builder.UseSetting("ServiceTokens:AgentRuntimeToApi", InternalToken);
        foreach (var (key, value) in ExtraSettings)
            builder.UseSetting(key, value);
        builder.ConfigureTestServices(services =>
        {
            if (DatabaseConnectionString is null)
            {
                var options = new DbContextOptionsBuilder<OpsPilotDbContext>().UseInMemoryDatabase(_databaseName).AddInterceptors(Fault).Options;
                services.RemoveAll<DbContextOptions<OpsPilotDbContext>>();
                services.AddScoped(_ => options);
            }
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);
        });
    }

    public OpsPilotDbContext NewContext(Guid? tenantId = null) =>
        new(DatabaseConnectionString is null
            ? new DbContextOptionsBuilder<OpsPilotDbContext>().UseInMemoryDatabase(_databaseName).Options
            : new DbContextOptionsBuilder<OpsPilotDbContext>().UseOpsPilotDatabase(DatabaseConnectionString).Options, tenantId, Clock);

    public async Task SeedAsync()
    {
        await using var db = NewContext();
        db.Tenants.AddRange(new Tenant { Id = TenantA, Name = "A" }, new Tenant { Id = TenantB, Name = "B" });
        // Some tenant foreign keys exist only in SQL, not in the EF model, so tenants must be saved first on PostgreSQL.
        await db.SaveChangesAsync();
        db.Users.AddRange(
            NewUser(ViewerA, TenantA, Role.Viewer),
            NewUser(EngineerA, TenantA, Role.Engineer),
            NewUser(AdminA, TenantA, Role.Admin),
            NewUser(ApproverA, TenantA, Role.Approver),
            NewUser(ApproverA2, TenantA, Role.Approver),
            NewUser(EngineerB, TenantB, Role.Engineer),
            NewUser(AdminB, TenantB, Role.Admin),
            NewUser(ApproverB, TenantB, Role.Approver));
        foreach (var tenant in new[] { TenantA, TenantB })
        {
            foreach (var key in ServiceKeys)
                db.IncidentServices.Add(new Service { Id = Guid.CreateVersion7(), TenantId = tenant, Key = key, Name = key });
            db.ServiceStates.AddRange(ScenarioCatalog.Default.CreateInitialStates(tenant, Clock.GetUtcNow()));
        }
        await db.SaveChangesAsync();
    }

    public async Task<Guid> SeedIncidentAsync(Guid tenantId = default, IncidentStatus status = IncidentStatus.New, string title = "Payment API checkout failures")
    {
        tenantId = tenantId == default ? TenantA : tenantId;
        await using var db = NewContext();
        var service = await db.IncidentServices.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId && x.Key == "payment-api");
        var count = await db.Incidents.IgnoreQueryFilters().CountAsync(x => x.TenantId == tenantId);
        var incident = new Incident
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Number = $"INC-{count + 1:000000}",
            Title = title,
            Severity = IncidentSeverity.High,
            Status = status,
            ServiceId = service.Id,
        };
        db.Incidents.Add(incident);
        await db.SaveChangesAsync();
        return incident.Id;
    }

    /// <summary>Seeds a task directly, as the API and worker would have left it.</summary>
    public async Task<Guid> SeedTaskAsync(
        Guid incidentId,
        InvestigationTaskStatus status = InvestigationTaskStatus.Dispatched,
        Guid? tenantId = null,
        string? key = null,
        int attempt = 1,
        TimeSpan? deadlineIn = null)
    {
        var tenant = tenantId ?? TenantA;
        await using var db = NewContext();
        var now = Clock.GetUtcNow();
        var task = new InvestigationTask
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            IncidentId = incidentId,
            Status = status,
            Attempt = attempt,
            IdempotencyKey = key ?? Guid.NewGuid().ToString("N"),
            CreatedByUserId = EngineerA,
            DeadlineAtUtc = now + (deadlineIn ?? TimeSpan.FromMinutes(10)),
            DispatchedAtUtc = status == InvestigationTaskStatus.Queued ? null : now,
        };
        db.InvestigationTasks.Add(task);
        var incident = await db.Incidents.IgnoreQueryFilters().SingleAsync(x => x.Id == incidentId);
        if (task.IsActive && incident.Status != IncidentStatus.Investigating)
            incident.Status = IncidentStatus.Investigating;
        await db.SaveChangesAsync();
        return task.Id;
    }

    public async Task<HttpClient> SignedInClientAsync(Guid userId)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        var response = await client.PostAsJsonAsync("/api/dev/sign-in", new { userId });
        response.EnsureSuccessStatusCode();
        return client;
    }

    /// <summary>A client for <c>/internal/*</c> with valid service credentials and context headers.</summary>
    public HttpClient InternalClient(Guid? tenantId = null, string? token = AgentToken, string serviceName = "agent-runtime")
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-Service-Name", serviceName);
        client.DefaultRequestHeaders.Add("X-Tenant-Id", (tenantId ?? TenantA).ToString());
        client.DefaultRequestHeaders.Add("X-Correlation-Id", "corr-test");
        client.DefaultRequestHeaders.Add("X-Request-Id", Guid.NewGuid().ToString());
        client.DefaultRequestHeaders.TryAddWithoutValidation("traceparent", "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01");
        return client;
    }

    public static Task<HttpResponseMessage> PostInternalAsync(HttpClient client, string path, object body, Guid? taskId = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        if (taskId is not null)
            request.Headers.Add("X-Task-Id", taskId.Value.ToString());
        return client.SendAsync(request);
    }

    public async Task<Guid> SeedKnowledgeChunkAsync(Guid tenantId, string headingPath = "Runbook > Diagnosis")
    {
        await using var db = NewContext();
        var document = new KnowledgeDocument
        {
            Id = Guid.CreateVersion7(), TenantId = tenantId, Title = "Payment DB pool runbook", FileName = "pool.md",
            ContentType = "text/markdown", SizeBytes = 10, Sha256 = new string('a', 64), StorageKey = "k",
            Status = KnowledgeDocumentStatus.Indexed, UploadedByUserId = EngineerA,
        };
        db.KnowledgeDocuments.Add(document);
        db.KnowledgeChunks.Add(new KnowledgeChunk
        {
            Id = KnowledgeChunk.VectorId(document.Id, 1, 0), TenantId = tenantId, DocumentId = document.Id, Version = 1,
            ChunkIndex = 0, HeadingPath = headingPath, ContentHash = new string('c', 64),
            Text = "Check pool utilization first.", EmbeddingIdentity = "test/m/8/v1",
        });
        await db.SaveChangesAsync();
        return document.Id;
    }

    private static User NewUser(Guid id, Guid tenantId, Role role) => new()
    {
        Id = id,
        TenantId = tenantId,
        DisplayName = $"{role} {tenantId.ToString()[..1]}",
        Email = $"{id}@example.test",
        Role = role,
        Active = true
    };
}
