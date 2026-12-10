namespace OpsPilot.Worker;

using Microsoft.Data.SqlClient;
using System.Net.Http.Headers;

public class Worker(
    ILogger<Worker> logger,
    IConfiguration configuration,
    IHttpClientFactory httpClientFactory) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var connectionString = configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            logger.LogWarning("Outbox dispatch is disabled: ConnectionStrings:Default is missing.");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (connectionString is not null)
                {
                    await DispatchOneBatchAsync(connectionString, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Outbox dispatch failed; retrying after the polling interval.");
            }
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
    }

    private async Task DispatchOneBatchAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);

        var owner = Environment.MachineName + ":" + Environment.ProcessId;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            ;WITH next_message AS (
                SELECT TOP (10) *
                FROM messaging.OutboxMessages WITH (UPDLOCK, READPAST)
                WHERE Status IN (0, 1)
                  AND AvailableAtUtc <= SYSUTCDATETIME()
                  AND (LeaseExpiresAtUtc IS NULL OR LeaseExpiresAtUtc <= SYSUTCDATETIME())
                  AND Attempts <= 5
                ORDER BY CreatedAtUtc
            )
            UPDATE next_message
            SET Status = 1,
                LockOwner = @Owner,
                LeaseExpiresAtUtc = DATEADD(MINUTE, 5, SYSUTCDATETIME()),
                Attempts = Attempts + 1
            OUTPUT inserted.Id, inserted.TenantId, inserted.Type, inserted.PayloadJson,
                   inserted.CorrelationId, inserted.TraceParent, inserted.Attempts;
            """;
        command.Parameters.AddWithValue("@Owner", owner);

        var messages = new List<(Guid Id, Guid TenantId, string Type, string Payload, string CorrelationId, string TraceParent, int Attempts)>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                messages.Add((
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetInt32(6)));
            }
        }
        await transaction.CommitAsync(cancellationToken);

        foreach (var message in messages)
        {
            await DeliverAsync(connectionString, message, cancellationToken);
        }
    }

    private async Task DeliverAsync(
        string connectionString,
        (Guid Id, Guid TenantId, string Type, string Payload, string CorrelationId, string TraceParent, int Attempts) message,
        CancellationToken cancellationToken)
    {
        var ragUrl = configuration["Integrations:RagBaseUrl"] ?? configuration["RAG_SERVICE_URL"];
        var ragToken = configuration["ServiceTokens:DotNetWorkerToRag"] ?? configuration["DOTNET_WORKER_TO_RAG_TOKEN"];
        if (message.Type != "Diagnostics.Ping")
        {
            await MarkDeadLetterAsync(connectionString, message.Id, "Unknown message type", cancellationToken);
            return;
        }
        if (string.IsNullOrWhiteSpace(ragUrl) || string.IsNullOrWhiteSpace(ragToken))
        {
            await MarkRetryAsync(connectionString, message, "RAG integration configuration is missing", cancellationToken);
            return;
        }

        try
        {
            var client = httpClientFactory.CreateClient();
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                ragUrl.TrimEnd('/') + "/internal/v1/diagnostics/ping");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ragToken);
            request.Headers.Add("X-Service-Name", "dotnet-worker");
            request.Headers.Add("X-Correlation-Id", message.CorrelationId);
            request.Headers.Add("X-Request-Id", message.Id.ToString());
            request.Headers.Add("X-Tenant-Id", message.TenantId.ToString());
            request.Headers.Add("traceparent", message.TraceParent);
            request.Headers.Add("Idempotency-Key", message.Id.ToString());
            request.Content = new StringContent(message.Payload, System.Text.Encoding.UTF8, "application/json");

            using var response = await client.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
                await MarkSucceededAsync(connectionString, message.Id, cancellationToken);
            else
                await MarkRetryAsync(connectionString, message, $"RAG returned {(int)response.StatusCode}", cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            await MarkRetryAsync(connectionString, message, exception.GetType().Name, cancellationToken);
        }
    }

    private async Task MarkSucceededAsync(string connectionString, Guid id, CancellationToken cancellationToken)
    {
        await UpdateOutboxAsync(connectionString, id, 2, null, cancellationToken);
    }

    private async Task MarkRetryAsync(
        string connectionString,
        (Guid Id, Guid TenantId, string Type, string Payload, string CorrelationId, string TraceParent, int Attempts) message,
        string error,
        CancellationToken cancellationToken)
    {
        if (message.Attempts >= 5)
        {
            await MarkDeadLetterAsync(connectionString, message.Id, error, cancellationToken);
            return;
        }
        var exponentialDelay = Math.Min(300, Math.Pow(2, message.Attempts) * 5);
        var jitter = Random.Shared.Next(0, 1001) / 1000d;
        var delaySeconds = exponentialDelay * (0.8 + (jitter * 0.4));
        await UpdateOutboxAsync(connectionString, message.Id, 0, error, cancellationToken, TimeSpan.FromSeconds(delaySeconds));
    }

    private async Task MarkDeadLetterAsync(string connectionString, Guid id, string error, CancellationToken cancellationToken)
    {
        await UpdateOutboxAsync(connectionString, id, 3, error, cancellationToken);
    }

    private static async Task UpdateOutboxAsync(
        string connectionString,
        Guid id,
        int status,
        string? error,
        CancellationToken cancellationToken,
        TimeSpan? retryDelay = null)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE messaging.OutboxMessages
            SET Status = @Status,
                AvailableAtUtc = CASE WHEN @Status = 0 THEN DATEADD(SECOND, @DelaySeconds, SYSUTCDATETIME()) ELSE AvailableAtUtc END,
                LeaseExpiresAtUtc = NULL,
                LockOwner = NULL,
                LastError = @Error
            WHERE Id = @Id;
            """;
        command.Parameters.AddWithValue("@Status", status);
        command.Parameters.AddWithValue("@Error", (object?)error ?? DBNull.Value);
        command.Parameters.AddWithValue("@Id", id);
        command.Parameters.AddWithValue("@DelaySeconds", retryDelay?.TotalSeconds ?? 0);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
