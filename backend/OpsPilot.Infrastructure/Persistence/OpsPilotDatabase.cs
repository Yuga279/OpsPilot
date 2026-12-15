using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Npgsql;

namespace OpsPilot.Infrastructure.Persistence;

/// <summary>
/// The one place that binds OpsPilot to its database engine (ADR 0032): PostgreSQL through Npgsql, with
/// snake_case identifiers. Everything provider-specific about a host (TLS, timeouts, pooling) comes from
/// the connection string, never from code.
/// </summary>
public static class OpsPilotDatabase
{
    public static DbContextOptionsBuilder<OpsPilotDbContext> UseOpsPilotDatabase(
        this DbContextOptionsBuilder<OpsPilotDbContext> options, string connectionString)
    {
        options.UseNpgsql(connectionString).UseSnakeCaseNamingConvention();
        return options;
    }

    public static DbContextOptionsBuilder UseOpsPilotDatabase(this DbContextOptionsBuilder options, string connectionString) =>
        options.UseNpgsql(connectionString).UseSnakeCaseNamingConvention();

    /// <summary>
    /// Maps a row version to PostgreSQL's <c>xmin</c> system column (ADR 0032 row 5). Every update gives the
    /// row a new value, so a stale value in an UPDATE's WHERE clause matches no row and EF Core raises
    /// <see cref="DbUpdateConcurrencyException"/>.
    /// </summary>
    public static PropertyBuilder<uint> IsXminRowVersion(this PropertyBuilder<uint> property) =>
        property.HasColumnName("xmin").HasColumnType("xid").ValueGeneratedOnAddOrUpdate().IsConcurrencyToken();

    /// <summary>True when a save failed on a unique constraint or unique index (SQLSTATE 23505).</summary>
    public static bool IsUniqueViolation(Exception exception) =>
        exception is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }
        || exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
}
