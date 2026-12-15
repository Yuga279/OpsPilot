using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpsPilot.Domain.Investigations;
using OpsPilot.Tests.Investigations;

namespace OpsPilot.Tests.Security;

/// <summary>
/// Every <c>/internal/v1</c> route, found through the endpoint data source, refuses a missing token, a wrong token,
/// another service's token, a wrong or missing caller name, and a signed-in user's cookie. Nothing may change.
/// </summary>
public sealed class InternalAuthTests : IAsyncLifetime
{
    private const string WorkerToRag = "worker-to-rag-token-value";
    private const string ApiToRag = "api-to-rag-token-value";
    private const string WorkerToAgent = "worker-to-agent-token-value";

    private readonly InvestigationApiFactory _factory = new()
    {
        ExtraSettings = new()
        {
            ["ServiceTokens:DotNetWorkerToRag"] = WorkerToRag,
            ["ServiceTokens:DotNetApiToRag"] = ApiToRag,
            ["ServiceTokens:DotNetWorkerToAgent"] = WorkerToAgent,
        },
    };

    private Guid _taskId;

    public async Task InitializeAsync()
    {
        await _factory.SeedAsync();
        var incident = await _factory.SeedIncidentAsync();
        _taskId = await _factory.SeedTaskAsync(incident, InvestigationTaskStatus.Running);
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    private IReadOnlyList<(string Method, string Template)> InternalEndpoints() =>
        _factory.Services.GetServices<EndpointDataSource>().SelectMany(x => x.Endpoints).OfType<RouteEndpoint>()
            .Where(x => x.RoutePattern.RawText!.Trim('/').StartsWith("internal/", StringComparison.OrdinalIgnoreCase))
            .SelectMany(x => (x.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? []).Select(m => (m, x.RoutePattern.RawText!.Trim('/'))))
            .ToList();

    private string PathFor(string template) =>
        "/" + System.Text.RegularExpressions.Regex.Replace(template, @"\{\w+:guid\}", _taskId.ToString());

    [Fact]
    public void The_internal_surface_is_the_expected_set_so_a_new_route_gets_reviewed()
    {
        var found = InternalEndpoints().Select(x => $"{x.Method} {x.Template}").Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(
        [
            "POST internal/v1/simulation/evidence",
            "POST internal/v1/tasks/{taskId:guid}/events",
            "POST internal/v1/tasks/{taskId:guid}/result",
        ], found);
    }

    public static TheoryData<string> Scenarios() => new(
        "no-token", "empty-token", "wrong-token", "token-prefix", "token-with-suffix",
        "worker-to-rag-token", "api-to-rag-token", "worker-to-agent-token",
        "valid-token-as-dotnet-worker", "valid-token-as-rag-service", "valid-token-without-service-name",
        "valid-token-with-basic-scheme", "valid-token-in-query-string",
        "cookie-viewer", "cookie-engineer", "cookie-approver", "cookie-admin");

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task Every_internal_route_refuses_the_credential(string scenario)
    {
        var endpoints = InternalEndpoints();
        Assert.NotEmpty(endpoints);

        foreach (var (method, template) in endpoints)
        {
            var client = await ClientForAsync(scenario);
            var path = PathFor(template);
            if (scenario == "valid-token-in-query-string")
                path += $"?access_token={InvestigationApiFactory.AgentToken}&token={InvestigationApiFactory.AgentToken}";

            var response = await SendAsync(client, method, path);

            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized,
                $"{method} {template} with '{scenario}': got {(int)response.StatusCode}, expected 401.");
        }

        // A refused call changes nothing.
        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        var task = await db.InvestigationTasks.SingleAsync();
        Assert.Equal(InvestigationTaskStatus.Running, task.Status);
        Assert.Empty(await db.InvestigationEvents.ToListAsync());
        Assert.Empty(await db.IncidentEvidenceItems.ToListAsync());
        Assert.DoesNotContain(await db.AuditEvents.ToListAsync(), x => x.Action.StartsWith("investigation.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_valid_credential_is_accepted_on_every_internal_route_as_a_control()
    {
        foreach (var (method, template) in InternalEndpoints())
        {
            var client = _factory.InternalClient();

            var response = await SendAsync(client, method, PathFor(template));

            Assert.NotEqual(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode);
        }
    }

    [Fact]
    public async Task The_result_route_does_not_finish_a_task_for_a_user_cookie_or_a_wrong_token()
    {
        var body = new { outcome = "Failed", error_code = "internal_error", error_message = "injected" };
        var path = $"/internal/v1/tasks/{_taskId}/result";

        var byCookie = await InvestigationApiFactory.PostInternalAsync(await ClientForAsync("cookie-admin"), path, body);
        var byWrongToken = await InvestigationApiFactory.PostInternalAsync(_factory.InternalClient(token: "wrong"), path, body);
        var byOtherService = await InvestigationApiFactory.PostInternalAsync(_factory.InternalClient(token: WorkerToAgent), path, body);

        Assert.Equal(HttpStatusCode.Unauthorized, byCookie.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, byWrongToken.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, byOtherService.StatusCode);
        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.Equal(InvestigationTaskStatus.Running, (await db.InvestigationTasks.SingleAsync()).Status);
    }

    private async Task<HttpClient> ClientForAsync(string scenario)
    {
        switch (scenario)
        {
            case "no-token": return _factory.InternalClient(token: null);
            case "empty-token": return _factory.InternalClient(token: "");
            case "wrong-token": return _factory.InternalClient(token: "not-the-token");
            case "token-prefix": return _factory.InternalClient(token: InvestigationApiFactory.AgentToken[..^1]);
            case "token-with-suffix": return _factory.InternalClient(token: InvestigationApiFactory.AgentToken + "x");
            case "worker-to-rag-token": return _factory.InternalClient(token: WorkerToRag);
            case "api-to-rag-token": return _factory.InternalClient(token: ApiToRag);
            case "worker-to-agent-token": return _factory.InternalClient(token: WorkerToAgent);
            case "valid-token-as-dotnet-worker": return _factory.InternalClient(serviceName: "dotnet-worker");
            case "valid-token-as-rag-service": return _factory.InternalClient(serviceName: "rag-service");
            case "valid-token-without-service-name":
            {
                var client = _factory.InternalClient();
                client.DefaultRequestHeaders.Remove("X-Service-Name");
                return client;
            }
            case "valid-token-with-basic-scheme":
            {
                var client = _factory.InternalClient(token: null);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", InvestigationApiFactory.AgentToken);
                return client;
            }
            case "valid-token-in-query-string": return _factory.InternalClient(token: null);
        }

        var user = scenario switch
        {
            "cookie-viewer" => InvestigationApiFactory.ViewerA,
            "cookie-engineer" => InvestigationApiFactory.EngineerA,
            "cookie-approver" => InvestigationApiFactory.ApproverA,
            "cookie-admin" => InvestigationApiFactory.AdminA,
            _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null),
        };
        // A signed-in user who also sends every context header the runtime would.
        var signedIn = await _factory.SignedInClientAsync(user);
        signedIn.DefaultRequestHeaders.Add("X-Service-Name", "agent-runtime");
        signedIn.DefaultRequestHeaders.Add("X-Tenant-Id", InvestigationApiFactory.TenantA.ToString());
        signedIn.DefaultRequestHeaders.Add("X-Correlation-Id", "corr-test");
        signedIn.DefaultRequestHeaders.Add("X-Request-Id", Guid.NewGuid().ToString());
        return signedIn;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpClient client, string method, string path)
    {
        var body = path.EndsWith("/events", StringComparison.Ordinal) || path.Contains("/events?", StringComparison.Ordinal)
            ? new { sequence = 1, type = "StepStarted", step = "TRIAGE" }
            : path.Contains("/result", StringComparison.Ordinal)
                ? (object)new { outcome = "Failed", error_code = "internal_error", error_message = "x" }
                : new { service = "payment-api", operation = "DbPool", window_minutes = 60 };
        using var request = new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        request.Headers.Add("X-Task-Id", _taskId.ToString());
        return await client.SendAsync(request);
    }
}
