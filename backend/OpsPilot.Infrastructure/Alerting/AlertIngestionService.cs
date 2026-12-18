using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpsPilot.Application.Alerting;
using OpsPilot.Application.Observability;
using OpsPilot.Domain.Alerting;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Incidents;
using OpsPilot.Infrastructure.Incidents;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Infrastructure.Alerting;

/// <summary>The authenticated integration a notification came from. The tenant comes from the key, never the body.</summary>
public sealed record AlertIngestionCaller(
    Guid TenantId,
    Guid IntegrationId,
    string IntegrationName,
    AlertIntegrationFormat Format,
    IncidentSeverity DefaultSeverity,
    IncidentEnvironment DefaultEnvironment,
    string ServiceLabel);

/// <summary>What happened to one group: the incident it feeds, if any, and whether this request created it.</summary>
public sealed record AlertGroupOutcome(Guid? IncidentId, string? IncidentNumber, bool Created);

/// <summary>
/// Applies a parsed notification (ADR 0035 decisions 4 and 5). Each group row is locked (<c>FOR UPDATE</c>) while
/// it is processed, so concurrent copies of one notification (an Alertmanager HA pair) open one incident. Incident status never changes
/// here: a cleared alert adds an <see cref="IncidentEventType.AlertResolved"/> event only. PostgreSQL only: the group
/// upsert and lock are SQL.
/// </summary>
public sealed class AlertIngestionService(
    OpsPilotDbContext db,
    IncidentCreator creator,
    TimeProvider clock,
    ILogger<AlertIngestionService> logger)
{
    public const int MaxAttempts = 5;
    private static readonly TimeSpan LastUsedResolution = TimeSpan.FromMinutes(1);

    public async Task<IReadOnlyList<AlertGroupOutcome>> IngestAsync(
        AlertIngestionCaller caller,
        IReadOnlyList<ReceivedAlertGroup> groups,
        string correlationId,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var outcomes = await IngestOnceAsync(caller, groups, correlationId, cancellationToken);
                foreach (var _ in outcomes.Where(x => x.Created))
                    OpsPilotMetrics.AlertIncidentCreated(OpsPilotMetrics.Label(caller.Format));
                await TouchLastUsedAsync(caller.IntegrationId, cancellationToken);
                return outcomes;
            }
            catch (Exception exception) when (attempt < MaxAttempts && IsRetryable(exception))
            {
                // A concurrent notification won the serializable transaction; run again against what it committed.
                db.ChangeTracker.Clear();
                logger.LogInformation("Alert notification for integration {IntegrationId} conflicted (attempt {Attempt}); retrying.",
                    caller.IntegrationId, attempt);
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(10, 40) * attempt), cancellationToken);
            }
        }
    }

    private async Task<IReadOnlyList<AlertGroupOutcome>> IngestOnceAsync(
        AlertIngestionCaller caller,
        IReadOnlyList<ReceivedAlertGroup> groups,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        // Read committed, not serializable: the group row lock is what orders notifications for one group, and a
        // waiter must then see what the lock holder committed instead of failing. Number allocation across groups
        // is still safe: the counter row's xmin check fails the losing save, and the whole attempt is retried.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        // Lock groups in one order, so two requests that share groups cannot deadlock.
        var byHash = groups.Select((group, index) => (group, index, hash: AlertPayloadParser.Sha256Hex(group.GroupKey)))
            .OrderBy(x => x.hash, StringComparer.Ordinal)
            .ToList();
        var outcomes = new AlertGroupOutcome[groups.Count];
        foreach (var (group, index, hash) in byHash)
            outcomes[index] = await IngestGroupAsync(caller, group, hash, now, correlationId, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return outcomes;
    }

    private async Task<AlertGroupOutcome> IngestGroupAsync(
        AlertIngestionCaller caller,
        ReceivedAlertGroup group,
        string hash,
        DateTimeOffset now,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var groupKey = group.GroupKey.Length <= AlertGroup.MaxGroupKeyLength ? group.GroupKey : group.GroupKey[..AlertGroup.MaxGroupKeyLength];
        var groupLabelsJson = AlertIncidentMapping.LabelsJson(group.GroupLabels);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO alerting.alert_groups
                (id, tenant_id, integration_id, group_key_hash, group_key, group_labels_json, current_incident_id, created_at_utc, updated_at_utc)
            VALUES ({Guid.CreateVersion7()}, {caller.TenantId}, {caller.IntegrationId}, {hash}, {groupKey}, {groupLabelsJson}, NULL, {now}, {now})
            ON CONFLICT (integration_id, group_key_hash) DO NOTHING
            """, cancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM alerting.alert_groups WHERE integration_id = {caller.IntegrationId} AND group_key_hash = {hash} FOR UPDATE",
            cancellationToken);
        var row = await db.AlertGroups.SingleAsync(x => x.IntegrationId == caller.IntegrationId && x.GroupKeyHash == hash, cancellationToken);

        // Within one notification the last report of a fingerprint wins.
        var alerts = group.Alerts.GroupBy(x => x.Fingerprint, StringComparer.Ordinal).Select(x => x.Last()).ToList();
        var firing = alerts.Where(x => x.Status == AlertStatus.Firing).ToList();

        var current = row.CurrentIncidentId is { } currentId
            ? await db.Incidents.SingleOrDefaultAsync(x => x.Id == currentId, cancellationToken)
            : null;
        var created = false;
        if (current is null || current.Status == IncidentStatus.Resolved)
        {
            // Only cleared alerts for a group with no open incident: nothing to record.
            if (firing.Count == 0)
                return new AlertGroupOutcome(null, null, false);
            current = await CreateIncidentAsync(caller, firing, current, correlationId, cancellationToken);
            row.CurrentIncidentId = current.Id;
            created = true;
        }

        var actorId = AlertIntegration.ActorIdFor(caller.IntegrationId);
        var stored = created ? [] : await db.Alerts.Where(x => x.IncidentId == current.Id).ToListAsync(cancellationToken);
        var firingBefore = stored.Any(x => x.Status == AlertStatus.Firing);
        foreach (var alert in alerts)
        {
            var existing = stored.FirstOrDefault(x => x.Fingerprint == alert.Fingerprint);
            if (existing is null)
            {
                if (alert.Status == AlertStatus.Resolved)
                    continue;
                existing = new Alert
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = caller.TenantId,
                    GroupId = row.Id,
                    IncidentId = current.Id,
                    Fingerprint = alert.Fingerprint,
                    Status = AlertStatus.Firing,
                    StartsAtUtc = alert.StartsAtUtc ?? now,
                    FirstSeenAtUtc = now,
                };
                Refresh(existing, alert, now);
                db.Alerts.Add(existing);
                stored.Add(existing);
                AddEvent(current, IncidentEventType.AlertFired, actorId, existing.AlertName);
            }
            else if (alert.Status == AlertStatus.Firing)
            {
                if (existing.Status == AlertStatus.Resolved)
                {
                    existing.Status = AlertStatus.Firing;
                    existing.StartsAtUtc = alert.StartsAtUtc ?? now;
                    existing.EndsAtUtc = null;
                    AddEvent(current, IncidentEventType.AlertFired, actorId, AlertIncidentMapping.AlertName(alert));
                }
                Refresh(existing, alert, now);
            }
            else
            {
                if (existing.Status == AlertStatus.Firing)
                {
                    existing.Status = AlertStatus.Resolved;
                    existing.EndsAtUtc = alert.EndsAtUtc ?? now;
                }
                existing.LastSeenAtUtc = now;
            }
        }

        if (firingBefore && stored.All(x => x.Status == AlertStatus.Resolved))
            AddEvent(current, IncidentEventType.AlertResolved, actorId, "All alerts cleared");

        row.GroupLabelsJson = groupLabelsJson;
        row.UpdatedAtUtc = now;
        await db.SaveChangesAsync(cancellationToken);
        return new AlertGroupOutcome(current.Id, current.Number, created);
    }

    private async Task<Incident> CreateIncidentAsync(
        AlertIngestionCaller caller,
        IReadOnlyList<ReceivedAlert> firing,
        Incident? previous,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var lead = firing.OrderBy(x => x.StartsAtUtc ?? DateTimeOffset.MaxValue).ThenBy(x => x.Fingerprint, StringComparer.Ordinal).First();
        var serviceKey = AlertIncidentMapping.ServiceKey(lead.Labels, caller.ServiceLabel);
        var serviceId = serviceKey is null
            ? null
            : await db.IncidentServices.Where(x => x.Key == serviceKey).Select(x => (Guid?)x.Id).SingleOrDefaultAsync(cancellationToken);

        var request = new NewIncident(
            AlertIncidentMapping.Title(lead),
            AlertIncidentMapping.Description(lead, caller.IntegrationName, previous?.Number, serviceKey is not null && serviceId is null ? serviceKey : null),
            AlertIncidentMapping.GroupSeverity(firing, caller.DefaultSeverity),
            AlertIncidentMapping.Environment(lead.Labels, caller.DefaultEnvironment),
            IncidentSource.Alert,
            serviceId,
            AssigneeId: null);
        var incident = await creator.AddAsync(
            caller.TenantId, request, new IncidentActor(AuditActorType.Service, AlertIntegration.ActorIdFor(caller.IntegrationId)),
            correlationId, cancellationToken);
        // Saved now so the group row and alerts can reference it in the same transaction.
        await db.SaveChangesAsync(cancellationToken);
        return incident;
    }

    private static void Refresh(Alert stored, ReceivedAlert alert, DateTimeOffset now)
    {
        stored.AlertName = AlertIncidentMapping.AlertName(alert);
        stored.LabelsJson = AlertIncidentMapping.LabelsJson(alert.Labels);
        stored.AnnotationsJson = AlertIncidentMapping.AnnotationsJson(alert.Annotations);
        stored.GeneratorUrl = alert.GeneratorUrl ?? stored.GeneratorUrl;
        stored.LastSeenAtUtc = now;
    }

    private void AddEvent(Incident incident, IncidentEventType type, string actorId, string value) =>
        db.IncidentEvents.Add(new IncidentEvent
        {
            Id = Guid.CreateVersion7(),
            TenantId = incident.TenantId,
            IncidentId = incident.Id,
            Type = type,
            ActorId = actorId,
            FieldName = "alert",
            ToValue = value,
        });

    /// <summary>Best effort and outside the main transaction, so busy integrations do not conflict on their own row.</summary>
    private async Task TouchLastUsedAsync(Guid integrationId, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var threshold = now - LastUsedResolution;
        try
        {
            await db.AlertIntegrations
                .Where(x => x.Id == integrationId && (x.LastUsedAtUtc == null || x.LastUsedAtUtc < threshold))
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastUsedAtUtc, now), cancellationToken);
        }
        catch (Exception exception) when (exception is DbUpdateException or NpgsqlException or InvalidOperationException)
        {
            logger.LogWarning(exception, "Could not record the last use of alert integration {IntegrationId}.", integrationId);
        }
    }

    private static bool IsRetryable(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is DbUpdateConcurrencyException)
                return true;
            // Unique violation: two first incidents of a tenant both inserting its counter row.
            if (current is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.UniqueViolation })
                return true;
        }
        return false;
    }
}
