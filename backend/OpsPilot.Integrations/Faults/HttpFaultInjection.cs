using System.Net;

namespace OpsPilot.Integrations.Faults;

/// <summary>
/// Configuration-driven faults for outbound HTTP (ADR 0015), for the Phase 6 failure-injection suite. A rule is
/// <c>kind:count</c>, for example <c>timeout:2</c>, <c>connect_error:1</c> or <c>status_503:3</c>; each count is
/// consumed by one request, after which calls pass through. Rules are read from <c>Faults:Http:&lt;Client&gt;</c>
/// (environment variable <c>Faults__Http__Rag</c>, <c>Faults__Http__AgentRuntime</c>, ...) and are allowed only in
/// Development and Test: <see cref="EnsureAllowed"/> fails startup anywhere else.
/// </summary>
public sealed class HttpFaultPlan
{
    private readonly object _lock = new();
    private readonly Queue<HttpFaultKind> _faults = new();

    public HttpFaultPlan(string? rules)
    {
        if (string.IsNullOrWhiteSpace(rules))
            return;
        foreach (var rule in rules.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = rule.Split(':', 2, StringSplitOptions.TrimEntries);
            var count = parts.Length == 2 && int.TryParse(parts[1], out var parsed) && parsed > 0 ? parsed : 1;
            var kind = HttpFaultKind.Parse(parts[0]);
            for (var i = 0; i < count; i++)
                _faults.Enqueue(kind);
        }
    }

    public bool IsEmpty { get { lock (_lock) return _faults.Count == 0; } }

    public HttpFaultKind? Take()
    {
        lock (_lock)
            return _faults.Count > 0 ? _faults.Dequeue() : null;
    }

    public static HttpFaultPlan For(Func<string, string?> configuration, string client) => new(configuration($"Faults:Http:{client}"));

    /// <summary>Fails startup when any fault is configured outside Development and Test.</summary>
    public static void EnsureAllowed(bool developmentOrTest, IEnumerable<(string Name, bool Configured)> faults)
    {
        var configured = faults.Where(x => x.Configured).Select(x => x.Name).ToList();
        if (configured.Count > 0 && !developmentOrTest)
            throw new InvalidOperationException(
                $"Fault injection is configured ({string.Join(", ", configured)}) but is allowed only in Development and Test.");
    }
}

public sealed record HttpFaultKind(string Name, HttpStatusCode? Status)
{
    public static HttpFaultKind Parse(string text) => text.ToLowerInvariant() switch
    {
        "timeout" => new("timeout", null),
        "connect_error" or "unavailable" => new("connect_error", null),
        var status when status.StartsWith("status_", StringComparison.Ordinal) && int.TryParse(status[7..], out var code) && code is >= 400 and <= 599
            => new(status, (HttpStatusCode)code),
        _ => throw new FormatException($"Unknown HTTP fault '{text}'. Use timeout, connect_error or status_<4xx|5xx>."),
    };
}

/// <summary>Applies an <see cref="HttpFaultPlan"/> to a typed HttpClient; with an empty plan it only passes through.</summary>
public sealed class HttpFaultHandler(HttpFaultPlan plan) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        switch (plan.Take())
        {
            case null:
                return base.SendAsync(request, cancellationToken);
            case { Name: "timeout" }:
                // What HttpClient throws when its Timeout elapses.
                throw new TaskCanceledException("Injected timeout.", new TimeoutException("Injected timeout."));
            case { Name: "connect_error" }:
                throw new HttpRequestException("Injected connection failure.", null, null);
            case { Status: { } status }:
                return Task.FromResult(new HttpResponseMessage(status)
                {
                    RequestMessage = request,
                    Content = new StringContent(
                        System.Text.Json.JsonSerializer.Serialize(new
                        {
                            error = new { code = "injected_fault", message = $"Injected {(int)status}.", retryable = (int)status is 408 or 429 or >= 500 },
                        }),
                        System.Text.Encoding.UTF8, "application/json"),
                });
            default:
                return base.SendAsync(request, cancellationToken);
        }
    }
}
