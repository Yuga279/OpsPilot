namespace OpsPilot.Domain.Messaging;

public enum OutboxStatus
{
    Pending,
    Processing,
    Succeeded,
    DeadLettered
}

public sealed class OutboxMessage
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string Type { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = "{}";
    public string CorrelationId { get; set; } = string.Empty;
    public string TraceParent { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset AvailableAtUtc { get; set; }
    public int Attempts { get; set; }
    public string? LockOwner { get; set; }
    public DateTimeOffset? LeaseExpiresAtUtc { get; set; }
    public OutboxStatus Status { get; set; } = OutboxStatus.Pending;
    public string? LastError { get; set; }
}
