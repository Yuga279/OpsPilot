using System.Net;
using OpsPilot.Integrations.Faults;
using OpsPilot.Tests.Investigations;

namespace OpsPilot.Tests.Reliability;

/// <summary>The configuration-driven outbound HTTP faults (ADR 0015) and their environment guard.</summary>
[Trait("Category", "FailureInjection")]
public sealed class FaultInjectionTests
{
    private sealed class Ok : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private static (HttpClient Client, Ok Inner) Client(string rules)
    {
        var inner = new Ok();
        return (new HttpClient(new HttpFaultHandler(new HttpFaultPlan(rules)) { InnerHandler = inner }) { BaseAddress = new Uri("http://rag.test") }, inner);
    }

    [Fact]
    public async Task Each_fault_is_consumed_once_in_order_and_then_calls_pass_through()
    {
        var (client, inner) = Client("timeout:1;connect_error:1;status_503:2");

        var timeout = await Assert.ThrowsAsync<TaskCanceledException>(() => client.GetAsync("/x"));
        Assert.IsType<TimeoutException>(timeout.InnerException);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("/x"));
        var first = await client.GetAsync("/x");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.Contains("\"retryable\":true", await first.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/x")).StatusCode);
        Assert.Equal(0, inner.Calls);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/x")).StatusCode);
        Assert.Equal(1, inner.Calls);
    }

    [Theory]
    [InlineData("explode")]
    [InlineData("status_200")]
    [InlineData("status_abc")]
    public void Unknown_fault_rules_are_rejected(string rule) =>
        Assert.Throws<FormatException>(() => new HttpFaultPlan(rule));

    [Fact]
    public void An_empty_plan_injects_nothing() => Assert.True(new HttpFaultPlan(null).IsEmpty);

    [Fact]
    public void Faults_are_refused_outside_development_and_test()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            HttpFaultPlan.EnsureAllowed(developmentOrTest: false, [("Faults:Http:Rag", true), ("Remediation:Faults", false)]));
        Assert.Contains("Faults:Http:Rag", error.Message);
        HttpFaultPlan.EnsureAllowed(developmentOrTest: true, [("Faults:Http:Rag", true)]);
        HttpFaultPlan.EnsureAllowed(developmentOrTest: false, [("Faults:Http:Rag", false)]);
    }

    [Fact]
    public void The_api_does_not_start_in_production_with_a_fault_configured()
    {
        using var factory = new InvestigationApiFactory
        {
            Environment = "Production",
            ExtraSettings =
            {
                ["DevAuth:Enabled"] = "false",
                ["Auth:Oidc:Authority"] = "https://idp.example.test",
                ["Auth:Oidc:ClientId"] = "opspilot-web",
                ["Faults:Http:Rag"] = "status_503:1",
            },
        };
        var error = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Contains("allowed only in Development and Test", error.Message);
    }

    [Fact]
    public async Task An_injected_rag_outage_reaches_the_search_caller_as_a_typed_retryable_error()
    {
        await using var factory = new InvestigationApiFactory
        {
            ExtraSettings =
            {
                ["Faults:Http:Rag"] = "status_503:1",
                ["RAG_SERVICE_URL"] = "http://rag.invalid",
                ["DOTNET_API_TO_RAG_TOKEN"] = "api-token",
            },
        };
        await factory.SeedAsync();
        using var viewer = await factory.SignedInClientAsync(InvestigationApiFactory.ViewerA);
        var response = await viewer.PostAsync("/api/knowledge/search",
            new StringContent("""{"query":"pool exhaustion","topK":3}""", System.Text.Encoding.UTF8, "application/json"));

        // The search route maps a retryable RAG failure to 503 with ProblemDetails; no partial result is invented.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }
}
