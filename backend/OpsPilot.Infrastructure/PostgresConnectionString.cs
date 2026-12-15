using Npgsql;

#if OPSPILOT_MIGRATIONS
namespace OpsPilot.Migrations;
#else
namespace OpsPilot.Infrastructure;
#endif

/// <summary>
/// Accepts a database connection string in either form that PostgreSQL hosts hand out: Npgsql's
/// <c>Host=...;Database=...</c> keywords, or a libpq URL (<c>postgresql://user:password@host:5432/db?sslmode=require</c>),
/// which Render's <c>fromDatabase</c>, Neon and Supabase all provide. Npgsql reads only the first form, so a URL
/// is converted once, at startup (ADR 0032 provider neutrality: configuration only, no code per host).
/// </summary>
/// <remarks>
/// Also compiled into OpsPilot.Migrations as source (OPSPILOT_MIGRATIONS), as an internal type in that tool's
/// namespace; keep it free of other OpsPilot dependencies.
/// </remarks>
#if OPSPILOT_MIGRATIONS
internal
#else
public
#endif
static class PostgresConnectionString
{
    public static string Normalize(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var trimmed = connectionString.Trim();
        if (!trimmed.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase)
            && !trimmed.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
            return connectionString;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            throw new ArgumentException("The database URL is not a valid postgresql:// URL.");

        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.IsDefaultPort || uri.Port <= 0 ? 5432 : uri.Port,
        };

        var database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
        if (database.Length > 0)
            builder.Database = database;

        if (uri.UserInfo.Length > 0)
        {
            var separator = uri.UserInfo.IndexOf(':');
            builder.Username = Uri.UnescapeDataString(separator < 0 ? uri.UserInfo : uri.UserInfo[..separator]);
            if (separator >= 0)
                builder.Password = Uri.UnescapeDataString(uri.UserInfo[(separator + 1)..]);
        }

        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            var name = Uri.UnescapeDataString(parts[0]).ToLowerInvariant();
            var value = parts.Length == 2 ? Uri.UnescapeDataString(parts[1]) : string.Empty;
            switch (name)
            {
                case "sslmode":
                    builder.SslMode = value.ToLowerInvariant() switch
                    {
                        "disable" => SslMode.Disable,
                        "allow" => SslMode.Allow,
                        "prefer" => SslMode.Prefer,
                        "require" => SslMode.Require,
                        "verify-ca" => SslMode.VerifyCA,
                        "verify-full" => SslMode.VerifyFull,
                        _ => throw new ArgumentException($"The database URL has an unsupported sslmode '{value}'."),
                    };
                    break;
                case "channel_binding":
                    builder.ChannelBinding = value.ToLowerInvariant() switch
                    {
                        "disable" => ChannelBinding.Disable,
                        "prefer" => ChannelBinding.Prefer,
                        "require" => ChannelBinding.Require,
                        _ => throw new ArgumentException($"The database URL has an unsupported channel_binding '{value}'."),
                    };
                    break;
                case "application_name":
                    builder.ApplicationName = value;
                    break;
                case "connect_timeout":
                    builder.Timeout = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
                    break;
                default:
                    // Refuse rather than drop a setting silently; use the keyword form for anything else.
                    throw new ArgumentException(
                        $"The database URL parameter '{name}' is not supported. Use an Npgsql connection string (Host=...;Database=...) instead.");
            }
        }

        return builder.ConnectionString;
    }
}
