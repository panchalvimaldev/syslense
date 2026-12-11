using DuckDB.NET.Data;
using SysLense.Contracts;
using SysLense.Contracts.Api;
using SysLense.Contracts.Payloads;

namespace SysLense.Server.Storage;

/// <summary>SQL Server batches (Phase 4): event-like kinds get their own tables, snapshots are kept as JSON.</summary>
internal sealed partial class IngestRows
{
    /// <summary>Kinds stored whole in <c>sql_snapshots</c> (read back as their contract payloads).</summary>
    internal static readonly IReadOnlySet<string> SqlSnapshotKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        BatchKinds.SqlStatus, BatchKinds.SqlMemory, BatchKinds.SqlConfig, BatchKinds.SqlJobs, BatchKinds.SqlIndexes, BatchKinds.SqlFragmentation,
    };

    private readonly List<SqlWaitsPayload> _sqlWaits = [];
    private readonly List<(string Instance, SqlRequestSample R)> _sqlRequests = [];
    private readonly List<SqlQueriesPayload> _sqlQueries = [];
    private readonly List<(string Instance, SqlJobRun R)> _sqlJobRuns = [];
    private readonly List<(string Instance, SqlBackup B)> _sqlBackups = [];
    private readonly List<(string Instance, SqlErrorLogEntry E)> _sqlErrorLog = [];
    private readonly List<(string Kind, string Instance, string? Database, DateTime Ts, string Json)> _sqlSnapshots = [];
    private readonly List<(string Instance, string SourceDb, SqlMaintenanceCommand C)> _sqlCommandLog = [];

    private bool TryAddSql(BatchItem item)
    {
        switch (item.Kind)
        {
            case BatchKinds.SqlWaits:
                _sqlWaits.Add(Read(item, ContractsJsonContext.Default.SqlWaitsPayload));
                return true;
            case BatchKinds.SqlRequests:
                var r = Read(item, ContractsJsonContext.Default.SqlRequestsPayload);
                _sqlRequests.AddRange(r.Requests.Select(x => (r.Instance, x)));
                return true;
            case BatchKinds.SqlQueries:
                _sqlQueries.Add(Read(item, ContractsJsonContext.Default.SqlQueriesPayload));
                return true;
            case BatchKinds.SqlJobHistory:
                var h = Read(item, ContractsJsonContext.Default.SqlJobHistoryPayload);
                _sqlJobRuns.AddRange(h.Runs.Select(x => (h.Instance, x)));
                return true;
            case BatchKinds.SqlBackups:
                var b = Read(item, ContractsJsonContext.Default.SqlBackupsPayload);
                _sqlBackups.AddRange(b.Backups.Select(x => (b.Instance, x)));
                return true;
            case BatchKinds.SqlErrorLog:
                var e = Read(item, ContractsJsonContext.Default.SqlErrorLogPayload);
                _sqlErrorLog.AddRange(e.Entries.Select(x => (e.Instance, x)));
                return true;
            case BatchKinds.SqlCommandLog:
                var cl = Read(item, ContractsJsonContext.Default.SqlCommandLogPayload);
                _sqlCommandLog.AddRange(cl.Commands.Select(x => (cl.Instance, cl.Database, x)));
                return true;
            case BatchKinds.SqlStatus:
                Snapshot(item, "", null, Read(item, ContractsJsonContext.Default.SqlStatusPayload).TimestampUtc);
                return true;
            case BatchKinds.SqlMemory:
                var m = Read(item, ContractsJsonContext.Default.SqlMemoryPayload);
                Snapshot(item, m.Instance, null, m.TimestampUtc);
                return true;
            case BatchKinds.SqlConfig:
                var c = Read(item, ContractsJsonContext.Default.SqlConfigPayload);
                Snapshot(item, c.Instance, null, c.TimestampUtc);
                return true;
            case BatchKinds.SqlJobs:
                var j = Read(item, ContractsJsonContext.Default.SqlJobsPayload);
                Snapshot(item, j.Instance, null, j.TimestampUtc);
                return true;
            case BatchKinds.SqlIndexes:
                var i = Read(item, ContractsJsonContext.Default.SqlIndexesPayload);
                Snapshot(item, i.Instance, i.Database, i.TimestampUtc);
                return true;
            case BatchKinds.SqlFragmentation:
                var f = Read(item, ContractsJsonContext.Default.SqlFragmentationPayload);
                Snapshot(item, f.Instance, f.Database, f.TimestampUtc);
                return true;
            default:
                return false;
        }
    }

    private void Snapshot(BatchItem item, string instance, string? database, DateTime ts) =>
        _sqlSnapshots.Add((item.Kind, instance, database, Utc(ts), item.Payload.GetRawText()));

    private void AppendSql(DuckDBConnection conn)
    {
        if (_sqlWaits.Count > 0)
        {
            using var a = conn.CreateAppender("sql_waits");
            foreach (var p in _sqlWaits)
            {
                foreach (var w in p.Waits)
                {
                    a.CreateRow().AppendValue(agentId).AppendValue(p.Instance).AppendValue((DateTime?)Utc(p.FromUtc)).AppendValue((DateTime?)Utc(p.ToUtc))
                        .AppendValue(w.WaitType).AppendValue((long?)w.WaitMs).AppendValue((long?)w.SignalMs).AppendValue((long?)w.Tasks).EndRow();
                }
            }
        }

        if (_sqlRequests.Count > 0)
        {
            using var a = conn.CreateAppender("sql_requests");
            foreach (var (instance, r) in _sqlRequests)
            {
                a.CreateRow().AppendValue(agentId).AppendValue(instance).AppendValue((DateTime?)Utc(r.TimestampUtc)).AppendValue((int?)r.SessionId)
                    .AppendValue(r.Database).AppendValue(r.Status).AppendValue(r.Command).AppendValue(r.WaitType).AppendValue((long?)r.WaitMs)
                    .AppendValue(r.BlockingSessionId).AppendValue((bool?)r.IsHeadBlocker).AppendValue((long?)r.CpuMs).AppendValue((long?)r.ElapsedMs)
                    .AppendValue((long?)r.LogicalReads).AppendValue((long?)r.Writes).AppendValue(r.Dop).AppendValue(r.GrantedMemoryKb)
                    .AppendValue(r.QueryHash).AppendValue(r.TextHash).AppendValue(r.StatementText).AppendValue(r.ObjectName).AppendValue(r.HostName)
                    .AppendValue(r.ProgramName).AppendValue(r.LoginName).AppendValue(r.OpenTransactions).EndRow();
            }
        }

        if (_sqlQueries.Count > 0)
        {
            using var a = conn.CreateAppender("sql_queries");
            foreach (var p in _sqlQueries)
            {
                foreach (var q in p.Queries)
                {
                    a.CreateRow().AppendValue(agentId).AppendValue(p.Instance).AppendValue((DateTime?)Utc(p.FromUtc)).AppendValue((DateTime?)Utc(p.ToUtc))
                        .AppendValue(p.Source).AppendValue(q.Database).AppendValue(q.QueryHash).AppendValue(q.PlanHash).AppendValue(q.QueryId)
                        .AppendValue(q.Text).AppendValue(q.ObjectName).AppendValue((long?)q.Executions).AppendValue((double?)q.CpuMs)
                        .AppendValue((double?)q.DurationMs).AppendValue((double?)q.MaxDurationMs).AppendValue((long?)q.LogicalReads)
                        .AppendValue((long?)q.PhysicalReads).AppendValue((long?)q.LogicalWrites).EndRow();
                }
            }
        }

        if (_sqlJobRuns.Count > 0)
        {
            using var a = conn.CreateAppender("sql_job_runs");
            foreach (var (instance, r) in _sqlJobRuns)
            {
                a.CreateRow().AppendValue(agentId).AppendValue(instance).AppendValue((long?)r.HistoryId).AppendValue(r.JobId).AppendValue(r.JobName)
                    .AppendValue((int?)r.StepId).AppendValue(r.StepName).AppendValue((DateTime?)Utc(r.StartUtc)).AppendValue((long?)r.DurationSeconds)
                    .AppendValue(r.Status).AppendValue(r.SqlMessageId).AppendValue(r.SqlSeverity).AppendValue(r.Message).EndRow();
            }
        }

        if (_sqlBackups.Count > 0)
        {
            using var a = conn.CreateAppender("sql_backups");
            foreach (var (instance, b) in _sqlBackups)
            {
                a.CreateRow().AppendValue(agentId).AppendValue(instance).AppendValue((long?)b.BackupSetId).AppendValue(b.Database).AppendValue(b.Type)
                    .AppendValue((DateTime?)Utc(b.StartUtc)).AppendValue((DateTime?)Utc(b.FinishUtc)).AppendValue((long?)b.SizeBytes)
                    .AppendValue(b.CompressedBytes).AppendValue((bool?)b.IsCopyOnly).AppendValue((bool?)b.IsSnapshot).AppendValue(b.DeviceType)
                    .AppendValue(b.RecoveryModel).EndRow();
            }
        }

        if (_sqlErrorLog.Count > 0)
        {
            using var a = conn.CreateAppender("sql_errorlog");
            foreach (var (instance, e) in _sqlErrorLog)
            {
                a.CreateRow().AppendValue(agentId).AppendValue(instance).AppendValue((DateTime?)Utc(e.TimestampUtc)).AppendValue(e.Source)
                    .AppendValue(e.Category).AppendValue(e.ErrorNumber).AppendValue(e.Severity).AppendValue(e.Text).EndRow();
            }
        }

        if (_sqlCommandLog.Count > 0)
        {
            using var a = conn.CreateAppender("sql_commandlog");
            foreach (var (instance, sourceDb, c) in _sqlCommandLog)
            {
                a.CreateRow().AppendValue(agentId).AppendValue(instance).AppendValue(sourceDb).AppendValue((long?)c.Id).AppendValue(c.DatabaseName)
                    .AppendValue(c.SchemaName).AppendValue(c.ObjectName).AppendValue(c.IndexName).AppendValue(c.CommandType).AppendValue(c.Operation)
                    .AppendValue((DateTime?)Utc(c.StartUtc)).AppendValue(c.EndUtc is { } e ? Utc(e) : (DateTime?)null).AppendValue(c.ErrorNumber)
                    .AppendValue(c.ErrorMessage).AppendValue(c.PageCount).AppendValue(c.FragmentationPct).EndRow();
            }
        }

        if (_sqlSnapshots.Count > 0)
        {
            using var a = conn.CreateAppender("sql_snapshots");
            foreach (var (kind, instance, database, ts, json) in _sqlSnapshots)
            {
                a.CreateRow().AppendValue(agentId).AppendValue(kind).AppendValue(instance).AppendValue(database ?? string.Empty)
                    .AppendValue((DateTime?)ts).AppendValue(json).EndRow();
            }
        }
    }
}
