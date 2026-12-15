using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpsPilot.Infrastructure.Persistence;
using OpsPilot.Tests.Investigations;

namespace OpsPilot.Tests.Reliability;

/// <summary>SQL Server unavailable (ADR 0015): the connection settings point at a host that does not answer.</summary>
[Trait("Category", "FailureInjection")]
public sealed class SqlOutageTests
{
    private const string Unreachable = "Server=127.0.0.1,1;Database=OpsPilot;User Id=sa;Password=Never_Disclosed!42;Connect Timeout=2;Encrypt=False";

    private static InvestigationApiFactory Factory() => new()
    {
        ExtraSettings = { ["ConnectionStrings:Default"] = Unreachable },
    };

    [Fact]
    public async Task Readiness_is_503_when_sql_is_unreachable_and_discloses_no_connection_details()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();

        var live = await client.GetAsync("/health/live");
        var ready = await client.GetAsync("/health/ready");
        var body = await ready.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.DoesNotContain("Never_Disclosed", body);
        Assert.DoesNotContain("127.0.0.1", body);
    }

    [Fact]
    public async Task A_request_that_needs_the_database_fails_as_problem_details_without_leaking_the_connection()
    {
        await using var factory = Factory();
        await factory.SeedAsync();
        using var viewer = await factory.SignedInClientAsync(InvestigationApiFactory.ViewerA);

        // From here the database is gone: every context now points at the unreachable server.
        await using var down = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            var options = new DbContextOptionsBuilder<OpsPilotDbContext>().UseSqlServer(Unreachable).Options;
            services.RemoveAll<DbContextOptions<OpsPilotDbContext>>();
            services.AddScoped(_ => options);
        }));
        using var client = down.CreateClient();
        var response = await client.PostAsJsonAsync("/api/dev/sign-in", new { userId = InvestigationApiFactory.ViewerA });
        var body = await response.Content.ReadAsStringAsync();

        Assert.True((int)response.StatusCode >= 500, $"Expected a server error, got {(int)response.StatusCode}.");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.DoesNotContain("Never_Disclosed", body);
        Assert.DoesNotContain("127.0.0.1", body);
    }
}
