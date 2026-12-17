namespace OpsPilot.Worker;

using Npgsql;
using NpgsqlTypes;

public sealed record OutboxDispatchMessage(
    Guid Id,
    Guid TenantId,
    string Type,
    string Payload,
    string CorrelationId,
    string TraceParent,
    int Attempts);

/// <summary>
/// The transactional outbox's claim, lease and completion statements (ADR 0032 row 9). Workers claim rows
/// with <c>FOR UPDATE SKIP LOCKED</c>, so parallel workers never claim the same message, and every later
/// update checks that the caller still owns the lease.
/// </summary>
public sealed class PostgresOutboxStore(string connectionString)
{
    // Status values: 0 Pending, 1 Processing, 2 Succeeded, 3 DeadLetter.

    public async Task<IReadOnlyList<OutboxDispatchMessage>> ClaimBatchAsync(
        string owner,
        int batchSize,
        int maxAttempts,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("A claim owner is required.", nameof(owner));
        if (batchSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(batchSize));
        if (maxAttempts <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxAttempts));
        if (leaseDuration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(leaseDuration));

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // Dead-letter messages that used every attempt and are not held by a live lease.
        await using (var deadLetter = connection.CreateCommand())
        {
            deadLetter.Transaction = transaction;
            deadLetter.CommandText = """
                UPDATE messaging.outbox_messages
                SET status = 3,
                    lock_owner = NULL,
                    lease_expires_at_utc = NULL,
                    last_error = COALESCE(last_error, 'Lease expired after maximum delivery attempts')
                WHERE attempts >= @max_attempts
                  AND (status = 0 OR (status = 1 AND
                      (lease_expires_at_utc IS NULL OR lease_expires_at_utc <= clock_timestamp())));
                """;
            deadLetter.Parameters.Add(new NpgsqlParameter<int>("max_attempts", maxAttempts));
            await deadLetter.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            WITH claimed AS (
                UPDATE messaging.outbox_messages AS m
                SET status = 1,
                    lock_owner = @owner,
                    lease_expires_at_utc = clock_timestamp() + make_interval(secs => @lease_seconds),
                    attempts = m.attempts + 1
                WHERE m.id IN (
                    SELECT id
                    FROM messaging.outbox_messages
                    WHERE status IN (0, 1)
                      AND available_at_utc <= clock_timestamp()
                      AND attempts < @max_attempts
                      AND (lease_expires_at_utc IS NULL OR lease_expires_at_utc <= clock_timestamp())
                    ORDER BY created_at_utc, id
                    LIMIT @batch_size
                    FOR UPDATE SKIP LOCKED)
                RETURNING m.id, m.tenant_id, m.type, m.payload_json, m.correlation_id, m.trace_parent, m.attempts, m.created_at_utc
            )
            SELECT id, tenant_id, type, payload_json, correlation_id, trace_parent, attempts
            FROM claimed
            ORDER BY created_at_utc, id;
            """;
        command.Parameters.Add(new NpgsqlParameter("owner", NpgsqlDbType.Varchar) { Value = owner });
        command.Parameters.Add(new NpgsqlParameter<int>("batch_size", batchSize));
        command.Parameters.Add(new NpgsqlParameter<int>("max_attempts", maxAttempts));
        command.Parameters.Add(new NpgsqlParameter<double>("lease_seconds", Math.Ceiling(leaseDuration.TotalSeconds)));

        var messages = new List<OutboxDispatchMessage>(batchSize);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                messages.Add(new OutboxDispatchMessage(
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
        return messages;
    }

    public Task<bool> ReleaseLeaseAsync(
        OutboxDispatchMessage message,
        string owner,
        CancellationToken cancellationToken = default) =>
        ExecuteOwnedUpdateAsync(
            """
            UPDATE messaging.outbox_messages
            SET status = 0,
                lock_owner = NULL,
                lease_expires_at_utc = NULL,
                attempts = CASE WHEN attempts > 0 THEN attempts - 1 ELSE 0 END
            WHERE id = @id
              AND status = 1
              AND lock_owner = @owner
              AND attempts = @attempts;
            """,
            message.Id,
            owner,
            cancellationToken,
            addAdditionalParameters: command =>
                command.Parameters.Add(new NpgsqlParameter<int>("attempts", message.Attempts)));

    public Task<bool> MarkSucceededAsync(Guid id, string owner, CancellationToken cancellationToken) =>
        ExecuteOwnedUpdateAsync(
            """
            UPDATE messaging.outbox_messages
            SET status = 2,
                lease_expires_at_utc = NULL,
                lock_owner = NULL,
                last_error = NULL
            WHERE id = @id AND status = 1 AND lock_owner = @owner;
            """,
            id,
            owner,
            cancellationToken);

    public Task<bool> MarkDeadLetterAsync(
        Guid id,
        string owner,
        string error,
        CancellationToken cancellationToken) =>
        ExecuteOwnedUpdateAsync(
            """
            UPDATE messaging.outbox_messages
            SET status = 3,
                lease_expires_at_utc = NULL,
                lock_owner = NULL,
                last_error = @error
            WHERE id = @id AND status = 1 AND lock_owner = @owner;
            """,
            id,
            owner,
            cancellationToken,
            error);

    public Task<bool> MarkFailedAsync(
        OutboxDispatchMessage message,
        string owner,
        string error,
        TimeSpan retryDelay,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        if (retryDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(retryDelay));
        if (maxAttempts <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxAttempts));
        return ExecuteOwnedUpdateAsync(
            """
            UPDATE messaging.outbox_messages
            SET status = CASE WHEN attempts >= @max_attempts THEN 3 ELSE 0 END,
                available_at_utc = CASE
                    WHEN attempts >= @max_attempts THEN available_at_utc
                    ELSE clock_timestamp() + make_interval(secs => @delay_seconds)
                END,
                lease_expires_at_utc = NULL,
                lock_owner = NULL,
                last_error = @error
            WHERE id = @id
              AND status = 1
              AND lock_owner = @owner
              AND attempts = @attempts;
            """,
            message.Id,
            owner,
            cancellationToken,
            error,
            command =>
            {
                command.Parameters.Add(new NpgsqlParameter<int>("max_attempts", maxAttempts));
                command.Parameters.Add(new NpgsqlParameter<int>("attempts", message.Attempts));
                // Whole milliseconds, as before: a sub-millisecond delay rounds up.
                command.Parameters.Add(new NpgsqlParameter<double>("delay_seconds", Math.Ceiling(retryDelay.TotalMilliseconds) / 1000d));
            });
    }

    private async Task<bool> ExecuteOwnedUpdateAsync(
        string commandText,
        Guid id,
        string owner,
        CancellationToken cancellationToken,
        string? error = null,
        Action<NpgsqlCommand>? addAdditionalParameters = null)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        command.Parameters.Add(new NpgsqlParameter<Guid>("id", id));
        command.Parameters.Add(new NpgsqlParameter("owner", NpgsqlDbType.Varchar) { Value = owner });
        if (commandText.Contains("@error", StringComparison.Ordinal))
            command.Parameters.Add(new NpgsqlParameter("error", NpgsqlDbType.Varchar) { Value = (object?)error ?? DBNull.Value });
        addAdditionalParameters?.Invoke(command);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }
}
