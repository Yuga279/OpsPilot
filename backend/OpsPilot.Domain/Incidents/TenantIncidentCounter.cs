namespace OpsPilot.Domain.Incidents;

public sealed class TenantIncidentCounter
{
    public Guid TenantId { get; set; }
    public int NextIncidentNumber { get; set; } = 1;
    public byte[] RowVersion { get; set; } = [];
}
