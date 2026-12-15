using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpsPilot.Infrastructure;

namespace OpsPilot.Tests;

public sealed class SqlServerHealthCheckTests
{
    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task Missing_connection_string_returns_unhealthy_without_network_access()
    {
        var configuration = new ConfigurationBuilder().Build();
        var check = new SqlServerHealthCheck(configuration);

        var result = await check.CheckHealthAsync(
            new HealthCheckContext(),
            CancellationToken.None);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
    }
}
