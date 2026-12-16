using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Data.SqlClient;
using OpenTelemetry;
using OpenTelemetry.Trace;
using OpsPilot.Worker;
using WorkerService = OpsPilot.Worker.Worker;

namespace OpsPilot.Tests;

public sealed class SqlOutboxStoreTests : IAsyncLifetime
{
    private readonly string? _baseConnectionString = Environment.GetEnvironmentVariable("OPSPILOT_TEST_SQL_CONNECTION");
    private string? _databaseName;
    private string? _connectionString;

    [Trait("Category", "FailureInjection")]
    [SqlServerFact]
    public async Task Concurrent_claims_never_return_the_same_message()
    {
        var ids = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray();
        await InsertMessagesAsync(ids);

        var firstStore = new SqlOutboxStore(_connectionString!);
        var secondStore = new SqlOutboxStore(_connectionString!);
        var results = await Task.WhenAll(
            firstStore.ClaimBatchAsync("worker-a", 10, 5, TimeSpan.FromMinutes(1), CancellationToken.None),
            secondStore.ClaimBatchAsync("worker-b", 10, 5, TimeSpan.FromMinutes(1), CancellationToken.None));

        var claimed = results.SelectMany(batch => batch).ToArray();
        Assert.NotEmpty(claimed);
        Assert.Equal(claimed.Length, claimed.Select(message => message.Id).Distinct().Count());
        Assert.All(claimed, message => Assert.Equal(1, message.Attempts));

        var remaining = await firstStore.ClaimBatchAsync(
            "worker-after-concurrency",
            20,
            5,
            TimeSpan.FromMinutes(1),
            CancellationToken.None);
        Assert.Equal(20 - claimed.Length, remaining.Count);
        Assert.Empty(claimed.Select(message => message.Id).Intersect(remaining.Select(message => message.Id)));
    }

    [Trait("Category", "FailureInjection")]
    [SqlServerFact]
    public async Task Retry_attempts_are_bounded_and_final_failure_is_dead_lettered()
    {
        var id = Guid.NewGuid();
        await InsertMessagesAsync([id]);
        var store = new SqlOutboxStore(_connectionString!);

        for (var attempt = 1; attempt <= 5; attempt++)
        {
            var owner = $"worker-{attempt}";
            var message = Assert.Single(await store.ClaimBatchAsync(
                owner, 1, 5, TimeSpan.FromMinutes(1), CancellationToken.None));
            Assert.Equal(attempt, message.Attempts);
            Assert.True(await store.MarkFailedAsync(
                message, owner, "temporary failure", TimeSpan.Zero, 5, CancellationToken.None));
        }

        var persisted = await ReadMessageAsync(id);
        Assert.Equal(3, persisted.Status);
        Assert.Equal(5, persisted.Attempts);
        Assert.Equal("temporary failure", persisted.LastError);
        Assert.Empty(await store.ClaimBatchAsync(
            "worker-after-final-failure", 1, 5, TimeSpan.FromMinutes(1), CancellationToken.None));
    }

    [Trait("Category", "FailureInjection")]
    [SqlServerFact]
    public async Task Retry_delay_prevents_reclaim_until_the_message_is_available()
    {
        var id = Guid.NewGuid();
        await InsertMessagesAsync([id]);
        var store = new SqlOutboxStore(_connectionString!);
        var message = Assert.Single(await store.ClaimBatchAsync(
            "first-owner", 1, 5, TimeSpan.FromMinutes(1), CancellationToken.None));

        Assert.True(await store.MarkFailedAsync(
            message, "first-owner", "temporary failure", TimeSpan.FromMinutes(1), 5, CancellationToken.None));
        var scheduledRetry = await ReadMessageAsync(id);
        Assert.Equal(0, scheduledRetry.Status);
        Assert.Equal(1, scheduledRetry.Attempts);
        Assert.True(scheduledRetry.AvailableAtUtc > DateTimeOffset.UtcNow);
        Assert.Empty(await store.ClaimBatchAsync(
            "early-owner", 1, 5, TimeSpan.FromMinutes(1), CancellationToken.None));

        await SetAvailableNowAsync(id);
        var retry = Assert.Single(await store.ClaimBatchAsync(
            "retry-owner", 1, 5, TimeSpan.FromMinutes(1), CancellationToken.None));
        Assert.Equal(2, retry.Attempts);
    }

    [Trait("Category", "FailureInjection")]
    [SqlServerFact]
    public async Task Expired_lease_is_reclaimed_and_stale_owner_cannot_complete_it()
    {
        var recoverableId = Guid.NewGuid();
        var exhaustedId = Guid.NewGuid();
        await InsertMessagesAsync(
        [
            recoverableId,
            exhaustedId
        ]);
        await SetProcessingLeaseAsync(recoverableId, "old-owner", attempts: 2);
        await SetProcessingLeaseAsync(exhaustedId, "exhausted-owner", attempts: 5);

        var store = new SqlOutboxStore(_connectionString!);
        var reclaimed = Assert.Single(await store.ClaimBatchAsync(
            "new-owner", 10, 5, TimeSpan.FromMinutes(1), CancellationToken.None));

        Assert.Equal(recoverableId, reclaimed.Id);
        Assert.Equal(3, reclaimed.Attempts);
        Assert.False(await store.MarkSucceededAsync(recoverableId, "old-owner", CancellationToken.None));
        Assert.True(await store.MarkSucceededAsync(recoverableId, "new-owner", CancellationToken.None));
        Assert.Equal(2, (await ReadMessageAsync(recoverableId)).Status);

        var exhausted = await ReadMessageAsync(exhaustedId);
        Assert.Equal(3, exhausted.Status);
        Assert.Equal(5, exhausted.Attempts);
        Assert.Null(exhausted.LockOwner);
    }

    [SqlServerFact]
    public async Task Worker_creates_a_child_span_and_propagates_it_to_rag()
    {
        var id = Guid.NewGuid();
        var traceId = ActivityTraceId.CreateRandom().ToHexString();
        var parentSpanId = ActivitySpanId.CreateRandom().ToHexString();
        var traceParent = $"00-{traceId}-{parentSpanId}-01";
        await InsertMessagesAsync([id], traceParent);

        var spans = new ConcurrentQueue<(string TraceId, string SpanId, string ParentSpanId)>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is "OpsPilot.Worker" or "System.Net.Http",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.Source.Name == "OpsPilot.Worker" && activity.OperationName == "outbox.deliver")
                {
                    spans.Enqueue((
                        activity.TraceId.ToHexString(),
                        activity.SpanId.ToHexString(),
                        activity.ParentSpanId.ToHexString()));
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        var handler = new TraceCapturingHandler();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = _connectionString,
                ["Integrations:RagBaseUrl"] = "http://rag.test",
                ["ServiceTokens:DotNetWorkerToRag"] = "worker-token"
            })
            .Build();
        using var tracerProvider = Sdk.CreateTracerProviderBuilder()
            .AddHttpClientInstrumentation()
            .AddSource("OpsPilot.Worker")
            .Build();
        var clientFactory = new FixedHttpClientFactory(new HttpClient(handler));
        var worker = new WorkerService(
            NullLogger<WorkerService>.Instance,
            configuration,
            clientFactory);

        await worker.StartAsync(CancellationToken.None);
        string? outgoingTraceParent;
        try
        {
            outgoingTraceParent = await handler.TraceParent.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while ((await ReadMessageAsync(id)).Status != 2 && DateTime.UtcNow < deadline)
                await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        Assert.NotNull(outgoingTraceParent);
        Assert.True(ActivityContext.TryParse(outgoingTraceParent, null, out var outgoingContext));
        Assert.Equal(traceId, outgoingContext.TraceId.ToHexString());
        Assert.NotEqual(parentSpanId, outgoingContext.SpanId.ToHexString());

        var workerSpan = Assert.Single(spans);
        Assert.Equal(traceId, workerSpan.TraceId);
        Assert.Equal(parentSpanId, workerSpan.ParentSpanId);
        Assert.Equal(2, (await ReadMessageAsync(id)).Status);
    }

    [SqlServerFact]
    [Trait("Category", "FailureInjection")]
    public async Task A_pending_message_survives_a_worker_outage_and_is_delivered_after_a_restart()
    {
        var id = Guid.NewGuid();
        await InsertMessagesAsync([id]);
        var configuration = (string? connection) => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = connection,
                ["Integrations:RagBaseUrl"] = "http://rag.test",
                ["ServiceTokens:DotNetWorkerToRag"] = "worker-token"
            })
            .Build();

        // First worker: the database is unreachable. It must keep running and must not touch the message.
        var unreachable = "Server=127.0.0.1,1;Database=nope;User Id=sa;Password=x;Connect Timeout=1;Encrypt=False";
        var down = new WorkerService(NullLogger<WorkerService>.Instance, configuration(unreachable),
            new FixedHttpClientFactory(new HttpClient(new TraceCapturingHandler())));
        await down.StartAsync(CancellationToken.None);
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.False(down.ExecuteTask!.IsCompleted, "The worker must survive a database outage.");
        await down.StopAsync(CancellationToken.None);
        var untouched = await ReadMessageAsync(id);
        Assert.Equal(0, untouched.Status);
        Assert.Equal(0, untouched.Attempts);

        // Restart against the recovered database: the message is still there and is delivered once.
        var handler = new TraceCapturingHandler();
        var restarted = new WorkerService(NullLogger<WorkerService>.Instance, configuration(_connectionString),
            new FixedHttpClientFactory(new HttpClient(handler)));
        await restarted.StartAsync(CancellationToken.None);
        try
        {
            await handler.TraceParent.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while ((await ReadMessageAsync(id)).Status != 2 && DateTime.UtcNow < deadline)
                await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
        finally
        {
            await restarted.StopAsync(CancellationToken.None);
        }

        var delivered = await ReadMessageAsync(id);
        Assert.Equal(2, delivered.Status);
        Assert.Equal(1, delivered.Attempts);
    }

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(_baseConnectionString))
            return;

        var master = new SqlConnectionStringBuilder(_baseConnectionString)
        {
            InitialCatalog = "master"
        };
        _databaseName = $"OpsPilotOutboxTests_{Guid.NewGuid():N}";
        await using (var connection = new SqlConnection(master.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE DATABASE [{_databaseName}]";
            await command.ExecuteNonQueryAsync();
        }

        master.InitialCatalog = _databaseName;
        _connectionString = master.ConnectionString;
        try
        {
            await using var testConnection = new SqlConnection(_connectionString);
            await testConnection.OpenAsync();
            await using (var createSchema = testConnection.CreateCommand())
            {
                createSchema.CommandText = "CREATE SCHEMA messaging;";
                await createSchema.ExecuteNonQueryAsync();
            }

            await using var createTable = testConnection.CreateCommand();
            createTable.CommandText = """
                CREATE TABLE messaging.OutboxMessages (
                    Id uniqueidentifier NOT NULL PRIMARY KEY,
                    TenantId uniqueidentifier NOT NULL,
                    Type nvarchar(200) NOT NULL,
                    PayloadJson nvarchar(max) NOT NULL,
                    CorrelationId nvarchar(200) NOT NULL,
                    TraceParent nvarchar(200) NOT NULL,
                    CreatedAtUtc datetimeoffset NOT NULL,
                    AvailableAtUtc datetimeoffset NOT NULL,
                    Attempts int NOT NULL,
                    LockOwner nvarchar(200) NULL,
                    LeaseExpiresAtUtc datetimeoffset NULL,
                    Status int NOT NULL,
                    LastError nvarchar(2000) NULL
                );
                CREATE INDEX IX_OutboxMessages_Status_AvailableAtUtc
                    ON messaging.OutboxMessages(Status, AvailableAtUtc);
                """;
            await createTable.ExecuteNonQueryAsync();
        }
        catch
        {
            await DropDatabaseAsync();
            throw;
        }
    }

    public Task DisposeAsync() => DropDatabaseAsync();

    private async Task DropDatabaseAsync()
    {
        if (_baseConnectionString is null || _databaseName is null)
            return;

        var master = new SqlConnectionStringBuilder(_baseConnectionString)
        {
            InitialCatalog = "master"
        };
        await using var connection = new SqlConnection(master.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            ALTER DATABASE [{_databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
            DROP DATABASE [{_databaseName}];
            """;
        await command.ExecuteNonQueryAsync();
        _databaseName = null;
    }

    private async Task InsertMessagesAsync(
        IReadOnlyCollection<Guid> ids,
        string traceParent = "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01")
    {
        await using var connection = new SqlConnection(_connectionString!);
        await connection.OpenAsync();
        foreach (var id in ids)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO messaging.OutboxMessages
                    (Id, TenantId, Type, PayloadJson, CorrelationId, TraceParent, CreatedAtUtc, AvailableAtUtc, Attempts, Status)
                VALUES
                    (@Id, @TenantId, N'Diagnostics.Ping', N'{}', N'correlation', @TraceParent,
                     SYSUTCDATETIME(), SYSUTCDATETIME(), 0, 0);
                """;
            command.Parameters.Add("@Id", System.Data.SqlDbType.UniqueIdentifier).Value = id;
            command.Parameters.Add("@TenantId", System.Data.SqlDbType.UniqueIdentifier).Value = Guid.NewGuid();
            command.Parameters.Add("@TraceParent", System.Data.SqlDbType.NVarChar, 200).Value = traceParent;
            await command.ExecuteNonQueryAsync();
        }
    }

    private async Task SetProcessingLeaseAsync(Guid id, string owner, int attempts)
    {
        await using var connection = new SqlConnection(_connectionString!);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE messaging.OutboxMessages
            SET Status = 1,
                LockOwner = @Owner,
                LeaseExpiresAtUtc = DATEADD(MINUTE, -1, SYSUTCDATETIME()),
                Attempts = @Attempts
            WHERE Id = @Id;
            """;
        command.Parameters.Add("@Id", System.Data.SqlDbType.UniqueIdentifier).Value = id;
        command.Parameters.Add("@Owner", System.Data.SqlDbType.NVarChar, 200).Value = owner;
        command.Parameters.Add("@Attempts", System.Data.SqlDbType.Int).Value = attempts;
        await command.ExecuteNonQueryAsync();
    }

    private async Task SetAvailableNowAsync(Guid id)
    {
        await using var connection = new SqlConnection(_connectionString!);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE messaging.OutboxMessages
            SET AvailableAtUtc = DATEADD(SECOND, -1, SYSUTCDATETIME())
            WHERE Id = @Id;
            """;
        command.Parameters.Add("@Id", System.Data.SqlDbType.UniqueIdentifier).Value = id;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<PersistedMessage> ReadMessageAsync(Guid id)
    {
        await using var connection = new SqlConnection(_connectionString!);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Status, Attempts, LastError, LockOwner, AvailableAtUtc
            FROM messaging.OutboxMessages
            WHERE Id = @Id;
            """;
        command.Parameters.Add("@Id", System.Data.SqlDbType.UniqueIdentifier).Value = id;
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new PersistedMessage(
            reader.GetInt32(0),
            reader.GetInt32(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetDateTimeOffset(4));
    }

    private sealed record PersistedMessage(
        int Status,
        int Attempts,
        string? LastError,
        string? LockOwner,
        DateTimeOffset AvailableAtUtc);

    private sealed class TraceCapturingHandler : HttpMessageHandler
    {
        public TaskCompletionSource<string?> TraceParent { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var traceParent = request.Headers.TryGetValues("traceparent", out var values)
                ? values.Single()
                : null;
            TraceParent.TrySetResult(traceParent);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class FixedHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}

public sealed class SqlServerFactAttribute : FactAttribute
{
    public SqlServerFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPSPILOT_TEST_SQL_CONNECTION")))
            Skip = "Set OPSPILOT_TEST_SQL_CONNECTION to run SQL Server integration tests.";
    }
}
