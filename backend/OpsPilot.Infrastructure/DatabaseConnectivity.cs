using Npgsql;

namespace OpsPilot.Infrastructure;

public static class DatabaseConnectivity
{
    public static async Task VerifyAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
    }
}
