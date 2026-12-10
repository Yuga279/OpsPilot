using System.Text.Json;
using OpsPilot.Domain.Investigations;

namespace OpsPilot.Application.Investigations;

// Callback bodies from the Agent Runtime (snake_case on the wire).

public sealed record AgentTriage(string? Category, List<string>? SuspectedServices, string? SeverityAssessment, string? Summary);

public sealed record AgentHypothesis(
    int Rank,
    string? Title,
    string? Statement,
    double Confidence,
    List<string>? SupportingEvidenceIds,
    List<string>? CitedChunkIds);

public sealed record AgentProposal(
    string? ActionType,
    string? TargetService,
    string? Environment,
    Dictionary<string, JsonElement>? Parameters,
    string? Rationale,
    int AddressesHypothesisRank);

public sealed record AgentModelUsage(string? Step, string? Provider, string? Model, bool Fallback);

public sealed record AgentResultRequest(
    string? Outcome,
    string? ErrorCode,
    string? ErrorMessage,
    AgentTriage? Triage,
    List<AgentHypothesis>? Hypotheses,
    AgentProposal? Proposal,
    List<AgentModelUsage>? ModelUsage,
    bool ProposalRejected = false,
    string? ProposalRejectionReason = null);

public sealed record ValidatedHypothesis(
    int Rank,
    string Title,
    string Statement,
    double Confidence,
    IReadOnlyList<Guid> SupportingEvidenceIds,
    IReadOnlyList<string> CitedChunkIds,
    HypothesisStatus Status);

public sealed record ValidatedResult(
    TriageResponse? Triage,
    IReadOnlyList<ValidatedHypothesis> Hypotheses,
    ProposalResponse? Proposal,
    bool ProposalRejected,
    IReadOnlyList<ModelUsageResponse> ModelUsage,
    IReadOnlyList<string> Notes,
    string? ProposalRejectionReason = null);

/// <summary>
/// Re-validates an agent result before it is stored (ADR 0024). The runtime is not trusted: evidence IDs must
/// have been issued for the task, chunk IDs must exist for the tenant, and proposals must be allowlisted.
/// </summary>
public static class InvestigationResultValidator
{
    private const int MaxHypotheses = 10;
    private const int MaxIdsPerHypothesis = 20;

    public static ValidatedResult Validate(
        AgentResultRequest result,
        IReadOnlySet<Guid> taskEvidenceIds,
        IReadOnlySet<string> knownChunkIds,
        IReadOnlySet<string> knownServiceKeys)
    {
        var notes = new List<string>();

        TriageResponse? triage = null;
        if (result.Triage is { } agentTriage)
        {
            triage = new TriageResponse(
                Cap(agentTriage.Category, 100),
                (agentTriage.SuspectedServices ?? []).Select(x => Cap(x, 100)).Where(x => x.Length > 0).Take(10).ToList(),
                Cap(agentTriage.SeverityAssessment, 50),
                Cap(agentTriage.Summary, 2000));
        }

        var hypotheses = new List<ValidatedHypothesis>();
        var usedRanks = new HashSet<int>();
        foreach (var candidate in (result.Hypotheses ?? []).Take(MaxHypotheses))
        {
            var title = Cap(candidate.Title, 200);
            var statement = Cap(candidate.Statement, 4000);
            if (title.Length == 0 || statement.Length == 0)
            {
                notes.Add("A hypothesis without a title or statement was dropped.");
                continue;
            }

            var rank = candidate.Rank >= 1 && usedRanks.Add(candidate.Rank) ? candidate.Rank : NextRank(usedRanks);

            var evidence = new List<Guid>();
            foreach (var raw in (candidate.SupportingEvidenceIds ?? []).Take(MaxIdsPerHypothesis))
            {
                if (Guid.TryParse(raw, out var id) && taskEvidenceIds.Contains(id))
                {
                    if (!evidence.Contains(id))
                        evidence.Add(id);
                }
                else
                {
                    notes.Add($"Hypothesis {rank}: evidence ID '{Cap(raw, 60)}' was not issued for this task and was removed.");
                }
            }

            var chunks = new List<string>();
            foreach (var raw in (candidate.CitedChunkIds ?? []).Take(MaxIdsPerHypothesis))
            {
                if (raw is not null && knownChunkIds.Contains(raw))
                {
                    if (!chunks.Contains(raw))
                        chunks.Add(raw);
                }
                else
                {
                    notes.Add($"Hypothesis {rank}: chunk ID '{Cap(raw, 60)}' does not exist for this tenant and was removed.");
                }
            }

            hypotheses.Add(new ValidatedHypothesis(
                rank, title, statement,
                double.IsNaN(candidate.Confidence) ? 0 : Math.Clamp(candidate.Confidence, 0, 1),
                evidence, chunks,
                evidence.Count > 0 ? HypothesisStatus.Supported : HypothesisStatus.Unverified));
        }

        ProposalResponse? proposal = null;
        var rejected = false;
        string? reason = null;
        if (result.Proposal is { } agentProposal)
        {
            var action = agentProposal.ActionType;
            var target = agentProposal.TargetService;
            if (action is null || !InvestigationVocabulary.ActionAllowlist.Contains(action, StringComparer.Ordinal))
            {
                rejected = true;
                reason = "The proposal action is not allowlisted.";
                notes.Add($"Proposal action '{Cap(action, 60)}' is not allowlisted; the proposal was dropped.");
            }
            else if (target is null || !knownServiceKeys.Contains(target))
            {
                rejected = true;
                reason = "The proposal target service is unknown.";
                notes.Add($"Proposal target service '{Cap(target, 60)}' is unknown; the proposal was dropped.");
            }
            else
            {
                proposal = new ProposalResponse(
                    action, target, Cap(agentProposal.Environment, 50),
                    agentProposal.Parameters ?? new Dictionary<string, JsonElement>(),
                    Cap(agentProposal.Rationale, 2000), agentProposal.AddressesHypothesisRank);
            }
        }

        var usage = (result.ModelUsage ?? [])
            .Take(20)
            .Select(item => new ModelUsageResponse(Cap(item.Step, 50), Cap(item.Provider, 100), Cap(item.Model, 200), item.Fallback))
            .ToList();

        // The runtime may drop a proposal itself (ADR 0024); that also marks the result.
        if (result.ProposalRejected)
        {
            rejected = true;
            var runtimeReason = Cap(result.ProposalRejectionReason, 500);
            reason ??= runtimeReason.Length > 0 ? runtimeReason : "The runtime dropped the proposal.";
            notes.Add($"The runtime dropped the proposal: {reason}");
        }

        return new ValidatedResult(triage, hypotheses, proposal, rejected, usage, notes, reason);
    }

    private static int NextRank(HashSet<int> used)
    {
        var rank = 1;
        while (!used.Add(rank))
            rank++;
        return rank;
    }

    private static string Cap(string? value, int max)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }
}
