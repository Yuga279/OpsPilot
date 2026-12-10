using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Messaging;
using OpsPilot.Domain.Tenancy;
using OpsPilot.Domain.Incidents;

namespace OpsPilot.Infrastructure.Persistence;

public sealed class OpsPilotDbContext : DbContext
{
    private readonly Guid? _tenantId;
    private readonly TimeProvider _timeProvider;

    public OpsPilotDbContext(DbContextOptions<OpsPilotDbContext> options, Guid? tenantId = null, TimeProvider? timeProvider = null) : base(options)
    {
        _tenantId = tenantId;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<User> Users => Set<User>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<Service> IncidentServices => Set<Service>();
    public DbSet<Incident> Incidents => Set<Incident>();
    public DbSet<IncidentEvent> IncidentEvents => Set<IncidentEvent>();
    public DbSet<TenantIncidentCounter> TenantIncidentCounters => Set<TenantIncidentCounter>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("dbo");
        modelBuilder.Entity<Tenant>(entity =>
        {
            entity.ToTable("Tenants", "tenancy");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Name).HasMaxLength(200).IsRequired();
            entity.Property(x => x.RowVersion).IsRowVersion();
        });

        modelBuilder.Entity<User>(entity =>
        {
            entity.ToTable("Users", "tenancy");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.DisplayName).HasMaxLength(200).IsRequired();
            entity.Property(x => x.Email).HasMaxLength(320).IsRequired();
            entity.Property(x => x.RowVersion).IsRowVersion();
            entity.HasIndex(x => new { x.TenantId, x.Email }).IsUnique();
            entity.HasOne(x => x.Tenant).WithMany().HasForeignKey(x => x.TenantId);
            entity.HasQueryFilter(x => _tenantId != null && x.TenantId == _tenantId);
        });

        modelBuilder.Entity<AuditEvent>(entity =>
        {
            entity.ToTable("AuditEvents", "audit");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Action).HasMaxLength(200).IsRequired();
            entity.Property(x => x.ResourceType).HasMaxLength(200).IsRequired();
            entity.Property(x => x.ResourceId).HasMaxLength(200).IsRequired();
            entity.Property(x => x.CorrelationId).HasMaxLength(200).IsRequired();
            entity.Property(x => x.DetailsJson).HasColumnType("nvarchar(max)").IsRequired();
            entity.HasQueryFilter(x => _tenantId != null && x.TenantId == _tenantId);
        });

        modelBuilder.Entity<OutboxMessage>(entity =>
        {
            entity.ToTable("OutboxMessages", "messaging");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Type).HasMaxLength(200).IsRequired();
            entity.Property(x => x.PayloadJson).HasColumnType("nvarchar(max)").IsRequired();
            entity.Property(x => x.CorrelationId).HasMaxLength(200).IsRequired();
            entity.Property(x => x.TraceParent).HasMaxLength(200).IsRequired();
            entity.Property(x => x.LastError).HasMaxLength(2000);
            entity.HasIndex(x => new { x.Status, x.AvailableAtUtc });
            entity.HasQueryFilter(x => _tenantId != null && x.TenantId == _tenantId);
        });

        modelBuilder.Entity<Service>(entity =>
        {
            entity.ToTable("Services", "incidents");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Key).HasMaxLength(100).IsRequired();
            entity.Property(x => x.Name).HasMaxLength(200).IsRequired();
            entity.Property(x => x.Description).HasMaxLength(10_000);
            entity.HasIndex(x => new { x.TenantId, x.Key }).IsUnique();
            entity.HasQueryFilter(x => _tenantId != null && x.TenantId == _tenantId);
        });

        modelBuilder.Entity<TenantIncidentCounter>(entity =>
        {
            entity.ToTable("TenantIncidentCounters", "incidents");
            entity.HasKey(x => x.TenantId);
            entity.Property(x => x.RowVersion).IsRowVersion();
            entity.Property(x => x.NextIncidentNumber).IsRequired();
            entity.HasQueryFilter(x => _tenantId != null && x.TenantId == _tenantId);
        });

        modelBuilder.Entity<Incident>(entity =>
        {
            entity.ToTable("Incidents", "incidents");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Number).HasMaxLength(10).IsRequired();
            entity.Property(x => x.Title).HasMaxLength(200).IsRequired();
            entity.Property(x => x.Description).HasMaxLength(10_000);
            entity.Property(x => x.ResolutionNote).HasMaxLength(10_000);
            entity.Property(x => x.RowVersion).IsRowVersion();
            entity.HasIndex(x => new { x.TenantId, x.Number }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.Status, x.CreatedAtUtc });
            entity.HasIndex(x => new { x.TenantId, x.AssigneeId });
            entity.HasIndex(x => new { x.TenantId, x.ServiceId });
            entity.HasOne(x => x.Service).WithMany().HasForeignKey(x => x.ServiceId);
            entity.HasOne(x => x.Assignee).WithMany().HasForeignKey(x => x.AssigneeId);
            entity.HasQueryFilter(x => _tenantId != null && x.TenantId == _tenantId);
        });

        modelBuilder.Entity<IncidentEvent>(entity =>
        {
            entity.ToTable("IncidentEvents", "incidents");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.ActorId).HasMaxLength(200).IsRequired();
            entity.Property(x => x.FieldName).HasMaxLength(100);
            entity.Property(x => x.FromValue).HasMaxLength(10_000);
            entity.Property(x => x.ToValue).HasMaxLength(10_000);
            entity.HasIndex(x => new { x.TenantId, x.IncidentId, x.OccurredAtUtc });
            entity.HasOne<Incident>().WithMany(x => x.Events).HasForeignKey(x => x.IncidentId);
            entity.HasQueryFilter(x => _tenantId != null && x.TenantId == _tenantId);
        });

        base.OnModelCreating(modelBuilder);
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        RejectAuditMutations();
        ApplyUtcTimes();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        RejectAuditMutations();
        ApplyUtcTimes();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void RejectAuditMutations()
    {
        var mutated = ChangeTracker.Entries<AuditEvent>().Any(x => x.State is EntityState.Modified or EntityState.Deleted);
        if (mutated)
            throw new InvalidOperationException("Audit events are append-only.");
    }

    private void ApplyUtcTimes()
    {
        var utcNow = _timeProvider.GetUtcNow();
        foreach (var entry in ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified))
                continue;

            if (entry.Entity is AuditEvent auditEvent && entry.State == EntityState.Added)
                auditEvent.OccurredAtUtc = utcNow;
            if (entry.Entity is OutboxMessage outbox)
            {
                if (entry.State == EntityState.Added)
                {
                    outbox.CreatedAtUtc = utcNow;
                    outbox.AvailableAtUtc = utcNow;
                }
            }
            if (entry.Entity is Incident incident && entry.State == EntityState.Added)
            {
                incident.CreatedAtUtc = utcNow;
                incident.UpdatedAtUtc = utcNow;
            }
            else if (entry.Entity is Incident incidentModified && entry.State == EntityState.Modified)
            {
                incidentModified.UpdatedAtUtc = utcNow;
            }
            if (entry.Entity is IncidentEvent incidentEvent && entry.State == EntityState.Added)
                incidentEvent.OccurredAtUtc = utcNow;
        }
    }
}
