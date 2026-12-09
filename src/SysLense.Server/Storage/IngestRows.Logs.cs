using System.Text.Json;
using DuckDB.NET.Data;
using SysLense.Contracts;
using SysLense.Contracts.Api;
using SysLense.Contracts.Payloads;

namespace SysLense.Server.Storage;

/// <summary>Windows events, custom application logs and scheduled tasks (Phase 5).</summary>
internal sealed partial class IngestRows
{
    private readonly List<WindowsEvent> _winEvents = [];
    private readonly List<AppLogEntry> _appLogEntries = [];
    private readonly List<AppLogMinute> _appLogMinutes = [];
    private readonly List<ScheduledTaskRun> _taskRuns = [];
    private readonly List<(string Kind, DateTime Ts, string Json)> _logSnapshots = [];

    private bool TryAddLogs(BatchItem item)
    {
        switch (item.Kind)
        {
            case BatchKinds.WindowsEvents:
                _winEvents.AddRange(Read(item, ContractsJsonContext.Default.WindowsEventsPayload).Events);
                return true;
            case BatchKinds.AppLogEntries:
                _appLogEntries.AddRange(Read(item, ContractsJsonContext.Default.AppLogEntriesPayload).Entries);
                return true;
            case BatchKinds.AppLogMinutes:
                _appLogMinutes.AddRange(Read(item, ContractsJsonContext.Default.AppLogMinutesPayload).Rows);
                return true;
            case BatchKinds.ScheduledTaskRuns:
                _taskRuns.AddRange(Read(item, ContractsJsonContext.Default.ScheduledTaskRunsPayload).Runs);
                return true;
            case BatchKinds.AppLogSources:
                _logSnapshots.Add((item.Kind, Utc(Read(item, ContractsJsonContext.Default.AppLogSourcesPayload).TimestampUtc), item.Payload.GetRawText()));
                return true;
            case BatchKinds.ScheduledTasks:
                _logSnapshots.Add((item.Kind, Utc(Read(item, ContractsJsonContext.Default.ScheduledTasksPayload).TimestampUtc), item.Payload.GetRawText()));
                return true;
            default:
                return false;
        }
    }

    private void AppendLogs(DuckDBConnection conn)
    {
        if (_winEvents.Count > 0)
        {
            using var a = conn.CreateAppender("win_events");
            foreach (var e in _winEvents)
            {
                a.CreateRow().AppendValue(agentId).AppendValue((DateTime?)Utc(e.TimestampUtc)).AppendValue(e.Channel).AppendValue((long?)e.RecordId)
                    .AppendValue(e.Provider).AppendValue((int?)e.EventId).AppendValue(e.Level).AppendValue(e.Category).AppendValue(e.Subject)
                    .AppendValue(e.Message).EndRow();
            }
        }

        if (_appLogEntries.Count > 0)
        {
            using var a = conn.CreateAppender("applog_entries");
            foreach (var e in _appLogEntries)
            {
                var attributes = e.Attributes is { Count: > 0 }
                    ? JsonSerializer.Serialize(e.Attributes, ContractsJsonContext.Default.IReadOnlyDictionaryStringString)
                    : null;
                a.CreateRow().AppendValue(agentId).AppendValue(e.Source).AppendValue((DateTime?)Utc(e.TimestampUtc)).AppendValue(e.Level)
                    .AppendValue(e.Event).AppendValue(e.Entity).AppendValue(e.DurationMs).AppendValue(e.SizeBytes).AppendValue(e.BytesPerSecond)
                    .AppendValue(attributes).AppendValue(e.File).AppendValue((int?)e.Lines).AppendValue(e.Message).EndRow();
            }
        }

        if (_appLogMinutes.Count > 0)
        {
            using var a = conn.CreateAppender("applog_minutes");
            foreach (var m in _appLogMinutes)
            {
                a.CreateRow().AppendValue(agentId).AppendValue(m.Source).AppendValue((DateTime?)Utc(m.MinuteUtc)).AppendValue((int?)m.Total)
                    .AppendValue((int?)m.Warnings).AppendValue((int?)m.Errors).AppendValue((int?)m.Dropped).EndRow();
            }
        }

        if (_taskRuns.Count > 0)
        {
            using var a = conn.CreateAppender("task_runs");
            foreach (var r in _taskRuns)
            {
                a.CreateRow().AppendValue(agentId).AppendValue(r.Path).AppendValue((DateTime?)Utc(r.StartUtc))
                    .AppendValue(r.EndUtc is { } end ? Utc(end) : (DateTime?)null).AppendValue(r.Result).AppendValue(r.ResultText).EndRow();
            }
        }

        if (_logSnapshots.Count > 0)
        {
            using var a = conn.CreateAppender("snapshots");
            foreach (var (kind, ts, json) in _logSnapshots)
            {
                a.CreateRow().AppendValue(agentId).AppendValue(kind).AppendValue((DateTime?)ts).AppendValue(json).EndRow();
            }
        }
    }
}
