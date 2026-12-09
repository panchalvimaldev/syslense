using System.Globalization;
using Microsoft.Extensions.Options;
using SysLense.Agent.Configuration;
using SysLense.Agent.Sql;
using SysLense.Agent.Storage;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Collectors;

/// <summary>
/// SQL Server indexes (SPEC §5.3), off-peak only: daily usage, sizes, definitions and missing-index suggestions per
/// database; weekly fragmentation (LIMITED mode, indexes above a page threshold) and heap forwarded records (DETAILED
/// up to a size cap, else SAMPLED). Progress is committed per database, so a restart resumes where it stopped.
/// </summary>
internal sealed class SqlIndexCollector(SqlInstanceRegistry registry, ISqlReader reader, IBatchStore store, IOptions<AgentOptions> options,
    TimeProvider time) : Collector
{
    internal static string ProgressKey(string instance, string task) => $"sql.{instance}.{task}.progress";

    private SqlCollectorOptions O => options.Value.Collectors.Sql;

    public override string Name => "sql.indexes";

    public override TimeSpan Interval => TimeSpan.FromMinutes(5);

    public override bool Enabled => O.Enabled;

    /// <summary>True when <paramref name="localHour"/> is inside [start, end), allowing windows that wrap past midnight.</summary>
    internal static bool InWindow(int localHour, int start, int end) =>
        start == end || (start < end ? localHour >= start && localHour < end : localHour >= start || localHour < end);

    public override async Task CollectAsync(CollectorContext context, CancellationToken cancellationToken)
    {
        var o = O;
        var local = TimeZoneInfo.ConvertTimeFromUtc(context.NowUtc, time.LocalTimeZone);
        if (!InWindow(local.Hour, o.OffPeakStartHour, o.OffPeakEndHour))
        {
            return;
        }

        var today = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        foreach (var target in registry.Targets(context.NowUtc))
        {
            var probe = await registry.ProbeAsync(target, context.NowUtc, cancellationToken).ConfigureAwait(false);
            if (probe is null)
            {
                continue;
            }

            try
            {
                await RunAsync(target, probe, "indexes", today, context, cancellationToken).ConfigureAwait(false);
                if (local.DayOfWeek == o.FragmentationDay)
                {
                    await RunAsync(target, probe, "fragmentation", today, context, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (SqlInstanceRegistry.IsSqlFailure(ex) && !cancellationToken.IsCancellationRequested)
            {
                registry.ReportFailure(target, context.NowUtc, ex);
                context.ReportDegraded($"{target.Name}: {SqlInstanceRegistry.Describe(ex)}");
            }
        }
    }

    /// <summary>Runs one task for every remaining database of the day; each database is committed with the progress.</summary>
    internal async Task RunAsync(SqlInstanceTarget target, SqlProbe probe, string task, string day, CollectorContext context,
        CancellationToken cancellationToken)
    {
        var o = O;
        var key = ProgressKey(target.Name, task);
        var done = Progress.Parse(await store.GetStateAsync(key, cancellationToken).ConfigureAwait(false), day);
        if (done.Complete)
        {
            return;
        }

        var clock = new ServerClock(target.IsLocal, probe.TzOffsetMinutes);
        var databases = probe.Databases
            .Where(d => SqlMapping.IncludeDatabase(d, target.Options.IncludeDatabases, target.Options.ExcludeDatabases, o.IncludeSystemDatabases)
                && d.Name != "tempdb")
            .ToList();
        foreach (var db in databases.Where(d => !done.Databases.Contains(d.Name)))
        {
            var batches = new List<PendingBatch>();
            try
            {
                if (task == "indexes")
                {
                    var payload = await reader.ReadIndexesAsync(target, clock, db.Name, probe.StartTimeUtc, context.NowUtc, cancellationToken).ConfigureAwait(false);
                    batches.Add(SqlActivityCollector.Pending(BatchKinds.SqlIndexes, context.NowUtc, payload, ContractsJsonContext.Default.SqlIndexesPayload));
                }
                else
                {
                    var rows = await reader.ReadFragmentationAsync(target, db.Name, o.FragmentationMinPages, o.HeapDetailedMaxPages, cancellationToken)
                        .ConfigureAwait(false);
                    batches.Add(SqlActivityCollector.Pending(BatchKinds.SqlFragmentation, context.NowUtc,
                        new SqlFragmentationPayload(target.Name, db.Name, context.NowUtc, rows), ContractsJsonContext.Default.SqlFragmentationPayload));
                }
            }
            catch (Microsoft.Data.SqlClient.SqlException ex) when (!cancellationToken.IsCancellationRequested)
            {
                // One unreadable database (offline meanwhile, no user, lock timeout) must not block the others today.
                context.ReportDegraded($"{target.Name}/{db.Name}: {task} skipped ({SqlInstanceRegistry.Describe(ex)}).");
            }

            done.Databases.Add(db.Name);
            var state = new Dictionary<string, string>(StringComparer.Ordinal) { [key] = done.Format(false) };
            await store.CommitAsync(batches, state, cancellationToken).ConfigureAwait(false);
        }

        await store.CommitAsync([], new Dictionary<string, string>(StringComparer.Ordinal) { [key] = done.Format(true) }, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>"day|complete|db1|db2…": databases already handled on that day.</summary>
    internal sealed class Progress(string day, bool complete, HashSet<string> databases)
    {
        public bool Complete { get; } = complete;

        public HashSet<string> Databases { get; } = databases;

        public static Progress Parse(string? value, string day)
        {
            var parts = value?.Split('|') ?? [];
            return parts.Length >= 2 && parts[0] == day
                ? new Progress(day, parts[1] == "1", parts.Skip(2).ToHashSet(StringComparer.Ordinal))
                : new Progress(day, false, new HashSet<string>(StringComparer.Ordinal));
        }

        public string Format(bool complete) => string.Join('|', [day, complete ? "1" : "0", .. Databases]);
    }
}
