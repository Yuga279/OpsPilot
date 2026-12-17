namespace OpsPilot.Worker;

using System.Diagnostics;
using OpsPilot.Application.Observability;
using System.Net.Http.Headers;

public class Worker(
    ILogger<Worker> logger,
    IConfiguration configuration,
    IHttpClientFactory httpClientFactory,
    IServiceScopeFactory? scopeFactory = null) : BackgroundService
{
    private static readonly ActivitySource ActivitySource = new("OpsPilot.Worker");
    private const int MaxAttempts = 5;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var connectionString = configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            logger.LogWarning("Outbox dispatch is disabled: ConnectionStrings:Default is missing.");
            connectionString = null;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (connectionString is not null)
                {
                    await DispatchOneBatchAsync(connectionString, stoppingToken);
                }
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Outbox dispatch failed; retrying after the polling interval.");
            }
        }
    }

    private async Task DispatchOneBatchAsync(string connectionString, CancellationToken cancellationToken)
    {
        var store = new PostgresOutboxStore(connectionString);
        var owner = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";
        var messages = await store.ClaimBatchAsync(
            owner,
            batchSize: 10,
            maxAttempts: MaxAttempts,
            leaseDuration: TimeSpan.FromMinutes(5),
            cancellationToken);

        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            if (cancellationToken.IsCancellationRequested)
            {
                await ReleaseRemainingLeasesAsync(store, owner, messages, i);
                throw new OperationCanceledException(cancellationToken);
            }

            try
            {
                await DeliverAsync(store, owner, message, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await ReleaseRemainingLeasesAsync(store, owner, messages, i);
                throw;
            }
        }
    }

    private async Task ReleaseRemainingLeasesAsync(
        PostgresOutboxStore store,
        string owner,
        IReadOnlyList<OutboxDispatchMessage> messages,
        int startIndex)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        for (var i = startIndex; i < messages.Count; i++)
        {
            try
            {
                await store.ReleaseLeaseAsync(messages[i], owner, timeout.Token);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Could not release outbox lease for message {MessageId} during shutdown.", messages[i].Id);
            }
        }
    }

    private async Task DeliverAsync(
        PostgresOutboxStore store,
        string owner,
        OutboxDispatchMessage message,
        CancellationToken cancellationToken)
    {
        var parentContext = default(ActivityContext);
        if (!ActivityContext.TryParse(message.TraceParent, null, out parentContext))
        {
            logger.LogWarning("Outbox message {MessageId} has an invalid trace parent.", message.Id);
        }

        using var activity = ActivitySource.StartActivity(
            "outbox.deliver",
            ActivityKind.Consumer,
            parentContext);
        activity?.SetTag("messaging.system", "postgresql");
        activity?.SetTag("messaging.operation", "process");
        activity?.SetTag("messaging.message.id", message.Id);
        activity?.SetTag("messaging.destination.name", message.Type);
        activity?.SetTag("tenant.id", message.TenantId);
        activity?.SetTag("messaging.message.attempt", message.Attempts);

        if (message.Type != "Diagnostics.Ping")
        {
            await DispatchToHandlerAsync(store, owner, message, activity, cancellationToken);
            return;
        }

        var ragUrl = configuration["Integrations:RagBaseUrl"] ?? configuration["RAG_SERVICE_URL"];
        var ragToken = configuration["ServiceTokens:DotNetWorkerToRag"] ?? configuration["DOTNET_WORKER_TO_RAG_TOKEN"];
        if (string.IsNullOrWhiteSpace(ragUrl) || string.IsNullOrWhiteSpace(ragToken))
        {
            await MarkRetryAsync(store, owner, message, "RAG integration configuration is missing", cancellationToken);
            activity?.SetStatus(ActivityStatusCode.Error, "RAG integration configuration is missing");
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
            request.Headers.TryAddWithoutValidation(
                "traceparent",
                Activity.Current?.Id ?? message.TraceParent);
            request.Headers.Add("Idempotency-Key", message.Id.ToString());
            request.Content = new StringContent(message.Payload, System.Text.Encoding.UTF8, "application/json");

            using var response = await client.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                if (!await store.MarkSucceededAsync(message.Id, owner, cancellationToken))
                    logger.LogWarning("Outbox message {MessageId} completion was rejected because its lease is no longer owned.", message.Id);
                else
                    OpsPilotMetrics.OutboxDelivered(message.Type, "succeeded");
            }
            else
            {
                var error = $"RAG returned {(int)response.StatusCode}";
                await MarkRetryAsync(store, owner, message, error, cancellationToken);
                activity?.SetStatus(ActivityStatusCode.Error, error);
            }
        }
        catch (HttpRequestException exception)
        {
            await MarkRetryAsync(store, owner, message, exception.GetType().Name, cancellationToken);
            activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await MarkRetryAsync(store, owner, message, "Request timed out", cancellationToken);
            activity?.SetStatus(ActivityStatusCode.Error, "Request timed out");
        }
    }

    private async Task DispatchToHandlerAsync(
        PostgresOutboxStore store,
        string owner,
        OutboxDispatchMessage message,
        Activity? activity,
        CancellationToken cancellationToken)
    {
        if (scopeFactory is null)
        {
            await MarkDeadLetterAsync(store, owner, message, "Unknown message type", cancellationToken);
            activity?.SetStatus(ActivityStatusCode.Error, "Unknown message type");
            return;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var handler = scope.ServiceProvider.GetServices<IOutboxMessageHandler>()
            .FirstOrDefault(candidate => candidate.MessageType == message.Type);
        if (handler is null)
        {
            await MarkDeadLetterAsync(store, owner, message, "Unknown message type", cancellationToken);
            activity?.SetStatus(ActivityStatusCode.Error, "Unknown message type");
            return;
        }

        OutboxHandlerResult result;
        try
        {
            result = await handler.HandleAsync(message, new OutboxHandlingContext(MaxAttempts), cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "Outbox handler for {MessageType} failed on message {MessageId}.", message.Type, message.Id);
            result = OutboxHandlerResult.Retry(exception.GetType().Name);
        }

        switch (result)
        {
            case OutboxHandlerResult.SucceededResult:
                if (!await store.MarkSucceededAsync(message.Id, owner, cancellationToken))
                    logger.LogWarning("Outbox message {MessageId} completion was rejected because its lease is no longer owned.", message.Id);
                else
                    OpsPilotMetrics.OutboxDelivered(message.Type, "succeeded");
                break;
            case OutboxHandlerResult.RetryResult retry:
                await MarkRetryAsync(store, owner, message, retry.Error, cancellationToken);
                activity?.SetStatus(ActivityStatusCode.Error, retry.Error);
                break;
            case OutboxHandlerResult.DeadLetterResult deadLetter:
                await MarkDeadLetterAsync(store, owner, message, deadLetter.Error, cancellationToken);
                activity?.SetStatus(ActivityStatusCode.Error, deadLetter.Error);
                break;
        }
    }

    private async Task MarkRetryAsync(
        PostgresOutboxStore store,
        string owner,
        OutboxDispatchMessage message,
        string error,
        CancellationToken cancellationToken)
    {
        var exponentialDelay = Math.Min(300, Math.Pow(2, message.Attempts) * 5);
        var jitter = Random.Shared.Next(0, 1001) / 1000d;
        var delaySeconds = exponentialDelay * (0.8 + (jitter * 0.4));
        if (!await store.MarkFailedAsync(
                message,
                owner,
                error,
                TimeSpan.FromSeconds(delaySeconds),
                MaxAttempts,
                cancellationToken))
        {
            logger.LogWarning("Outbox message {MessageId} retry was rejected because its lease is no longer owned.", message.Id);
        }
        else
        {
            // MarkFailedAsync dead-letters the message once it has used its last attempt.
            OpsPilotMetrics.OutboxDelivered(message.Type, message.Attempts >= MaxAttempts ? "dead_lettered" : "retry");
        }
    }

    private async Task MarkDeadLetterAsync(
        PostgresOutboxStore store,
        string owner,
        OutboxDispatchMessage message,
        string error,
        CancellationToken cancellationToken)
    {
        if (!await store.MarkDeadLetterAsync(message.Id, owner, error, cancellationToken))
            logger.LogWarning("Outbox message {MessageId} dead-letter update was rejected because its lease is no longer owned.", message.Id);
        else
            OpsPilotMetrics.OutboxDelivered(message.Type, "dead_lettered");
    }
}
