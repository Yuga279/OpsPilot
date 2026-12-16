using System.Security.Cryptography;
using System.Text;
using Npgsql;

return await MigrationProgram.RunAsync(args);

internal static class MigrationProgram
{
    // Read by SchemaVersionVerifier at API and worker startup; keep the two names in step.
    private const string HistoryTable = "public.opspilot_schema_migrations";

    // Any fixed 64-bit key: serialises concurrent runs of this tool against one database.
    private const long MigrationLockKey = 0x4F70_7350_696C_6F74; // "OpsPilot"

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            var command = ParseArguments(args);
            await using var connection = new NpgsqlConnection(command.ConnectionString);
            await connection.OpenAsync();
            await AcquireMigrationLockAsync(connection);
            await EnsureHistoryTableAsync(connection);

            var migrations = LoadMigrations();
            var applied = await GetAppliedMigrationsAsync(connection);
            if (command.VerifyOnly)
            {
                Verify(migrations, applied);
                Console.WriteLine($"Verified {migrations.Count} schema migration(s).");
                return 0;
            }

            foreach (var migration in migrations)
            {
                if (applied.TryGetValue(migration.Id, out var recordedChecksum))
                {
                    if (!string.Equals(recordedChecksum, migration.Checksum, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"Migration '{migration.Id}' was changed after it was applied. Add a new migration instead.");
                    Console.WriteLine($"Already applied: {migration.Id}");
                    continue;
                }

                await ApplyMigrationAsync(connection, migration);
                Console.WriteLine($"Applied: {migration.Id}");
            }

            if (command.SeedPath is not null)
            {
                // Development data only; the script is idempotent and is not recorded as a migration.
                await using var seedCommand = connection.CreateCommand();
                seedCommand.CommandText = await File.ReadAllTextAsync(command.SeedPath, Encoding.UTF8);
                await seedCommand.ExecuteNonQueryAsync();
                Console.WriteLine($"Seeded: {Path.GetFileName(command.SeedPath)}");
            }

            return 0;
        }
        catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException or ArgumentException or IOException)
        {
            Console.Error.WriteLine($"Migration failed: {exception.Message}");
            return 1;
        }
    }

    internal static MigrationCommand ParseArguments(string[] args)
    {
        string? connectionString = null;
        string? seedPath = null;
        var verifyOnly = false;
        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--connection" when index + 1 < args.Length:
                    connectionString = args[++index];
                    break;
                case "--verify":
                    verifyOnly = true;
                    break;
                case "--seed" when index + 1 < args.Length:
                    seedPath = args[++index];
                    break;
                default:
                    throw new ArgumentException("Usage: OpsPilot.Migrations --connection <PostgreSQL connection string> [--verify | --seed <SQL file>].");
            }
        }

        if (verifyOnly && seedPath is not null)
            throw new ArgumentException("--verify and --seed cannot be combined.");
        if (seedPath is not null && !File.Exists(seedPath))
            throw new ArgumentException($"Seed script '{seedPath}' was not found.");

        connectionString ??= Environment.GetEnvironmentVariable("ConnectionStrings__Default");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("A PostgreSQL connection string is required. Pass --connection or set ConnectionStrings__Default.");
        return new MigrationCommand(OpsPilot.Migrations.PostgresConnectionString.Normalize(connectionString), verifyOnly, seedPath);
    }

    internal static IReadOnlyList<MigrationScript> LoadMigrations()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "sql");
        if (!Directory.Exists(directory))
            throw new InvalidOperationException("Migration scripts were not included in this release artifact.");

        var migrations = Directory.EnumerateFiles(directory, "*.sql", SearchOption.TopDirectoryOnly)
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .Select(path =>
            {
                var sql = File.ReadAllText(path, Encoding.UTF8);
                return new MigrationScript(Path.GetFileName(path), sql, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql))));
            })
            .ToList();

        if (migrations.Count == 0)
            throw new InvalidOperationException("No schema migration scripts were found in the release artifact.");
        return migrations;
    }

    /// <summary>Applies one script with its history row, exactly as a run does. For tests.</summary>
    internal static async Task ApplyAsync(string connectionString, MigrationScript migration)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await AcquireMigrationLockAsync(connection);
        await EnsureHistoryTableAsync(connection);
        await ApplyMigrationAsync(connection, migration);
    }

    private static async Task AcquireMigrationLockAsync(NpgsqlConnection connection)
    {
        // A session-level lock, released when the connection closes.
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT pg_advisory_lock(@key);";
        command.Parameters.AddWithValue("key", MigrationLockKey);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task EnsureHistoryTableAsync(NpgsqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {HistoryTable} (
                id varchar(260) NOT NULL,
                checksum character(64) NOT NULL,
                applied_at_utc timestamptz NOT NULL,
                CONSTRAINT pk_opspilot_schema_migrations PRIMARY KEY (id)
            );
            """;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Dictionary<string, string>> GetAppliedMigrationsAsync(NpgsqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT id, checksum FROM {HistoryTable};";
        await using var reader = await command.ExecuteReaderAsync();
        var applied = new Dictionary<string, string>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
            applied.Add(reader.GetString(0), reader.GetString(1));
        return applied;
    }

    private static void Verify(IReadOnlyList<MigrationScript> migrations, IReadOnlyDictionary<string, string> applied)
    {
        foreach (var migration in migrations)
        {
            if (!applied.TryGetValue(migration.Id, out var checksum))
                throw new InvalidOperationException($"Migration '{migration.Id}' has not been applied.");
            if (!string.Equals(checksum, migration.Checksum, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Migration '{migration.Id}' checksum does not match this release artifact.");
        }
    }

    private static async Task ApplyMigrationAsync(NpgsqlConnection connection, MigrationScript migration)
    {
        // PostgreSQL DDL is transactional: a failing script leaves no partial schema and no history row.
        await using var transaction = await connection.BeginTransactionAsync();
        try
        {
            await using (var scriptCommand = connection.CreateCommand())
            {
                scriptCommand.Transaction = transaction;
                scriptCommand.CommandText = migration.Sql;
                await scriptCommand.ExecuteNonQueryAsync();
            }

            await using (var historyCommand = connection.CreateCommand())
            {
                historyCommand.Transaction = transaction;
                historyCommand.CommandText = $"INSERT INTO {HistoryTable} (id, checksum, applied_at_utc) VALUES (@id, @checksum, now());";
                historyCommand.Parameters.AddWithValue("id", migration.Id);
                historyCommand.Parameters.AddWithValue("checksum", migration.Checksum);
                await historyCommand.ExecuteNonQueryAsync();
            }

            await transaction.CommitAsync();
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    internal sealed record MigrationCommand(string ConnectionString, bool VerifyOnly, string? SeedPath = null);
    internal sealed record MigrationScript(string Id, string Sql, string Checksum);
}
