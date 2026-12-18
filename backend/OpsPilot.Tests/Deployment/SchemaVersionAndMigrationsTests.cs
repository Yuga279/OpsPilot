using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using OpsPilot.Infrastructure;
using OpsPilot.Tests.Support;
using OpsPilot.Worker;

namespace OpsPilot.Tests.Deployment;

public sealed class SchemaVersionAndMigrationsTests : IAsyncLifetime
{
    private PostgresTestDatabase? _database;

    private string ConnectionString => _database!.ConnectionString;

    [Fact]
    public async Task Schema_version_verifier_skips_when_unset_and_rejects_oversized_names()
    {
        await SchemaVersionVerifier.VerifyRequiredVersionAsync("Host=unused.invalid;Database=unused", null);
        await SchemaVersionVerifier.VerifyRequiredVersionAsync("Host=unused.invalid;Database=unused", "   ");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SchemaVersionVerifier.VerifyRequiredVersionAsync(
                "Host=unused.invalid;Database=unused",
                new string('a', 261)));
    }

    [Fact]
    public void Migration_scripts_load_in_deterministic_order()
    {
        var migrations = MigrationProgram.LoadMigrations();

        Assert.Equal(
            [
                "001-platform-core.sql",
                "002-incidents.sql",
                "003-knowledge.sql",
                "004-investigations.sql",
                "005-remediation.sql",
                "006-alerting.sql",
            ],
            migrations.Select(x => x.Id).ToArray());
        Assert.All(migrations, migration => Assert.Equal(64, migration.Checksum.Length));
    }

    [Fact]
    public void Migration_cli_argument_parser_validates_flags()
    {
        var parsed = MigrationProgram.ParseArguments(["--connection", "Host=localhost;Database=opspilot", "--verify"]);
        Assert.Equal("Host=localhost;Database=opspilot", parsed.ConnectionString);
        Assert.True(parsed.VerifyOnly);

        Assert.Throws<ArgumentException>(() => MigrationProgram.ParseArguments(["--unknown"]));
    }

    [PostgresFact]
    public async Task Migrations_apply_verify_and_satisfy_schema_version_verifier_and_outbox_lease_release()
    {
        // Before migrations run, requiring a migration fails clearly instead of with a missing-table error.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SchemaVersionVerifier.VerifyRequiredVersionAsync(ConnectionString, "004-investigations.sql"));

        // --verify fails before anything is applied.
        Assert.Equal(1, await MigrationProgram.RunAsync(["--connection", ConnectionString, "--verify"]));
        Assert.Equal(0, await MigrationProgram.RunAsync(["--connection", ConnectionString]));
        Assert.Equal(0, await MigrationProgram.RunAsync(["--connection", ConnectionString, "--verify"]));
        // Applying a second time is idempotent.
        Assert.Equal(0, await MigrationProgram.RunAsync(["--connection", ConnectionString]));

        await SchemaVersionVerifier.VerifyRequiredVersionAsync(ConnectionString, "004-investigations.sql");
        await SchemaVersionVerifier.VerifyRequiredVersionAsync(ConnectionString, "005-remediation.sql");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SchemaVersionVerifier.VerifyRequiredVersionAsync(ConnectionString, "999-missing.sql"));

        // Graceful-shutdown outbox lease release restores Pending status and the attempt count.
        var outboxId = Guid.NewGuid();
        await using (var connection = await _database!.OpenAsync())
        {
            await using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO messaging.outbox_messages
                    (id, tenant_id, type, payload_json, correlation_id, trace_parent, created_at_utc, available_at_utc, attempts, status)
                VALUES
                    (@id, @tenant_id, 'Diagnostics.Ping', '{}', 'corr', '00-0123456789abcdef0123456789abcdef-0123456789abcdef-01',
                     clock_timestamp(), clock_timestamp(), 0, 0);
                """;
            insert.Parameters.AddWithValue("id", outboxId);
            insert.Parameters.AddWithValue("tenant_id", Guid.NewGuid());
            await insert.ExecuteNonQueryAsync();
        }

        var store = new PostgresOutboxStore(ConnectionString);
        var claimed = Assert.Single(await store.ClaimBatchAsync("worker-shutdown", 1, 5, TimeSpan.FromMinutes(5), CancellationToken.None));
        Assert.Equal(1, claimed.Attempts);

        Assert.True(await store.ReleaseLeaseAsync(claimed, "worker-shutdown", CancellationToken.None));
        // Releasing again fails because the lease is no longer owned.
        Assert.False(await store.ReleaseLeaseAsync(claimed, "worker-shutdown", CancellationToken.None));

        var reclaimed = Assert.Single(await store.ClaimBatchAsync("worker-next", 1, 5, TimeSpan.FromMinutes(5), CancellationToken.None));
        Assert.Equal(outboxId, reclaimed.Id);
        Assert.Equal(1, reclaimed.Attempts);
    }

    [PostgresFact]
    public async Task A_failing_migration_leaves_no_partial_schema_and_no_history_row()
    {
        Assert.Equal(0, await MigrationProgram.RunAsync(["--connection", ConnectionString]));
        var broken = new MigrationProgram.MigrationScript(
            "900-broken.sql",
            "CREATE TABLE public.half_done (id int); SELECT * FROM public.no_such_table;",
            new string('0', 64));

        await Assert.ThrowsAnyAsync<Npgsql.PostgresException>(() =>
            MigrationProgram.ApplyAsync(ConnectionString, broken));

        await using var connection = await _database!.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (to_regclass('public.half_done') IS NULL)
               AND NOT EXISTS (SELECT 1 FROM public.opspilot_schema_migrations WHERE id = '900-broken.sql');
            """;
        Assert.Equal(true, await command.ExecuteScalarAsync());
    }

    /// <summary>
    /// The hand-written scripts and the EF Core model describe the same tables, columns, types and nullability,
    /// so a model change without a script (or the reverse) fails here instead of at runtime.
    /// </summary>
    [PostgresFact]
    public async Task Every_table_and_column_in_the_ef_model_matches_the_schema_scripts()
    {
        Assert.Equal(0, await MigrationProgram.RunAsync(["--connection", ConnectionString]));

        var actual = new Dictionary<(string Schema, string Table, string Column), (string Type, bool Nullable)>();
        await using (var connection = await _database!.OpenAsync())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT c.table_schema, c.table_name, c.column_name,
                       format_type(a.atttypid, a.atttypmod), c.is_nullable = 'YES'
                FROM information_schema.columns c
                JOIN pg_catalog.pg_attribute a
                  ON a.attrelid = format('%I.%I', c.table_schema, c.table_name)::regclass
                 AND a.attname = c.column_name
                WHERE c.table_schema NOT IN ('pg_catalog', 'information_schema');
                """;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                actual[(reader.GetString(0), reader.GetString(1), reader.GetString(2))] = (reader.GetString(3), reader.GetBoolean(4));
        }

        await using var db = _database.Context(null);
        var model = db.GetService<IDesignTimeModel>().Model;
        var problems = new List<string>();
        var modelTables = new HashSet<(string, string)>();
        foreach (var entity in model.GetEntityTypes())
        {
            var table = StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
            modelTables.Add((table.Schema!, table.Name));
            foreach (var property in entity.GetProperties())
            {
                var column = property.GetColumnName(table)!;
                if (column == "xmin")
                    continue; // A system column on every PostgreSQL table, not declared by the scripts.
                if (!actual.TryGetValue((table.Schema!, table.Name, column), out var found))
                {
                    problems.Add($"{table.Schema}.{table.Name}.{column} is in the EF model but not in the scripts.");
                    continue;
                }

                var expectedType = Normalize(property.GetColumnType(table));
                if (expectedType != Normalize(found.Type))
                    problems.Add($"{table.Schema}.{table.Name}.{column}: EF expects {expectedType}, the scripts create {found.Type}.");
                if (property.IsColumnNullable(table) != found.Nullable)
                    problems.Add($"{table.Schema}.{table.Name}.{column}: EF nullable={property.IsColumnNullable(table)}, the scripts nullable={found.Nullable}.");
            }
        }

        foreach (var (schema, tableName, column) in actual.Keys)
        {
            if (schema == "public" && tableName == "opspilot_schema_migrations")
                continue;
            if (!modelTables.Contains((schema, tableName)))
                problems.Add($"{schema}.{tableName} is created by the scripts but not mapped in the EF model.");
            else if (!model.GetEntityTypes().Any(e => e.GetSchema() == schema && e.GetTableName() == tableName
                         && e.GetProperties().Any(p => p.GetColumnName(StoreObjectIdentifier.Table(tableName, schema)) == column)))
                problems.Add($"{schema}.{tableName}.{column} is created by the scripts but not mapped in the EF model.");
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems.Distinct()));
    }

    private static string Normalize(string type) => type.ToLowerInvariant() switch
    {
        "integer" or "int" or "int4" => "integer",
        "bigint" or "int8" => "bigint",
        "boolean" or "bool" => "boolean",
        "timestamp with time zone" or "timestamptz" => "timestamp with time zone",
        "double precision" or "float8" => "double precision",
        var other => other,
    };

    public async Task InitializeAsync() => _database = await PostgresTestDatabase.CreateAsync("migrations");

    public async Task DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }
}
