using OpsPilot.Domain.Alerting;

namespace OpsPilot.Application.Alerting;

/// <summary>One alert as a sender reported it, in the shape every payload format is turned into (ADR 0035).</summary>
public sealed record ReceivedAlert(
    string Fingerprint,
    AlertStatus Status,
    IReadOnlyDictionary<string, string> Labels,
    IReadOnlyDictionary<string, string> Annotations,
    DateTimeOffset? StartsAtUtc,
    DateTimeOffset? EndsAtUtc,
    string? GeneratorUrl);

/// <summary>The alerts of one sender group. Grouping decides which incident they feed (ADR 0035 decision 4).</summary>
public sealed record ReceivedAlertGroup(
    string GroupKey,
    IReadOnlyDictionary<string, string> GroupLabels,
    IReadOnlyList<ReceivedAlert> Alerts);

/// <summary>Either the parsed groups or a client error to return as 400.</summary>
public sealed record AlertParseResult(IReadOnlyList<ReceivedAlertGroup> Groups, string? Error)
{
    public bool IsValid => Error is null;

    public static AlertParseResult Invalid(string error) => new([], error);
}
