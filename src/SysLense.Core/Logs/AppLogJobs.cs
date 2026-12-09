using System.Text.RegularExpressions;
using SysLense.Contracts.Payloads;

namespace SysLense.Core.Logs;

/// <summary>A batch job run reconstructed from a custom log (SPEC §5.5 "job extraction").</summary>
/// <param name="Source">Custom log source.</param>
/// <param name="Job">Job name from the source's configuration.</param>
/// <param name="Instance">What the run was about (the <c>job</c> group, e.g. a database), or null.</param>
/// <param name="StartUtc">Start, or null if only the end was logged and it carried no duration.</param>
/// <param name="EndUtc">End, or null while running (or if the end was never logged).</param>
/// <param name="Outcome">One of <see cref="AppLogJobs.Succeeded"/>, <see cref="AppLogJobs.FailedOutcome"/>,
/// <see cref="AppLogJobs.Running"/> or <see cref="AppLogJobs.NoEnd"/>.</param>
/// <param name="DurationMs">Duration logged at the end, else end − start.</param>
/// <param name="SizeBytes">Size logged by the run, if any.</param>
/// <param name="Message">The message of the line that ended the run (or started it, while running).</param>
public sealed record AppLogJobRun(
    string Source,
    string Job,
    string? Instance,
    DateTime? StartUtc,
    DateTime? EndUtc,
    string Outcome,
    double? DurationMs,
    long? SizeBytes,
    string Message);

/// <summary>
/// Job events in custom logs. The agent tags entries matched by a source's <c>Jobs</c> patterns with the event
/// <c>name:start</c>, <c>name:end</c> or <c>name:failed</c>; <see cref="Runs"/> pairs them into runs (pure).
/// </summary>
public static partial class AppLogJobs
{
    /// <summary>Separates the job name from the phase in an event name.</summary>
    public const char Separator = ':';
    /// <summary>Phase: a run started.</summary>
    public const string Start = "start";
    /// <summary>Phase: a run ended successfully.</summary>
    public const string End = "end";
    /// <summary>Phase: a run failed.</summary>
    public const string Failed = "failed";

    /// <summary>Named group identifying the instance of a run (pairs a start with its end).</summary>
    public const string InstanceGroup = "job";

    /// <summary>Outcome: ended successfully.</summary>
    public const string Succeeded = "succeeded";
    /// <summary>Outcome: ended with a failure.</summary>
    public const string FailedOutcome = "failed";
    /// <summary>Outcome: started, not ended yet.</summary>
    public const string Running = "running";

    /// <summary>Started, but a later run started before any end was logged.</summary>
    public const string NoEnd = "no end logged";

    /// <summary>True if <paramref name="name"/> can name a job.</summary>
    public static bool IsValidName(string? name) => name is not null && NamePattern().IsMatch(name);

    /// <summary>Event name of a job phase, e.g. "nightly_export:end".</summary>
    public static string EventName(string job, string phase) => job + Separator + phase;

    /// <summary>Splits an event name into job and phase; false for ordinary events.</summary>
    public static bool TryParseEvent(string? eventName, out string job, out string phase)
    {
        job = phase = string.Empty;
        var i = eventName?.LastIndexOf(Separator) ?? -1;
        if (i <= 0 || eventName![(i + 1)..] is not (Start or End or Failed))
        {
            return false;
        }

        job = eventName[..i];
        phase = eventName[(i + 1)..];
        return true;
    }

    /// <summary>
    /// Pairs job events into runs, newest first. Per source, job and instance: a start opens a run, the next end or
    /// failure closes it. An end without a start becomes a run starting at end − logged duration (or with no start).
    /// </summary>
    public static IReadOnlyList<AppLogJobRun> Runs(IEnumerable<AppLogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var runs = new List<AppLogJobRun>();
        var open = new Dictionary<(string Source, string Job, string Instance), AppLogEntry>();
        foreach (var e in entries.OrderBy(e => e.TimestampUtc))
        {
            if (!TryParseEvent(e.Event, out var job, out var phase))
            {
                continue;
            }

            var instance = Instance(e);
            var key = (e.Source, job, instance ?? string.Empty);
            if (phase == Start)
            {
                if (open.Remove(key, out var unfinished))
                {
                    runs.Add(new AppLogJobRun(e.Source, job, instance, unfinished.TimestampUtc, null, NoEnd, null, unfinished.SizeBytes, unfinished.Message));
                }

                open[key] = e;
                continue;
            }

            open.Remove(key, out var started);
            var startUtc = started?.TimestampUtc ?? (e.DurationMs is { } d ? e.TimestampUtc - TimeSpan.FromMilliseconds(d) : null);
            var duration = e.DurationMs ?? (startUtc is { } s ? (e.TimestampUtc - s).TotalMilliseconds : null);
            runs.Add(new AppLogJobRun(e.Source, job, instance, startUtc, e.TimestampUtc, phase == Failed ? FailedOutcome : Succeeded, duration,
                e.SizeBytes ?? started?.SizeBytes, e.Message));
        }

        runs.AddRange(open.Select(kv =>
            new AppLogJobRun(kv.Key.Source, kv.Key.Job, Instance(kv.Value), kv.Value.TimestampUtc, null, Running, null, kv.Value.SizeBytes, kv.Value.Message)));

        return [.. runs.OrderByDescending(r => r.StartUtc ?? r.EndUtc)];
    }

    private static string? Instance(AppLogEntry e) =>
        e.Attributes?.GetValueOrDefault(InstanceGroup) is { Length: > 0 } job ? job : null;

    [GeneratedRegex(@"^[A-Za-z0-9_.\-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();
}
