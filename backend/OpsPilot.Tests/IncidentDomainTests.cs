using OpsPilot.Domain.Incidents;

namespace OpsPilot.Tests;

public sealed class IncidentDomainTests
{
    [Fact]
    public void Text_validation_rejects_blank_or_oversized_values()
    {
        Assert.Throws<InvalidOperationException>(() => Incident.ValidateText(" ", null));
        Assert.Throws<InvalidOperationException>(() => Incident.ValidateText(new string('x', 201), null));
        Assert.Throws<InvalidOperationException>(() => Incident.ValidateText("Valid", new string('x', 10_001)));
    }

    [Theory]
    [InlineData(IncidentStatus.New, IncidentStatus.Triaging, false, true)]
    [InlineData(IncidentStatus.New, IncidentStatus.Resolved, false, true)]
    [InlineData(IncidentStatus.Triaging, IncidentStatus.Resolved, false, true)]
    [InlineData(IncidentStatus.Investigating, IncidentStatus.Resolved, false, true)]
    [InlineData(IncidentStatus.Investigating, IncidentStatus.Resolved, true, false)]
    [InlineData(IncidentStatus.Investigating, IncidentStatus.Triaging, false, true)]
    [InlineData(IncidentStatus.Investigating, IncidentStatus.Triaging, true, false)]
    [InlineData(IncidentStatus.Failed, IncidentStatus.Triaging, false, true)]
    [InlineData(IncidentStatus.Resolved, IncidentStatus.Triaging, false, true)]
    [InlineData(IncidentStatus.Resolved, IncidentStatus.Investigating, false, false)]
    [InlineData(IncidentStatus.New, IncidentStatus.Remediating, false, false)]
    public void Manual_transitions_match_the_status_table(
        IncidentStatus from,
        IncidentStatus to,
        bool hasActiveInvestigation,
        bool expected)
    {
        var incident = new Incident { Status = from };
        var note = to == IncidentStatus.Resolved || from == IncidentStatus.Resolved ? "reason" : null;

        Assert.Equal(expected, incident.TryGetManualTransition(to, hasActiveInvestigation, note, out _));
    }

    [Theory]
    [InlineData(IncidentStatus.New, IncidentStatus.Investigating, true)]
    [InlineData(IncidentStatus.Investigating, IncidentStatus.Investigating, true)]
    [InlineData(IncidentStatus.Investigating, IncidentStatus.Triaging, true)]
    [InlineData(IncidentStatus.Investigating, IncidentStatus.Failed, true)]
    [InlineData(IncidentStatus.Investigating, IncidentStatus.AwaitingApproval, true)]
    [InlineData(IncidentStatus.Triaging, IncidentStatus.AwaitingApproval, true)]
    [InlineData(IncidentStatus.Failed, IncidentStatus.AwaitingApproval, false)]
    [InlineData(IncidentStatus.AwaitingApproval, IncidentStatus.Triaging, true)]
    [InlineData(IncidentStatus.AwaitingApproval, IncidentStatus.Remediating, true)]
    [InlineData(IncidentStatus.Remediating, IncidentStatus.Failed, true)]
    [InlineData(IncidentStatus.Remediating, IncidentStatus.Verifying, true)]
    [InlineData(IncidentStatus.Verifying, IncidentStatus.Resolved, true)]
    [InlineData(IncidentStatus.Verifying, IncidentStatus.Failed, true)]
    [InlineData(IncidentStatus.Resolved, IncidentStatus.Investigating, false)]
    [InlineData(IncidentStatus.New, IncidentStatus.Remediating, false)]
    public void System_transitions_match_the_status_table(
        IncidentStatus from,
        IncidentStatus to,
        bool expected)
    {
        var incident = new Incident { Status = from };
        Assert.Equal(expected, incident.CanSystemTransition(to));
    }

    [Theory]
    [InlineData("INC-000001", true)]
    [InlineData("INC-123456", true)]
    [InlineData("INC-00000A", false)]
    [InlineData("INC-123", false)]
    [InlineData("inc-123456", false)]
    public void Incident_numbers_use_the_tenant_sequence_format(string number, bool expected)
    {
        Assert.Equal(expected, new Incident { Number = number }.IsValidNumber());
    }
}
