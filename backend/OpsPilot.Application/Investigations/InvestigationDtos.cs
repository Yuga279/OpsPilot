using System.Text.Json;
using OpsPilot.Domain.Investigations;

namespace OpsPilot.Application.Investigations;

// Public response shapes (camelCase on the wire); see docs/api-contracts/investigation-v1.md section 5.

public sealed record TriageResponse(string Category, IReadOnlyList<string> SuspectedServices, string SeverityAssessment, string Summary);

public sealed record ProposalResponse(
    string ActionType,
    string TargetService,
    string Environment,
    IReadOnlyDictionary<string, JsonElement> Parameters,
    string Rationale,
    int AddressesHypothesisRank);

public sealed record ModelUsageResponse(string Step, string Provider, string Model, bool Fallback);

public sealed record TaskResponse(
    Guid Id,
    Guid IncidentId,
    string Kind,
    string Status,
    string? CurrentStep,
    bool CancellationRequested,
    int Attempt,
    Guid CreatedByUserId,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    DateTimeOffset DeadlineAtUtc,
    DateTimeOffset? LastEventAtUtc,
    string? ErrorCode,
    string? ErrorMessage,
    TriageResponse? Triage,
    ProposalResponse? Proposal,
    bool ProposalRejected,
    IReadOnlyList<ModelUsageResponse> ModelUsage,
    bool FallbackUsed);

public sealed record InvestigationEventResponse(
    Guid TaskId,
    int Sequence,
    string Type,
    string? Step,
    DateTimeOffset OccurredAtUtc,
    JsonElement Payload);

public sealed record EvidenceResponse(
    Guid Id,
    Guid TaskId,
    string Kind,
    string? Service,
    string? Query,
    string Summary,
    DateTimeOffset CapturedAtUtc,
    DateTimeOffset? WindowStartUtc,
    DateTimeOffset? WindowEndUtc,
    JsonElement Result);

public sealed record CitationResponse(string ChunkId, Guid DocumentId, string DocumentTitle, string? HeadingPath, string Text);

public sealed record HypothesisResponse(
    Guid Id,
    int Rank,
    string Title,
    string Statement,
    double Confidence,
    string Status,
    IReadOnlyList<Guid> SupportingEvidenceIds,
    IReadOnlyList<CitationResponse> Citations);

public sealed record SimulationStateResponse(
    string ServiceKey,
    string DeployedVersion,
    string? PreviousVersion,
    int Replicas,
    string Health,
    string? ActiveScenario,
    DateTimeOffset? ScenarioStartedAtUtc,
    DateTimeOffset LastDeployedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public static class InvestigationMapper
{
    public static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    public static TaskResponse ToResponse(InvestigationTask task)
    {
        var usage = Deserialize<List<ModelUsageResponse>>(task.ModelUsageJson) ?? [];
        return new TaskResponse(
            task.Id, task.IncidentId, task.Kind.ToString(), task.Status.ToString(), task.CurrentStep,
            task.CancellationRequested, task.Attempt, task.CreatedByUserId, task.CreatedAtUtc, task.StartedAtUtc,
            task.CompletedAtUtc, task.DeadlineAtUtc, task.LastEventAtUtc, task.ErrorCode, task.ErrorMessage,
            Deserialize<TriageResponse>(task.TriageJson), Deserialize<ProposalResponse>(task.ProposalJson),
            task.ProposalRejected, usage, usage.Any(item => item.Fallback));
    }

    public static InvestigationEventResponse ToResponse(InvestigationEvent item) =>
        new(item.TaskId, item.Sequence, item.Type, item.Step, item.OccurredAtUtc, ParsePayload(item.PayloadJson));

    public static EvidenceResponse ToResponse(IncidentEvidence item) =>
        new(item.Id, item.TaskId, item.Kind.ToString(), item.ServiceKey, item.Query, item.Summary, item.CapturedAtUtc,
            item.WindowStartUtc, item.WindowEndUtc, ParsePayload(item.ResultJson));

    public static SimulationStateResponse ToResponse(OpsPilot.Domain.Simulation.ServiceState state) =>
        new(state.ServiceKey, state.DeployedVersion, state.PreviousVersion, state.Replicas, state.Health.ToString(),
            state.ActiveScenario, state.ScenarioStartedAtUtc, state.LastDeployedAtUtc, state.UpdatedAtUtc);

    public static JsonElement ParsePayload(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            using var empty = JsonDocument.Parse("{}");
            return empty.RootElement.Clone();
        }
    }

    public static T? Deserialize<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<T>(json, WebJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
