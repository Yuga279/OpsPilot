using OpsPilot.Tests.Investigations;

namespace OpsPilot.Tests.Security;

/// <summary>Every API response, including errors and anonymous ones, forbids content-type sniffing (threat model §5).</summary>
public sealed class SecurityHeadersTests
{
    [Theory]
    [InlineData("/health/live")]        // anonymous success
    [InlineData("/api/incidents")]      // authentication required: 401
    [InlineData("/api/does-not-exist")] // unmatched route
    public async Task Every_response_carries_nosniff(string path)
    {
        await using var factory = new InvestigationApiFactory();
        using var client = factory.CreateClient();

        var response = await client.GetAsync(path);

        Assert.True(response.Headers.TryGetValues("X-Content-Type-Options", out var values), $"{path} has no X-Content-Type-Options");
        Assert.Equal("nosniff", Assert.Single(values));
    }
}
