using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SysLense.Agent.Configuration;
using SysLense.Agent.Storage;
using SysLense.Agent.Tasks;
using SysLense.Agent.Windows;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Collectors;

/// <summary>
/// Scheduled task collector (SPEC §5.6): tasks outside <c>\Microsoft\</c> with actions, triggers, last result and
/// next run (sent when something meaningful changes, and hourly), plus observed runs. Read-only.
/// </summary>
internal sealed class ScheduledTasksCollector(IBatchStore store, IScheduledTaskSource source, IOptions<AgentOptions> options) : Collector
{
    internal const string StateKey = "tasks.seen";

    private Dictionary<string, TaskSeen>? _seen;
    private string? _lastSignature;
    private string? _committedSeenJson;
    private DateTime _lastSnapshotUtc;

    private ScheduledTasksCollectorOptions Options => options.Value.Collectors.ScheduledTasks;

    public override string Name => "tasks.scheduled";

    public override TimeSpan Interval => TimeSpan.FromSeconds(Options.IntervalSeconds);

    public override bool Enabled => Options.Enabled;

    public override async Task CollectAsync(CollectorContext context, CancellationToken cancellationToken)
    {
        var o = Options;
        var excluded = o.IncludeMicrosoft ? o.ExcludeFolders.ToList() : [@"\Microsoft", .. o.ExcludeFolders];
        IReadOnlyList<RawScheduledTask> raw;
        string? problem = null;
        try
        {
            (raw, var problems) = source.Read(excluded);
            if (problems.Count > 0)
            {
                problem = string.Join("; ", problems.Take(5));
                context.ReportDegraded(problem);
            }
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidCastException)
        {
            problem = $"Task Scheduler could not be read: {ex.Message}";
            context.ReportDegraded(problem);
            raw = [];
        }

        _seen ??= await LoadSeenAsync(cancellationToken).ConfigureAwait(false);
        var batches = new List<PendingBatch>();
        var state = new Dictionary<string, string>(StringComparer.Ordinal);
        Dictionary<string, TaskSeen>? seen = null;
        if (problem is null || raw.Count > 0)
        {
            (var runs, seen) = TaskRunTracker.Update(_seen, raw, context.NowUtc);
            if (runs.Count > 0)
            {
                batches.Add(new(BatchKinds.ScheduledTaskRuns, context.NowUtc,
                    JsonSerializer.Serialize(new ScheduledTaskRunsPayload(runs), ContractsJsonContext.Default.ScheduledTaskRunsPayload)));
            }

            state[StateKey] = JsonSerializer.Serialize(seen, TaskStateJsonContext.Default.DictionaryStringTaskSeen);
        }

        var payload = new ScheduledTasksPayload(context.NowUtc, raw.Select(Describe).OrderBy(t => t.Path, StringComparer.OrdinalIgnoreCase).ToList(), problem);
        var signature = Signature(payload);
        if (signature != _lastSignature || context.NowUtc - _lastSnapshotUtc >= TimeSpan.FromMinutes(o.SnapshotIntervalMinutes))
        {
            batches.Add(new(BatchKinds.ScheduledTasks, context.NowUtc,
                JsonSerializer.Serialize(payload, ContractsJsonContext.Default.ScheduledTasksPayload)));
            _lastSignature = signature;
            _lastSnapshotUtc = context.NowUtc;
        }

        var stateChanged = state.TryGetValue(StateKey, out var seenJson) && seenJson != _committedSeenJson;
        if (batches.Count > 0 || stateChanged)
        {
            await store.CommitAsync(batches, state, cancellationToken).ConfigureAwait(false);
            _committedSeenJson = seenJson ?? _committedSeenJson;
        }

        if (seen is not null)
        {
            _seen = seen;
        }
    }

    internal ScheduledTaskInfo Describe(RawScheduledTask t)
    {
        var def = TaskXml.Parse(t.Xml);
        var runAs = TaskXml.WellKnownAccount(def.RunAs);
        if (runAs is not null && runAs.StartsWith("S-1-", StringComparison.Ordinal))
        {
            runAs = source.ResolveAccount(runAs) ?? runAs;
        }

        var result = t.LastResult is ScheduledTaskResults.HasNotRun || t.LastRunUtc is null ? null : t.LastResult;
        return new ScheduledTaskInfo(t.Path, t.Enabled, ScheduledTaskResults.State(t.State), def.Author, runAs, def.Actions, def.Triggers, t.LastRunUtc,
            result, ScheduledTaskResults.Describe(result), t.NextRunUtc, t.MissedRuns, def.ExecutionTimeLimit);
    }

    /// <summary>What makes the task list worth re-sending: not run times or running state, which change all the time.</summary>
    private static string Signature(ScheduledTasksPayload p) => string.Join('\n',
        [p.Problem ?? string.Empty, .. p.Tasks.Select(t => string.Join('|', t.Path, t.Enabled, t.Author, t.RunAs, string.Join(';', t.Actions),
            string.Join(';', t.Triggers), t.LastResult, t.MissedRuns, t.ExecutionTimeLimit))]);

    private async Task<Dictionary<string, TaskSeen>> LoadSeenAsync(CancellationToken cancellationToken)
    {
        var json = await store.GetStateAsync(StateKey, cancellationToken).ConfigureAwait(false);
        if (json is null)
        {
            return new Dictionary<string, TaskSeen>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            return new Dictionary<string, TaskSeen>(
                JsonSerializer.Deserialize(json, TaskStateJsonContext.Default.DictionaryStringTaskSeen) ?? [], StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return new Dictionary<string, TaskSeen>(StringComparer.OrdinalIgnoreCase);
        }
    }
}
