using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SysLense.Agent.Configuration;
using SysLense.Agent.Sql;
using SysLense.Agent.Storage;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Collectors;

/// <summary>
/// SQL Server inventory (SPEC §5.3): configuration snapshot (at start, then daily), SQL Agent job definitions (when
/// changed, at least daily), new job history and new backups since the last run (cursors persisted with the data).
/// The first run backfills 7 days of job history and 30 days of backups.
/// </summary>
internal sealed class SqlInventoryCollector(SqlInstanceRegistry registry, ISqlReader reader, IBatchStore store, IOptions<AgentOptions> options) : Collector
{
    internal const int MaxRowsPerRun = 5000;
    internal static readonly TimeSpan JobHistoryBackfill = TimeSpan.FromDays(7);
    internal static readonly TimeSpan BackupsBackfill = TimeSpan.FromDays(30);

    internal static string JobHistoryCursorKey(string instance) => $"sql.{instance}.jobhistory.cursor";

    internal static string BackupsCursorKey(string instance) => $"sql.{instance}.backups.cursor";

    private readonly Dictionary<string, InstanceState> _instances = new(StringComparer.OrdinalIgnoreCase);

    private SqlCollectorOptions O => options.Value.Collectors.Sql;

    public override string Name => "sql.inventory";

    public override TimeSpan Interval => TimeSpan.FromMinutes(1);

    public override bool Enabled => O.Enabled;

    public override async Task CollectAsync(CollectorContext context, CancellationToken cancellationToken)
    {
        var now = context.NowUtc;
        foreach (var target in registry.Targets(now))
        {
            var probe = await registry.ProbeAsync(target, now, cancellationToken).ConfigureAwait(false);
            if (probe is null)
            {
                continue;
            }

            if (!_instances.TryGetValue(target.Name, out var s))
            {
                _instances[target.Name] = s = new InstanceState();
            }

            var batches = new List<PendingBatch>();
            var state = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                await CollectInstanceAsync(target, probe, s, context, batches, state, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (SqlInstanceRegistry.IsSqlFailure(ex) && !cancellationToken.IsCancellationRequested)
            {
                registry.ReportFailure(target, now, ex);
                context.ReportDegraded($"{target.Name}: {SqlInstanceRegistry.Describe(ex)}");
            }

            // Whatever was read before a failure is kept, with its cursors.
            await store.CommitAsync(batches, state, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task CollectInstanceAsync(SqlInstanceTarget target, SqlProbe probe, InstanceState s, CollectorContext context,
        List<PendingBatch> batches, Dictionary<string, string> state, CancellationToken cancellationToken)
    {
        var now = context.NowUtc;
        var o = O;
        var clock = new ServerClock(target.IsLocal, probe.TzOffsetMinutes);

        if (Due(s.ConfigUtc, now, TimeSpan.FromHours(o.ConfigHours)) || s.ConfigStart != probe.StartTimeUtc)
        {
            var config = await reader.ReadConfigAsync(target, probe, clock, now, cancellationToken).ConfigureAwait(false);
            batches.Add(SqlActivityCollector.Pending(BatchKinds.SqlConfig, now, config, ContractsJsonContext.Default.SqlConfigPayload));
            s.ConfigUtc = now;
            s.ConfigStart = probe.StartTimeUtc;
        }

        if (!probe.MsdbJobs)
        {
            ReportOnce(context, s, "jobs", $"{target.Name}: no SELECT permission on the msdb job tables; SQL Agent jobs are skipped.");
        }
        else if (Due(s.JobsUtc, now, TimeSpan.FromMinutes(o.JobsMinutes)))
        {
            var jobs = await reader.ReadJobsAsync(target, clock, now, cancellationToken).ConfigureAwait(false);
            var signature = JsonSerializer.Serialize(jobs with { TimestampUtc = default, OldestHistoryUtc = null, HistoryRows = 0 },
                ContractsJsonContext.Default.SqlJobsPayload);
            if (signature != s.JobsSignature || Due(s.JobsSentUtc, now, TimeSpan.FromHours(o.ConfigHours)))
            {
                batches.Add(SqlActivityCollector.Pending(BatchKinds.SqlJobs, now, jobs, ContractsJsonContext.Default.SqlJobsPayload));
                s.JobsSignature = signature;
                s.JobsSentUtc = now;
            }

            var since = await CursorAsync(JobHistoryCursorKey(target.Name), cancellationToken).ConfigureAwait(false);
            var runs = await reader.ReadJobHistoryAsync(target, clock, since, ServerLocal(now - JobHistoryBackfill, probe), MaxRowsPerRun,
                cancellationToken).ConfigureAwait(false);
            if (runs.Count > 0)
            {
                batches.Add(SqlActivityCollector.Pending(BatchKinds.SqlJobHistory, now, new SqlJobHistoryPayload(target.Name, runs),
                    ContractsJsonContext.Default.SqlJobHistoryPayload));
                state[JobHistoryCursorKey(target.Name)] = runs.Max(r => r.HistoryId).ToString(CultureInfo.InvariantCulture);
            }

            s.JobsUtc = now;
        }

        if (!probe.MsdbBackups)
        {
            ReportOnce(context, s, "backups", $"{target.Name}: no SELECT permission on msdb.dbo.backupset; backups are skipped.");
        }
        else if (Due(s.BackupsUtc, now, TimeSpan.FromMinutes(o.BackupsMinutes)))
        {
            var since = await CursorAsync(BackupsCursorKey(target.Name), cancellationToken).ConfigureAwait(false);
            var backups = await reader.ReadBackupsAsync(target, clock, probe.TzOffsetMinutes, since, ServerLocal(now - BackupsBackfill, probe),
                MaxRowsPerRun, cancellationToken).ConfigureAwait(false);
            if (backups.Count > 0)
            {
                batches.Add(SqlActivityCollector.Pending(BatchKinds.SqlBackups, now, new SqlBackupsPayload(target.Name, backups),
                    ContractsJsonContext.Default.SqlBackupsPayload));
                state[BackupsCursorKey(target.Name)] = backups.Max(b => b.BackupSetId).ToString(CultureInfo.InvariantCulture);
            }

            s.BackupsUtc = now;
        }

        if (Due(s.CommandLogUtc, now, TimeSpan.FromMinutes(o.BackupsMinutes)))
        {
            var databases = o.CommandLogDatabases.Count > 0 ? (IEnumerable<string>)o.CommandLogDatabases : SqlCollectorOptions.DefaultCommandLogDatabases;
            foreach (var database in databases.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var key = CommandLogCursorKey(target.Name, database);
                var since = await CursorAsync(key, cancellationToken).ConfigureAwait(false);
                var read = await reader.ReadCommandLogAsync(target, clock, database, since, ServerLocal(now - BackupsBackfill, probe), MaxRowsPerRun,
                    cancellationToken).ConfigureAwait(false);
                if (read.Access == CommandLogAccess.NoPermission)
                {
                    ReportOnce(context, s, "commandlog:" + database,
                        $"{target.Name}: dbo.CommandLog in [{database}] cannot be read; index maintenance history comes from job history only. Re-run the sql-setup script.");
                }
                else if (read.Commands.Count > 0)
                {
                    batches.Add(SqlActivityCollector.Pending(BatchKinds.SqlCommandLog, now, new SqlCommandLogPayload(target.Name, database, read.Commands),
                        ContractsJsonContext.Default.SqlCommandLogPayload));
                    state[key] = read.Commands.Max(c => c.Id).ToString(CultureInfo.InvariantCulture);
                }
            }

            s.CommandLogUtc = now;
        }
    }

    internal static string CommandLogCursorKey(string instance, string database) => $"sql.{instance}.commandlog.{database}.cursor";

    private async Task<long> CursorAsync(string key, CancellationToken cancellationToken)
    {
        var saved = await store.GetStateAsync(key, cancellationToken).ConfigureAwait(false);
        return long.TryParse(saved, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    private static DateTime ServerLocal(DateTime utc, SqlProbe probe) => utc.AddMinutes(probe.TzOffsetMinutes);

    private static void ReportOnce(CollectorContext context, InstanceState s, string what, string message)
    {
        if (s.Reported.Add(what))
        {
            context.ReportDegraded(message);
        }
    }

    private static bool Due(DateTime? last, DateTime now, TimeSpan interval) => last is null || now - last.Value >= interval - TimeSpan.FromSeconds(1);

    private sealed class InstanceState
    {
        public DateTime? ConfigUtc { get; set; }
        public DateTime ConfigStart { get; set; }
        public DateTime? JobsUtc { get; set; }
        public DateTime? JobsSentUtc { get; set; }
        public string? JobsSignature { get; set; }
        public DateTime? BackupsUtc { get; set; }
        public DateTime? CommandLogUtc { get; set; }
        public HashSet<string> Reported { get; } = new(StringComparer.Ordinal);
    }
}
