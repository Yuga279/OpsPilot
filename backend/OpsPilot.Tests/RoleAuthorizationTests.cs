using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using OpsPilot.Api.Authorization;
using OpsPilot.Domain.Tenancy;

namespace OpsPilot.Tests;

public sealed class RoleAuthorizationTests
{
    [Theory]
    [InlineData(nameof(Role.Viewer), AuthorizationPolicies.Viewer, true)]
    [InlineData(nameof(Role.Viewer), AuthorizationPolicies.Engineer, false)]
    [InlineData(nameof(Role.Viewer), AuthorizationPolicies.Approver, false)]
    [InlineData(nameof(Role.Viewer), AuthorizationPolicies.Admin, false)]
    [InlineData(nameof(Role.Engineer), AuthorizationPolicies.Viewer, true)]
    [InlineData(nameof(Role.Engineer), AuthorizationPolicies.Engineer, true)]
    [InlineData(nameof(Role.Engineer), AuthorizationPolicies.Approver, false)]
    [InlineData(nameof(Role.Engineer), AuthorizationPolicies.Admin, false)]
    [InlineData(nameof(Role.Approver), AuthorizationPolicies.Viewer, true)]
    [InlineData(nameof(Role.Approver), AuthorizationPolicies.Engineer, true)]
    [InlineData(nameof(Role.Approver), AuthorizationPolicies.Approver, true)]
    [InlineData(nameof(Role.Approver), AuthorizationPolicies.Admin, false)]
    [InlineData(nameof(Role.Admin), AuthorizationPolicies.Viewer, true)]
    [InlineData(nameof(Role.Admin), AuthorizationPolicies.Engineer, true)]
    [InlineData(nameof(Role.Admin), AuthorizationPolicies.Approver, false)]
    [InlineData(nameof(Role.Admin), AuthorizationPolicies.Admin, true)]
    public async Task Role_policy_matches_the_platform_matrix(string role, string policy, bool expected)
    {
        using var services = new ServiceCollection()
                        .AddLogging()
                        .AddAuthorization(AuthorizationPolicies.Configure)
                        .BuildServiceProvider();
        var authorization = services.GetRequiredService<IAuthorizationService>();
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Role, role)],
            authenticationType: "test"));

        var result = await authorization.AuthorizeAsync(principal, policy);

        Assert.Equal(expected, result.Succeeded);
    }
}
