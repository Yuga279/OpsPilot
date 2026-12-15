using System.Data;
using Microsoft.Data.SqlClient;
using OpsPilot.Infrastructure;
using OpsPilot.Worker;

namespace OpsPilot.Tests.Deployment;

public sealed class SchemaVersionAndMigrationsTests : IAsyncLifetime
{
    private readonly string? _baseConnectionString = Environment.GetEnvironmentVariable("OPSPILOT_TEST_SQL_CONNECTION");
    private string? _databaseName;
    private string? _connectionString;

    [Fact]
    public async Task Schema_version_verifier_skips_when_unset_and_rejects_oversized_names()
    {
        await SchemaVersionVerifier.VerifyRequiredVersionAsync("Server=unused.invalid;Database=unused", null);
        await SchemaVersionVerifier.VerifyRequiredVersionAsync("Server=unused.invalid;Database=unused", "   ");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SchemaVersionVerifier.VerifyRequiredVersionAsync(
                "Server=unused.invalid;Database=unused",
                new string('a', 261)));
    }

    [Fact]
    public void Migration_scripts_load_in_deterministic_order_without_go_batches()
    {
        var migrations = MigrationProgram.LoadMigrations();

        Assert.Equal(
            [
                "001-platform-core.sql",
                "002-incidents.sql",
                "002-knowledge.sql",
                "003-investigations.sql",
                "004-remediation.sql",
                "005-tenant-scoped-keys.sql",
            ],
            migrations.Select(x => x.Id).ToArray());
        Assert.All(migrations, migration => Assert.Equal(64, migration.Checksum.Length));
    }

    [Fact]
    public void Migration_cli_argument_parser_validates_flags()
    {
        var parsed = MigrationProgram.ParseArguments(["--connection", "Server=.;Database=OpsPilot", "--verify"]);
        Assert.Equal("Server=.;Database=OpsPilot", parsed.ConnectionString);
        Assert.True(parsed.VerifyOnly);

        Assert.Throws<ArgumentException>(() => MigrationProgram.ParseArguments(["--unknown"]));
    }

    [SqlServerFact]
    public async Task Migrations_apply_verify_and_satisfy_schema_version_verifier_and_outbox_lease_release()
    {
        // Before migrations run, requiring 003-investigations.sql fails clearly.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SchemaVersionVerifier.VerifyRequiredVersionAsync(_connectionString!, "003-investigations.sql"));

        Assert.Equal(0, await MigrationProgram.RunAsync(["--connection", _connectionString!]));
        Assert.Equal(0, await MigrationProgram.RunAsync(["--connection", _connectionString!, "--verify"]));
        // Applying a second time is idempotent.
        Assert.Equal(0, await MigrationProgram.RunAsync(["--connection", _connectionString!]));

        await SchemaVersionVerifier.VerifyRequiredVersionAsync(_connectionString!, "003-investigations.sql");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SchemaVersionVerifier.VerifyRequiredVersionAsync(_connectionString!, "999-missing.sql"));

        // Verify graceful-shutdown outbox lease release restores Pending status and Attempts count.
        var outboxId = Guid.NewGuid();
        await using (var connection = new SqlConnection(_connectionString!))
        {
            await connection.OpenAsync();
            await using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO messaging.OutboxMessages
                    (Id, TenantId, Type, PayloadJson, CorrelationId, TraceParent, CreatedAtUtc, AvailableAtUtc, Attempts, Status)
                VALUES
                    (@Id, @TenantId, N'Diagnostics.Ping', N'{}', N'corr', N'00-0123456789abcdef0123456789abcdef-0123456789abcdef-01', SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 0);
                """;
            insert.Parameters.Add("@Id", SqlDbType.UniqueIdentifier).Value = outboxId;
            insert.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = Guid.NewGuid();
            await insert.ExecuteNonQueryAsync();
        }

        var store = new SqlOutboxStore(_connectionString!);
        var claimed = Assert.Single(await store.ClaimBatchAsync("worker-shutdown", 1, 5, TimeSpan.FromMinutes(5), CancellationToken.None));
        Assert.Equal(1, claimed.Attempts);

        Assert.True(await store.ReleaseLeaseAsync(claimed, "worker-shutdown", CancellationToken.None));
        // Releasing again fails because the lease is no longer owned.
        Assert.False(await store.ReleaseLeaseAsync(claimed, "worker-shutdown", CancellationToken.None));

        var reclaimed = Assert.Single(await store.ClaimBatchAsync("worker-next", 1, 5, TimeSpan.FromMinutes(5), CancellationToken.None));
        Assert.Equal(outboxId, reclaimed.Id);
        Assert.Equal(1, reclaimed.Attempts);
    }

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(_baseConnectionString))
            return;

        _databaseName = $"OpsPilotMigrationsTest_{Guid.NewGuid():N}";
        await using (var master = new SqlConnection(_baseConnectionString))
        {
            await master.OpenAsync();
            await using var create = master.CreateCommand();
            create.CommandText = $"CREATE DATABASE [{_databaseName}];";
            await create.ExecuteNonQueryAsync();
        }

        var builder = new SqlConnectionStringBuilder(_baseConnectionString)
        {
            InitialCatalog = _databaseName,
        };
        _connectionString = builder.ConnectionString;
    }

    public async Task DisposeAsync()
    {
        if (string.IsNullOrWhiteSpace(_baseConnectionString) || string.IsNullOrWhiteSpace(_databaseName))
            return;

        await using var master = new SqlConnection(_baseConnectionString);
        await master.OpenAsync();
        await using var drop = master.CreateCommand();
        drop.CommandText = $"""
            ALTER DATABASE [{_databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
            DROP DATABASE [{_databaseName}];
            """;
        await drop.ExecuteNonQueryAsync();
    }
}
