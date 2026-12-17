using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Api.Authorization;
using OpsPilot.Domain.Incidents;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Api.Controllers;

/// <summary>Read-only operational summary for the dashboard. Tenant scoping comes from the DbContext query filters.</summary>
[ApiController]
[Route("api/dashboard")]
[Authorize]
public sealed class DashboardController(OpsPilotDbContext db, TimeProvider timeProvider) : ControllerBase
{
    private const int ServiceLimit = 5;
    private const int ActivityLimit = 8;
    private const int TrendDays = 30;
    private const int MaxUtcOffsetMinutes = 14 * 60;
    private static readonly TimeSpan ResolutionWindow = TimeSpan.FromDays(7);

    public sealed record ServiceHealthItem(Guid? ServiceId, string? ServiceName, int OpenIncidents, int CriticalOrHighOpen);

    public sealed record ActivityItem(
        Guid EventId,
        Guid IncidentId,
        string IncidentNumber,
        string IncidentTitle,
        IncidentEventType Type,
        string? FieldName,
        string? FromValue,
        string? ToValue,
        DateTimeOffset OccurredAtUtc);

    /// <summary>Incidents opened on one calendar day in the caller's time zone, by severity.</summary>
    public sealed record TrendDay(DateOnly Date, int Critical, int High, int Medium, int Low);

    public sealed record DashboardSummaryResponse(
        int OpenIncidents,
        int CriticalOrHighOpen,
        int AwaitingApproval,
        int ResolvedLast7Days,
        double? MeanTimeToResolveMinutes,
        IReadOnlyList<ServiceHealthItem> Services,
        IReadOnlyList<ActivityItem> RecentActivity,
        IReadOnlyList<TrendDay> Trend,
        DateTimeOffset GeneratedAtUtc);

    [HttpGet("summary")]
    [Authorize(Policy = AuthorizationPolicies.Viewer)]
    [ProducesResponseType<DashboardSummaryResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<DashboardSummaryResponse>> Summary(
        [FromQuery] int utcOffsetMinutes = 0,
        CancellationToken cancellationToken = default)
    {
        if (Math.Abs(utcOffsetMinutes) > MaxUtcOffsetMinutes)
            return Problem(statusCode: 400, title: "utcOffsetMinutes must be between -840 and 840.");
        var now = timeProvider.GetUtcNow();
        var resolvedSince = now - ResolutionWindow;
        var incidents = db.Incidents.AsNoTracking();
        var open = incidents.Where(x => x.Status != IncidentStatus.Resolved);

        var openCount = await open.CountAsync(cancellationToken);
        var criticalOrHigh = await open.CountAsync(
            x => x.Severity == IncidentSeverity.Critical || x.Severity == IncidentSeverity.High, cancellationToken);
        var awaitingApproval = await open.CountAsync(x => x.Status == IncidentStatus.AwaitingApproval, cancellationToken);

        var resolutions = await incidents
            .Where(x => x.Status == IncidentStatus.Resolved && x.ResolvedAtUtc != null && x.ResolvedAtUtc >= resolvedSince)
            .Select(x => new { x.CreatedAtUtc, ResolvedAtUtc = x.ResolvedAtUtc!.Value })
            .ToListAsync(cancellationToken);
        double? meanMinutes = resolutions.Count == 0
            ? null
            : Math.Round(resolutions.Average(x => Math.Max(0, (x.ResolvedAtUtc - x.CreatedAtUtc).TotalMinutes)), 1);

        var serviceCounts = await open
            .GroupBy(x => x.ServiceId)
            .Select(g => new
            {
                ServiceId = g.Key,
                Open = g.Count(),
                CriticalOrHigh = g.Count(x => x.Severity == IncidentSeverity.Critical || x.Severity == IncidentSeverity.High)
            })
            .ToListAsync(cancellationToken);
        var serviceIds = serviceCounts.Where(x => x.ServiceId != null).Select(x => x.ServiceId!.Value).ToList();
        var serviceNames = await db.IncidentServices.AsNoTracking()
            .Where(x => serviceIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
        var services = serviceCounts
            .OrderByDescending(x => x.CriticalOrHigh)
            .ThenByDescending(x => x.Open)
            .Take(ServiceLimit)
            .Select(x => new ServiceHealthItem(
                x.ServiceId,
                x.ServiceId is Guid id ? serviceNames.GetValueOrDefault(id) : null,
                x.Open,
                x.CriticalOrHigh))
            .ToList();

        var activity = await (
                from e in db.IncidentEvents.AsNoTracking()
                join i in incidents on e.IncidentId equals i.Id
                orderby e.OccurredAtUtc descending
                select new ActivityItem(e.Id, i.Id, i.Number, i.Title, e.Type, e.FieldName, e.FromValue, e.ToValue, e.OccurredAtUtc))
            .Take(ActivityLimit)
            .ToListAsync(cancellationToken);

        var trend = await BuildTrend(incidents, now, TimeSpan.FromMinutes(utcOffsetMinutes), cancellationToken);

        return new DashboardSummaryResponse(
            openCount,
            criticalOrHigh,
            awaitingApproval,
            resolutions.Count,
            meanMinutes,
            services,
            activity,
            trend,
            now);
    }

    private static async Task<IReadOnlyList<TrendDay>> BuildTrend(
        IQueryable<Incident> incidents,
        DateTimeOffset now,
        TimeSpan offset,
        CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(now.ToOffset(offset).DateTime);
        var firstDay = today.AddDays(-(TrendDays - 1));
        // Midnight in the caller's time zone, as a UTC instant: PostgreSQL's timestamptz accepts only UTC values
        // from Npgsql (ADR 0032 row 7).
        var since = new DateTimeOffset(firstDay.ToDateTime(TimeOnly.MinValue), offset).ToUniversalTime();
        var opened = await incidents
            .Where(x => x.CreatedAtUtc >= since)
            .Select(x => new { x.CreatedAtUtc, x.Severity })
            .ToListAsync(cancellationToken);
        var byDay = opened
            .GroupBy(x => DateOnly.FromDateTime(x.CreatedAtUtc.ToOffset(offset).DateTime))
            .ToDictionary(g => g.Key, g => g.ToList());
        return Enumerable.Range(0, TrendDays)
            .Select(i =>
            {
                var day = firstDay.AddDays(i);
                var items = byDay.GetValueOrDefault(day) ?? [];
                return new TrendDay(
                    day,
                    items.Count(x => x.Severity == IncidentSeverity.Critical),
                    items.Count(x => x.Severity == IncidentSeverity.High),
                    items.Count(x => x.Severity == IncidentSeverity.Medium),
                    items.Count(x => x.Severity == IncidentSeverity.Low));
            })
            .ToList();
    }
}
