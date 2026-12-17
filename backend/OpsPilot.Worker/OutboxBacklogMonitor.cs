using Npgsql;
using OpsPilot.Application.Observability;

namespace OpsPilot.Worker;

/// <summary>
/// Feeds the <c>opspilot_outbox_messages</c> gauge (docs/operations/metrics.md). It counts messages by status in the
/// database every <see cref="Interval"/>, and the gauge reports the cached counts on each scrape, so a scrape never waits
/// on the database. A message reaches DeadLettered by three separate SQL paths, so counting the table is the only complete source.
/// </summary>
public sealed class OutboxBacklogMonitor(IConfiguration configuration, ILogger<OutboxBacklogMonitor> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    private static readonly (int Status, string Label)[] Statuses = [(0, "pending"), (1, "processing"), (3, "dead_lettered")];
    private volatile IReadOnlyList<(string Status, long Count)> _counts = [];

    public IReadOnlyList<(string Status, long Count)> Counts => _counts;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        OpsPilotMetrics.ObserveOutboxBacklog(() => _counts);
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var connectionString = configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(connectionString))
            return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                _counts = await ReadAsync(connectionString, stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                // Keep the last counts; readiness reports the outage. A metrics feed must never stop the worker: an
                // unhandled exception here would end the host (BackgroundServiceExceptionBehavior.StopHost), so even a
                // malformed connection string (ArgumentException from Npgsql) is only logged.
                logger.LogWarning("Outbox backlog could not be read ({Error}).", exception.GetType().Name);
            }
            try
            {
                await Task.Delay(Interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static async Task<IReadOnlyList<(string, long)>> ReadAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT status, COUNT(*) FROM messaging.outbox_messages WHERE status IN (0, 1, 3) GROUP BY status;", connection);
        var found = new Dictionary<int, long>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            found[Convert.ToInt32(reader.GetValue(0))] = reader.GetInt64(1);
        return Statuses.Select(s => (s.Label, found.GetValueOrDefault(s.Status))).ToList();
    }
}
