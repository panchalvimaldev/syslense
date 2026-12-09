using System.Text.Json.Serialization;
using SysLense.Agent.Windows;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Tasks;

/// <summary>What was last seen of one task: its last start and whether it was running.</summary>
internal sealed record TaskSeen(DateTime? LastRunUtc, bool Running);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Dictionary<string, TaskSeen>))]
internal sealed partial class TaskStateJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Turns successive task snapshots into runs (SPEC §5.6, used to correlate jobs with load in Phase 6). A run is
/// emitted when it finishes: its start is Task Scheduler's last run time, its end the first check at which the task
/// was no longer running (null if it started and finished between two checks). Runs that happened before the first
/// check are not reported (the task list carries the last run).
/// </summary>
internal static class TaskRunTracker
{
    public static (IReadOnlyList<ScheduledTaskRun> Runs, Dictionary<string, TaskSeen> Seen) Update(
        IReadOnlyDictionary<string, TaskSeen> previous, IReadOnlyList<RawScheduledTask> tasks, DateTime nowUtc)
    {
        var runs = new List<ScheduledTaskRun>();
        var seen = new Dictionary<string, TaskSeen>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in tasks)
        {
            var running = t.State == 4;
            seen[t.Path] = new TaskSeen(t.LastRunUtc, running);
            if (!previous.TryGetValue(t.Path, out var before) || t.LastRunUtc is not { } start)
            {
                continue;
            }

            var result = running ? null : t.LastResult;
            if (before.LastRunUtc != start)
            {
                // A new start since the last check.
                if (before.Running && before.LastRunUtc is { } earlier)
                {
                    runs.Add(new ScheduledTaskRun(t.Path, earlier, nowUtc, null, "Finished (result overwritten by a newer run)"));
                }

                if (!running)
                {
                    runs.Add(new ScheduledTaskRun(t.Path, start, null, result, ScheduledTaskResults.Describe(result)));
                }
            }
            else if (before.Running && !running)
            {
                runs.Add(new ScheduledTaskRun(t.Path, start, nowUtc, result, ScheduledTaskResults.Describe(result)));
            }
        }

        return (runs, seen);
    }
}
