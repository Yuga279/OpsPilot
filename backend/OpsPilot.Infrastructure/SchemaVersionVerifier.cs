using Microsoft.Data.SqlClient;

namespace OpsPilot.Infrastructure;

/// <summary>Verifies that a deployment is running against the schema release it was built for.</summary>
public static class SchemaVersionVerifier
{
    public static async Task VerifyRequiredVersionAsync(
        string connectionString,
        string? requiredMigration,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(requiredMigration))
            return;
        if (requiredMigration.Length > 260)
            throw new InvalidOperationException("Database:RequiredSchemaVersion exceeds the migration identifier limit.");

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            IF OBJECT_ID(N'dbo.OpsPilotSchemaMigrations', N'U') IS NULL
                SELECT CAST(0 AS int);
            ELSE
                SELECT COUNT(*) FROM dbo.OpsPilotSchemaMigrations WHERE Id = @Migration;
            """;
        command.Parameters.AddWithValue("@Migration", requiredMigration);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        if (Convert.ToInt32(result) != 1)
            throw new InvalidOperationException(
                $"The required database schema migration '{requiredMigration}' has not been applied. Run OpsPilot.Migrations before starting this service.");
    }
}
