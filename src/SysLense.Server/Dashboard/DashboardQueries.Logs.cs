using SysLense.Contracts;
using SysLense.Contracts.Payloads;
using SysLense.Core.Logs;
using SysLense.Core.Timeline;
using SysLense.Server.Configuration;
using SysLense.Server.Storage;

namespace SysLense.Server.Dashboard;

/// <summary>Everything the Events &amp; logs page shows.</summary>
/// <param name="JobRuns">Runs of jobs configured on custom log sources (SPEC §5.5 job extraction), newest first.</param>
/// <param name="JobEvents">Custom log entries tagged by a job or event rule.</param>
/// <param name="LogEntries">Other notable custom log entries (warnings, errors).</param>
internal sealed record EventsModel(
    AgentConfig Agent,
    TimeRange Range,
    TimeZoneInfo Zone,
    string? Category,
    bool ErrorsOnly,
    string? Source,
    IReadOnlyList<WindowsEventCount> EventCounts,
    IReadOnlyList<WindowsEvent> Events,
    AppLogSourcesPayload? Sources,
    IReadOnlyList<AppLogTotals> LogTotals,
    IReadOnlyList<AppLogJobRun> JobRuns,
    IReadOnlyList<AppLogEntry> JobEvents,
    IReadOnlyList<AppLogEntry> LogEntries,
    ScheduledTasksPayload? Tasks,
    IReadOnlyList<TaskRunRow> TaskRuns)
{
    public bool HasAnyData => EventCounts.Count > 0 || Sources is not null || Tasks is not null || LogTotals.Count > 0 || TaskRuns.Count > 0;

    /// <summary>Enabled tasks whose last run failed.</summary>
    public IReadOnlyList<ScheduledTaskInfo> FailingTasks => Tasks?.Tasks.Where(t => t.Enabled && ScheduledTaskResults.IsFailure(t.LastResult)).ToList() ?? [];
}

/// <summary>Event, log and task hints for an Overview card.</summary>
/// <param name="UnexpectedShutdowns">Unexpected shutdowns in the last 7 days.</param>
/// <param name="ErrorEvents">Critical and error Windows events in the last 24 hours.</param>
/// <param name="FailingTasks">Enabled scheduled tasks whose last run failed.</param>
/// <param name="SourceProblems">Custom log sources that cannot be read.</param>
internal sealed record LogHints(long UnexpectedShutdowns, long ErrorEvents, IReadOnlyList<ScheduledTaskInfo> FailingTasks, IReadOnlyList<AppLogSourceStatus> SourceProblems)
{
    public static LogHints None { get; } = new(0, 0, [], []);

    public bool Any => UnexpectedShutdowns > 0 || ErrorEvents > 0 || FailingTasks.Count > 0 || SourceProblems.Count > 0;
}

/// <summary>Windows events, custom logs and scheduled tasks read side (Phase 5).</summary>
internal sealed partial class DashboardQueries
{
    public const int EventsLimit = 200;
    public const int LogEntriesLimit = 100;

    /// <summary>Job runs may start up to this long before the window (long backups, exports).</summary>
    private static readonly TimeSpan s_jobLookBack = TimeSpan.FromDays(1);

    public async Task<EventsModel?> GetEventsAsync(string agentId, TimeRange range, string? category, bool errorsOnly, string? source, CancellationToken ct)
    {
        var agent = FindAgent(agentId);
        if (agent is null)
        {
            return null;
        }

        var state = await store.GetAgentStateAsync(agent.Id, ct).ConfigureAwait(false);
        var host = state?.TimeZoneId is null ? await store.GetLatestHostSnapshotAsync(agent.Id, ct).ConfigureAwait(false) : null;
        var zone = DisplayTimeZone.Resolve(state?.TimeZoneId ?? host?.TimeZoneId);
        var sources = await store.GetLatestSnapshotAsync(agent.Id, BatchKinds.AppLogSources, ContractsJsonContext.Default.AppLogSourcesPayload, ct)
            .ConfigureAwait(false);
        var knownSource = sources?.Sources.FirstOrDefault(s => string.Equals(s.Name, source, StringComparison.OrdinalIgnoreCase))?.Name;

        return new EventsModel(agent, range, zone, category, errorsOnly, knownSource,
            await store.GetWindowsEventCountsAsync(agent.Id, range, ct).ConfigureAwait(false),
            await store.GetWindowsEventsAsync(agent.Id, range, category, errorsOnly, EventsLimit, ct).ConfigureAwait(false),
            sources,
            await store.GetAppLogTotalsAsync(agent.Id, range, ct).ConfigureAwait(false),
            await JobRunsAsync(agent.Id, range, knownSource, ct).ConfigureAwait(false),
            await store.GetAppLogEntriesAsync(agent.Id, range, knownSource, eventsOnly: true, LogEntriesLimit, ct).ConfigureAwait(false),
            await store.GetAppLogEntriesAsync(agent.Id, range, knownSource, eventsOnly: false, LogEntriesLimit, ct).ConfigureAwait(false),
            await store.GetLatestSnapshotAsync(agent.Id, BatchKinds.ScheduledTasks, ContractsJsonContext.Default.ScheduledTasksPayload, ct).ConfigureAwait(false),
            await store.GetTaskRunsAsync(agent.Id, range, LogEntriesLimit, ct).ConfigureAwait(false));
    }

    /// <summary>Job runs from custom logs that overlap the window (starts are looked for up to a day earlier).</summary>
    private async Task<IReadOnlyList<AppLogJobRun>> JobRunsAsync(string agentId, TimeRange range, string? source, CancellationToken ct)
    {
        var entries = await store.GetAppLogJobEntriesAsync(agentId, new TimeRange(range.FromUtc - s_jobLookBack, range.ToUtc), source, 5000, ct)
            .ConfigureAwait(false);
        var now = NowUtc;
        return [.. AppLogJobs.Runs(entries)
            .Where(r => (r.StartUtc ?? r.EndUtc) < range.ToUtc && (r.EndUtc ?? (r.Outcome == AppLogJobs.Running ? now : r.StartUtc)) >= range.FromUtc)
            .Take(LogEntriesLimit)];
    }

    internal async Task<LogHints> LogHintsAsync(string agentId, DateTime nowUtc, CancellationToken ct)
    {
        var week = await store.GetWindowsEventCountsAsync(agentId, TimeRange.Last(TimeSpan.FromDays(7), nowUtc), ct).ConfigureAwait(false);
        var day = await store.GetWindowsEventCountsAsync(agentId, TimeRange.Last(TimeSpan.FromDays(1), nowUtc), ct).ConfigureAwait(false);
        var tasks = await store.GetLatestSnapshotAsync(agentId, BatchKinds.ScheduledTasks, ContractsJsonContext.Default.ScheduledTasksPayload, ct)
            .ConfigureAwait(false);
        var sources = await store.GetLatestSnapshotAsync(agentId, BatchKinds.AppLogSources, ContractsJsonContext.Default.AppLogSourcesPayload, ct)
            .ConfigureAwait(false);

        return new LogHints(
            week.Where(c => c.Category == WindowsEventCategories.UnexpectedShutdown).Sum(c => c.Count),
            day.Where(c => c.Level is WindowsEventLevels.Critical or WindowsEventLevels.Error).Sum(c => c.Count),
            tasks?.Tasks.Where(t => t.Enabled && ScheduledTaskResults.IsFailure(t.LastResult)).ToList() ?? [],
            sources?.Sources.Where(s => s.Problem is not null).ToList() ?? []);
    }

    /// <summary>Error rates from the event log and custom logs, when the agent sent any in the window.</summary>
    private async Task<IReadOnlyList<ChartLane>> LogLanesAsync(string agentId, TimeRange range, TimeSpan bucket, CancellationToken ct)
    {
        var events = await store.GetWindowsErrorCountsAsync(agentId, range, ct).ConfigureAwait(false);
        var logs = await store.GetAppLogErrorCountsAsync(agentId, range, ct).ConfigureAwait(false);
        if (events.Count == 0 && logs.Count == 0)
        {
            return [];
        }

        // Zero between bursts, but only while the agent was collecting (not before it was installed, not in the future).
        var extent = await store.GetMetricExtentAsync(agentId, ct).ConfigureAwait(false);
        var from = extent is { } e && e.From > range.FromUtc ? e.From : range.FromUtc;
        var to = range.ToUtc < NowUtc ? range.ToUtc : NowUtc;
        var series = new List<ChartSeries> { new("Event log errors", 0, CountSeries.PerHour(events, from, to, bucket), ShowBand: false) };
        if (logs.Count > 0)
        {
            series.Add(new ChartSeries("Application log errors", 1, CountSeries.PerHour(logs, from, to, bucket), ShowBand: false));
        }

        return [new ChartLane("Errors (Windows event log, application logs)", "/h", series, 1)];
    }
}
