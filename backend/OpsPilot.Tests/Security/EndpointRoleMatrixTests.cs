using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using OpsPilot.Tests.Investigations;

namespace OpsPilot.Tests.Security;

/// <summary>
/// Calls every public API endpoint with every role and compares the outcome with an explicit table that mirrors the
/// role matrix (docs/plans/phase-1.2-platform-core.md). A new endpoint that is not in the table fails
/// <see cref="Every_public_endpoint_is_in_the_expected_table"/>, so each new endpoint must declare its roles.
/// </summary>
public sealed partial class EndpointRoleMatrixTests : IAsyncLifetime
{
    public const string Anonymous = nameof(Anonymous);

    // Who may call an endpoint. "Allowed" means the response is neither 401 nor 403 (400 and 404 are fine here).
    private static readonly string[] Everyone = [Anonymous, "Viewer", "Engineer", "Approver", "Admin"];
    private static readonly string[] Authenticated = ["Viewer", "Engineer", "Approver", "Admin"];
    private static readonly string[] EngineerUp = ["Engineer", "Approver", "Admin"];
    private static readonly string[] ApproverOnly = ["Approver"]; // ADR 0012: an Admin does not approve.
    private static readonly string[] AdminOnly = ["Admin"];

    private static readonly Dictionary<string, string[]> Expected = new(StringComparer.Ordinal)
    {
        // Sign-in and session.
        ["GET api/auth/sign-in"] = Everyone,
        ["POST api/dev/sign-in"] = Everyone,
        ["POST api/auth/sign-out"] = Authenticated,
        ["GET api/auth/antiforgery"] = Authenticated,
        ["GET api/me"] = Authenticated,

        // Read incidents, knowledge, investigations, evidence, hypotheses and reports: Viewer and up.
        ["GET api/incidents"] = Authenticated,
        ["GET api/incidents/{guid}"] = Authenticated,
        ["GET api/incidents/{guid}/events"] = Authenticated,
        ["GET api/incidents/{guid}/alerts"] = Authenticated,
        ["GET api/incidents/{guid}/investigations"] = Authenticated,
        ["GET api/incidents/{guid}/evidence"] = Authenticated,
        ["GET api/incidents/{guid}/hypotheses"] = Authenticated,
        ["GET api/incidents/{guid}/remediation"] = Authenticated,
        ["GET api/incidents/{guid}/report"] = Authenticated,
        ["GET api/tasks/{guid}"] = Authenticated,
        ["GET api/tasks/{guid}/events"] = Authenticated,
        ["GET api/tasks/{guid}/events/list"] = Authenticated,
        ["GET api/actions/{guid}"] = Authenticated,
        ["GET api/approvals/{guid}"] = Authenticated,
        ["GET api/dashboard/summary"] = Authenticated,
        ["GET api/services"] = Authenticated,
        ["GET api/users"] = Authenticated,
        ["GET api/knowledge/documents"] = Authenticated,
        ["GET api/knowledge/documents/{guid}"] = Authenticated,
        ["POST api/knowledge/search"] = Authenticated,

        // Create and update incidents, upload documents, investigations, remediation requests, audit history.
        ["POST api/incidents"] = EngineerUp,
        ["PATCH api/incidents/{guid}"] = EngineerUp,
        ["POST api/incidents/{guid}/investigations"] = EngineerUp,
        ["POST api/incidents/{guid}/remediation"] = EngineerUp,
        ["GET api/incidents/{guid}/audit"] = EngineerUp,
        ["POST api/tasks/{guid}/cancel"] = EngineerUp,
        ["POST api/knowledge/documents"] = EngineerUp,
        ["POST api/diagnostics/ping"] = EngineerUp,

        // Approve or reject remediation: Approver only.
        ["GET api/approvals"] = ApproverOnly,
        ["POST api/approvals/{guid}/decision"] = ApproverOnly,

        // Users and roles, delete and re-index documents, simulation reset: Admin only.
        ["POST api/users"] = AdminOnly,
        ["PATCH api/users/{guid}"] = AdminOnly,
        ["DELETE api/knowledge/documents/{guid}"] = AdminOnly,
        ["POST api/knowledge/documents/{guid}/reindex"] = AdminOnly,
        ["POST api/knowledge/reindex"] = AdminOnly,
        ["POST api/dev/simulation/reset"] = AdminOnly,
        // Alert integrations (ADR 0035).
        ["GET api/alert-integrations"] = AdminOnly,
        ["POST api/alert-integrations"] = AdminOnly,
        ["PATCH api/alert-integrations/{guid}"] = AdminOnly,
        ["POST api/alert-integrations/{guid}/rotate"] = AdminOnly,
        ["DELETE api/alert-integrations/{guid}"] = AdminOnly,
    };

    private static readonly Dictionary<string, Guid> RoleUsers = new(StringComparer.Ordinal)
    {
        ["Viewer"] = InvestigationApiFactory.ViewerA,
        ["Engineer"] = InvestigationApiFactory.EngineerA,
        ["Approver"] = InvestigationApiFactory.ApproverA,
        ["Admin"] = InvestigationApiFactory.AdminA,
    };

    private readonly InvestigationApiFactory _factory = new();

    public Task InitializeAsync() => _factory.SeedAsync();

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    public static TheoryData<string> Endpoints() => new(Expected.Keys.Order(StringComparer.Ordinal));

    [Fact]
    public void Every_public_endpoint_is_in_the_expected_table()
    {
        var discovered = DiscoverPublicEndpoints(_factory.Services).Select(x => x.Key).ToHashSet(StringComparer.Ordinal);

        var undeclared = discovered.Except(Expected.Keys).Order(StringComparer.Ordinal).ToList();
        var stale = Expected.Keys.Except(discovered).Order(StringComparer.Ordinal).ToList();

        Assert.True(undeclared.Count == 0,
            $"New endpoint(s) must declare their roles in {nameof(EndpointRoleMatrixTests)}.{nameof(Expected)}: {string.Join("; ", undeclared)}");
        Assert.True(stale.Count == 0, $"The table lists endpoint(s) that no longer exist: {string.Join("; ", stale)}");
    }

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task Each_role_gets_the_response_the_role_matrix_expects(string endpoint)
    {
        var (method, path) = Split(endpoint);
        var allowed = Expected[endpoint];

        foreach (var role in Everyone)
        {
            // A fresh client per call: sign-out and the rate limiters must not leak between roles.
            using var client = role == Anonymous ? _factory.CreateClient() : await _factory.SignedInClientAsync(RoleUsers[role]);
            var status = await SendAsync(client, method, path);

            var denied = status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
            var expectedDenied = !allowed.Contains(role);
            Assert.True(denied == expectedDenied,
                $"{endpoint} as {role}: got {(int)status} {status}, expected {(expectedDenied ? "401/403" : "not 401/403")}.");
            if (expectedDenied)
            {
                var expectedStatus = role == Anonymous ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden;
                Assert.True(status == expectedStatus, $"{endpoint} as {role}: got {(int)status} {status}, expected {(int)expectedStatus}.");
            }
        }
    }

    /// <summary>
    /// The public API surface: controller endpoints outside /internal, /ingest, health, metrics and OpenAPI. /ingest takes
    /// ingestion keys, not roles; AlertIngestionAuthTests covers it.
    /// </summary>
    public static IReadOnlyList<(string Key, string Method, string Path)> DiscoverPublicEndpoints(IServiceProvider services)
    {
        var result = new List<(string, string, string)>();
        foreach (var endpoint in services.GetServices<EndpointDataSource>().SelectMany(x => x.Endpoints).OfType<RouteEndpoint>())
        {
            var template = endpoint.RoutePattern.RawText!.Trim('/');
            if (IsExcluded(template))
                continue;
            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [];
            Assert.True(methods.Count > 0, $"Endpoint '{template}' declares no HTTP method.");
            foreach (var method in methods)
            {
                var normalized = ParameterRegex().Replace(template, "{guid}");
                Assert.DoesNotContain("{", normalized.Replace("{guid}", string.Empty));
                result.Add(($"{method} {normalized}", method, normalized));
            }
        }
        return result;
    }

    private static bool IsExcluded(string template) =>
        template.StartsWith("internal/", StringComparison.OrdinalIgnoreCase)
        || template.StartsWith("ingest/", StringComparison.OrdinalIgnoreCase)
        || template.StartsWith("health", StringComparison.OrdinalIgnoreCase)
        || template.StartsWith("metrics", StringComparison.OrdinalIgnoreCase)
        || template.Contains("openapi", StringComparison.OrdinalIgnoreCase);

    private static (string Method, string Path) Split(string endpoint)
    {
        var parts = endpoint.Split(' ', 2);
        return (parts[0], parts[1]);
    }

    private static async Task<HttpStatusCode> SendAsync(HttpClient client, string method, string template)
    {
        var path = "/" + template.Replace("{guid}", Guid.NewGuid().ToString());
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method is "POST" or "PATCH")
        {
            // [Consumes("multipart/form-data")] picks a 415 endpoint for any other type, which skips the role policy.
            request.Content = template == "api/knowledge/documents" ? new MultipartFormDataContent() : JsonContent.Create(new { });
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        }
        if (method == "PATCH")
            request.Headers.Add("If-Match", "\"x\"");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        // Headers only: a stream endpoint must not keep the call open.
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        return response.StatusCode;
    }

    [GeneratedRegex(@"\{\w+:guid\}")]
    private static partial Regex ParameterRegex();
}
