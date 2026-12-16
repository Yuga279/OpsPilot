using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Investigations;
using OpsPilot.Domain.Knowledge;
using OpsPilot.Domain.Simulation;
using OpsPilot.Domain.Messaging;
using OpsPilot.Domain.Remediation;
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
    public DbSet<KnowledgeDocument> KnowledgeDocuments => Set<KnowledgeDocument>();
    public DbSet<KnowledgeChunk> KnowledgeChunks => Set<KnowledgeChunk>();
    public DbSet<InvestigationTask> InvestigationTasks => Set<InvestigationTask>();
    public DbSet<InvestigationEvent> InvestigationEvents => Set<InvestigationEvent>();
    public DbSet<IncidentEvidence> IncidentEvidenceItems => Set<IncidentEvidence>();
    public DbSet<RootCauseHypothesis> RootCauseHypotheses => Set<RootCauseHypothesis>();
    public DbSet<ServiceState> ServiceStates => Set<ServiceState>();
    public DbSet<AppliedSimulatedAction> AppliedSimulatedActions => Set<AppliedSimulatedAction>();
    public DbSet<RemediationPlan> RemediationPlans => Set<RemediationPlan>();
    public DbSet<Approval> Approvals => Set<Approval>();
    public DbSet<AgentAction> AgentActions => Set<AgentAction>();
    public DbSet<RecoveryVerification> RecoveryVerifications => Set<RecoveryVerification>();
    public DbSet<IncidentReport> IncidentReports => Set<IncidentReport>();

    /// <summary>The tenant this context is scoped to, or null when it fails closed.</summary>
    public Guid? TenantId => _tenantId;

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

        modelBuilder.Entity<KnowledgeDocument>(entity =>
        {
            entity.ToTable("KnowledgeDocuments", "knowledge");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Title).HasMaxLength(300).IsRequired();
            entity.Property(x => x.FileName).HasMaxLength(260).IsRequired();
            entity.Property(x => x.ContentType).HasMaxLength(100).IsRequired();
            entity.Property(x => x.Sha256).HasMaxLength(64).IsFixedLength().IsUnicode(false).IsRequired();
            entity.Property(x => x.Source).HasMaxLength(200);
            entity.Property(x => x.FailureCode).HasMaxLength(100);
            entity.Property(x => x.FailureMessage).HasMaxLength(2000);
            entity.Property(x => x.EmbeddingIdentity).HasMaxLength(300);
            entity.Property(x => x.StorageKey).HasMaxLength(500).IsRequired();
            entity.Property(x => x.RowVersion).IsRowVersion();
            // Tenant plus SHA-256 is unique among non-deleted documents (ADR 0019).
            entity.HasIndex(x => new { x.TenantId, x.Sha256 })
                .IsUnique()
                .HasFilter($"[Status] <> {(int)KnowledgeDocumentStatus.Deleted}")
                .HasDatabaseName("UX_KnowledgeDocuments_Tenant_Sha256_Active");
            entity.HasIndex(x => new { x.TenantId, x.Status, x.CreatedAtUtc })
                .HasDatabaseName("IX_KnowledgeDocuments_Tenant_Status_Created");
            entity.HasQueryFilter(x => _tenantId != null && x.TenantId == _tenantId);
        });

        modelBuilder.Entity<KnowledgeChunk>(entity =>
        {
            entity.ToTable("KnowledgeChunks", "knowledge");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasMaxLength(100).IsUnicode(false);
            entity.Property(x => x.HeadingPath).HasMaxLength(1000);
            entity.Property(x => x.ContentHash).HasMaxLength(64).IsFixedLength().IsUnicode(false).IsRequired();
            entity.Property(x => x.Text).HasColumnType("nvarchar(max)").IsRequired();
            entity.Property(x => x.EmbeddingIdentity).HasMaxLength(300).IsRequired();
            entity.HasIndex(x => new { x.TenantId, x.DocumentId })
                .HasDatabaseName("IX_KnowledgeChunks_Tenant_Document");
            entity.HasOne<KnowledgeDocument>().WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
            entity.HasQueryFilter(x => _tenantId != null && x.TenantId == _tenantId);
        });

        modelBuilder.Entity<InvestigationTask>(entity =>
        {
            entity.ToTable("InvestigationTasks", "investigations");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.CurrentStep).HasMaxLength(50);
            entity.Property(x => x.IdempotencyKey).HasMaxLength(100).IsRequired();
            entity.Property(x => x.ErrorCode).HasMaxLength(100);
            entity.Property(x => x.ErrorMessage).HasMaxLength(2000);
            entity.Property(x => x.TriageJson).HasColumnType("nvarchar(max)");
            entity.Property(x => x.ProposalJson).HasColumnType("nvarchar(max)");
            entity.Property(x => x.ModelUsageJson).HasColumnType("nvarchar(max)");
            entity.Property(x => x.RowVersion).IsRowVersion();
            // One active task per incident; the status values 0, 1, 2 are Queued, Dispatched and Running.
            entity.HasIndex(x => new { x.TenantId, x.IncidentId })
                .IsUnique()
                .HasFilter($"[Status] IN ({(int)InvestigationTaskStatus.Queued}, {(int)InvestigationTaskStatus.Dispatched}, {(int)InvestigationTaskStatus.Running})")
                .HasDatabaseName("UX_InvestigationTasks_ActivePerIncident");
            entity.HasIndex(x => new { x.TenantId, x.IncidentId, x.IdempotencyKey })
                .IsUnique()
                .HasDatabaseName("UX_InvestigationTasks_Idempotency");
            entity.HasIndex(x => new { x.Status, x.LastEventAtUtc })
                .HasDatabaseName("IX_InvestigationTasks_Status_LastEvent");
            entity.HasOne<Incident>().WithMany().HasForeignKey(x => x.IncidentId);
            entity.HasQueryFilter(x => _tenantId != null && x.TenantId == _tenantId);
        });

        modelBuilder.Entity<InvestigationEvent>(entity =>
        {
            entity.ToTable("InvestigationEvents", "investigations");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Type).HasMaxLength(50).IsRequired();
            entity.Property(x => x.Step).HasMaxLength(50);
            entity.Property(x => x.PayloadJson).HasColumnType("nvarchar(max)").IsRequired();
            entity.HasIndex(x => new { x.TaskId, x.Sequence })
                .IsUnique()
                .HasDatabaseName("UX_InvestigationEvents_Task_Sequence");
            entity.HasOne<InvestigationTask>().WithMany().HasForeignKey(x => x.TaskId);
            entity.HasQueryFilter(x => _tenantId != null && x.TenantId == _tenantId);
        });

        modelBuilder.Entity<IncidentEvidence>(entity =>
        {
            entity.ToTable("IncidentEvidence", "investigations");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.ServiceKey).HasMaxLength(100);
            entity.Property(x => x.RequestKey).HasMaxLength(450).IsRequired();
            entity.Property(x => x.Query).HasMaxLength(200);
            entity.Property(x => x.Summary).HasMaxLength(1000).IsRequired();
            entity.Property(x => x.ResultJson).HasColumnType("nvarchar(max)").IsRequired();
            entity.HasIndex(x => new { x.TaskId, x.RequestKey })
                .IsUnique()
                .HasDatabaseName("UX_IncidentEvidence_Task_RequestKey");
            entity.HasIndex(x => new { x.TenantId, x.IncidentId })
                .HasDatabaseName("IX_IncidentEvidence_Tenant_Incident");
            entity.HasOne<InvestigationTask>().WithMany().HasForeignKey(x => x.TaskId);
            entity.HasQueryFilter(x => _tenantId != null && x.TenantId == _tenantId);
        });

        modelBuilder.Entity<RootCauseHypothesis>(entity =>
        {
            entity.ToTable("RootCauseHypotheses", "investigations");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Title).HasMaxLength(200).IsRequired();
            entity.Property(x => x.Statement).HasMaxLength(4000).IsRequired();
            entity.Property(x => x.SupportingEvidenceIdsJson).HasColumnType("nvarchar(max)").IsRequired();
            entity.Property(x => x.CitedChunkIdsJson).HasColumnType("nvarchar(max)").IsRequired();
            entity.HasIndex(x => new { x.TaskId, x.Rank })
                .IsUnique()
                .HasDatabaseName("UX_RootCauseHypotheses_Task_Rank");
            entity.HasIndex(x => new { x.TenantId, x.IncidentId })
                .HasDatabaseName("IX_RootCauseHypotheses_Tenant_Incident");
            entity.HasOne<InvestigationTask>().WithMany().HasForeignKey(x => x.TaskId);
            entity.HasQueryFilter(x => _tenantId != null && x.TenantId == _tenantId);
        });

        modelBuilder.Entity<ServiceState>(entity =>
        {
            entity.ToTable("ServiceStates", "simulation");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.ServiceKey).HasMaxLength(100).IsRequired();
            entity.Property(x => x.DeployedVersion).HasMaxLength(50).IsRequired();
            entity.Property(x => x.PreviousVersion).HasMaxLength(50);
            entity.Property(x => x.ActiveScenario).HasMaxLength(100);
            entity.Property(x => x.RowVersion).IsRowVersion();
            entity.HasIndex(x => new { x.TenantId, x.ServiceKey })
                .IsUnique()
                .HasDatabaseName("UX_ServiceStates_Tenant_ServiceKey");
            entity.HasQueryFilter(x => _tenantId != null && x.TenantId == _tenantId);
        });

        modelBuilder.Entity<AppliedSimulatedAction>(entity =>
        {
            entity.ToTable("AppliedActions", "simulation");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.IdempotencyKey).HasMaxLength(100).IsRequired();
            entity.Property(x => x.ActionType).HasMaxLength(50).IsRequired();
            entity.Property(x => x.ServiceKey).HasMaxLength(100).IsRequired();
            entity.Property(x => x.OutcomeJson).HasColumnType("nvarchar(max)").IsRequired();
            entity.HasIndex(x => new { x.TenantId, x.IdempotencyKey })
                .IsUnique()
                .HasDatabaseName("UX_AppliedActions_Tenant_Key");
            entity.HasQueryFilter(x => _tenantId != null && x.TenantId == _tenantId);
        });

        modelBuilder.Entity<RemediationPlan>(entity =>
        {
            entity.ToTable("RemediationPlans", "remediation");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.ActionType).HasMaxLength(50).IsRequired();
            entity.Property(x => x.TargetService).HasMaxLength(100).IsRequired();
            entity.Property(x => x.ParametersJson).HasMaxLength(2000).IsRequired();
            entity.Property(x => x.ProposedParametersJson).HasMaxLength(2000).IsRequired();
            entity.Property(x => x.ActionHash).HasMaxLength(64).IsFixedLength().IsUnicode(false).IsRequired();
            entity.Property(x => x.Rationale).HasMaxLength(2000).IsRequired();
            entity.Property(x => x.Justification).HasMaxLength(2000);
            entity.Property(x => x.IdempotencyKey).HasMaxLength(100).IsRequired();
            entity.Property(x => x.RowVersion).IsRowVersion();
            entity.HasIndex(x => new { x.TenantId, x.IncidentId, x.Version })
                .IsUnique()
                .HasDatabaseName("UX_RemediationPlans_Incident_Version");
            entity.HasIndex(x => new { x.TenantId, x.IncidentId, x.IdempotencyKey })
                .IsUnique()
                .HasDatabaseName("UX_RemediationPlans_Idempotency");
            entity.HasOne<Incident>().WithMany().HasForeignKey(x => x.IncidentId);
            entity.HasOne<InvestigationTask>().WithMany().HasForeignKey(x => x.SourceTaskId);
            entity.HasQueryFilter(x => _tenantId != null && x.TenantId == _tenantId);
        });

        modelBuilder.Entity<Approval>(entity =>
        {
            entity.ToTable("Approvals", "remediation");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.ActionHash).HasMaxLength(64).IsFixedLength().IsUnicode(false).IsRequired();
            entity.Property(x => x.Comment).HasMaxLength(2000);
            entity.Property(x => x.DecisionIdempotencyKey).HasMaxLength(100);
            entity.Property(x => x.RowVersion).IsRowVersion();
            entity.Ignore(x => x.JustificationRequired);
            entity.HasIndex(x => x.PlanId).IsUnique().HasDatabaseName("UX_Approvals_Plan");
            entity.HasIndex(x => new { x.Status, x.ExpiresAtUtc }).HasDatabaseName("IX_Approvals_Status_Expires");
            entity.HasIndex(x => new { x.TenantId, x.IncidentId }).HasDatabaseName("IX_Approvals_Tenant_Incident");
            entity.HasOne<RemediationPlan>().WithMany().HasForeignKey(x => x.PlanId);
            entity.HasQueryFilter(x => _tenantId != null && x.TenantId == _tenantId);
        });

        modelBuilder.Entity<AgentAction>(entity =>
        {
            entity.ToTable("AgentActions", "remediation");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.IdempotencyKey).HasMaxLength(100).IsRequired();
            entity.Property(x => x.ActionType).HasMaxLength(50).IsRequired();
            entity.Property(x => x.TargetService).HasMaxLength(100).IsRequired();
            entity.Property(x => x.ParametersJson).HasMaxLength(2000).IsRequired();
            entity.Property(x => x.ResultJson).HasColumnType("nvarchar(max)");
            entity.Property(x => x.ErrorCode).HasMaxLength(100);
            entity.Property(x => x.ErrorMessage).HasMaxLength(2000);
            entity.Property(x => x.RowVersion).IsRowVersion();
            entity.Ignore(x => x.IsTerminal);
            entity.HasIndex(x => new { x.TenantId, x.IdempotencyKey }).IsUnique().HasDatabaseName("UX_AgentActions_Tenant_Key");
            entity.HasIndex(x => x.ApprovalId).IsUnique().HasDatabaseName("UX_AgentActions_Approval");
            entity.HasIndex(x => new { x.TenantId, x.IncidentId }).HasDatabaseName("IX_AgentActions_Tenant_Incident");
            entity.HasOne<RemediationPlan>().WithMany().HasForeignKey(x => x.PlanId);
            entity.HasOne<Approval>().WithMany().HasForeignKey(x => x.ApprovalId);
            entity.HasQueryFilter(x => _tenantId != null && x.TenantId == _tenantId);
        });

        modelBuilder.Entity<RecoveryVerification>(entity =>
        {
            entity.ToTable("RecoveryVerifications", "remediation");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Reason).HasMaxLength(1000).IsRequired();
            entity.Property(x => x.CriteriaJson).HasColumnType("nvarchar(max)").IsRequired();
            entity.Property(x => x.EvidenceIdsJson).HasMaxLength(1000).IsRequired();
            entity.HasIndex(x => x.ActionId).IsUnique().HasDatabaseName("UX_RecoveryVerifications_Action");
            entity.HasIndex(x => new { x.TenantId, x.IncidentId }).HasDatabaseName("IX_RecoveryVerifications_Tenant_Incident");
            entity.HasOne<AgentAction>().WithMany().HasForeignKey(x => x.ActionId);
            entity.HasQueryFilter(x => _tenantId != null && x.TenantId == _tenantId);
        });

        modelBuilder.Entity<IncidentReport>(entity =>
        {
            entity.ToTable("IncidentReports", "remediation");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.FactsJson).HasColumnType("nvarchar(max)");
            entity.Property(x => x.NarrativeJson).HasColumnType("nvarchar(max)");
            entity.Property(x => x.Markdown).HasColumnType("nvarchar(max)");
            entity.Property(x => x.Provider).HasMaxLength(100);
            entity.Property(x => x.Model).HasMaxLength(200);
            entity.Property(x => x.ErrorMessage).HasMaxLength(2000);
            entity.Property(x => x.RowVersion).IsRowVersion();
            entity.HasIndex(x => new { x.TenantId, x.IncidentId, x.Version })
                .IsUnique()
                .HasDatabaseName("UX_IncidentReports_Incident_Version");
            entity.HasOne<Incident>().WithMany().HasForeignKey(x => x.IncidentId);
            entity.HasQueryFilter(x => _tenantId != null && x.TenantId == _tenantId);
        });

        base.OnModelCreating(modelBuilder);
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        RejectAuditMutations();
        ApplyUtcTimes();
        var metrics = MetricObservations.Collect(ChangeTracker);
        var saved = base.SaveChanges(acceptAllChangesOnSuccess);
        metrics.ForEach(record => record());
        return saved;
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        RejectAuditMutations();
        ApplyUtcTimes();
        // Metrics are recorded only once the change has committed (docs/operations/metrics.md).
        var metrics = MetricObservations.Collect(ChangeTracker);
        var saved = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        metrics.ForEach(record => record());
        return saved;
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
            if (entry.Entity is KnowledgeDocument document)
            {
                if (entry.State == EntityState.Added)
                    document.CreatedAtUtc = utcNow;
                document.UpdatedAtUtc = utcNow;
            }
            if (entry.Entity is KnowledgeChunk chunk && entry.State == EntityState.Added)
                chunk.CreatedAtUtc = utcNow;
            if (entry.Entity is OutboxMessage outbox)
            {
                if (entry.State == EntityState.Added)
                {
                    outbox.CreatedAtUtc = utcNow;
                    // A message may be scheduled for later (the Phase 5 verification settle period).
                    if (outbox.AvailableAtUtc == default)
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
            if (entry.Entity is InvestigationTask investigationTask && entry.State == EntityState.Added)
                investigationTask.CreatedAtUtc = utcNow;
            if (entry.Entity is RootCauseHypothesis hypothesis && entry.State == EntityState.Added)
                hypothesis.CreatedAtUtc = utcNow;
            if (entry.Entity is RemediationPlan plan)
            {
                if (entry.State == EntityState.Added)
                    plan.CreatedAtUtc = utcNow;
                plan.UpdatedAtUtc = utcNow;
            }
            if (entry.Entity is Approval approval && entry.State == EntityState.Added && approval.RequestedAtUtc == default)
                approval.RequestedAtUtc = utcNow;
            if (entry.Entity is AgentAction agentAction && entry.State == EntityState.Added)
                agentAction.CreatedAtUtc = utcNow;
            if (entry.Entity is RecoveryVerification verification && entry.State == EntityState.Added)
                verification.VerifiedAtUtc = utcNow;
            if (entry.Entity is IncidentReport report && entry.State == EntityState.Added)
                report.CreatedAtUtc = utcNow;
            if (entry.Entity is AppliedSimulatedAction applied && entry.State == EntityState.Added)
                applied.AppliedAtUtc = utcNow;
            if (entry.Entity is ServiceState serviceState)
            {
                if (entry.State == EntityState.Added && serviceState.LastDeployedAtUtc == default)
                    serviceState.LastDeployedAtUtc = utcNow;
                serviceState.UpdatedAtUtc = utcNow;
            }
        }
    }
}
