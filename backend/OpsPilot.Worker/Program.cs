using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Application.Investigations;
using OpsPilot.Application.Knowledge;
using OpsPilot.Application.Reports;
using OpsPilot.Application.Simulation;
using OpsPilot.Infrastructure;
using OpsPilot.Infrastructure.Knowledge;
using OpsPilot.Infrastructure.Persistence;
using OpsPilot.Integrations.AgentRuntime;
using OpsPilot.Integrations.Rag;
using OpsPilot.Worker;
using OpsPilot.Worker.Investigations;
using OpsPilot.Worker.Knowledge;
using OpsPilot.Worker.Remediation;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);
var telemetryEndpoint = builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService("opspilot-worker"))
    .WithTracing(tracing =>
    {
        tracing
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddSource("OpsPilot.Worker");
        if (!string.IsNullOrWhiteSpace(telemetryEndpoint))
            tracing.AddOtlpExporter(options => options.Endpoint = new Uri(telemetryEndpoint, UriKind.Absolute));
        else if (builder.Environment.IsDevelopment())
            tracing.AddConsoleExporter();
    });

builder.Services.AddHostedService<Worker>();
builder.Services.AddHttpClient();
builder.Services.AddSingleton(TimeProvider.System);

// Knowledge indexing handlers (ADR 0018). The worker never changes schema (ADR 0010).
var connectionString = builder.Configuration.GetConnectionString("Default");
if (string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException("ConnectionStrings:Default must be configured.");
// A postgresql:// URL (Render, Neon, Supabase) becomes an Npgsql connection string for every reader of
// ConnectionStrings:Default: EF Core, the health check and the outbox store.
connectionString = PostgresConnectionString.Normalize(connectionString);
builder.Configuration["ConnectionStrings:Default"] = connectionString;

await SchemaVersionVerifier.VerifyRequiredVersionAsync(
    connectionString,
    builder.Configuration["Database:RequiredSchemaVersion"]);

builder.Services.AddSingleton(new DbContextOptionsBuilder<OpsPilotDbContext>().UseOpsPilotDatabase(connectionString).Options);
builder.Services.AddSingleton<ITenantDbContextFactory, TenantDbContextFactory>();
builder.Services.AddSingleton<IDocumentStore>(_ => DocumentStoreFactory.Create(builder.Configuration));
builder.Services.AddSingleton(new RagClientOptions
{
    BaseUrl = builder.Configuration["Integrations:RagBaseUrl"] ?? builder.Configuration["RAG_SERVICE_URL"],
    Token = builder.Configuration["ServiceTokens:DotNetWorkerToRag"] ?? builder.Configuration["DOTNET_WORKER_TO_RAG_TOKEN"],
    ServiceName = "dotnet-worker",
});
var indexTimeout = TimeSpan.FromSeconds(builder.Configuration.GetValue("Integrations:RagIndexTimeoutSeconds", 120));
builder.Services.AddHttpClient<IRagClient, RagClient>(client => client.Timeout = indexTimeout);
builder.Services.AddScoped<IOutboxMessageHandler, IndexDocumentHandler>();
builder.Services.AddScoped<IOutboxMessageHandler, ReindexDocumentHandler>();
builder.Services.AddScoped<IOutboxMessageHandler, DeleteDocumentVectorsHandler>();

// Investigations (Phase 4): dispatch to the Agent Runtime and watch for stuck tasks (ADR 0023).
builder.Services.AddSingleton(new AgentRuntimeClientOptions
{
    BaseUrl = builder.Configuration["Integrations:AgentRuntimeBaseUrl"] ?? builder.Configuration["AGENT_RUNTIME_URL"],
    Token = builder.Configuration["ServiceTokens:DotNetWorkerToAgent"] ?? builder.Configuration["DOTNET_WORKER_TO_AGENT_TOKEN"],
    ServiceName = "dotnet-worker",
});
var agentTimeout = TimeSpan.FromSeconds(builder.Configuration.GetValue("Integrations:AgentRuntimeTimeoutSeconds", 30));
builder.Services.AddHttpClient<IAgentRuntimeClient, AgentRuntimeClient>(client => client.Timeout = agentTimeout);
builder.Services.AddScoped<IOutboxMessageHandler, StartInvestigationHandler>();
builder.Services.AddSingleton(new InvestigationWatchdogOptions
{
    Silence = TimeSpan.FromSeconds(builder.Configuration.GetValue("Investigations:WatchdogSilenceSeconds", 120)),
    Interval = TimeSpan.FromSeconds(builder.Configuration.GetValue("Investigations:WatchdogIntervalSeconds", 15)),
});
builder.Services.AddHostedService<InvestigationWatchdog>();

// Remediation (Phase 5): simulated execution, deterministic verification, reports and approval expiry (ADR 0025-0028).
builder.Services.AddSingleton(new SimulationEngine(ScenarioCatalog.Default));
builder.Services.AddSingleton(new RemediationOptions
{
    SettlePeriod = TimeSpan.FromSeconds(Math.Max(0, builder.Configuration.GetValue("Remediation:SettleSeconds", 30))),
    ExecutorTimeout = TimeSpan.FromSeconds(Math.Max(1, builder.Configuration.GetValue("Remediation:ExecutorTimeoutSeconds", 10))),
    ExpiryScanInterval = TimeSpan.FromSeconds(Math.Max(1, builder.Configuration.GetValue("Remediation:ExpiryScanSeconds", 30))),
    ExecutionWindow = TimeSpan.FromMinutes(Math.Max(1, builder.Configuration.GetValue("Remediation:ExecutionWindowMinutes", 60))),
});
var remediationFaults = new RemediationFaults();
// Fault hooks exist for failure-injection tests only and are never bound outside Development (ADR 0026).
if (builder.Environment.IsDevelopment())
    builder.Configuration.GetSection("Remediation:Faults").Bind(remediationFaults);
builder.Services.AddSingleton(remediationFaults);
builder.Services.AddSingleton<SimulatedActionExecutor>();
builder.Services.AddScoped<IOutboxMessageHandler, ExecuteActionHandler>();
builder.Services.AddScoped<IOutboxMessageHandler, VerifyActionHandler>();
builder.Services.AddScoped<IOutboxMessageHandler, GenerateReportHandler>();
var reportTimeout = TimeSpan.FromSeconds(builder.Configuration.GetValue("Integrations:AgentRuntimeReportTimeoutSeconds", 90));
builder.Services.AddHttpClient<IReportNarrativeClient, ReportNarrativeClient>(client => client.Timeout = reportTimeout);
builder.Services.AddHostedService<ApprovalExpiryJob>();
builder.Services.AddHealthChecks()
    .AddCheck(
        "self",
        () => HealthCheckResult.Healthy(),
        tags: new[] { "live" })
    .AddCheck<DatabaseHealthCheck>(
        "database",
        tags: new[] { "ready" });

var app = builder.Build();

// Fail deployment startup for an invalid R2 configuration rather than during the first outbox dispatch.
_ = app.Services.GetRequiredService<IDocumentStore>();

app.MapHealthChecks(
    "/health/live",
    new HealthCheckOptions
    {
        Predicate = check => check.Tags.Contains("live"),
    });
app.MapHealthChecks(
    "/health/ready",
    new HealthCheckOptions
    {
        Predicate = check => check.Tags.Contains("ready"),
    });

app.Run();
