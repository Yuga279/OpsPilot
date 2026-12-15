extern alias ApiAssembly;

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpsPilot.Tests.Investigations;

namespace OpsPilot.Tests.Contracts;

/// <summary>
/// The contract drift check for the .NET API (ADR 0013). The API generates its OpenAPI documents, and this test
/// fails when a committed snapshot under <c>contracts/</c> differs from what the code produces now.
/// To regenerate after an intended endpoint change, run the tests with <c>OPSPILOT_UPDATE_CONTRACTS=1</c>
/// and commit the changed files.
/// </summary>
public sealed class ContractSnapshotTests
{
    public const string UpdateVariable = "OPSPILOT_UPDATE_CONTRACTS";

    public static TheoryData<string, string> Documents => new()
    {
        { ApiAssembly::OpsPilot.Api.ContractDocuments.Public, "contracts/public/opspilot-api.v1.json" },
        { ApiAssembly::OpsPilot.Api.ContractDocuments.Internal, "contracts/internal/opspilot-api-internal.v1.json" },
    };

    [Theory]
    [MemberData(nameof(Documents))]
    public async Task Committed_snapshot_matches_the_generated_document(string documentName, string snapshotPath)
    {
        await using var factory = new InvestigationApiFactory();
        using var client = factory.CreateClient();
        var response = await client.GetAsync($"/openapi/{documentName}.json");
        response.EnsureSuccessStatusCode();
        var generated = Normalize(await response.Content.ReadAsStringAsync());

        var path = Path.Combine(RepositoryRoot(), snapshotPath);
        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
        {
            await File.WriteAllTextAsync(path, generated);
            return;
        }

        var committed = File.Exists(path) ? await File.ReadAllTextAsync(path) : "";
        Assert.True(
            SnapshotIsCurrent(committed, generated),
            $"{snapshotPath} is stale. Run 'dotnet test --filter ContractSnapshotTests' with {UpdateVariable}=1 and commit the result.");
    }

    [Fact]
    public void A_stale_snapshot_is_detected()
    {
        var generated = Normalize("""{"openapi":"3.1.1","paths":{"/api/incidents":{"get":{}},"/api/me":{"get":{}}}}""");

        Assert.True(SnapshotIsCurrent(generated, generated));
        Assert.True(SnapshotIsCurrent(generated.Replace("\n", "\r\n"), generated));
        Assert.False(SnapshotIsCurrent(Normalize("""{"openapi":"3.1.1","paths":{"/api/me":{"get":{}}}}"""), generated));
        Assert.False(SnapshotIsCurrent(generated.Replace("/api/me", "/api/whoami"), generated));
        Assert.False(SnapshotIsCurrent("", generated));
    }

    /// <summary>Line endings are ignored so a Windows checkout with autocrlf still passes.</summary>
    public static bool SnapshotIsCurrent(string committed, string generated) =>
        string.Equals(committed.Replace("\r\n", "\n"), generated, StringComparison.Ordinal);

    /// <summary>Indented, LF line endings, trailing newline; key order is the generator's, which is stable.</summary>
    public static string Normalize(string json)
    {
        var node = JsonNode.Parse(json) ?? throw new InvalidOperationException("The OpenAPI document is empty.");
        var text = node.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        return text.Replace("\r\n", "\n") + "\n";
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        // global.json marks the repository root; this test folder is also called Contracts on a case-insensitive disk.
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "global.json")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("The repository root (with global.json) was not found.");
    }
}
