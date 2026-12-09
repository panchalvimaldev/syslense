using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using DuckDB.NET.Data;
using SysLense.Contracts;
using SysLense.Contracts.Api;
using SysLense.Contracts.Payloads;

namespace SysLense.Server.Storage;

internal enum AddOutcome
{
    Added,
    Unknown,
    Invalid,
}

/// <summary>
/// Maps batches of known kinds to table rows and appends them with DuckDB appenders. Appenders use the
/// connection's transaction, so rows commit or roll back together with the cursor update.
/// </summary>
internal sealed partial class IngestRows(string agentId)
{
    private readonly List<MetricPoint> _metrics = [];
    private readonly List<(DateTime Ts, string List, int Rank, ProcessSample P)> _processes = [];
    private readonly List<(DateTime Ts, AgentFootprint F)> _footprints = [];
    private readonly List<(DateTime Ts, VolumeSpace V)> _volumes = [];
    private readonly List<HostSnapshotPayload> _snapshots = [];
    private readonly List<IisRequestAggregate> _iisRequests = [];
    private readonly List<IisClientAggregate> _iisClients = [];
    private readonly List<IisRequestSample> _iisSamples = [];
    private readonly List<(BatchItem Item, IisSitesPayload P)> _iisSites = [];
    private readonly List<BatchItem> _raw = [];

    public List<IngestEvent> Events { get; } = [];

    public AddOutcome TryAdd(BatchItem item)
    {
        try
        {
            switch (item.Kind)
            {
                case BatchKinds.PerfCounters or BatchKinds.PerfNetwork:
                    _metrics.AddRange(Read(item, ContractsJsonContext.Default.MetricsPayload).Points);
                    return AddOutcome.Added;

                case BatchKinds.PerfProcesses:
                    var p = Read(item, ContractsJsonContext.Default.ProcessesPayload);
                    var ts = Utc(p.TimestampUtc);
                    _processes.AddRange(p.TopByCpu.Select((s, i) => (ts, "cpu", i + 1, s)));
                    _processes.AddRange(p.TopByMemory.Select((s, i) => (ts, "mem", i + 1, s)));
                    _footprints.Add((ts, p.Agent));
                    return AddOutcome.Added;

                case BatchKinds.PerfDiskSpace:
                    var d = Read(item, ContractsJsonContext.Default.DiskSpacePayload);
                    _volumes.AddRange(d.Volumes.Select(v => (Utc(d.TimestampUtc), v)));
                    return AddOutcome.Added;

                case BatchKinds.HostSnapshot:
                    _snapshots.Add(Read(item, ContractsJsonContext.Default.HostSnapshotPayload));
                    return AddOutcome.Added;

                case BatchKinds.IisRequests:
                    _iisRequests.AddRange(Read(item, ContractsJsonContext.Default.IisRequestsPayload).Rows);
                    return AddOutcome.Added;

                case BatchKinds.IisClients:
                    _iisClients.AddRange(Read(item, ContractsJsonContext.Default.IisClientsPayload).Rows);
                    return AddOutcome.Added;

                case BatchKinds.IisSamples:
                    _iisSamples.AddRange(Read(item, ContractsJsonContext.Default.IisSamplesPayload).Samples);
                    return AddOutcome.Added;

                case BatchKinds.IisSites:
                    _iisSites.Add((item, Read(item, ContractsJsonContext.Default.IisSitesPayload)));
                    return AddOutcome.Added;

                case BatchKinds.SqlCounters:
                    _metrics.AddRange(Read(item, ContractsJsonContext.Default.MetricsPayload).Points);
                    return AddOutcome.Added;

                default:
                    if (TryAddSql(item) || TryAddLogs(item))
                    {
                        return AddOutcome.Added;
                    }

                    _raw.Add(item);
                    return AddOutcome.Unknown;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or NotSupportedException or InvalidOperationException)
        {
            _raw.Add(item);
            return AddOutcome.Invalid;
        }
    }

    /// <summary>Appends all collected rows; every appender is closed (flushed) before returning.</summary>
    public void AppendAll(DuckDBConnection conn)
    {
        if (_metrics.Count > 0)
        {
            using var a = conn.CreateAppender("metrics");
            foreach (var m in _metrics)
            {
                a.CreateRow().AppendValue(agentId).AppendValue(m.Metric).AppendValue(m.Instance ?? string.Empty)
                    .AppendValue((DateTime?)Utc(m.MinuteUtc)).AppendValue((double?)m.Avg).AppendValue((double?)m.Min)
                    .AppendValue((double?)m.Max).AppendValue((int?)m.Samples).AppendValue(m.Sum).EndRow();
            }
        }

        if (_processes.Count > 0)
        {
            using var a = conn.CreateAppender("process_samples");
            foreach (var (ts, list, rank, p) in _processes)
            {
                a.CreateRow().AppendValue(agentId).AppendValue((DateTime?)ts).AppendValue(list).AppendValue((int?)rank)
                    .AppendValue((int?)p.Pid).AppendValue(p.Name).AppendValue(p.AppPool).AppendValue(p.CpuPct)
                    .AppendValue((long?)p.PrivateBytes).AppendValue((long?)p.WorkingSetBytes).EndRow();
            }
        }

        if (_footprints.Count > 0)
        {
            using var a = conn.CreateAppender("agent_footprint");
            foreach (var (ts, f) in _footprints)
            {
                a.CreateRow().AppendValue(agentId).AppendValue((DateTime?)ts).AppendValue(f.CpuPct)
                    .AppendValue((long?)f.PrivateBytes).AppendValue((long?)f.WorkingSetBytes).EndRow();
            }
        }

        if (_volumes.Count > 0)
        {
            using var a = conn.CreateAppender("disk_space");
            foreach (var (ts, v) in _volumes)
            {
                a.CreateRow().AppendValue(agentId).AppendValue((DateTime?)ts).AppendValue(v.Name).AppendValue(v.Label)
                    .AppendValue(v.FileSystem).AppendValue((long?)v.TotalBytes).AppendValue((long?)v.FreeBytes).EndRow();
            }
        }

        if (_snapshots.Count > 0)
        {
            using var a = conn.CreateAppender("host_snapshots");
            foreach (var s in _snapshots)
            {
                a.CreateRow().AppendValue(agentId).AppendValue((DateTime?)Utc(s.TimestampUtc)).AppendValue(s.MachineName)
                    .AppendValue(s.OsProductName).AppendValue(s.OsVersion).AppendValue((int?)s.OsBuild).AppendValue(s.OsUpdateRevision)
                    .AppendValue(s.OsDisplayVersion).AppendValue(s.CpuModel).AppendValue((int?)s.LogicalProcessors)
                    .AppendValue((long?)s.TotalPhysicalMemoryBytes).AppendValue((DateTime?)Utc(s.LastBootUtc))
                    .AppendValue((long?)s.UptimeSeconds).AppendValue(s.TimeZoneId).AppendValue((int?)s.TimeZoneUtcOffsetMinutes)
                    .AppendValue(s.AgentVersion).EndRow();
            }
        }

        AppendIis(conn);
        AppendSql(conn);
        AppendLogs(conn);

        if (_raw.Count > 0)
        {
            using var a = conn.CreateAppender("raw_batches");
            foreach (var item in _raw)
            {
                a.CreateRow().AppendValue(agentId).AppendValue((long?)item.Cursor).AppendValue(item.Kind)
                    .AppendValue((DateTime?)Utc(item.CreatedUtc)).AppendValue(item.Payload.GetRawText()).EndRow();
            }
        }
    }

    private void AppendIis(DuckDBConnection conn)
    {
        if (_iisRequests.Count > 0)
        {
            using var a = conn.CreateAppender("iis_requests");
            foreach (var r in _iisRequests)
            {
                a.CreateRow().AppendValue(agentId).AppendValue((int?)r.SiteId).AppendValue(r.Method).AppendValue(r.Url)
                    .AppendValue((DateTime?)Utc(r.MinuteUtc)).AppendValue((int?)r.Count).AppendValue((int?)r.Status2xx)
                    .AppendValue((int?)r.Status3xx).AppendValue((int?)r.Status4xx).AppendValue((int?)r.Status5xx)
                    .AppendValue(r.TimeAvgMs).AppendValue(r.TimeP95Ms).AppendValue(r.TimeMaxMs).AppendValue(r.TimeSumMs)
                    .AppendValue(r.BytesSent).AppendValue(r.BytesReceived).EndRow();
            }
        }

        if (_iisClients.Count > 0)
        {
            using var a = conn.CreateAppender("iis_clients");
            foreach (var c in _iisClients)
            {
                a.CreateRow().AppendValue(agentId).AppendValue((int?)c.SiteId).AppendValue(c.Client).AppendValue((DateTime?)Utc(c.MinuteUtc))
                    .AppendValue((int?)c.Count).AppendValue((int?)c.Status4xx).AppendValue((int?)c.Status404).AppendValue((int?)c.Status5xx)
                    .AppendValue(c.TimeSumMs).AppendValue(c.TimeMaxMs).AppendValue(c.BytesSent).AppendValue((int?)c.DistinctUrls)
                    .AppendValue(JsonSerializer.Serialize(c.TopUrls, ContractsJsonContext.Default.IReadOnlyListIisUrlCount))
                    .AppendValue(c.UserAgent).EndRow();
            }
        }

        if (_iisSamples.Count > 0)
        {
            using var a = conn.CreateAppender("iis_samples");
            foreach (var s in _iisSamples)
            {
                a.CreateRow().AppendValue(agentId).AppendValue((DateTime?)Utc(s.TimestampUtc)).AppendValue((int?)s.SiteId).AppendValue(s.Method)
                    .AppendValue(s.UriStem).AppendValue(s.UriQuery).AppendValue(s.Host).AppendValue((int?)s.Status)
                    .AppendValue((int?)s.SubStatus).AppendValue((int?)s.Win32Status).AppendValue(s.TimeTakenMs).AppendValue(s.BytesSent)
                    .AppendValue(s.BytesReceived).AppendValue(s.Client).AppendValue(s.UserName).AppendValue(s.UserAgent)
                    .AppendValue(string.Join(',', s.Reasons)).EndRow();
            }
        }

        if (_iisSites.Count > 0)
        {
            using var a = conn.CreateAppender("iis_sites");
            foreach (var (item, p) in _iisSites)
            {
                a.CreateRow().AppendValue(agentId).AppendValue((DateTime?)Utc(p.TimestampUtc)).AppendValue(item.Payload.GetRawText()).EndRow();
            }
        }
    }

    private static T Read<T>(BatchItem item, JsonTypeInfo<T> type) =>
        item.Payload.Deserialize(type) ?? throw new InvalidDataException("Empty payload.");

    private static DateTime Utc(DateTime value) =>
        value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
