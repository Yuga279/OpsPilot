using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpsPilot.Application.Investigations;
using OpsPilot.Application.Remediation;

namespace OpsPilot.Application.Reports;

// Fact sections rendered from SQL (ADR 0028); see docs/api-contracts/remediation-v1.md section 3, ReportFacts.

public sealed record ReportIncidentFacts(
    Guid Id, string Number, string Title, string Severity, string Environment, string Status, string? Service,
    DateTimeOffset CreatedAtUtc, DateTimeOffset? ResolvedAtUtc, string? ResolutionNote, bool ManualResolution);

public sealed record ReportTimelineEntry(DateTimeOffset AtUtc, string Kind, string Summary, string RefId);

public sealed record ReportEvidenceFact(Guid Id, string Kind, string Summary);

public sealed record ReportHypothesisFact(
    Guid Id, int Rank, string Title, string Statement, double Confidence, string Status, IReadOnlyList<ReportEvidenceFact> Evidence);

public sealed record ReportRunbookReference(string ChunkId, Guid DocumentId, string DocumentTitle, string? HeadingPath);

public sealed record ReportActionFact(Guid Id, string Status, int Attempt);

public sealed record ReportRemediationFact(
    Guid PlanId, int Version, string ActionType, string TargetService, string Environment,
    IReadOnlyDictionary<string, object> Parameters, string RiskLevel, string Status, ReportActionFact? Action);

public sealed record ReportApprovalFact(
    Guid Id, int PlanVersion, string Status, string? RequestedBy, string? DecidedBy, string? Comment, DateTimeOffset? DecidedAtUtc);

public sealed record ReportVerificationFact(Guid ActionId, string Outcome, string Reason, IReadOnlyList<CriterionResponse> Criteria);

public sealed record ReportFacts(
    ReportIncidentFacts Incident,
    IReadOnlyList<ReportTimelineEntry> Timeline,
    IReadOnlyList<ReportHypothesisFact> Hypotheses,
    IReadOnlyList<ReportRunbookReference> RunbookReferences,
    IReadOnlyList<ReportRemediationFact> Remediation,
    IReadOnlyList<ReportApprovalFact> Approvals,
    ReportVerificationFact? Verification);

public sealed record ReportNarrative(string Summary, IReadOnlyList<string> OutstandingRisks, IReadOnlyList<string> FollowUps);

public sealed record ReportResponse(
    Guid Id, Guid IncidentId, int Version, string Status, string Trigger, ReportFacts? Facts, ReportNarrative? Narrative,
    string? Markdown, string? Provider, string? Model, string? ErrorMessage, DateTimeOffset CreatedAtUtc, DateTimeOffset? GeneratedAtUtc);

/// <summary>What the Agent Runtime returned for a report run (contract section 4).</summary>
public sealed record NarrativeResult(ReportNarrative Narrative, IReadOnlyList<string> ReferencedIds, string Provider, string Model, bool Fallback);

/// <summary>Port for <c>POST /v1/reports</c> on the Agent Runtime; implemented in OpsPilot.Integrations.</summary>
public interface IReportNarrativeClient
{
    Task<NarrativeResult> GenerateAsync(AgentRuntimeRequestContext context, Guid reportId, ReportFacts facts, CancellationToken cancellationToken);
}

public static class ReportJson
{
    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, InvestigationMapper.WebJson);

    public static T? Deserialize<T>(string? json) where T : class => InvestigationMapper.Deserialize<T>(json);
}

/// <summary>
/// Checks the model-written narrative against the recorded facts (ADR 0028). The narrative may not refer to evidence,
/// actions or approvals that do not exist.
/// </summary>
public static partial class ReportNarrativeValidator
{
    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b")]
    private static partial Regex GuidPattern();

    [GeneratedRegex(@"[a-z][a-z0-9+.-]*:/{1,}|\bwww\.|\]\s*\(|\bmailto:|\bdata:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LinkPattern();

    private static readonly (string ActionType, Regex Pattern)[] ActionMentions =
    [
        // Only wording that says the action was carried out counts: "the service restarts cleanly" or "scale up if it
        // recurs" describe behaviour or advice, not an action that happened.
        ("RestartService", new Regex(@"\b(RestartService|restarted|restart\s+(was|of))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("ScaleDeployment", new Regex(@"\b(ScaleDeployment|scaled|scale-out\s+was|scaling\s+(up|out|down)\s+(was|of))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("RollbackDeployment", new Regex(@"\b(RollbackDeployment|roll(ed|ing)?[\s-]?back|rollback)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
    ];

    private static readonly Regex ApprovalMention = new(@"\b(approv(al|als|ed|er|ing))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static IReadOnlySet<string> KnownIds(ReportFacts facts)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { facts.Incident.Id.ToString("D") };
        foreach (var hypothesis in facts.Hypotheses)
        {
            ids.Add(hypothesis.Id.ToString("D"));
            foreach (var evidence in hypothesis.Evidence)
                ids.Add(evidence.Id.ToString("D"));
        }
        foreach (var plan in facts.Remediation)
        {
            if (plan.Action is { } action)
                ids.Add(action.Id.ToString("D"));
        }
        foreach (var approval in facts.Approvals)
            ids.Add(approval.Id.ToString("D"));
        if (facts.Verification is { } verification)
            ids.Add(verification.ActionId.ToString("D"));
        return ids;
    }

    /// <returns>Null when the narrative is acceptable, otherwise the reason it was rejected.</returns>
    public static string? Validate(ReportNarrative narrative, IReadOnlyList<string> referencedIds, ReportFacts facts)
    {
        if (string.IsNullOrWhiteSpace(narrative.Summary) || narrative.Summary.Length > 2000)
            return "The narrative summary is empty or longer than 2000 characters.";
        if (narrative.OutstandingRisks.Count > 5 || narrative.FollowUps.Count > 5
            || narrative.OutstandingRisks.Concat(narrative.FollowUps).Any(item => string.IsNullOrWhiteSpace(item) || item.Length > 500))
            return "A narrative list has more than 5 items or an item that is empty or longer than 500 characters.";

        var known = KnownIds(facts);
        var allowedInText = new HashSet<string>(known, StringComparer.OrdinalIgnoreCase);
        foreach (var reference in facts.RunbookReferences)
            allowedInText.Add(reference.DocumentId.ToString("D"));
        if (referencedIds.FirstOrDefault(id => !known.Contains(id)) is { } unknown)
            return "The narrative references an ID that is not a record in this report.";

        var texts = new[] { narrative.Summary }.Concat(narrative.OutstandingRisks).Concat(narrative.FollowUps).ToList();
        // The narrative is model-written and may carry injected content: links could leak data or phish once the
        // Markdown is opened in a previewer, so it may not contain any.
        if (texts.Any(text => LinkPattern().IsMatch(text)))
            return "The narrative contains a link or URL, which is not allowed.";
        foreach (var text in texts)
        {
            foreach (Match match in GuidPattern().Matches(text))
            {
                if (!allowedInText.Contains(match.Value))
                    return "The narrative mentions an ID that is not a record in this report.";
            }
        }

        // The summary describes what happened; it may only name actions and approvals that exist.
        var executedTypes = facts.Remediation.Where(plan => plan.Action is not null).Select(plan => plan.ActionType).ToHashSet(StringComparer.Ordinal);
        foreach (var (actionType, pattern) in ActionMentions)
        {
            if (pattern.IsMatch(narrative.Summary) && !executedTypes.Contains(actionType))
                return $"The narrative summary describes a {actionType} action that does not exist.";
        }
        if (ApprovalMention.IsMatch(narrative.Summary) && facts.Approvals.Count == 0)
            return "The narrative summary describes an approval that does not exist.";
        return null;
    }

}

/// <summary>Renders the report Markdown: the fact part from SQL and, when present, the labelled narrative part.</summary>
public static partial class ReportMarkdownRenderer
{
    public static string Render(ReportFacts facts, ReportNarrative? narrative, string? provider, string? model, int version, DateTimeOffset generatedAtUtc)
    {
        var md = new StringBuilder();
        var incident = facts.Incident;
        md.AppendLine($"# Incident report {Escape(incident.Number)}: {Escape(incident.Title)}");
        md.AppendLine();
        md.AppendLine($"Report version {version}, generated {Time(generatedAtUtc)}.");
        md.AppendLine();
        md.AppendLine("## Facts");
        md.AppendLine();
        md.AppendLine("_Recorded by OpsPilot. These sections come from the incident's records, not from a model._");
        md.AppendLine();

        md.AppendLine("### Incident summary");
        md.AppendLine();
        md.AppendLine($"- Status: {incident.Status}");
        md.AppendLine($"- Severity: {incident.Severity}");
        md.AppendLine($"- Environment: {incident.Environment}");
        md.AppendLine($"- Service: {Escape(incident.Service ?? "none")}");
        md.AppendLine($"- Opened: {Time(incident.CreatedAtUtc)}");
        if (incident.ResolvedAtUtc is { } resolved)
            md.AppendLine($"- Resolved: {Time(resolved)} ({(incident.ManualResolution ? "manually" : "after verified recovery")})");
        if (!string.IsNullOrWhiteSpace(incident.ResolutionNote))
            md.AppendLine($"- Resolution note: {Escape(incident.ResolutionNote)}");
        md.AppendLine();

        md.AppendLine("### Timeline");
        md.AppendLine();
        if (facts.Timeline.Count == 0)
            md.AppendLine("No events recorded.");
        foreach (var entry in facts.Timeline)
            md.AppendLine($"- {Time(entry.AtUtc)} [{entry.Kind}] {Escape(entry.Summary)}");
        md.AppendLine();

        md.AppendLine("### Hypotheses and evidence");
        md.AppendLine();
        if (facts.Hypotheses.Count == 0)
            md.AppendLine("No hypotheses recorded.");
        foreach (var hypothesis in facts.Hypotheses)
        {
            md.AppendLine($"{hypothesis.Rank}. **{Escape(hypothesis.Title)}** ({hypothesis.Status}, confidence {hypothesis.Confidence.ToString("0.00", CultureInfo.InvariantCulture)}): {Escape(hypothesis.Statement)}");
            foreach (var evidence in hypothesis.Evidence)
                md.AppendLine($"   - {evidence.Kind}: {Escape(evidence.Summary)} (`{evidence.Id}`)");
        }
        md.AppendLine();

        md.AppendLine("### Runbook references");
        md.AppendLine();
        if (facts.RunbookReferences.Count == 0)
            md.AppendLine("None.");
        foreach (var reference in facts.RunbookReferences)
            md.AppendLine($"- {Escape(reference.DocumentTitle)}{(reference.HeadingPath is null ? string.Empty : $" > {Escape(reference.HeadingPath)}")} (`{reference.ChunkId}`)");
        md.AppendLine();

        md.AppendLine("### Remediation attempted");
        md.AppendLine();
        if (facts.Remediation.Count == 0)
            md.AppendLine("No remediation was requested.");
        foreach (var plan in facts.Remediation)
        {
            var parameters = plan.Parameters.Count == 0 ? "no parameters" : string.Join(", ", plan.Parameters.Select(p => $"{p.Key}={p.Value}"));
            md.AppendLine($"- Plan v{plan.Version}: {plan.ActionType} on {Escape(plan.TargetService)} ({plan.Environment}, {parameters}), risk {plan.RiskLevel}, status {plan.Status}"
                + (plan.Action is { } action ? $"; action `{action.Id}` {action.Status} after {action.Attempt} attempt(s)" : string.Empty));
        }
        md.AppendLine();

        md.AppendLine("### Approvals");
        md.AppendLine();
        if (facts.Approvals.Count == 0)
            md.AppendLine("No approvals were requested.");
        foreach (var approval in facts.Approvals)
            md.AppendLine($"- Plan v{approval.PlanVersion}: {approval.Status}; requested by {Escape(approval.RequestedBy ?? "unknown")}"
                + (approval.DecidedBy is null ? string.Empty : $", decided by {Escape(approval.DecidedBy)} at {Time(approval.DecidedAtUtc)}")
                + (string.IsNullOrWhiteSpace(approval.Comment) ? string.Empty : $" — \"{Escape(approval.Comment)}\""));
        md.AppendLine();

        md.AppendLine("### Verification outcome");
        md.AppendLine();
        if (facts.Verification is not { } verification)
        {
            md.AppendLine("No recovery verification was recorded.");
        }
        else
        {
            md.AppendLine($"**{verification.Outcome}** — {Escape(verification.Reason)}");
            md.AppendLine();
            md.AppendLine("| Metric | Before | After | Healthy | Threshold | Met | Moved halfway |");
            md.AppendLine("|---|---|---|---|---|---|---|");
            foreach (var c in verification.Criteria)
                md.AppendLine($"| {c.Metric} | {Number(c.Before)} | {Number(c.After)} | {Number(c.Healthy)} | {Number(c.Threshold)} | {(c.Met ? "yes" : "no")} | {(c.MovedHalfway ? "yes" : "no")} |");
        }
        md.AppendLine();

        if (narrative is not null)
        {
            md.AppendLine("## Narrative (model-written)");
            md.AppendLine();
            md.AppendLine($"_Written by {Escape(provider ?? "unknown")}/{Escape(model ?? "unknown")}. This is judgement, not a record; check it against the facts above._");
            md.AppendLine();
            md.AppendLine("### Summary");
            md.AppendLine();
            md.AppendLine(Escape(narrative.Summary));
            md.AppendLine();
            md.AppendLine("### Outstanding risks");
            md.AppendLine();
            AppendList(md, narrative.OutstandingRisks);
            md.AppendLine();
            md.AppendLine("### Follow-up recommendations");
            md.AppendLine();
            AppendList(md, narrative.FollowUps);
        }
        else
        {
            md.AppendLine("## Narrative (model-written)");
            md.AppendLine();
            md.AppendLine("_Not available: the report run did not produce a narrative. The facts above are complete._");
        }
        return md.ToString();
    }

    private static void AppendList(StringBuilder md, IReadOnlyList<string> items)
    {
        if (items.Count == 0)
            md.AppendLine("None.");
        foreach (var item in items)
            md.AppendLine($"- {Escape(item)}");
    }

    private static string Time(DateTimeOffset? value) =>
        value is null ? "n/a" : value.Value.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string Number(double? value) => value is null ? "n/a" : value.Value.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>
    /// Untrusted text stays on one line and renders as literal text: it cannot open HTML, form links or images,
    /// add emphasis or code, start a heading, quote or list, or break the table layout.
    /// </summary>
    private static string Escape(string value)
    {
        var text = new StringBuilder(value.Length + 16);
        foreach (var c in value)
        {
            switch (c)
            {
                case '\r' or '\n': text.Append(' '); break;
                case '&': text.Append("&amp;"); break;
                case '<': text.Append("&lt;"); break;
                case '>': text.Append("&gt;"); break;
                case '\\' or '`' or '*' or '_' or '[' or ']' or '(' or ')' or '!' or '#' or '|' or '~':
                    text.Append('\\').Append(c);
                    break;
                default: text.Append(c); break;
            }
        }
        // A leading "-", "+", "=" or "1." would start a list or underline a heading; escape its punctuation.
        return LeadingBlockMarker().Replace(text.ToString(), match => $"{match.Groups[1].Value}\\{match.Groups[2].Value}", 1);
    }

    [GeneratedRegex(@"^(\s*\d*)([-+=.)])")]
    private static partial Regex LeadingBlockMarker();
}
