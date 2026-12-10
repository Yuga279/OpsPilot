namespace OpsPilot.Worker;

/// <summary>Handles one outbox message type. Handlers must be idempotent (at-least-once delivery).</summary>
public interface IOutboxMessageHandler
{
    string MessageType { get; }

    Task<OutboxHandlerResult> HandleAsync(OutboxDispatchMessage message, OutboxHandlingContext context, CancellationToken cancellationToken);
}

/// <param name="MaxAttempts">The delivery attempt limit; the last attempt must record a final outcome.</param>
public sealed record OutboxHandlingContext(int MaxAttempts)
{
    public bool IsFinalAttempt(OutboxDispatchMessage message) => message.Attempts >= MaxAttempts;
}

public abstract record OutboxHandlerResult
{
    public static OutboxHandlerResult Succeeded { get; } = new SucceededResult();

    public static OutboxHandlerResult Retry(string error) => new RetryResult(error);

    public static OutboxHandlerResult DeadLetter(string error) => new DeadLetterResult(error);

    public sealed record SucceededResult : OutboxHandlerResult;

    public sealed record RetryResult(string Error) : OutboxHandlerResult;

    public sealed record DeadLetterResult(string Error) : OutboxHandlerResult;
}
