using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Application.Investigations;
using OpsPilot.Application.Remediation;
using OpsPilot.Application.Reports;
using OpsPilot.Domain.Investigations;
using OpsPilot.Domain.Remediation;
using OpsPilot.Infrastructure.Persistence;
using OpsPilot.Worker.Knowledge;

namespace OpsPilot.Worker.Remediation;

/// <summary>Builds the report's fact sections from SQL only (ADR 0028).</summary>
public static class ReportFactsBuilder
{
    public static async Task<ReportFacts> BuildAsync(OpsPilotDbContext db, Guid incidentId, CancellationToken cancellationToken)
    {
        var incident = await db.Incidents.AsNoTracking().Include(x => x.Service).SingleAsync(x => x.Id == incidentId, cancellationToken);
        var names = await db.Users.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.DisplayName, cancellationToken);
        string Name(string actorId) => Guid.TryParse(actorId, out var id) && names.TryGetValue(id, out var name) ? name : actorId;
        string? NameOf(Guid? id) => id is { } value ? names.GetValueOrDefault(value) ?? value.ToString() : null;

        var events = await db.IncidentEvents.AsNoTracking().Where(x => x.IncidentId == incidentId).ToListAsync(cancellationToken);
        var tasks = await db.InvestigationTasks.AsNoTracking().Where(x => x.IncidentId == incidentId).ToListAsync(cancellationToken);
        var plans = await db.RemediationPlans.AsNoTracking().Where(x => x.IncidentId == incidentId).OrderBy(x => x.Version).ToListAsync(cancellationToken);
        var approvals = await db.Approvals.AsNoTracking().Where(x => x.IncidentId == incidentId).OrderBy(x => x.PlanVersion).ToListAsync(cancellationToken);
        var actions = await db.AgentActions.AsNoTracking().Where(x => x.IncidentId == incidentId).ToListAsync(cancellationToken);
        var verifications = await db.RecoveryVerifications.AsNoTracking().Where(x => x.IncidentId == incidentId).ToListAsync(cancellationToken);

        var timeline = new List<ReportTimelineEntry>();
        foreach (var item in events)
        {
            var summary = item.Type switch
            {
                Domain.Incidents.IncidentEventType.Created => "Incident created",
                Domain.Incidents.IncidentEventType.StatusChanged => $"Status {item.FromValue} → {item.ToValue}",
                Domain.Incidents.IncidentEventType.Reopened => $"Reopened ({item.FromValue} → {item.ToValue})",
                Domain.Incidents.IncidentEventType.Assigned => $"Assigned to {NameOf(Guid.TryParse(item.ToValue, out var a) ? a : null) ?? "nobody"}",
                _ => $"{item.FieldName} changed",
            };
            timeline.Add(new ReportTimelineEntry(item.OccurredAtUtc, "Incident", $"{summary} by {Name(item.ActorId)}", item.Id.ToString()));
        }
        foreach (var task in tasks)
        {
            timeline.Add(new ReportTimelineEntry(task.CreatedAtUtc, "Investigation", $"Investigation started by {Name(task.CreatedByUserId.ToString())}", task.Id.ToString()));
            if (task.CompletedAtUtc is { } completed)
                timeline.Add(new ReportTimelineEntry(completed, "Investigation",
                    $"Investigation {task.Status}{(task.ErrorCode is null ? string.Empty : $" ({task.ErrorCode})")}", task.Id.ToString()));
        }
        foreach (var approval in approvals)
        {
            timeline.Add(new ReportTimelineEntry(approval.RequestedAtUtc, "Approval",
                $"Approval requested for plan v{approval.PlanVersion} by {NameOf(approval.RequestedByUserId)} (risk {approval.RiskLevel})", approval.Id.ToString()));
            if (approval.DecidedAtUtc is { } decided)
                timeline.Add(new ReportTimelineEntry(decided, "Approval", $"Plan v{approval.PlanVersion} {approval.Status} by {NameOf(approval.DecidedByUserId)}", approval.Id.ToString()));
            else if (approval.Status is ApprovalStatus.Expired or ApprovalStatus.Invalidated)
                timeline.Add(new ReportTimelineEntry(approval.ExpiresAtUtc < DateTimeOffset.MaxValue ? approval.ExpiresAtUtc : approval.RequestedAtUtc,
                    "Approval", $"Approval for plan v{approval.PlanVersion} {approval.Status}", approval.Id.ToString()));
        }
        foreach (var action in actions)
        {
            if (action.StartedAtUtc is { } started)
                timeline.Add(new ReportTimelineEntry(started, "Action", $"{action.ActionType} on {action.TargetService} started", action.Id.ToString()));
            if (action.CompletedAtUtc is { } done)
                timeline.Add(new ReportTimelineEntry(done, "Action", $"{action.ActionType} on {action.TargetService} {action.Status} (attempt {action.Attempt})", action.Id.ToString()));
        }
        foreach (var verification in verifications)
            timeline.Add(new ReportTimelineEntry(verification.VerifiedAtUtc, "Verification", $"Recovery verification: {verification.Outcome}", verification.Id.ToString()));

        // Hypotheses from the investigation the latest plan came from, else the latest one with results.
        var sourceTaskId = plans.LastOrDefault()?.SourceTaskId;
        var hypotheses = await db.RootCauseHypotheses.AsNoTracking().Where(x => x.IncidentId == incidentId).ToListAsync(cancellationToken);
        var chosenTask = sourceTaskId is { } source && hypotheses.Any(h => h.TaskId == source)
            ? source
            : tasks.Where(t => hypotheses.Any(h => h.TaskId == t.Id)).OrderByDescending(t => t.CreatedAtUtc).Select(t => (Guid?)t.Id).FirstOrDefault();
        var chosen = hypotheses.Where(h => h.TaskId == chosenTask).OrderBy(h => h.Rank).ToList();
        var evidenceIds = chosen.SelectMany(h => ReadList<Guid>(h.SupportingEvidenceIdsJson)).Distinct().ToList();
        var evidence = evidenceIds.Count == 0
            ? new Dictionary<Guid, IncidentEvidence>()
            : await db.IncidentEvidenceItems.AsNoTracking().Where(x => evidenceIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        var hypothesisFacts = chosen.Select(h => new ReportHypothesisFact(
            h.Id, h.Rank, h.Title, h.Statement, h.Confidence, h.Status.ToString(),
            ReadList<Guid>(h.SupportingEvidenceIdsJson).Where(evidence.ContainsKey)
                .Select(id => new ReportEvidenceFact(id, evidence[id].Kind.ToString(), evidence[id].Summary)).ToList())).ToList();

        var chunkIds = chosen.SelectMany(h => ReadList<string>(h.CitedChunkIdsJson)).Distinct(StringComparer.Ordinal).ToList();
        var chunks = chunkIds.Count == 0
            ? []
            : await db.KnowledgeChunks.AsNoTracking().Where(c => chunkIds.Contains(c.Id)).ToListAsync(cancellationToken);
        var documentIds = chunks.Select(c => c.DocumentId).Distinct().ToList();
        var titles = documentIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.KnowledgeDocuments.AsNoTracking().Where(d => documentIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.Title, cancellationToken);
        var references = chunks.OrderBy(c => chunkIds.IndexOf(c.Id))
            .Select(c => new ReportRunbookReference(c.Id, c.DocumentId, titles.GetValueOrDefault(c.DocumentId, "Knowledge document"), c.HeadingPath)).ToList();

        var remediation = plans.Select(plan =>
        {
            var action = actions.SingleOrDefault(a => a.PlanId == plan.Id);
            return new ReportRemediationFact(plan.Id, plan.Version, plan.ActionType, plan.TargetService, plan.Environment.ToString(),
                ActionParameters.FromJson(plan.ParametersJson), plan.RiskLevel.ToString(), plan.Status.ToString(),
                action is null ? null : new ReportActionFact(action.Id, action.Status.ToString(), action.Attempt));
        }).ToList();
        var approvalFacts = approvals.Select(a => new ReportApprovalFact(
            a.Id, a.PlanVersion, a.Status.ToString(), NameOf(a.RequestedByUserId), NameOf(a.DecidedByUserId), a.Comment, a.DecidedAtUtc)).ToList();

        var latestVerification = verifications.OrderByDescending(v => v.VerifiedAtUtc).FirstOrDefault();
        var verificationFact = latestVerification is null
            ? null
            : new ReportVerificationFact(latestVerification.ActionId, latestVerification.Outcome.ToString(), latestVerification.Reason,
                RemediationMapper.ToResponse(latestVerification).Criteria);

        return new ReportFacts(
            new ReportIncidentFacts(incident.Id, incident.Number, incident.Title, incident.Severity.ToString(), incident.Environment.ToString(),
                incident.Status.ToString(), incident.Service?.Key, incident.CreatedAtUtc, incident.ResolvedAtUtc, incident.ResolutionNote,
                incident.ManualResolution),
            timeline.OrderBy(t => t.AtUtc).ThenBy(t => t.RefId, StringComparer.Ordinal).ToList(),
            hypothesisFacts, references, remediation, approvalFacts, verificationFact);
    }

    private static List<T> ReadList<T>(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<T>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

/// <summary>
/// <c>Report.Generate</c> (ADR 0028): render the facts from SQL, ask the Agent Runtime for the narrative, validate
/// it against the facts, and store the report. When the run fails the facts are still stored and shown.
/// </summary>
public sealed class GenerateReportHandler(
    ITenantDbContextFactory contextFactory,
    IReportNarrativeClient narrativeClient,
    TimeProvider timeProvider,
    ILogger<GenerateReportHandler> logger) : IOutboxMessageHandler
{
    public string MessageType => RemediationMessageTypes.GenerateReport;

    public async Task<OutboxHandlerResult> HandleAsync(OutboxDispatchMessage message, OutboxHandlingContext context, CancellationToken cancellationToken)
    {
        var payload = RemediationOutbox.Read<ReportMessagePayload>(message.Payload);
        if (payload is null || payload.ReportId == Guid.Empty)
            return OutboxHandlerResult.DeadLetter("Invalid report payload");

        await using var db = contextFactory.Create(message.TenantId);
        var report = await db.IncidentReports.SingleOrDefaultAsync(x => x.Id == payload.ReportId, cancellationToken);
        if (report is null)
            return OutboxHandlerResult.DeadLetter("Report not found");
        if (report.Status != IncidentReportStatus.Generating)
            return OutboxHandlerResult.Succeeded;

        var facts = await ReportFactsBuilder.BuildAsync(db, report.IncidentId, cancellationToken);
        report.FactsJson = ReportJson.Serialize(facts);
        var runtimeContext = new AgentRuntimeRequestContext(message.TenantId, message.CorrelationId, message.Id.ToString(),
            $"report:{report.Id:D}", Activity.Current?.Id ?? message.TraceParent);

        NarrativeResult result;
        try
        {
            result = await narrativeClient.GenerateAsync(runtimeContext, report.Id, facts, cancellationToken);
        }
        catch (AgentRuntimeException exception) when (exception.Retryable && !context.IsFinalAttempt(message))
        {
            logger.LogWarning("Report run {ReportId} failed with {Code}; retrying.", report.Id, exception.Code);
            return OutboxHandlerResult.Retry(exception.Code);
        }
        catch (AgentRuntimeException exception)
        {
            return await FailAsync(db, report, facts, $"The report run failed: {exception.Message}", message.CorrelationId, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Any other error is retried, and on the final attempt the report is failed, so it never stays
            // Generating (and the report page never polls forever).
            logger.LogError(exception, "Report run {ReportId} failed unexpectedly.", report.Id);
            if (!context.IsFinalAttempt(message))
                return OutboxHandlerResult.Retry("report_run_error");
            return await FailAsync(db, report, facts, "The report run failed unexpectedly.", message.CorrelationId, cancellationToken);
        }

        if (ReportNarrativeValidator.Validate(result.Narrative, result.ReferencedIds, facts) is { } rejection)
        {
            logger.LogWarning("Report run {ReportId} returned a narrative that failed validation: {Reason}", report.Id, rejection);
            return await FailAsync(db, report, facts, $"The narrative was rejected: {rejection}", message.CorrelationId, cancellationToken);
        }

        var now = timeProvider.GetUtcNow();
        report.Status = IncidentReportStatus.Ready;
        report.NarrativeJson = ReportJson.Serialize(result.Narrative);
        report.Provider = Clip(result.Provider, 100);
        report.Model = Clip(result.Model, 200);
        report.GeneratedAtUtc = now;
        report.Markdown = ReportMarkdownRenderer.Render(facts, result.Narrative, report.Provider, report.Model, report.Version, now);
        RemediationWorker.Audit(db, report.TenantId, "report.ready", "IncidentReport", report.Id, message.CorrelationId,
            new { report.IncidentId, report.Version, report.Provider, report.Model, fallback = result.Fallback });
        return await RemediationWorker.TrySaveAsync(db, cancellationToken)
            ? OutboxHandlerResult.Succeeded
            : OutboxHandlerResult.Retry("Report changed concurrently");
    }

    private async Task<OutboxHandlerResult> FailAsync(
        OpsPilotDbContext db, IncidentReport report, ReportFacts facts, string reason, string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        report.Status = IncidentReportStatus.Failed;
        report.ErrorMessage = Clip(reason, 2000);
        report.GeneratedAtUtc = now;
        report.Markdown = ReportMarkdownRenderer.Render(facts, null, null, null, report.Version, now);
        RemediationWorker.Audit(db, report.TenantId, "report.failed", "IncidentReport", report.Id, correlationId,
            new { report.IncidentId, report.Version, reason = report.ErrorMessage });
        return await RemediationWorker.TrySaveAsync(db, cancellationToken)
            ? OutboxHandlerResult.Succeeded
            : OutboxHandlerResult.Retry("Report changed concurrently");
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
}

/// <summary>Expires pending approvals 30 minutes after they were requested (ADR 0025), across all tenants.</summary>
public sealed class ApprovalExpiryJob(
    DbContextOptions<OpsPilotDbContext> dbOptions,
    ITenantDbContextFactory contextFactory,
    RemediationOptions options,
    TimeProvider timeProvider,
    ILogger<ApprovalExpiryJob> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.ExpiryScanInterval, timeProvider);
        try
        {
            do
            {
                try
                {
                    await ScanOnceAsync(stoppingToken);
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(exception, "The approval expiry scan failed; retrying at the next interval.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One pass over every tenant's overdue approvals. Public so tests can run it with a fake clock.</summary>
    public async Task<int> ScanOnceAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        List<(Guid Id, Guid TenantId)> overdue;
        // Like the investigation watchdog, only this identifier query crosses tenants; each change below goes
        // through a context scoped to the approval's own tenant.
        await using (var scan = new OpsPilotDbContext(dbOptions, tenantId: null, timeProvider))
        {
            overdue = (await scan.Approvals.IgnoreQueryFilters().AsNoTracking()
                    .Where(x => x.Status == ApprovalStatus.Pending && x.ExpiresAtUtc <= now)
                    .Select(x => new { x.Id, x.TenantId })
                    .ToListAsync(cancellationToken))
                .Select(x => (x.Id, x.TenantId)).ToList();
        }

        var expired = 0;
        foreach (var (id, tenantId) in overdue)
        {
            try
            {
                await using var db = contextFactory.Create(tenantId);
                var approval = await db.Approvals.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
                if (approval is null || !approval.IsExpiredAt(now))
                    continue;
                var plan = await db.RemediationPlans.SingleAsync(x => x.Id == approval.PlanId, cancellationToken);
                var incident = await db.Incidents.SingleAsync(x => x.Id == approval.IncidentId, cancellationToken);
                if (RemediationLifecycle.Expire(approval, plan, incident) is { } statusEvent)
                    db.IncidentEvents.Add(statusEvent);
                RemediationWorker.Audit(db, tenantId, "approval.expire", "Approval", approval.Id, $"approval-expiry-{approval.Id:N}",
                    new { approval.IncidentId, approval.PlanId, approval.PlanVersion, approval.ExpiresAtUtc });
                if (await RemediationWorker.TrySaveAsync(db, cancellationToken))
                    expired++;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(exception, "The expiry job could not expire approval {ApprovalId}.", id);
            }
        }
        return expired;
    }
}
