using System.Collections.Concurrent;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpsPilot.Tests.Investigations;

namespace OpsPilot.Tests.Observability;

/// <summary>Phase 6: known test secrets never appear in logs, even when calls fail with those secrets in hand.</summary>
public sealed class SecretLoggingTests
{
    private const string RagToken = "phase6-secret-api-to-rag-token-7f3a";
    private const string SqlPassword = "phase6-secret-sql-password-91c2";
    private const string WrongToken = "phase6-secret-guessed-token-55e0";

    private sealed class Capture : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, Lines);
        public void Dispose() { }

        private sealed class Logger(string category, ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                lines.Enqueue($"{logLevel} {category} {formatter(state, exception)} {exception}");
        }
    }

    [Fact]
    public async Task Failed_authentication_and_failing_outbound_calls_never_log_the_secrets()
    {
        var capture = new Capture();
        await using var factory = new InvestigationApiFactory
        {
            ExtraSettings =
            {
                ["RAG_SERVICE_URL"] = "http://rag.invalid",
                ["DOTNET_API_TO_RAG_TOKEN"] = RagToken,
                ["Faults:Http:Rag"] = "status_500:1;connect_error:1",
                ["ConnectionStrings:Default"] = $"Server=unused.invalid;Database=unused;User Id=sa;Password={SqlPassword}",
            },
        };
        await using var logged = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<ILoggerProvider>(capture)));
        await factory.SeedAsync();

        // A wrong service token on an internal route, and the right one with a tenant it does not own.
        using var intruder = logged.CreateClient();
        intruder.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", WrongToken);
        intruder.DefaultRequestHeaders.Add("X-Service-Name", "agent-runtime");
        await intruder.PostAsync("/internal/v1/simulation/evidence", new StringContent("{}"));
        using var agent = logged.CreateClient();
        agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", InvestigationApiFactory.AgentToken);
        agent.DefaultRequestHeaders.Add("X-Service-Name", "agent-runtime");
        await agent.PostAsync("/internal/v1/simulation/evidence", new StringContent("{}"));

        // Knowledge search with the RAG token, while RAG fails twice (500, then a connection error).
        var signIn = logged.CreateClient(new() { HandleCookies = true });
        await signIn.PostAsync("/api/dev/sign-in", new StringContent($$"""{"userId":"{{InvestigationApiFactory.ViewerA}}"}""", System.Text.Encoding.UTF8, "application/json"));
        for (var i = 0; i < 2; i++)
            await signIn.PostAsync("/api/knowledge/search", new StringContent("""{"query":"pool","topK":3}""", System.Text.Encoding.UTF8, "application/json"));
        // Readiness tries the SQL connection string and fails.
        await logged.CreateClient().GetAsync("/health/ready");

        Assert.NotEmpty(capture.Lines);
        var all = string.Join('\n', capture.Lines);
        foreach (var secret in new[] { RagToken, SqlPassword, WrongToken, InvestigationApiFactory.AgentToken })
            Assert.DoesNotContain(secret, all);
    }
}
