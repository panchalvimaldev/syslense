using SysLense.Core.Logs;
using SysLense.Core.Text;
using System.Text.Json;
using SysLense.Agent.AppLogs;
using SysLense.Agent.Collection;
using SysLense.Agent.Configuration;
using SysLense.Agent.Storage;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Collectors;

/// <summary>
/// Custom application log collector (SPEC §5.5): follows every configured source and buffers notable entries
/// (warnings and above, and entries matched by an event rule such as "backup_completed"), per-minute counts and the
/// sources' status. Entries and every source's file positions are committed in one transaction. A source that
/// cannot be read (folder missing, files locked, invalid definition) is reported in its status and in collector
/// health; the other sources carry on.
/// </summary>
internal sealed class AppLogCollector(IBatchStore store, LiveAgentOptions options) : Collector
{
    internal static string StateKey(string source) => "applog." + source.ToLowerInvariant();

    private readonly Dictionary<string, (string Signature, AppLogSourceTail Tail)> _tails = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AppLogSourceState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _committedJson = new(StringComparer.Ordinal);
    private string? _lastStatusSignature;
    private DateTime _lastStatusUtc;

    // Follows agent.json while running: sources saved from the App's Settings take effect without a restart.
    // Follows agent.json while running: sources saved from the App's Settings take effect without a restart.
    private AppLogCollectorOptions Options => options.Current.Collectors.AppLogs;

    public override string Name => "applogs";

    public override TimeSpan Interval => TimeSpan.FromSeconds(Options.IntervalSeconds);

    // Not tied to having sources: the runner starts loops only once, and a first source can be saved while the service runs.
    // With no sources a pass reads nothing and writes only an occasional (empty) status.
    public override bool Enabled => Options.Enabled;

    public override async Task CollectAsync(CollectorContext context, CancellationToken cancellationToken)
    {
        var o = Options;
        var sources = o.Sources.Where(s => s.Enabled && !string.IsNullOrWhiteSpace(s.Name)).ToList();
        var entries = new List<AppLogEntry>();
        var minutes = new List<AppLogMinute>();
        var statuses = new List<AppLogSourceStatus>();
        var state = new Dictionary<string, string>(StringComparer.Ordinal);
        var positions = new Dictionary<string, AppLogSourceState>(StringComparer.OrdinalIgnoreCase);
        var perSource = Math.Max(1000, o.MaxLinesPerRun / Math.Max(1, sources.Count));
        if (options.RejectedChange is { } rejected)
        {
            context.ReportDegraded("A change to agent.json was rejected; the previous settings are in effect: " + rejected);
        }

        foreach (var source in sources)
        {
            var (tail, problem) = GetTail(source, o);
            if (tail is null)
            {
                statuses.Add(new AppLogSourceStatus(source.Name, source.Folder, source.FilePattern, source.Format ?? AppLogFormat.RegexFormat,
                    source.Preset, 0, 0, null, 0, 0, 0, problem));
                context.ReportDegraded($"Source '{source.Name}': {problem}");
                continue;
            }

            var saved = await LoadStateAsync(source.Name, cancellationToken).ConfigureAwait(false);
            var pass = tail.Process(saved, context.NowUtc, TimeSpan.FromHours(o.BackfillHours), perSource);
            entries.AddRange(pass.Entries);
            minutes.AddRange(pass.Minutes);
            statuses.Add(pass.Status);
            if (pass.Status.Problem is { } p)
            {
                context.ReportDegraded($"Source '{source.Name}': {p}");
            }

            positions[source.Name] = pass.State;
            state[StateKey(source.Name)] = JsonSerializer.Serialize(pass.State, AppLogStateJsonContext.Default.AppLogSourceState);
        }

        var batches = new List<PendingBatch>();
        if (entries.Count > 0)
        {
            batches.Add(new(BatchKinds.AppLogEntries, context.NowUtc,
                JsonSerializer.Serialize(new AppLogEntriesPayload(entries), ContractsJsonContext.Default.AppLogEntriesPayload)));
        }

        if (minutes.Count > 0)
        {
            batches.Add(new(BatchKinds.AppLogMinutes, context.NowUtc,
                JsonSerializer.Serialize(new AppLogMinutesPayload(minutes), ContractsJsonContext.Default.AppLogMinutesPayload)));
        }

        var signature = string.Join('\n', statuses.Select(s => string.Join('|', s.Name, s.Folder, s.FilePattern, s.Format, s.Preset, s.FilesMatched,
            s.FilesTracked, s.Problem)));
        if (signature != _lastStatusSignature || context.NowUtc - _lastStatusUtc >= TimeSpan.FromMinutes(o.StatusIntervalMinutes))
        {
            batches.Add(new(BatchKinds.AppLogSources, context.NowUtc,
                JsonSerializer.Serialize(new AppLogSourcesPayload(context.NowUtc, statuses), ContractsJsonContext.Default.AppLogSourcesPayload)));
            _lastStatusSignature = signature;
            _lastStatusUtc = context.NowUtc;
        }

        // Nothing new and no position moved (the usual idle pass): no write to the buffer.
        if (batches.Count == 0 && state.All(kv => _committedJson.TryGetValue(kv.Key, out var json) && json == kv.Value))
        {
            return;
        }

        await store.CommitAsync(batches, state, cancellationToken).ConfigureAwait(false);

        // Only once buffered: a failed commit must re-read the same lines next run.
        foreach (var (name, position) in positions)
        {
            _states[name] = position;
        }

        foreach (var (key, json) in state)
        {
            _committedJson[key] = json;
        }
    }

    /// <summary>The tail of a source, rebuilt when its definition changes (configuration reload).</summary>
    private (AppLogSourceTail? Tail, string? Problem) GetTail(AppLogSourceOptions source, AppLogCollectorOptions o)
    {
        var signature = Signature(source, o);
        if (_tails.TryGetValue(source.Name, out var cached) && cached.Signature == signature)
        {
            return (cached.Tail, null);
        }

        AppLogFormat format;
        try
        {
            format = AppLogFormat.Create(source);
        }
        catch (ArgumentException ex)
        {
            return (null, ex.Message);
        }

        var redactor = new TextRedactor([.. o.Redact, .. source.Redact], o.MaskEmails);
        var limits = new AppLogLimits(o.MaxFilesPerSource, o.MaxEntriesPerMinute, o.MaxLinesPerEntry, o.MaxMessageLength);
        var tail = new AppLogSourceTail(format, Environment.ExpandEnvironmentVariables(source.Folder), source.FilePattern, source.Recursive, redactor, limits);
        _tails[source.Name] = (signature, tail);
        return (tail, null);
    }

    private async Task<AppLogSourceState?> LoadStateAsync(string source, CancellationToken cancellationToken)
    {
        if (_states.TryGetValue(source, out var cached))
        {
            return cached;
        }

        var json = await store.GetStateAsync(StateKey(source), cancellationToken).ConfigureAwait(false);
        if (json is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(json, AppLogStateJsonContext.Default.AppLogSourceState);
        }
        catch (JsonException)
        {
            return null; // Unreadable state: start again with the backfill window.
        }
    }

    private static string Signature(AppLogSourceOptions s, AppLogCollectorOptions o) => string.Join('\u001f',
        [s.Folder, s.FilePattern, s.Recursive.ToString(), s.Preset ?? "", s.Format ?? "", s.Pattern ?? "", string.Join('\u001e', s.TimestampFormats),
         s.TimeZone ?? "", s.Multiline?.ToString() ?? "", s.MinLevel ?? "", string.Join('\u001e', s.Fields.Select(kv => kv.Key + "=" + kv.Value)),
         s.DurationUnit ?? "", string.Join('\u001e', s.Events.Select(e => e.Name + "=" + e.Pattern + "=" + e.Level)), s.ReplacePresetEvents.ToString(),
         string.Join('\u001e', s.Redact), string.Join('\u001e', o.Redact), o.MaskEmails.ToString(), o.MaxFilesPerSource.ToString(System.Globalization.CultureInfo.InvariantCulture),
         o.MaxEntriesPerMinute.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
}
