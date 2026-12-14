using System.Text.Json;
using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Remediation;

namespace OpsPilot.Application.Remediation;

/// <summary>What the policy engine knows about the target service; null when the service is not in the tenant.</summary>
/// <param name="DeploymentHistory">Every version the service is known to have run, including the deployed one.</param>
public sealed record PolicyTarget(string ServiceKey, string? DeployedVersion, IReadOnlyCollection<string> DeploymentHistory);

public sealed record PolicyInput(
    string ActionType,
    string TargetService,
    IncidentEnvironment IncidentEnvironment,
    string? RequestedEnvironment,
    IReadOnlyDictionary<string, JsonElement> Parameters,
    PolicyTarget? Target,
    bool WasEverProduction = false);

/// <param name="Parameters">The checked parameters (string and integer values), or empty when not allowed.</param>
public sealed record PolicyDecision(
    bool Allowed,
    RiskLevel? RiskLevel,
    bool RequiresApproval,
    bool JustificationRequired,
    IReadOnlyList<string> Violations,
    IReadOnlyDictionary<string, object> Parameters);

/// <summary>
/// Deterministic remediation policy (ADR 0025). Model output never sets risk or approval: the action type and the
/// incident's environment decide the risk level, and the parameters are typed and bounded here.
/// </summary>
public static class RemediationPolicy
{
    public const string ReadOnlyInvestigation = "ReadOnlyInvestigation";
    public const string InvestigationNote = "InvestigationNote";

    /// <summary>The actions that may be executed. Read-only work and notes never reach the executor.</summary>
    public static readonly IReadOnlyList<string> ExecutableActions =
        [RemediationVocabulary.RestartService, RemediationVocabulary.ScaleDeployment, RemediationVocabulary.RollbackDeployment];

    /// <summary>The risk matrix from ADR 0025; null for an action that is not in it.</summary>
    public static RiskLevel? RiskFor(string actionType, IncidentEnvironment environment)
    {
        var production = environment == IncidentEnvironment.Production;
        return actionType switch
        {
            ReadOnlyInvestigation => RiskLevel.R0,
            InvestigationNote => RiskLevel.R1,
            RemediationVocabulary.RestartService => production ? RiskLevel.R3 : RiskLevel.R2,
            RemediationVocabulary.ScaleDeployment => production ? RiskLevel.R3 : RiskLevel.R2,
            RemediationVocabulary.RollbackDeployment => RiskLevel.R4,
            _ => null,
        };
    }

    public static bool RequiresApproval(RiskLevel risk) => risk >= RiskLevel.R2;

    public static bool RequiresJustification(RiskLevel risk) => risk == RiskLevel.R4;

    public static PolicyDecision Evaluate(PolicyInput input)
    {
        var violations = new List<string>();
        if (!ExecutableActions.Contains(input.ActionType, StringComparer.Ordinal))
        {
            violations.Add($"The action '{Clip(input.ActionType)}' is not allowlisted.");
            return Denied(violations);
        }

        // An incident that was ever in Production is rated as Production, so editing the environment first
        // cannot lower the risk level.
        var riskEnvironment = input.WasEverProduction ? IncidentEnvironment.Production : input.IncidentEnvironment;
        var risk = RiskFor(input.ActionType, riskEnvironment)!.Value;
        if (input.Target is null)
            violations.Add($"The target service '{Clip(input.TargetService)}' does not exist in this tenant.");
        if (input.RequestedEnvironment is not null
            && !string.Equals(input.RequestedEnvironment, input.IncidentEnvironment.ToString(), StringComparison.OrdinalIgnoreCase))
            violations.Add($"The target environment '{Clip(input.RequestedEnvironment)}' does not match the incident's environment ({input.IncidentEnvironment}).");

        var parameters = new SortedDictionary<string, object>(StringComparer.Ordinal);
        var supplied = input.Parameters
            .Where(pair => pair.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var expected = input.ActionType switch
        {
            RemediationVocabulary.ScaleDeployment => new[] { RemediationVocabulary.ReplicasParameter },
            RemediationVocabulary.RollbackDeployment => new[] { RemediationVocabulary.ToVersionParameter },
            _ => Array.Empty<string>(),
        };
        foreach (var unknown in supplied.Keys.Where(key => !expected.Contains(key, StringComparer.Ordinal)).Order(StringComparer.Ordinal))
            violations.Add($"The parameter '{Clip(unknown)}' is not accepted by {input.ActionType}.");

        if (input.ActionType == RemediationVocabulary.ScaleDeployment)
        {
            if (!supplied.TryGetValue(RemediationVocabulary.ReplicasParameter, out var replicas))
                violations.Add("ScaleDeployment needs the 'replicas' parameter.");
            else if (replicas.ValueKind != JsonValueKind.Number || !replicas.TryGetInt32(out var count))
                violations.Add("'replicas' must be a whole number.");
            else if (count is < RemediationVocabulary.MinReplicas or > RemediationVocabulary.MaxReplicas)
                violations.Add($"'replicas' must be from {RemediationVocabulary.MinReplicas} to {RemediationVocabulary.MaxReplicas}.");
            else
                parameters[RemediationVocabulary.ReplicasParameter] = (long)count;
        }

        if (input.ActionType == RemediationVocabulary.RollbackDeployment)
        {
            if (!supplied.TryGetValue(RemediationVocabulary.ToVersionParameter, out var version))
                violations.Add("RollbackDeployment needs the 'to_version' parameter.");
            else if (version.ValueKind != JsonValueKind.String || version.GetString() is not { } text || !IsVersion(text.Trim()))
                violations.Add("'to_version' must be a version string of 1 to 50 letters, digits, '.', '-' or '+'.");
            else
            {
                var target = text.Trim();
                if (input.Target is { } service)
                {
                    if (!service.DeploymentHistory.Contains(target, StringComparer.Ordinal))
                        violations.Add($"Version '{target}' is not in {service.ServiceKey}'s deployment history.");
                    else if (string.Equals(service.DeployedVersion, target, StringComparison.Ordinal))
                        violations.Add($"Version '{target}' is already deployed on {service.ServiceKey}.");
                }
                parameters[RemediationVocabulary.ToVersionParameter] = target;
            }
        }

        if (violations.Count > 0)
            return Denied(violations, risk);
        return new PolicyDecision(true, risk, RequiresApproval(risk), RequiresJustification(risk), [], parameters);
    }

    private static PolicyDecision Denied(List<string> violations, RiskLevel? risk = null) =>
        new(false, risk, risk is { } level && RequiresApproval(level), risk is { } r && RequiresJustification(r),
            violations, new Dictionary<string, object>());

    private static bool IsVersion(string value) =>
        value.Length is >= 1 and <= 50 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+');

    private static string Clip(string? value) =>
        value is null ? string.Empty : value.Length <= 60 ? value : value[..60];
}
