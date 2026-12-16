using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpsPilot.Worker;

namespace OpsPilot.Tests.Reliability;

/// <summary>The outbox gauge feed must never stop the worker, whatever the database or its settings do.</summary>
[Trait("Category", "FailureInjection")]
public sealed class OutboxBacklogMonitorTests
{
    [Theory]
    // Not an Npgsql keyword: Npgsql throws ArgumentException (the CI container probe once passed this SQL Server form).
    [InlineData("Server=127.0.0.1,1433;Database=OpsPilot;User Id=sa;Password=unused;Encrypt=False")]
    // Valid, but nothing listens there.
    [InlineData("Host=127.0.0.1;Port=1;Database=opspilot;Username=opspilot;Password=unused;Timeout=1")]
    public async Task Keeps_running_when_the_backlog_cannot_be_read(string connectionString)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Default"] = connectionString })
            .Build();
        var monitor = new OutboxBacklogMonitor(configuration, NullLogger<OutboxBacklogMonitor>.Instance);

        await monitor.StartAsync(CancellationToken.None);
        await Task.Delay(TimeSpan.FromSeconds(2));

        Assert.False(monitor.ExecuteTask!.IsCompleted, "The monitor must survive a failed read.");
        Assert.Empty(monitor.Counts);
        await monitor.StopAsync(CancellationToken.None);
    }
}
