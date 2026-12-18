using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpsPilot.Tests.Investigations;

namespace OpsPilot.Tests.Alerting;

/// <summary>
/// The <c>/ingest</c> surface accepts only a valid, active ingestion key, and the key opens nothing else (ADR 0035
/// decisions 2, 3 and 8). Every refusal here happens before any write, so the in-memory provider is enough.
/// </summary>
public sealed class AlertIngestionAuthTests : IAsyncLifetime
{
    private const string AlertmanagerPath = "/ingest/v1/alerts/alertmanager";
    private const string GenericPath = "/ingest/v1/alerts/generic";

    private readonly InvestigationApiFactory _factory = new()
    {
        ExtraSettings = new() { ["AlertIngestion:PermitsPerMinute"] = "3" },
    };

    private string _key = string.Empty;
    private string _inactiveKey = string.Empty;
    private string _revokedKey = string.Empty;

    public async Task InitializeAsync()
    {
        await _factory.SeedAsync();
        (_, _key) = await _factory.SeedIntegrationAsync(name: "active");
        (_, _inactiveKey) = await _factory.SeedIntegrationAsync(name: "inactive", active: false);
        (_, _revokedKey) = await _factory.SeedIntegrationAsync(name: "revoked", active: false, revoked: true);
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public void The_ingest_surface_is_the_expected_set_so_a_new_route_gets_reviewed()
    {
        var found = _factory.Services.GetServices<EndpointDataSource>().SelectMany(x => x.Endpoints).OfType<RouteEndpoint>()
            .Where(x => x.RoutePattern.RawText!.Trim('/').StartsWith("ingest/", StringComparison.OrdinalIgnoreCase))
            .SelectMany(x => (x.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? []).Select(m => $"{m} {x.RoutePattern.RawText!.Trim('/')}"))
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(["POST ingest/v1/alerts/alertmanager", "POST ingest/v1/alerts/generic"], found);
    }

    public static TheoryData<string> Refusals() => new(
        "no-header", "empty-bearer", "basic-scheme", "wrong-secret", "unknown-prefix", "malformed",
        "inactive", "revoked", "agent-service-token", "cookie-admin", "key-in-query-string");

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task Each_bad_credential_gets_401_on_both_routes_and_changes_nothing(string scenario)
    {
        foreach (var path in new[] { AlertmanagerPath, GenericPath })
        {
            using var client = await ClientForAsync(scenario);
            var target = scenario == "key-in-query-string" ? $"{path}?key={Uri.EscapeDataString(_key)}" : path;

            var response = await client.PostRawAsync(target, AlertingTestSupport.AlertmanagerPayload("g", ("f1", "firing", "X", "high", "payment-api")));

            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{scenario} on {path}: got {(int)response.StatusCode}.");
        }

        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.Empty(await db.Incidents.ToListAsync());
        Assert.Empty(await db.AlertGroups.ToListAsync());
    }

    [Theory]
    [InlineData("GET", "/api/incidents")]
    [InlineData("POST", "/api/incidents")]
    [InlineData("GET", "/api/alert-integrations")]
    [InlineData("POST", "/api/alert-integrations")]
    [InlineData("GET", "/api/me")]
    public async Task An_ingestion_key_opens_no_public_api_route(string method, string path)
    {
        using var client = _factory.IngestClient(_key);
        using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = method == "POST" ? new StringContent("{}", System.Text.Encoding.UTF8, "application/json") : null };

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task An_ingestion_key_opens_no_internal_route()
    {
        using var client = _factory.IngestClient(_key);
        client.DefaultRequestHeaders.Add("X-Service-Name", "agent-runtime");

        var response = await client.PostRawAsync("/internal/v1/simulation/evidence", "{}");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_key_sent_to_the_other_formats_route_gets_400()
    {
        using var client = _factory.IngestClient(_key);

        var response = await client.PostRawAsync(GenericPath, """{"alerts":[{"key":"k","status":"firing","title":"t"}]}""");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("/ingest/v1/alerts/alertmanager", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"alerts":"nope"}""")]
    [InlineData("""{"alerts":[{"status":"maybe"}]}""")]
    public async Task Malformed_bodies_get_400_problem_details(string body)
    {
        using var client = _factory.IngestClient(_key);

        var response = await client.PostRawAsync(AlertmanagerPath, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task A_body_over_one_mebibyte_gets_413()
    {
        using var client = _factory.IngestClient(_key);
        var body = "{\"alerts\":[{\"status\":\"firing\",\"labels\":{\"x\":\"" + new string('a', 1024 * 1024) + "\"}}]}";

        var response = await client.PostRawAsync(AlertmanagerPath, body);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task Each_integration_is_rate_limited()
    {
        using var client = _factory.IngestClient(_key);
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
            statuses.Add((await client.PostRawAsync(AlertmanagerPath, "{}")).StatusCode);

        Assert.Equal([HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.TooManyRequests], statuses);
    }

    private async Task<HttpClient> ClientForAsync(string scenario)
    {
        switch (scenario)
        {
            case "cookie-admin":
                return await _factory.SignedInClientAsync(InvestigationApiFactory.AdminA);
            case "agent-service-token":
                return _factory.InternalClient();
        }

        var client = _factory.IngestClient(null);
        var header = scenario switch
        {
            "no-header" or "key-in-query-string" => null,
            "empty-bearer" => new AuthenticationHeaderValue("Bearer", " "),
            "basic-scheme" => new AuthenticationHeaderValue("Basic", _key),
            "wrong-secret" => new AuthenticationHeaderValue("Bearer", _key[..^4] + "AAAA"),
            "unknown-prefix" => new AuthenticationHeaderValue("Bearer", "opsk_zzzzzzzzzz_" + _key.Split('_', 3)[2]),
            "malformed" => new AuthenticationHeaderValue("Bearer", "not-a-key"),
            "inactive" => new AuthenticationHeaderValue("Bearer", _inactiveKey),
            "revoked" => new AuthenticationHeaderValue("Bearer", _revokedKey),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null),
        };
        if (header is not null)
            client.DefaultRequestHeaders.Authorization = header;
        return client;
    }
}
