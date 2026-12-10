namespace OpsPilot.Domain.Incidents;

public enum IncidentSeverity
{
    Critical,
    High,
    Medium,
    Low
}

public enum IncidentEnvironment
{
    Production,
    Staging,
    Development
}

public enum IncidentSource
{
    Manual,
    Seed,
    Alert
}

public enum IncidentStatus
{
    New,
    Triaging,
    Investigating,
    AwaitingApproval,
    Remediating,
    Verifying,
    Resolved,
    Failed
}
