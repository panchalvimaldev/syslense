using SysLense.Core.Logs;
using SysLense.Core.Text;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SysLense.Agent.Collection;
using SysLense.Agent.Configuration;
using SysLense.Agent.Events;
using SysLense.Agent.Storage;
using SysLense.Agent.Windows;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Collectors;

/// <summary>
/// Windows Event Log collector (SPEC §5.4): critical, error and warning events plus notable informational ones
/// (restarts, unexpected shutdowns, app pool recycles, updates) from System and Application. The last record id per
/// channel is committed together with the events read up to it, so a restart neither loses nor repeats events.
/// A cleared log (newest record id below the saved one) starts again with the backfill window.
/// </summary>
internal sealed class EventLogCollector(IBatchStore store, IEventLogSource source, IOptions<AgentOptions> options) : Collector
{
    internal static string StateKey(string channel) => "eventlog." + channel.ToLowerInvariant();

    private TextRedactor? _redactor;

    private EventLogCollectorOptions Options => options.Value.Collectors.EventLog;

    public override string Name => "events.windows";

    public override TimeSpan Interval => TimeSpan.FromSeconds(Options.IntervalSeconds);

    public override bool Enabled => Options.Enabled;

    public override async Task CollectAsync(CollectorContext context, CancellationToken cancellationToken)
    {
        var o = Options;
        _redactor ??= new TextRedactor(o.Redact, o.MaskEmails);
        var events = new List<WindowsEvent>();
        var state = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var channel in o.EffectiveChannels)
        {
            var saved = await store.GetStateAsync(StateKey(channel), cancellationToken).ConfigureAwait(false);
            long? after = long.TryParse(saved, NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? s : null;
            try
            {
                var (read, position) = ReadChannel(channel, after, o);
                events.AddRange(read.Select(e => ToEvent(e, o)));
                if (position != after)
                {
                    state[StateKey(channel)] = position.ToString(CultureInfo.InvariantCulture);
                }
            }
            catch (EventLogNotFoundException)
            {
                context.ReportDegraded($"Event log channel '{channel}' does not exist on this machine.");
            }
            catch (UnauthorizedAccessException)
            {
                context.ReportDegraded($"Access denied reading the '{channel}' event log.");
            }
            catch (EventLogException ex)
            {
                context.ReportDegraded($"Could not read the '{channel}' event log: {ex.Message}");
            }
        }

        var batches = events.Count == 0
            ? []
            : new List<PendingBatch>
            {
                new(BatchKinds.WindowsEvents, context.NowUtc,
                    JsonSerializer.Serialize(new WindowsEventsPayload(events), ContractsJsonContext.Default.WindowsEventsPayload)),
            };
        if (batches.Count > 0 || state.Count > 0)
        {
            await store.CommitAsync(batches, state, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Reads new events of one channel; returns them and the record id to resume after.</summary>
    internal (IReadOnlyList<RawEvent> Events, long Position) ReadChannel(string channel, long? after, EventLogCollectorOptions o)
    {
        var latest = source.LatestRecordId(channel);
        if (after is { } a && latest < a)
        {
            after = null; // Cleared or recreated: record ids restarted.
        }

        var events = source.Read(channel, EventClassifier.BuildQuery(after, TimeSpan.FromHours(o.BackfillHours)), o.MaxEventsPerRun);
        var maxRead = events.Count > 0 ? events.Max(e => e.RecordId) : 0;

        // A full page may leave more behind: resume after the last one read. Otherwise everything up to the newest
        // record (matching or not) has been looked at.
        var position = events.Count >= o.MaxEventsPerRun ? maxRead : Math.Max(latest, Math.Max(maxRead, after ?? 0));
        return (events, position);
    }

    private WindowsEvent ToEvent(RawEvent e, EventLogCollectorOptions o)
    {
        var message = e.Message;
        if (string.IsNullOrWhiteSpace(message) && e.Properties.Count > 0)
        {
            // No message file for this provider (e.g. an uninstalled application): keep the event data.
            message = string.Join(" | ", e.Properties.Where(p => !string.IsNullOrWhiteSpace(p)));
        }

        return new WindowsEvent(
            e.TimestampUtc,
            e.Channel,
            e.RecordId,
            e.Provider,
            e.EventId,
            EventClassifier.Level(e.Level),
            EventClassifier.Category(e.Provider, e.EventId),
            _redactor!.Redact(EventClassifier.Subject(e.Provider, e.EventId, e.Properties)),
            _redactor.Redact(message?.Trim(), o.MaxMessageLength));
    }
}
