namespace OpsPilot.Worker;

using System.Data;
using Microsoft.Data.SqlClient;

public sealed record OutboxDispatchMessage(
    Guid Id,
    Guid TenantId,
    string Type,
    string Payload,
    string CorrelationId,
    string TraceParent,
    int Attempts);

public sealed class SqlOutboxStore(string connectionString)
{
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

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE messaging.OutboxMessages
            SET Status = 3,
                LockOwner = NULL,
                LeaseExpiresAtUtc = NULL,
                LastError = COALESCE(LastError, N'Lease expired after maximum delivery attempts')
            WHERE Attempts >= @MaxAttempts
              AND (Status = 0 OR (Status = 1 AND
                  (LeaseExpiresAtUtc IS NULL OR LeaseExpiresAtUtc <= SYSUTCDATETIME())));

            ;WITH next_message AS (
                SELECT TOP (@BatchSize) *
                FROM messaging.OutboxMessages WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE Status IN (0, 1)
                  AND AvailableAtUtc <= SYSUTCDATETIME()
                  AND Attempts < @MaxAttempts
                  AND (LeaseExpiresAtUtc IS NULL OR LeaseExpiresAtUtc <= SYSUTCDATETIME())
                ORDER BY CreatedAtUtc, Id
            )
            UPDATE next_message
            SET Status = 1,
                LockOwner = @Owner,
                LeaseExpiresAtUtc = DATEADD(SECOND, @LeaseSeconds, SYSUTCDATETIME()),
                Attempts = Attempts + 1
            OUTPUT inserted.Id, inserted.TenantId, inserted.Type, inserted.PayloadJson,
                   inserted.CorrelationId, inserted.TraceParent, inserted.Attempts;
            """;
        command.Parameters.Add("@Owner", SqlDbType.NVarChar, 200).Value = owner;
        command.Parameters.Add("@BatchSize", SqlDbType.Int).Value = batchSize;
        command.Parameters.Add("@MaxAttempts", SqlDbType.Int).Value = maxAttempts;
        command.Parameters.Add("@LeaseSeconds", SqlDbType.Int).Value = checked((int)Math.Ceiling(leaseDuration.TotalSeconds));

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
            UPDATE messaging.OutboxMessages
            SET Status = 0,
                LockOwner = NULL,
                LeaseExpiresAtUtc = NULL,
                Attempts = CASE WHEN Attempts > 0 THEN Attempts - 1 ELSE 0 END
            WHERE Id = @Id
              AND Status = 1
              AND LockOwner = @Owner
              AND Attempts = @Attempts;
            """,
            message.Id,
            owner,
            cancellationToken,
            addAdditionalParameters: command =>
                command.Parameters.Add("@Attempts", SqlDbType.Int).Value = message.Attempts);

    public Task<bool> MarkSucceededAsync(Guid id, string owner, CancellationToken cancellationToken) =>
        ExecuteOwnedUpdateAsync(
            """
            UPDATE messaging.OutboxMessages
            SET Status = 2,
                LeaseExpiresAtUtc = NULL,
                LockOwner = NULL,
                LastError = NULL
            WHERE Id = @Id AND Status = 1 AND LockOwner = @Owner;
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
            UPDATE messaging.OutboxMessages
            SET Status = 3,
                LeaseExpiresAtUtc = NULL,
                LockOwner = NULL,
                LastError = @Error
            WHERE Id = @Id AND Status = 1 AND LockOwner = @Owner;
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
            UPDATE messaging.OutboxMessages
            SET Status = CASE WHEN Attempts >= @MaxAttempts THEN 3 ELSE 0 END,
                AvailableAtUtc = CASE
                    WHEN Attempts >= @MaxAttempts THEN AvailableAtUtc
                    ELSE DATEADD(MILLISECOND, @DelayMilliseconds, SYSUTCDATETIME())
                END,
                LeaseExpiresAtUtc = NULL,
                LockOwner = NULL,
                LastError = @Error
            WHERE Id = @Id
              AND Status = 1
              AND LockOwner = @Owner
              AND Attempts = @Attempts;
            """,
            message.Id,
            owner,
            cancellationToken,
            error,
            command =>
            {
                command.Parameters.Add("@MaxAttempts", SqlDbType.Int).Value = maxAttempts;
                command.Parameters.Add("@Attempts", SqlDbType.Int).Value = message.Attempts;
                command.Parameters.Add("@DelayMilliseconds", SqlDbType.Int).Value =
                    checked((int)Math.Ceiling(retryDelay.TotalMilliseconds));
            });
    }

    private async Task<bool> ExecuteOwnedUpdateAsync(
        string commandText,
        Guid id,
        string owner,
        CancellationToken cancellationToken,
        string? error = null,
        Action<SqlCommand>? addAdditionalParameters = null)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        command.Parameters.Add("@Id", SqlDbType.UniqueIdentifier).Value = id;
        command.Parameters.Add("@Owner", SqlDbType.NVarChar, 200).Value = owner;
        if (commandText.Contains("@Error", StringComparison.Ordinal))
            command.Parameters.Add("@Error", SqlDbType.NVarChar, 2000).Value = (object?)error ?? DBNull.Value;
        addAdditionalParameters?.Invoke(command);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }
}
