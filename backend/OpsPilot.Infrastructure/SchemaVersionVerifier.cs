using Npgsql;

namespace OpsPilot.Infrastructure;

/// <summary>Verifies that a deployment is running against the schema release it was built for.</summary>
public static class SchemaVersionVerifier
{
    /// <summary>The migration history table that OpsPilot.Migrations writes.</summary>
    public const string HistoryTable = "public.opspilot_schema_migrations";

    public static async Task VerifyRequiredVersionAsync(
        string connectionString,
        string? requiredMigration,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(requiredMigration))
            return;
        if (requiredMigration.Length > 260)
            throw new InvalidOperationException("Database:RequiredSchemaVersion exceeds the migration identifier limit.");

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        // The history table is checked first: PostgreSQL resolves table names when it parses a statement,
        // so a query that names a missing table fails even in a branch that would not run.
        await using (var exists = connection.CreateCommand())
        {
            exists.CommandText = $"SELECT to_regclass('{HistoryTable}') IS NOT NULL;";
            if (await exists.ExecuteScalarAsync(cancellationToken) is not true)
                throw NotApplied(requiredMigration);
        }

        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT count(*)::int FROM {HistoryTable} WHERE id = @migration;";
        command.Parameters.AddWithValue("migration", requiredMigration);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        if (Convert.ToInt32(result) != 1)
            throw NotApplied(requiredMigration);
    }

    private static InvalidOperationException NotApplied(string requiredMigration) =>
        new($"The required database schema migration '{requiredMigration}' has not been applied. Run OpsPilot.Migrations before starting this service.");
}
