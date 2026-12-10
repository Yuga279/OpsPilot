using Microsoft.AspNetCore.Authorization;
using OpsPilot.Domain.Tenancy;

namespace OpsPilot.Api.Authorization;

public static class AuthorizationPolicies
{
    public const string Viewer = "Viewer";
    public const string Engineer = "Engineer";
    public const string Approver = "Approver";
    public const string Admin = "Admin";

    public static void Configure(AuthorizationOptions options)
    {
        options.FallbackPolicy = new AuthorizationPolicyBuilder()
                                        .RequireAuthenticatedUser()
                                        .Build();
        options.AddPolicy(Viewer, policy => policy.RequireRole(nameof(Role.Viewer), nameof(Role.Engineer), nameof(Role.Approver), nameof(Role.Admin)));
        options.AddPolicy(Engineer, policy => policy.RequireRole(nameof(Role.Engineer), nameof(Role.Approver), nameof(Role.Admin)));
        options.AddPolicy(Approver, policy => policy.RequireRole(nameof(Role.Approver), nameof(Role.Admin)));
        options.AddPolicy(Admin, policy => policy.RequireRole(nameof(Role.Admin)));
    }
}
