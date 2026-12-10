using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Application.Knowledge;
using OpsPilot.Infrastructure;
using OpsPilot.Infrastructure.Knowledge;
using OpsPilot.Infrastructure.Persistence;
using OpsPilot.Integrations.Rag;
using OpsPilot.Worker;
using OpsPilot.Worker.Knowledge;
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
if (!string.IsNullOrWhiteSpace(connectionString))
{
    builder.Services.AddSingleton(new DbContextOptionsBuilder<OpsPilotDbContext>().UseSqlServer(connectionString).Options);
    builder.Services.AddSingleton<ITenantDbContextFactory, TenantDbContextFactory>();
    builder.Services.AddSingleton<IDocumentStore>(new LocalDiskDocumentStore(LocalDiskDocumentStore.ResolveRoot(builder.Configuration)));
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
}
builder.Services.AddHealthChecks()
    .AddCheck(
        "self",
        () => HealthCheckResult.Healthy(),
        tags: new[] { "live" })
    .AddCheck<SqlServerHealthCheck>(
        "sql-server",
        tags: new[] { "ready" });

var app = builder.Build();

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
