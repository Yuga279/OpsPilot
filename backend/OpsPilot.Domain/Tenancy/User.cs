namespace OpsPilot.Domain.Tenancy;

public sealed class User
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Tenant? Tenant { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public Role Role { get; set; } = Role.Viewer;
    public bool Active { get; set; } = true;
    public byte[] RowVersion { get; set; } = [];
}
