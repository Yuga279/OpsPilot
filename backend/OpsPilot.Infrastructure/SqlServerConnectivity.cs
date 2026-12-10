using Microsoft.Data.SqlClient;

namespace OpsPilot.Infrastructure;

public static class SqlServerConnectivity
{
    public static async Task VerifyAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
    }
}
