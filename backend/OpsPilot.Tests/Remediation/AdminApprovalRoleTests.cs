using System.Net;
using System.Net.Http.Json;
using OpsPilot.Tests.Investigations;

namespace OpsPilot.Tests.Remediation;

/// <summary>The role matrix (docs/plans/phase-1.2-platform-core.md): only an Approver approves or rejects; an Admin does not.</summary>
public sealed class AdminApprovalRoleTests : IAsyncLifetime
{
    private readonly InvestigationApiFactory _factory = new();

    public Task InitializeAsync() => _factory.SeedAsync();

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task An_admin_cannot_decide_an_approval_or_read_the_approvals_inbox()
    {
        var admin = await _factory.SignedInClientAsync(InvestigationApiFactory.AdminA);

        var decision = new HttpRequestMessage(HttpMethod.Post, $"/api/approvals/{Guid.NewGuid()}/decision")
        {
            Content = JsonContent.Create(new { decision = "Approve", actionHash = new string('a', 64) }),
        };
        decision.Headers.Add("Idempotency-Key", "admin-decision");
        var decided = await admin.SendAsync(decision);
        var inbox = await admin.GetAsync("/api/approvals");

        Assert.Equal(HttpStatusCode.Forbidden, decided.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, inbox.StatusCode);
    }

    [Fact]
    public async Task An_approver_reaches_the_approvals_inbox()
    {
        var approver = await _factory.SignedInClientAsync(InvestigationApiFactory.ApproverA);

        var inbox = await approver.GetAsync("/api/approvals");

        Assert.Equal(HttpStatusCode.OK, inbox.StatusCode);
    }
}
