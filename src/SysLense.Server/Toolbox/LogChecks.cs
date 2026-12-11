using System.Globalization;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;
using SysLense.Core.Formatting;
using SysLense.Core.Logs;
using SysLense.Core.Timeline;
using SysLense.Core.Toolbox;

namespace SysLense.Server.Toolbox;

/// <summary><c>windows_events(from,to)</c>: crashes, application pool recycles, unexpected shutdowns, disk errors.</summary>
internal sealed class WindowsEventsCheck(ToolboxContext context) : StoreCheck(context)
{
    private const int MessageLimit = 300;

    /// <summary>The categories listed event by event, in this order.</summary>
    private static readonly (string Category, string Title)[] s_focus =
    [
        (WindowsEventCategories.UnexpectedShutdown, "Unexpected shutdowns"),
        (WindowsEventCategories.AppCrash, "Application crashes and hangs"),
        (WindowsEventCategories.Iis, "IIS application pools (recycles, rapid-fail, worker process failures)"),
        (WindowsEventCategories.Disk, "Disk and file system errors"),
        (WindowsEventCategories.Service, "Service crashes and start failures"),
    ];

    public override string Name => "windows_events";

    public override string Description => "Windows event log: crashes, application pool recycles, unexpected shutdowns, disk errors, service failures, and counts per category.";

    public override IReadOnlyList<CheckParameter> Parameters => [CheckParameters.Window, CheckParameters.Top];

    public override async Task<CheckResult> RunAsync(CheckRequest request, CancellationToken cancellationToken)
    {
        var (range, notes) = Context.Window(request);
        var top = CheckLimits.Top(request);
        var counts = await Context.Store.GetWindowsEventCountsAsync(Context.AgentId, range, cancellationToken).ConfigureAwait(false);
        if (counts.Count == 0)
        {
            return Unavailable($"No Windows events were collected {Describe(range)}.");
        }

        var groups = new List<object>();
        var parts = new List<string>();
        foreach (var (category, title) in s_focus)
        {
            var total = counts.Where(c => c.Category == category).Sum(c => c.Count);
            if (total == 0)
            {
                continue;
            }

            var events = await Context.Store.GetWindowsEventsAsync(Context.AgentId, range, category, errorsOnly: false, top, cancellationToken).ConfigureAwait(false);
            groups.Add(new
            {
                Category = category, Title = title, Count = total,
                Events = events.Select(e => new
                {
                    e.TimestampUtc, e.Channel, e.Provider, e.EventId, e.Level, e.Subject,
                    Message = e.Message is { Length: > MessageLimit } m ? m[..MessageLimit] + "…" : e.Message,
                }).ToList(),
            });
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{category} {total}"));
        }

        var errors = counts.Where(c => c.Level is WindowsEventLevels.Critical or WindowsEventLevels.Error).Sum(c => c.Count);
        var summary = string.Create(CultureInfo.InvariantCulture, $"{Units.Count(errors)} critical/error event(s) {Describe(range)}")
            + (parts.Count > 0 ? "; notable: " + string.Join(", ", parts) + "." : "; none in the notable categories.");
        return Ok(summary, new { Window = range, Counts = counts, Notable = groups }, notes);
    }
}

/// <summary><c>scheduled_tasks</c>: non-Microsoft scheduled tasks with their action, schedule and last result.</summary>
internal sealed class ScheduledTasksCheck(ToolboxContext context) : StoreCheck(context)
{
    public override string Name => "scheduled_tasks";

    public override string Description => "Non-Microsoft scheduled tasks: action, schedule, run-as account, last result, and failed runs in the last 7 days.";

    public override IReadOnlyList<CheckParameter> Parameters => [];

    public override async Task<CheckResult> RunAsync(CheckRequest request, CancellationToken cancellationToken)
    {
        var snapshot = await Context.Store.GetLatestSnapshotAsync(Context.AgentId, BatchKinds.ScheduledTasks, ContractsJsonContext.Default.ScheduledTasksPayload,
            cancellationToken).ConfigureAwait(false);
        if (snapshot is null)
        {
            return Unavailable("Scheduled tasks have not been collected yet.");
        }

        var week = TimeRange.Last(TimeSpan.FromDays(7), Context.NowUtc);
        var runs = (await Context.Store.GetTaskRunsAsync(Context.AgentId, week, 5000, cancellationToken).ConfigureAwait(false))
            .GroupBy(r => r.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (Runs: g.Count(), Failed: g.Count(r => ScheduledTaskResults.IsFailure(r.Result)),
                MaxMinutes: g.Max(r => r.Duration?.TotalMinutes)), StringComparer.OrdinalIgnoreCase);

        var tasks = snapshot.Tasks.Select(t =>
        {
            var r = runs.GetValueOrDefault(t.Path);
            return new
            {
                t.Path, t.Enabled, t.State, t.RunAs, t.Actions, t.Triggers, t.LastRunUtc, t.LastResult, t.LastResultText,
                LastRunFailed = ScheduledTaskResults.IsFailure(t.LastResult), t.NextRunUtc, t.MissedRuns, t.ExecutionTimeLimit,
                RunsLast7Days = r.Runs, FailedLast7Days = r.Failed, LongestMinutesLast7Days = r.MaxMinutes is { } m ? Math.Round(m, 1) : (double?)null,
            };
        }).OrderByDescending(t => t.Enabled && t.LastRunFailed).ThenBy(t => t.Path, StringComparer.OrdinalIgnoreCase).Take(CheckLimits.MaxTop).ToList();

        var failing = tasks.Count(t => t.Enabled && t.LastRunFailed);
        var notes = new List<string>();
        if (snapshot.Problem is not null)
        {
            notes.Add(snapshot.Problem);
        }

        if (snapshot.Tasks.Count > tasks.Count)
        {
            notes.Add($"Showing {tasks.Count} of {snapshot.Tasks.Count} tasks.");
        }

        return Ok(string.Create(CultureInfo.InvariantCulture, $"{snapshot.Tasks.Count} task(s) outside \\Microsoft\\; {failing} enabled task(s) whose last run failed."),
            new { SnapshotUtc = snapshot.TimestampUtc, Tasks = tasks }, notes);
    }
}

/// <summary><c>custom_log(source,from,to)</c>: a user-configured application log: errors, job runs and reading status.</summary>
internal sealed class CustomLogCheck(ToolboxContext context) : StoreCheck(context)
{
    private const int MessageLimit = 300;
    private static readonly TimeSpan s_jobLookBack = TimeSpan.FromDays(1);

    public override string Name => "custom_log";

    public override string Description =>
        "Summary of a custom log source (configured in Settings): entry and error counts, recent errors, job runs with start/end/duration/size, and reading status. Without a source, lists the sources.";

    public override IReadOnlyList<CheckParameter> Parameters =>
        [new("source", CheckParameterKind.Source, false, "Custom log source name; default: list all sources."), CheckParameters.Window, CheckParameters.Top];

    public override async Task<CheckResult> RunAsync(CheckRequest request, CancellationToken cancellationToken)
    {
        var (range, notes) = Context.Window(request);
        var top = CheckLimits.Top(request);
        var ct = cancellationToken;
        var sources = await Context.Store.GetLatestSnapshotAsync(Context.AgentId, BatchKinds.AppLogSources, ContractsJsonContext.Default.AppLogSourcesPayload, ct)
            .ConfigureAwait(false);
        var totals = await Context.Store.GetAppLogTotalsAsync(Context.AgentId, range, ct).ConfigureAwait(false);
        if (sources is null or { Sources.Count: 0 } && totals.Count == 0)
        {
            return Unavailable("No custom log sources are configured (Settings → Log sources).");
        }

        if (string.IsNullOrWhiteSpace(request.Source))
        {
            var names = (sources?.Sources.Select(s => s.Name) ?? []).Union(totals.Select(t => t.Source), StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
            var overview = names.Select(n => new
            {
                Source = n, Status = sources?.Sources.FirstOrDefault(s => string.Equals(s.Name, n, StringComparison.OrdinalIgnoreCase)),
                Totals = totals.FirstOrDefault(t => string.Equals(t.Source, n, StringComparison.OrdinalIgnoreCase)),
            }).ToList();
            return Ok(string.Create(CultureInfo.InvariantCulture, $"{overview.Count} custom log source(s); pass a source name for details."),
                new { Window = range, Sources = overview }, notes);
        }

        var status = sources?.Sources.FirstOrDefault(s => string.Equals(s.Name, request.Source.Trim(), StringComparison.OrdinalIgnoreCase));
        var name = status?.Name ?? totals.FirstOrDefault(t => string.Equals(t.Source, request.Source.Trim(), StringComparison.OrdinalIgnoreCase))?.Source
            ?? throw new ArgumentException($"There is no custom log source named \"{request.Source}\".", nameof(request));
        var total = totals.FirstOrDefault(t => t.Source == name);
        var entries = await Context.Store.GetAppLogEntriesAsync(Context.AgentId, range, name, eventsOnly: false, CheckLimits.MaxTop, ct).ConfigureAwait(false);
        var errors = entries.Where(e => e.Level is "Error" or "Critical" or "Fatal").Take(top)
            .Select(e => new { e.TimestampUtc, e.Level, Message = e.Message.Length > MessageLimit ? e.Message[..MessageLimit] + "…" : e.Message, e.File }).ToList();
        var jobEntries = await Context.Store.GetAppLogJobEntriesAsync(Context.AgentId, new TimeRange(range.FromUtc - s_jobLookBack, range.ToUtc), name, 5000, ct)
            .ConfigureAwait(false);
        var now = Context.NowUtc;
        var runs = AppLogJobs.Runs(jobEntries)
            .Where(r => (r.StartUtc ?? r.EndUtc) < range.ToUtc && (r.EndUtc ?? (r.Outcome == AppLogJobs.Running ? now : r.StartUtc)) >= range.FromUtc)
            .ToList();
        var jobs = runs.GroupBy(r => r.Job, StringComparer.Ordinal).Select(g => new
        {
            Job = g.Key, Runs = g.Count(), Failed = g.Count(r => r.Outcome == AppLogJobs.FailedOutcome),
            AvgMinutes = g.Where(r => r.DurationMs is not null).Select(r => r.DurationMs!.Value / 60000).DefaultIfEmpty().Average() is var a && a > 0 ? Math.Round(a, 1) : (double?)null,
            MaxMinutes = g.Max(r => r.DurationMs) is { } mx ? Math.Round(mx / 60000, 1) : (double?)null,
            Recent = g.OrderByDescending(r => r.StartUtc ?? r.EndUtc).Take(top).Select(r => new
            {
                r.Instance, r.StartUtc, r.EndUtc, r.Outcome, Minutes = r.DurationMs is { } d ? Math.Round(d / 60000, 1) : (double?)null, r.SizeBytes,
                Message = r.Message.Length > MessageLimit ? r.Message[..MessageLimit] + "…" : r.Message,
            }).ToList(),
        }).ToList();

        var notesOut = notes.ToList();
        if (status?.Problem is not null)
        {
            notesOut.Add(status.Problem);
        }

        if (total is { Dropped: > 0 })
        {
            notesOut.Add(string.Create(CultureInfo.InvariantCulture, $"{total.Dropped} entries were counted but not kept (rate limit)."));
        }

        var summary = string.Create(CultureInfo.InvariantCulture,
            $"{name} {Describe(range)}: {Units.Count(total?.Total ?? 0)} entries, {Units.Count(total?.Errors ?? 0)} errors, {Units.Count(total?.Warnings ?? 0)} warnings")
            + (runs.Count > 0 ? string.Create(CultureInfo.InvariantCulture, $"; {runs.Count} job run(s), {runs.Count(r => r.Outcome == AppLogJobs.FailedOutcome)} failed.") : ".");
        return Ok(summary, new { Window = range, Source = name, Status = status, Totals = total, RecentErrors = errors, Jobs = jobs }, notesOut);
    }
}
