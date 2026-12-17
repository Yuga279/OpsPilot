using OpsPilot.Tests.Knowledge;

namespace OpsPilot.Tests.Security;

public sealed class CorsTests : IAsyncLifetime
{
    private readonly KnowledgeApiFactory _factory = new();

    public Task InitializeAsync() => _factory.SeedAsync();

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task A_cross_origin_response_exposes_the_etag_so_the_frontend_can_send_if_match()
    {
        var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health/live");
        request.Headers.Add("Origin", "http://localhost:5173");

        using var response = await client.SendAsync(request);

        Assert.Equal("http://localhost:5173", Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
        var exposed = string.Join(",", response.Headers.GetValues("Access-Control-Expose-Headers"));
        Assert.Contains("ETag", exposed.Split(',', StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);
    }
}
