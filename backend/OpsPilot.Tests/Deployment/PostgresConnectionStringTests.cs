using Npgsql;
using OpsPilot.Infrastructure;

namespace OpsPilot.Tests.Deployment;

public sealed class PostgresConnectionStringTests
{
    [Fact]
    public void An_npgsql_connection_string_is_returned_unchanged()
    {
        const string value = "Host=localhost;Port=5432;Database=opspilot;Username=postgres;Password=x";
        Assert.Same(value, PostgresConnectionString.Normalize(value));
    }

    [Theory]
    [InlineData("postgresql://opspilot:s%40cret%3Bx@dpg-abc-a:5432/opspilot", "dpg-abc-a", 5432, "opspilot", "opspilot", "s@cret;x")]
    [InlineData("postgres://user:pw@db.example.com/app", "db.example.com", 5432, "app", "user", "pw")]
    [InlineData("postgresql://u:p@ep-cool-1.eu-central-1.aws.neon.tech:6543/neondb?sslmode=require&channel_binding=require", "ep-cool-1.eu-central-1.aws.neon.tech", 6543, "neondb", "u", "p")]
    public void A_libpq_url_becomes_an_npgsql_connection_string(
        string url, string host, int port, string database, string username, string password)
    {
        var builder = new NpgsqlConnectionStringBuilder(PostgresConnectionString.Normalize(url));

        Assert.Equal(host, builder.Host);
        Assert.Equal(port, builder.Port);
        Assert.Equal(database, builder.Database);
        Assert.Equal(username, builder.Username);
        Assert.Equal(password, builder.Password);
    }

    [Fact]
    public void Tls_settings_in_the_url_are_kept()
    {
        var builder = new NpgsqlConnectionStringBuilder(PostgresConnectionString.Normalize(
            "postgresql://u:p@host/db?sslmode=verify-full&channel_binding=require&application_name=opspilot&connect_timeout=7"));

        Assert.Equal(SslMode.VerifyFull, builder.SslMode);
        Assert.Equal(ChannelBinding.Require, builder.ChannelBinding);
        Assert.Equal("opspilot", builder.ApplicationName);
        Assert.Equal(7, builder.Timeout);
    }

    [Theory]
    [InlineData("postgresql://u:p@host/db?pgbouncer=true")]
    [InlineData("postgresql://u:p@host/db?sslmode=sometimes")]
    [InlineData("postgresql://")]
    public void Unsupported_or_malformed_urls_are_refused_instead_of_silently_changed(string url) =>
        Assert.Throws<ArgumentException>(() => PostgresConnectionString.Normalize(url));

    [Fact]
    public void The_migration_runner_accepts_a_url()
    {
        var parsed = MigrationProgram.ParseArguments(["--connection", "postgresql://u:p@host:5432/db"]);
        Assert.Equal("db", new NpgsqlConnectionStringBuilder(parsed.ConnectionString).Database);
    }
}
