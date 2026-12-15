using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;

return await MigrationProgram.RunAsync(args);

internal static class MigrationProgram
{
    private const string HistoryTable = "dbo.OpsPilotSchemaMigrations";

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            var command = ParseArguments(args);
            await using var connection = new SqlConnection(command.ConnectionString);
            await connection.OpenAsync();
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

            return 0;
        }
        catch (Exception exception) when (exception is SqlException or InvalidOperationException or ArgumentException)
        {
            Console.Error.WriteLine($"Migration failed: {exception.Message}");
            return 1;
        }
    }

    internal static MigrationCommand ParseArguments(string[] args)
    {
        string? connectionString = null;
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
                default:
                    throw new ArgumentException("Usage: OpsPilot.Migrations --connection <SQL Server connection string> [--verify].");
            }
        }

        connectionString ??= Environment.GetEnvironmentVariable("ConnectionStrings__Default");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("A SQL Server connection string is required. Pass --connection or set ConnectionStrings__Default.");
        return new MigrationCommand(connectionString, verifyOnly);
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
                if (sql.Split('\n').Any(line => string.Equals(line.Trim(), "GO", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException($"Migration '{Path.GetFileName(path)}' contains a GO batch separator, which release migrations do not support.");
                return new MigrationScript(Path.GetFileName(path), sql, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql))));
            })
            .ToList();

        if (migrations.Count == 0)
            throw new InvalidOperationException("No schema migration scripts were found in the release artifact.");
        return migrations;
    }

    private static async Task EnsureHistoryTableAsync(SqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            IF OBJECT_ID(N'{HistoryTable}', N'U') IS NULL
            CREATE TABLE {HistoryTable} (
                Id nvarchar(260) NOT NULL CONSTRAINT PK_OpsPilotSchemaMigrations PRIMARY KEY,
                Checksum char(64) NOT NULL,
                AppliedAtUtc datetimeoffset NOT NULL
            );
            """;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Dictionary<string, string>> GetAppliedMigrationsAsync(SqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT Id, Checksum FROM {HistoryTable};";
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

    private static async Task ApplyMigrationAsync(SqlConnection connection, MigrationScript migration)
    {
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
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
                historyCommand.CommandText = $"INSERT INTO {HistoryTable} (Id, Checksum, AppliedAtUtc) VALUES (@Id, @Checksum, SYSUTCDATETIME());";
                historyCommand.Parameters.AddWithValue("@Id", migration.Id);
                historyCommand.Parameters.AddWithValue("@Checksum", migration.Checksum);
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

    internal sealed record MigrationCommand(string ConnectionString, bool VerifyOnly);
    internal sealed record MigrationScript(string Id, string Sql, string Checksum);
}
