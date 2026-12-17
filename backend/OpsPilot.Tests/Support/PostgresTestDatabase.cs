using Microsoft.EntityFrameworkCore;
using Npgsql;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Tests.Support;

/// <summary>
/// A disposable PostgreSQL database for one integration test (ADR 0015, ADR 0032). The server comes from
/// <see cref="EnvironmentVariable"/>, a connection string to any database on it (usually <c>postgres</c>);
/// each test creates its own database there and drops it afterwards.
/// </summary>
public sealed class PostgresTestDatabase : IAsyncDisposable
{
    public const string EnvironmentVariable = "OPSPILOT_TEST_DB_CONNECTION";

    private readonly string _baseConnectionString;
    private readonly string _databaseName;

    private PostgresTestDatabase(string baseConnectionString, string databaseName, string connectionString)
    {
        _baseConnectionString = baseConnectionString;
        _databaseName = databaseName;
        ConnectionString = connectionString;
    }

    public static string? BaseConnectionString => Environment.GetEnvironmentVariable(EnvironmentVariable);

    public string ConnectionString { get; }

    /// <summary>Creates an empty database, or returns null when no test server is configured.</summary>
    public static async Task<PostgresTestDatabase?> CreateAsync(string purpose)
    {
        var baseConnectionString = BaseConnectionString;
        if (string.IsNullOrWhiteSpace(baseConnectionString))
            return null;

        // Unquoted identifiers are folded to lowercase; 63 bytes is PostgreSQL's identifier limit.
        var databaseName = $"opspilot_{purpose}_{Guid.NewGuid():N}".ToLowerInvariant();
        if (databaseName.Length > 63)
            throw new ArgumentException("The test database name is too long; use a shorter purpose.", nameof(purpose));

        await using (var connection = new NpgsqlConnection(baseConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE DATABASE {databaseName};";
            await command.ExecuteNonQueryAsync();
        }

        var builder = new NpgsqlConnectionStringBuilder(baseConnectionString) { Database = databaseName };
        return new PostgresTestDatabase(baseConnectionString, databaseName, builder.ConnectionString);
    }

    /// <summary>Applies every schema script in order, <paramref name="passes"/> times, to prove they are re-runnable.</summary>
    public async Task ApplySchemaScriptsAsync(int passes = 2)
    {
        var files = Directory.GetFiles(FindSqlDirectory(), "*.sql").Order(StringComparer.Ordinal).ToList();
        for (var pass = 0; pass < passes; pass++)
        {
            foreach (var file in files)
            {
                await using var connection = await OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = await File.ReadAllTextAsync(file);
                await command.ExecuteNonQueryAsync();
            }
        }
    }

    public async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    public DbContextOptions<OpsPilotDbContext> Options() =>
        new DbContextOptionsBuilder<OpsPilotDbContext>().UseOpsPilotDatabase(ConnectionString).Options;

    public OpsPilotDbContext Context(Guid? tenantId) => new(Options(), tenantId);

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await using var connection = new NpgsqlConnection(_baseConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"DROP DATABASE IF EXISTS {_databaseName} WITH (FORCE);";
        await command.ExecuteNonQueryAsync();
    }

    public static string FindSqlDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "infrastructure", "sql");
            if (Directory.Exists(candidate))
                return candidate;
            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("infrastructure/sql was not found above the test output directory.");
    }
}

/// <summary>A test that needs a PostgreSQL server; skipped when <see cref="PostgresTestDatabase.EnvironmentVariable"/> is unset.</summary>
public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(PostgresTestDatabase.BaseConnectionString))
            Skip = $"Set {PostgresTestDatabase.EnvironmentVariable} to run PostgreSQL integration tests.";
    }
}
