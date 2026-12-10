namespace OpsPilot.Domain.Tenancy;

public sealed class Tenant
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool Active { get; set; } = true;
    public byte[] RowVersion { get; set; } = [];
}
