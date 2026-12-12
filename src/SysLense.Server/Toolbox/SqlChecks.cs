using System.Globalization;
using SysLense.Contracts;
using SysLense.Contracts.Payloads;
using SysLense.Core.Formatting;
using SysLense.Core.Sql;
using SysLense.Core.Timeline;
using SysLense.Core.Toolbox;
using SysLense.Server.Storage;

namespace SysLense.Server.Toolbox;

/// <summary>Shared SQL Server helpers: every SQL check reports per instance.</summary>
internal abstract class SqlCheck(ToolboxContext context) : StoreCheck(context)
{
    protected const int TextLimit = 400;

    protected static readonly CheckParameter DatabaseParameter = new("database", CheckParameterKind.Database, false, "Database name; default all databases.");

    protected const string NoSql = "No SQL Server data has been collected (no instance configured, or the Agent cannot connect).";

    protected static string? Clip(string? text) => text is null || text.Length <= TextLimit ? text : text[..TextLimit] + "…";

    protected static bool Matches(string? filter, string value) =>
        string.IsNullOrWhiteSpace(filter) || string.Equals(filter.Trim(), value, StringComparison.OrdinalIgnoreCase);

    protected Task<IReadOnlyList<T>> PerDatabaseAsync<T>(string kind, string instance, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type,
        CancellationToken ct)
        where T : class =>
        Context.Store.GetLatestSqlSnapshotsPerDatabaseAsync(Context.AgentId, kind, instance, type, ct);
}

/// <summary><c>sql_memory</c>: memory settings and use, page life now, and who else uses RAM.</summary>
internal sealed class SqlMemoryCheck(ToolboxContext context) : SqlCheck(context)
{
    public override string Name => "sql_memory";

    public override string Description => "Max/min server memory, total RAM, memory held vs target, page life now, and other processes using RAM.";

    public override IReadOnlyList<CheckParameter> Parameters => [];

    public override async Task<CheckResult> RunAsync(CheckRequest request, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        var instances = await Context.SqlInstancesAsync(ct).ConfigureAwait(false);
        if (instances.Count == 0)
        {
            return Unavailable(NoSql);
        }

        var host = await Context.HostAsync(ct).ConfigureAwait(false);
        var notes = new List<string>();
        var list = new List<object>();
        var parts = new List<string>();
        foreach (var instance in instances)
        {
            var c = await Context.SqlConfigAsync(instance, ct).ConfigureAwait(false);
            var m = await Context.Store.GetLatestSqlSnapshotAsync(Context.AgentId, BatchKinds.SqlMemory, instance, null,
                ContractsJsonContext.Default.SqlMemoryPayload, ct).ConfigureAwait(false);
            var ple = (await Context.Store.ReadAsync("""
                SELECT arg_max(avg, minute_utc), MAX(minute_utc) FROM metrics WHERE agent_id = $id AND metric = $m AND instance = $inst;
                """, r => (Value: r.Double(0), AtUtc: r.NUtc(1)), ct, ("id", Context.AgentId), ("m", MetricNames.SqlPageLifeExpectancyS), ("inst", instance))
                .ConfigureAwait(false))[0];
            var max = c is null ? null : SqlConfigReview.Setting(c, "max server memory (MB)");
            var min = c is null ? null : SqlConfigReview.Setting(c, "min server memory (MB)");
            var ramMb = m?.TotalPhysicalMemoryKb / 1024 ?? c?.PhysicalMemoryKb / 1024 ?? host?.TotalPhysicalMemoryBytes / (1L << 20);
            if (max == SqlConfigReview.MaxServerMemoryNotSet)
            {
                notes.Add($"{instance}: max server memory is not set, so SQL Server may take nearly all RAM and squeeze the OS and other processes.");
            }

            list.Add(new
            {
                Instance = instance, MaxServerMemoryMb = max, MaxServerMemorySet = max is not null && max != SqlConfigReview.MaxServerMemoryNotSet,
                MinServerMemoryMb = min, RamMb = ramMb, HeldMb = m?.TotalServerMemoryKb / 1024, TargetMb = m?.TargetServerMemoryKb / 1024,
                m?.LockedPagesKb, m?.SystemMemoryState, AvailableRamMb = m?.AvailablePhysicalMemoryKb / 1024, m?.ProcessPhysicalMemoryLow,
                TopClerks = m?.TopClerks.Take(5).ToList(), PageLifeNowS = ple.Value, PageLifeAtUtc = ple.AtUtc, SnapshotUtc = m?.TimestampUtc,
            });
            if (m is not null)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{instance} holds {Units.Bytes(m.TotalServerMemoryKb * 1024.0)} of target {Units.Bytes(m.TargetServerMemoryKb * 1024.0)}")
                    + (max is { } x && x != SqlConfigReview.MaxServerMemoryNotSet ? string.Create(CultureInfo.InvariantCulture, $" (max {x} MB)") : " (max not set)"));
            }
        }

        var others = await Context.Store.ReadAsync("""
            SELECT name, app_pool, private_bytes, working_set_bytes, ts_utc FROM process_samples
            WHERE agent_id = $id AND list = 'mem' AND ts_utc = (SELECT MAX(ts_utc) FROM process_samples WHERE agent_id = $id AND list = 'mem')
              AND lower(name) <> 'sqlservr'
            ORDER BY private_bytes DESC LIMIT 10;
            """, r => new { Name = r.GetString(0), AppPool = r.Str(1), PrivateBytes = r.GetInt64(2), WorkingSetBytes = r.GetInt64(3), AtUtc = r.Utc(4) }, ct,
            ("id", Context.AgentId)).ConfigureAwait(false);

        var summary = parts.Count > 0 ? string.Join("; ", parts) + "." : "SQL Server memory has not been sampled yet.";
        return Ok(summary, new { RamBytes = host?.TotalPhysicalMemoryBytes, Instances = list, OtherProcesses = others }, notes);
    }
}

/// <summary><c>sql_top_queries(from,to,by)</c>: the heaviest queries from Query Store or the plan cache.</summary>
internal sealed class SqlTopQueriesCheck(ToolboxContext context) : SqlCheck(context)
{
    private static readonly string[] s_orders = ["cpu", "duration", "reads", "executions"];

    public override string Name => "sql_top_queries";

    public override string Description => "Top queries by CPU, duration, reads or executions (Query Store where enabled, else the plan cache).";

    public override IReadOnlyList<CheckParameter> Parameters =>
        [CheckParameters.Window, new("by", CheckParameterKind.OrderBy, false, "Order by; default cpu.", s_orders), CheckParameters.Top];

    public override async Task<CheckResult> RunAsync(CheckRequest request, CancellationToken cancellationToken)
    {
        var by = (request.By ?? "cpu").Trim().ToLowerInvariant();
        var order = by switch
        {
            "cpu" => SqlQueryOrder.Cpu,
            "duration" => SqlQueryOrder.Duration,
            "reads" => SqlQueryOrder.Reads,
            "executions" => SqlQueryOrder.Executions,
            _ => throw new ArgumentException($"Order by one of: {string.Join(", ", s_orders)}.", nameof(request)),
        };
        var (range, notes) = Context.Window(request);
        var top = CheckLimits.Top(request);
        var instances = await Context.SqlInstancesAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<object>();
        var count = 0;
        foreach (var instance in instances)
        {
            var queries = await Context.Store.GetSqlTopQueriesAsync(Context.AgentId, instance, range, order, top, cancellationToken).ConfigureAwait(false);
            count += queries.Count;
            list.Add(new
            {
                Instance = instance,
                Queries = queries.Select(q => new
                {
                    q.Source, q.Database, q.QueryHash, q.ObjectName, Text = Clip(q.Text), q.Executions, CpuMs = Math.Round(q.CpuMs), DurationMs = Math.Round(q.DurationMs),
                    AvgDurationMs = Math.Round(q.AvgDurationMs, 1), MaxDurationMs = Math.Round(q.MaxDurationMs), q.LogicalReads, q.PhysicalReads,
                }).ToList(),
            });
        }

        if (count == 0)
        {
            return Unavailable(instances.Count == 0 ? NoSql : $"No query statistics were collected {Describe(range)}.");
        }

        return Ok(string.Create(CultureInfo.InvariantCulture, $"Top {top} queries by {by} {Describe(range)}, per instance."), new { Window = range, By = by, Instances = list },
            [.. notes, "Query Store and plan cache rows are listed separately; they can describe the same query."]);
    }
}

/// <summary><c>sql_running_samples(from,to)</c>: what was running or blocked when the collector looked.</summary>
internal sealed class SqlRunningSamplesCheck(ToolboxContext context) : SqlCheck(context)
{
    public override string Name => "sql_running_samples";

    public override string Description => "What ran or was blocked in a window, from the collector's samples of running requests (500 ms and longer).";

    public override IReadOnlyList<CheckParameter> Parameters => [CheckParameters.Window, CheckParameters.Top];

    public override async Task<CheckResult> RunAsync(CheckRequest request, CancellationToken cancellationToken)
    {
        var (range, notes) = Context.Window(request);
        var top = CheckLimits.Top(request);
        var ct = cancellationToken;
        var instances = await Context.SqlInstancesAsync(ct).ConfigureAwait(false);
        var list = new List<object>();
        long samples = 0, blocked = 0;
        foreach (var instance in instances)
        {
            var totals = (await Context.Store.ReadAsync("""
                SELECT COUNT(*)::BIGINT, COUNT(*) FILTER (WHERE blocking_session_id IS NOT NULL)::BIGINT, COUNT(DISTINCT ts_utc)::BIGINT, MAX(elapsed_ms)
                FROM sql_requests WHERE agent_id = $id AND instance = $inst AND ts_utc >= $from AND ts_utc < $to;
                """, r => (Samples: r.GetInt64(0), Blocked: r.GetInt64(1), Moments: r.GetInt64(2), MaxElapsedMs: r.Long(3)), ct,
                ("id", Context.AgentId), ("inst", instance), ("from", range.FromUtc), ("to", range.ToUtc)).ConfigureAwait(false))[0];
            if (totals.Samples == 0)
            {
                continue;
            }

            samples += totals.Samples;
            blocked += totals.Blocked;
            var longest = await Context.Store.GetSqlRequestsAsync(Context.AgentId, instance, range, blocking: false, top, ct).ConfigureAwait(false);
            var blocking = await Context.Store.GetSqlRequestsAsync(Context.AgentId, instance, range, blocking: true, top, ct).ConfigureAwait(false);
            var waits = await Context.Store.ReadAsync("""
                SELECT wait_type, COUNT(*)::BIGINT AS n, MAX(wait_ms) FROM sql_requests
                WHERE agent_id = $id AND instance = $inst AND ts_utc >= $from AND ts_utc < $to AND wait_type IS NOT NULL
                GROUP BY wait_type ORDER BY n DESC LIMIT $n;
                """, r => new { WaitType = r.GetString(0), Samples = r.GetInt64(1), MaxWaitMs = r.Long(2) }, ct,
                ("id", Context.AgentId), ("inst", instance), ("from", range.FromUtc), ("to", range.ToUtc), ("n", (long)top)).ConfigureAwait(false);
            list.Add(new
            {
                Instance = instance, totals.Samples, totals.Blocked, totals.Moments, totals.MaxElapsedMs, TopWaits = waits,
                Longest = longest.Select(r => Row(r.Sample)).ToList(), Blocking = blocking.Select(r => Row(r.Sample)).ToList(),
            });
        }

        if (samples == 0)
        {
            return Unavailable(instances.Count == 0 ? NoSql : $"No running requests of 500 ms or longer were sampled {Describe(range)}.");
        }

        var summary = string.Create(CultureInfo.InvariantCulture, $"{Units.Count(samples)} running-request samples {Describe(range)}, {Units.Count(blocked)} of them blocked.");
        return Ok(summary, new { Window = range, Instances = list }, notes);
    }

    private static object Row(SqlRequestSample s) => new
    {
        s.TimestampUtc, s.SessionId, s.Database, s.Status, s.Command, s.WaitType, s.WaitMs, s.BlockingSessionId, s.IsHeadBlocker, s.CpuMs, s.ElapsedMs,
        s.LogicalReads, s.Writes, s.ObjectName, Statement = Clip(s.StatementText), s.HostName, s.ProgramName, s.LoginName, s.OpenTransactions,
    };
}

/// <summary><c>sql_jobs(from,to)</c>: SQL Agent jobs, their runs, failures and overlaps.</summary>
internal sealed class SqlJobsCheck(ToolboxContext context) : SqlCheck(context)
{
    public override string Name => "sql_jobs";

    public override string Description =>
        "SQL Agent jobs: schedules, runs and durations, failures (including steps that succeeded but logged an error), overlapping runs, and how far history goes back.";

    public override IReadOnlyList<CheckParameter> Parameters => [CheckParameters.Window, CheckParameters.Top];

    public override async Task<CheckResult> RunAsync(CheckRequest request, CancellationToken cancellationToken)
    {
        var (range, windowNotes) = Context.Window(request);
        var top = CheckLimits.Top(request);
        var ct = cancellationToken;
        var notes = windowNotes.ToList();
        var list = new List<object>();
        int runs = 0, failures = 0, jobs = 0;
        var instances = await Context.SqlInstancesAsync(ct).ConfigureAwait(false);
        foreach (var instance in instances)
        {
            var p = new (string, object?)[] { ("id", Context.AgentId), ("inst", instance), ("from", range.FromUtc), ("to", range.ToUtc) };
            var catalog = await Context.Store.GetLatestSqlSnapshotAsync(Context.AgentId, BatchKinds.SqlJobs, instance, null,
                ContractsJsonContext.Default.SqlJobsPayload, ct).ConfigureAwait(false);
            var outcomes = await Context.Store.ReadAsync("""
                SELECT job_name, start_utc, duration_s, status FROM sql_job_runs
                WHERE agent_id = $id AND instance = $inst AND step_id = 0 AND start_utc >= $from AND start_utc < $to ORDER BY start_utc;
                """, r => (Job: r.GetString(0), Start: r.Utc(1), Seconds: r.GetInt64(2), Status: r.GetString(3)), ct, p).ConfigureAwait(false);
            var failed = await Context.Store.ReadAsync("""
                SELECT job_name, step_id, step_name, start_utc, duration_s, status, message FROM sql_job_runs
                WHERE agent_id = $id AND instance = $inst AND start_utc >= $from AND start_utc < $to AND status NOT IN ('Succeeded', 'In progress')
                ORDER BY start_utc DESC LIMIT $n;
                """, r => new { Job = r.GetString(0), StepId = r.GetInt32(1), Step = r.GetString(2), StartUtc = r.Utc(3), Seconds = r.GetInt64(4),
                    Status = r.GetString(5), Message = Clip(r.Str(6)) }, ct, [.. p, ("n", (long)top)]).ConfigureAwait(false);
            var quietErrors = await Context.Store.ReadAsync("""
                SELECT job_name, step_id, step_name, start_utc, message FROM sql_job_runs
                WHERE agent_id = $id AND instance = $inst AND start_utc >= $from AND start_utc < $to AND step_id > 0 AND status = 'Succeeded'
                  AND (COALESCE(severity, 0) >= 11 OR message ILIKE '%error%' OR message ILIKE '%failed%')
                ORDER BY start_utc DESC LIMIT $n;
                """, r => new { Job = r.GetString(0), StepId = r.GetInt32(1), Step = r.GetString(2), StartUtc = r.Utc(3), Message = Clip(r.Str(4)) }, ct,
                [.. p, ("n", (long)top)]).ConfigureAwait(false);
            if (catalog is null && outcomes.Count == 0 && failed.Count == 0)
            {
                continue;
            }

            var perJob = outcomes.GroupBy(o => o.Job, StringComparer.Ordinal).Select(g => new
            {
                Job = g.Key, Runs = g.Count(), Failures = g.Count(o => o.Status != "Succeeded"), AvgSeconds = Math.Round(g.Average(o => o.Seconds), 1),
                MaxSeconds = g.Max(o => o.Seconds), LastStartUtc = g.Max(o => o.Start), LastStatus = g.MaxBy(o => o.Start).Status,
            }).OrderByDescending(j => j.Failures).ThenByDescending(j => j.MaxSeconds).Take(CheckLimits.MaxTop).ToList();
            var overlaps = Overlaps.Find(outcomes.Select(o => new TimedRun(o.Job, o.Start, o.Start.AddSeconds(o.Seconds))), TimeSpan.FromMinutes(1), top);

            if (catalog?.OldestHistoryUtc is { } oldest && oldest > range.FromUtc)
            {
                notes.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{instance}: job history in msdb only goes back to {oldest:yyyy-MM-dd HH:mm} UTC ({Units.Count(catalog.HistoryRows)} rows); older runs may be missing."));
            }

            runs += outcomes.Count;
            failures += failed.Count;
            jobs += catalog?.Jobs.Count ?? perJob.Count;
            list.Add(new
            {
                Instance = instance,
                History = catalog is null ? null : new { catalog.OldestHistoryUtc, catalog.HistoryRows },
                Jobs = catalog?.Jobs.Select(j => new
                {
                    j.Name, j.Enabled, j.Owner, j.Category, j.NotifyEmailOnFailure, Steps = j.Steps.Count,
                    Schedules = j.Schedules.Select(s => new { s.Name, s.Enabled, s.Description, s.NextRunUtc }).ToList(),
                }).ToList(),
                Runs = perJob, Failures = failed, SucceededWithErrorText = quietErrors,
                // Each run of a minute or longer (most recent 500), so rules can see when jobs ran.
                RunTimes = outcomes.Where(o => o.Seconds >= 60).OrderByDescending(o => o.Start).Take(500)
                    .Select(o => new { o.Job, StartUtc = o.Start, EndUtc = o.Start.AddSeconds(o.Seconds), Minutes = Math.Round(o.Seconds / 60.0, 1), o.Status }).ToList(),
                Overlaps = overlaps.Select(o => new { First = o.First.Name, FirstStartUtc = o.First.StartUtc, Second = o.Second.Name, SecondStartUtc = o.Second.StartUtc,
                    OverlapMinutes = Math.Round(o.Overlap.TotalMinutes, 1) }).ToList(),
            });
        }

        if (list.Count == 0)
        {
            return Unavailable(instances.Count == 0 ? NoSql : "No SQL Agent jobs or job history have been collected.");
        }

        return Ok(string.Create(CultureInfo.InvariantCulture, $"{jobs} job(s); {runs} run(s) and {failures} failed step(s) or run(s) {Describe(range)}."),
            new { Window = range, Instances = list }, notes);
    }
}

/// <summary><c>sql_backups(from,to)</c>: backups per database and the differential size trend.</summary>
internal sealed class SqlBackupsCheck(ToolboxContext context) : SqlCheck(context)
{
    public override string Name => "sql_backups";

    public override string Description => "Backups per database (type, start, finish, size) and how differential backups grow.";

    public override IReadOnlyList<CheckParameter> Parameters => [CheckParameters.Window, CheckParameters.Top];

    public override async Task<CheckResult> RunAsync(CheckRequest request, CancellationToken cancellationToken)
    {
        var (range, notes) = Context.Window(request);
        var top = CheckLimits.Top(request);
        var list = new List<object>();
        var count = 0;
        foreach (var instance in await Context.SqlInstancesAsync(cancellationToken).ConfigureAwait(false))
        {
            var rows = await Context.Store.ReadAsync("""
                SELECT database, type, start_utc, finish_utc, size_bytes, compressed_bytes, is_copy_only, device_type, recovery_model
                FROM sql_backups WHERE agent_id = $id AND instance = $inst AND finish_utc >= $from AND start_utc < $to
                ORDER BY database, finish_utc DESC LIMIT 10000;
                """, r => new
                {
                    Database = r.GetString(0), Type = r.GetString(1), StartUtc = r.Utc(2), FinishUtc = r.Utc(3), SizeBytes = r.GetInt64(4),
                    CompressedBytes = r.Long(5), CopyOnly = r.GetBoolean(6), Device = r.Str(7), RecoveryModel = r.Str(8),
                    Minutes = Math.Round((r.Utc(3) - r.Utc(2)).TotalMinutes, 1),
                }, cancellationToken, ("id", Context.AgentId), ("inst", instance), ("from", range.FromUtc), ("to", range.ToUtc)).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                continue;
            }

            count += rows.Count;
            list.Add(new
            {
                Instance = instance,
                Databases = rows.GroupBy(b => b.Database, StringComparer.OrdinalIgnoreCase).Select(g =>
                {
                    var diffs = g.Where(b => b.Type == "Differential").OrderBy(b => b.FinishUtc).ToList();
                    return new
                    {
                        Database = g.Key,
                        Counts = g.GroupBy(b => b.Type).ToDictionary(t => t.Key, t => t.Count()),
                        LastFullUtc = g.Where(b => b.Type == "Full" && !b.CopyOnly).Select(b => (DateTime?)b.FinishUtc).Max(),
                        LastDiffUtc = diffs.Select(b => (DateTime?)b.FinishUtc).LastOrDefault(),
                        LastLogUtc = g.Where(b => b.Type == "Log").Select(b => (DateTime?)b.FinishUtc).Max(),
                        DifferentialAvgBytes = diffs.Count > 0 ? (long)diffs.Average(b => b.SizeBytes) : (long?)null,
                        Fulls = g.Where(b => b.Type == "Full" && !b.CopyOnly).OrderByDescending(b => b.StartUtc).Take(CheckLimits.MaxTop)
                            .Select(b => new { b.StartUtc, b.FinishUtc, b.SizeBytes }).ToList(),
                        DifferentialTrend = diffs.Count < 2 ? null : new
                        {
                            FirstBytes = diffs[0].SizeBytes, LastBytes = diffs[^1].SizeBytes, Count = diffs.Count,
                            GrowthPct = diffs[0].SizeBytes > 0 ? Math.Round(100.0 * (diffs[^1].SizeBytes - diffs[0].SizeBytes) / diffs[0].SizeBytes, 1) : (double?)null,
                            Sizes = diffs.TakeLast(CheckLimits.MaxTop).Select(b => new { b.FinishUtc, b.SizeBytes }).ToList(),
                        },
                        Recent = g.Take(top).ToList(),
                    };
                }).ToList(),
            });
        }

        return count == 0
            ? Unavailable($"No backups were recorded {Describe(range)} (or no SQL Server data has been collected).")
            : Ok(string.Create(CultureInfo.InvariantCulture, $"{Units.Count(count)} backup(s) {Describe(range)}."), new { Window = range, Instances = list }, notes);
    }
}

/// <summary><c>sql_index_usage(db?,table?)</c>: how indexes are used, heaps, unused and temporary-looking indexes, differences between databases.</summary>
internal sealed class SqlIndexUsageCheck(ToolboxContext context) : SqlCheck(context)
{
    public override string Name => "sql_index_usage";

    public override string Description =>
        "Index seeks/scans/lookups/updates including heaps; unused and temporary-looking indexes; the same table in several databases with different indexes.";

    public override IReadOnlyList<CheckParameter> Parameters =>
        [DatabaseParameter, new("table", CheckParameterKind.Table, false, "Table name (or schema.table); default all tables."), CheckParameters.Top];

    public override async Task<CheckResult> RunAsync(CheckRequest request, CancellationToken cancellationToken)
    {
        var top = CheckLimits.Top(request);
        var list = new List<object>();
        var indexes = 0;
        DateTime? since = null;
        foreach (var instance in await Context.SqlInstancesAsync(cancellationToken).ConfigureAwait(false))
        {
            var all = await PerDatabaseAsync(BatchKinds.SqlIndexes, instance, ContractsJsonContext.Default.SqlIndexesPayload, cancellationToken).ConfigureAwait(false);
            var dbs = all.Where(d => Matches(request.Database, d.Database)).ToList();
            if (dbs.Count == 0)
            {
                continue;
            }

            since = dbs.Max(d => d.SqlStartUtc);
            var byDb = all.ToDictionary(d => d.Database, StringComparer.OrdinalIgnoreCase);
            var differences = IndexComparison.Compare(all).Where(d => TableMatches(request.Table, d.Schema, d.Table))
                .Where(d => request.Database is null || d.PresentIn.Concat(d.MissingIn).Any(x => Matches(request.Database, x))).Take(top)
                .Select(d => new
                {
                    d.Schema, d.Table, d.KeyColumns, d.IncludedColumns, d.Names, d.PresentIn, d.MissingIn, d.Reads,
                    // How the index is used where it exists, and how the table is read where it does not (per day since SQL Server started).
                    Present = d.PresentIn.Select(db => byDb[db]).SelectMany(db => db.Indexes
                        .Where(i => i.IndexId > 1 && string.Equals(i.Schema, d.Schema, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(i.Table, d.Table, StringComparison.OrdinalIgnoreCase) && i.Name is not null && d.Names.Contains(i.Name, StringComparer.OrdinalIgnoreCase))
                        .Select(i => new
                        {
                            db.Database, i.Name, i.UserSeeks, i.UserScans, i.UserLookups, i.UserUpdates,
                            ReadsPerDay = PerDay(i.UserSeeks + i.UserScans + i.UserLookups, db), LooksTemporary = IndexNames.LooksTemporary(i.Name),
                        })).ToList(),
                    Missing = d.MissingIn.Select(db => byDb[db]).Select(db => db.Indexes
                        .Where(i => i.IndexId <= 1 && string.Equals(i.Schema, d.Schema, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(i.Table, d.Table, StringComparison.OrdinalIgnoreCase))
                        .Select(i => new { db.Database, IsHeap = i.IndexId == 0, i.Rows, SizeMb = Math.Round(i.SizeKb / 1024.0, 1), i.UserScans, ScansPerDay = PerDay(i.UserScans, db) })
                        .FirstOrDefault()).OfType<object>().ToList(),
                }).ToList();
            list.Add(new
            {
                Instance = instance,
                Databases = dbs.Select(d =>
                {
                    var rows = d.Indexes.Where(i => TableMatches(request.Table, i.Schema, i.Table)).ToList();
                    indexes += rows.Count;
                    return new
                    {
                        d.Database, SnapshotUtc = d.TimestampUtc, UsageSinceUtc = d.SqlStartUtc, Indexes = rows.Count,
                        Largest = rows.OrderByDescending(i => i.SizeKb).Take(top).Select(Row).ToList(),
                        Heaps = rows.Where(i => i.IndexId == 0).OrderByDescending(i => i.SizeKb).Take(top).Select(Row).ToList(),
                        Unused = rows.Where(i => i.IndexId > 1 && !i.IsPrimaryKey && !i.IsUnique && !i.IsDisabled && i.UserSeeks + i.UserScans + i.UserLookups == 0)
                            .OrderByDescending(i => i.UserUpdates).Take(top).Select(Row).ToList(),
                        TemporaryLooking = rows.Where(i => IndexNames.LooksTemporary(i.Name)).Take(top).Select(Row).ToList(),
                        MissingSuggestions = d.MissingIndexes.Count,
                    };
                }).ToList(),
                DifferencesAcrossDatabases = differences,
            });
        }

        if (list.Count == 0)
        {
            return Unavailable(request.Database is null ? "No index statistics have been collected yet." : $"No index statistics for database \"{request.Database}\".");
        }

        var notes = new List<string>();
        if (since is { } s)
        {
            notes.Add(string.Create(CultureInfo.InvariantCulture,
                $"Usage counts start when SQL Server last started ({s:yyyy-MM-dd HH:mm} UTC); an index unused since then may still be needed for rare jobs (month-end, yearly)."));
        }

        return Ok(string.Create(CultureInfo.InvariantCulture, $"{Units.Count(indexes)} index(es) and heap(s) reviewed."), new { Instances = list }, notes);
    }

    /// <summary>A usage counter per day since SQL Server started (counts reset at start), at least one day.</summary>
    private static double PerDay(long count, SqlIndexesPayload db) =>
        Math.Round(count / Math.Max(1, (db.TimestampUtc - db.SqlStartUtc).TotalDays), 1);

    private static bool TableMatches(string? filter, string schema, string table) =>
        string.IsNullOrWhiteSpace(filter) || Matches(filter, table) || Matches(filter, schema + "." + table);

    private static object Row(SqlIndexInfo i) => new
    {
        Table = i.Schema + "." + i.Table, i.Name, i.IndexId, i.Type, i.IsUnique, i.IsPrimaryKey, i.IsDisabled, i.KeyColumns, i.IncludedColumns, i.Rows,
        SizeMb = Math.Round(i.SizeKb / 1024.0, 1), i.UserSeeks, i.UserScans, i.UserLookups, i.UserUpdates, i.LastUserReadUtc,
    };
}

/// <summary><c>sql_index_maintenance(from,to)</c>: index and statistics maintenance runs.</summary>
internal sealed class SqlIndexMaintenanceCheck(ToolboxContext context) : SqlCheck(context)
{
    /// <summary>Words in a job or step name that suggest index maintenance (used only without a CommandLog table).</summary>
    private const string JobPattern = "(?i)(index|reorg|rebuild|maint|optimi[sz]|statistic)";

    public override string Name => "sql_index_maintenance";

    public override string Description =>
        "Index maintenance runs: time per database and index, operation, fragmentation and size (CommandLog table if present, else SQL Agent job history).";

    public override IReadOnlyList<CheckParameter> Parameters => [CheckParameters.Window, CheckParameters.Top];

    public override async Task<CheckResult> RunAsync(CheckRequest request, CancellationToken cancellationToken)
    {
        var (range, windowNotes) = Context.Window(request);
        var top = CheckLimits.Top(request);
        var ct = cancellationToken;
        var notes = windowNotes.ToList();
        var list = new List<object>();
        var commands = 0L;
        var fromJobs = 0;
        foreach (var instance in await Context.SqlInstancesAsync(ct).ConfigureAwait(false))
        {
            (string, object?)[] p = [("id", Context.AgentId), ("inst", instance), ("from", range.FromUtc), ("to", range.ToUtc)];
            var perDb = await Context.Store.ReadAsync("""
                SELECT COALESCE(database, source_db), COUNT(*)::BIGINT, SUM(epoch(end_utc) - epoch(start_utc)),
                       COUNT(*) FILTER (WHERE error_number IS NOT NULL AND error_number <> 0)::BIGINT, MIN(start_utc), MAX(COALESCE(end_utc, start_utc))
                FROM sql_commandlog WHERE agent_id = $id AND instance = $inst AND start_utc >= $from AND start_utc < $to
                GROUP BY 1 ORDER BY 3 DESC NULLS LAST;
                """, r => new { Database = r.GetString(0), Commands = r.GetInt64(1), Seconds = r.Double(2) is { } s ? Math.Round(s) : (double?)null, Errors = r.GetInt64(3),
                    FirstUtc = r.Utc(4), LastUtc = r.Utc(5) }, ct, p).ConfigureAwait(false);
            if (perDb.Count > 0)
            {
                commands += perDb.Sum(d => d.Commands);
                var slowest = await Context.Store.ReadAsync("""
                    SELECT COALESCE(database, source_db), schema_name, object_name, index_name, command_type, operation, start_utc,
                           epoch(end_utc) - epoch(start_utc) AS s, fragmentation_pct, page_count, error_number, error_message
                    FROM sql_commandlog WHERE agent_id = $id AND instance = $inst AND start_utc >= $from AND start_utc < $to
                    ORDER BY s DESC NULLS LAST LIMIT $n;
                    """, r => new
                    {
                        Database = r.GetString(0), Object = r.Str(1) is { } sc ? sc + "." + r.Str(2) : r.Str(2), Index = r.Str(3), CommandType = r.GetString(4),
                        Operation = r.Str(5), StartUtc = r.Utc(6), Seconds = r.Double(7) is { } s ? Math.Round(s, 1) : (double?)null, FragmentationPct = r.Double(8),
                        SizeMb = r.Long(9) is { } pages ? Math.Round(pages * 8 / 1024.0, 1) : (double?)null, ErrorNumber = r.Long(10), Error = Clip(r.Str(11)),
                    }, ct, [.. p, ("n", (long)top)]).ConfigureAwait(false);
                var operations = await Context.Store.ReadAsync("""
                    SELECT command_type, COALESCE(operation, ''), COUNT(*)::BIGINT, SUM(epoch(end_utc) - epoch(start_utc))
                    FROM sql_commandlog WHERE agent_id = $id AND instance = $inst AND start_utc >= $from AND start_utc < $to
                    GROUP BY 1, 2 ORDER BY 4 DESC NULLS LAST;
                    """, r => new { CommandType = r.GetString(0), Operation = r.GetString(1) is { Length: > 0 } o ? o : null, Count = r.GetInt64(2),
                        Seconds = r.Double(3) is { } s ? Math.Round(s) : (double?)null }, ct, p).ConfigureAwait(false);
                var commandRows = await Context.Store.ReadAsync("""
                    SELECT COALESCE(database, source_db), command_type, COALESCE(operation, ''), start_utc, COALESCE(end_utc, start_utc), fragmentation_pct, page_count,
                           COALESCE(schema_name, '') || '.' || COALESCE(object_name, '') || '.' || COALESCE(index_name, '')
                    FROM sql_commandlog WHERE agent_id = $id AND instance = $inst AND start_utc >= $from AND start_utc < $to
                    ORDER BY start_utc LIMIT 50000;
                    """, r => new MaintenanceCommand(r.GetString(0), r.GetString(1), r.GetString(2), r.Utc(3), r.Utc(4), r.Double(5), r.Long(6), r.GetString(7)), ct, p)
                    .ConfigureAwait(false);
                list.Add(new
                {
                    Instance = instance, Source = "CommandLog", Databases = perDb, Operations = operations, Slowest = slowest,
                    Profile = MaintenanceCommand.Profile(commandRows), Sessions = MaintenanceCommand.Sessions(commandRows),
                });
                continue;
            }

            var jobRuns = await Context.Store.ReadAsync("""
                SELECT job_name, step_name, start_utc, duration_s, status FROM sql_job_runs
                WHERE agent_id = $id AND instance = $inst AND start_utc >= $from AND start_utc < $to AND step_id > 0
                  AND (regexp_matches(job_name, $re) OR regexp_matches(step_name, $re))
                ORDER BY start_utc DESC LIMIT 2000;
                """, r => (Job: r.GetString(0), Step: r.GetString(1), Start: r.Utc(2), Seconds: r.GetInt64(3), Status: r.GetString(4)), ct, [.. p, ("re", JobPattern)])
                .ConfigureAwait(false);
            if (jobRuns.Count == 0)
            {
                continue;
            }

            fromJobs++;
            list.Add(new
            {
                Instance = instance, Source = "SQL Agent job history",
                Steps = jobRuns.GroupBy(j => (j.Job, j.Step)).Select(g => new
                {
                    g.Key.Job, g.Key.Step, Runs = g.Count(), Failures = g.Count(j => j.Status != "Succeeded"), AvgMinutes = Math.Round(g.Average(j => j.Seconds) / 60.0, 1),
                    MaxMinutes = Math.Round(g.Max(j => j.Seconds) / 60.0, 1), LastStartUtc = g.Max(j => j.Start),
                }).OrderByDescending(s => s.MaxMinutes).Take(top).ToList(),
                // Each run of a matching job: its steps merged (no per-database detail without CommandLog).
                Sessions = MaintenanceCommand.Sessions(jobRuns.Select(j => new MaintenanceCommand(null, "JOB_STEP", j.Job, j.Start, j.Start.AddSeconds(j.Seconds), null, null, j.Step))
                    .OrderBy(c => c.StartUtc).ToList()),
            });
        }

        if (list.Count == 0)
        {
            return Unavailable($"No index maintenance was found {Describe(range)}: no CommandLog rows, and no SQL Agent job or step named like index maintenance.");
        }

        if (fromJobs > 0)
        {
            notes.Add("No CommandLog table was read on " + (fromJobs == list.Count ? "any instance" : "some instances")
                + ", so maintenance is taken from SQL Agent jobs and steps whose names mention index, rebuild, reorganize, maintenance, optimize or statistics; per-index detail is not available.");
        }

        return Ok(commands > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{Units.Count(commands)} maintenance command(s) {Describe(range)}.")
                : $"Index maintenance job steps found {Describe(range)} (no per-index detail).",
            new { Window = range, Instances = list }, notes);
    }
}

/// <summary>One maintenance command (a CommandLog row) or job step run, for sessions and the profile.</summary>
/// <param name="Database">The database; null for job steps.</param>
/// <param name="Operation">REBUILD or REORGANIZE for ALTER_INDEX; the job's name for job steps.</param>
/// <param name="Target">schema.table.index (or the step name).</param>
internal sealed record MaintenanceCommand(string? Database, string CommandType, string Operation, DateTime StartUtc, DateTime EndUtc, double? FragmentationPct,
    long? PageCount, string Target)
{
    /// <summary>An index of 1 GB or more (8 KB pages).</summary>
    public const long BigIndexPages = 131_072;

    /// <summary>A new session starts after this much quiet time.</summary>
    private static readonly TimeSpan s_gap = TimeSpan.FromMinutes(60);

    private bool IsRebuild => CommandType == "ALTER_INDEX" && Operation.Contains("REBUILD", StringComparison.OrdinalIgnoreCase);

    private bool IsReorganize => CommandType == "ALTER_INDEX" && Operation.Contains("REORGANIZE", StringComparison.OrdinalIgnoreCase);

    private double Seconds => Math.Max(0, (EndUtc - StartUtc).TotalSeconds);

    /// <summary>
    /// Runs of maintenance per database (or per job): commands less than an hour apart form one session. The most
    /// recent 200 sessions.
    /// </summary>
    public static IReadOnlyList<MaintenanceSession> Sessions(IReadOnlyList<MaintenanceCommand> commands)
    {
        var sessions = new List<MaintenanceSession>();
        foreach (var group in commands.GroupBy(c => c.Database ?? c.Operation, StringComparer.OrdinalIgnoreCase))
        {
            var run = new List<MaintenanceCommand>();
            foreach (var c in group.OrderBy(c => c.StartUtc))
            {
                if (run.Count > 0 && c.StartUtc - run.Max(x => x.EndUtc) > s_gap)
                {
                    sessions.Add(Session(run));
                    run = [];
                }

                run.Add(c);
            }

            if (run.Count > 0)
            {
                sessions.Add(Session(run));
            }
        }

        return [.. sessions.OrderByDescending(s => s.StartUtc).Take(200)];
    }

    /// <summary>What maintenance did: rebuilds of barely fragmented indexes, and long reorganizes of big indexes.</summary>
    public static object Profile(IReadOnlyList<MaintenanceCommand> commands)
    {
        var rebuilds = commands.Where(c => c.IsRebuild).ToList();
        var reorganizes = commands.Where(c => c.IsReorganize).ToList();
        var big = reorganizes.Where(c => c.PageCount >= BigIndexPages).ToList();
        var nights = commands.Where(c => c.CommandType == "ALTER_INDEX").Select(c => c.StartUtc.Date).Distinct().Count();
        return new
        {
            Nights = nights,
            Rebuilds = rebuilds.Count,
            RebuildsBelow30Pct = rebuilds.Count(c => c.FragmentationPct < 30),
            RebuildsBelow5Pct = rebuilds.Count(c => c.FragmentationPct < 5),
            RebuildMinutes = Math.Round(rebuilds.Sum(c => c.Seconds) / 60, 1),
            IndexesRebuilt = rebuilds.Select(c => c.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            Reorganizes = reorganizes.Count,
            ReorganizeMinutes = Math.Round(reorganizes.Sum(c => c.Seconds) / 60, 1),
            BigReorganizes = big.Count,
            BigReorganizeMinutes = Math.Round(big.Sum(c => c.Seconds) / 60, 1),
            BigReorganizeAvgFragmentationPct = big.Count > 0 && big.Any(c => c.FragmentationPct is not null)
                ? Math.Round(big.Where(c => c.FragmentationPct is not null).Average(c => c.FragmentationPct!.Value), 1) : (double?)null,
            BigReorganizeAvgSizeMb = big.Count > 0 ? Math.Round(big.Average(c => c.PageCount!.Value) * 8 / 1024.0) : (double?)null,
        };
    }

    private static MaintenanceSession Session(List<MaintenanceCommand> run) => new(
        run[0].Database,
        run[0].Database is null ? run[0].Operation : null,
        run[0].StartUtc,
        run.Max(c => c.EndUtc),
        Math.Round((run.Max(c => c.EndUtc) - run[0].StartUtc).TotalMinutes, 1),
        run.Count,
        run.Count(c => c.IsRebuild),
        run.Count(c => c.IsReorganize));
}

/// <summary>One night's maintenance of a database (CommandLog), or one run of a maintenance job (job history).</summary>
internal sealed record MaintenanceSession(string? Database, string? Job, DateTime StartUtc, DateTime EndUtc, double Minutes, int Commands, int Rebuilds,
    int Reorganizes);

/// <summary><c>sql_heaps(db?)</c>: tables without a clustered index, their size and forwarded records.</summary>
internal sealed class SqlHeapsCheck(ToolboxContext context) : SqlCheck(context)
{
    public override string Name => "sql_heaps";

    public override string Description => "Heap tables (no clustered index): size, rows and forwarded-record percentage, from the collector's periodic scan.";

    public override IReadOnlyList<CheckParameter> Parameters => [DatabaseParameter, CheckParameters.Top];

    public override async Task<CheckResult> RunAsync(CheckRequest request, CancellationToken cancellationToken)
    {
        var top = CheckLimits.Top(request);
        var list = new List<object>();
        var heaps = 0;
        var anyForwarded = false;
        foreach (var instance in await Context.SqlInstancesAsync(cancellationToken).ConfigureAwait(false))
        {
            var frag = (await PerDatabaseAsync(BatchKinds.SqlFragmentation, instance, ContractsJsonContext.Default.SqlFragmentationPayload, cancellationToken)
                .ConfigureAwait(false)).Where(d => Matches(request.Database, d.Database)).ToDictionary(d => d.Database, StringComparer.OrdinalIgnoreCase);
            var usage = (await PerDatabaseAsync(BatchKinds.SqlIndexes, instance, ContractsJsonContext.Default.SqlIndexesPayload, cancellationToken)
                .ConfigureAwait(false)).Where(d => Matches(request.Database, d.Database)).ToDictionary(d => d.Database, StringComparer.OrdinalIgnoreCase);
            foreach (var db in frag.Keys.Union(usage.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
            {
                var scanned = frag.GetValueOrDefault(db)?.Rows.Where(r => r.IndexId == 0)
                    .GroupBy(r => (r.Schema, r.Table))
                    .ToDictionary(g => g.Key, g => (Pages: g.Sum(r => r.PageCount), Records: g.Sum(r => r.RecordCount ?? 0), Forwarded: g.Any(r => r.ForwardedRecords is not null)
                        ? g.Sum(r => r.ForwardedRecords ?? 0) : (long?)null, Fragmentation: g.Max(r => r.AvgFragmentationPct))) ?? [];
                var known = usage.GetValueOrDefault(db)?.Indexes.Where(i => i.IndexId == 0).ToDictionary(i => (i.Schema, i.Table)) ?? [];
                var rows = scanned.Keys.Union(known.Keys).Select(k =>
                {
                    var s = scanned.TryGetValue(k, out var x) ? x : default((long Pages, long Records, long? Forwarded, double Fragmentation)?);
                    var u = known.GetValueOrDefault(k);
                    anyForwarded |= s?.Forwarded is not null;
                    return new
                    {
                        Table = k.Schema + "." + k.Table, Rows = u?.Rows ?? s?.Records, SizeMb = u is not null ? Math.Round(u.SizeKb / 1024.0, 1) : s is { } y ? Math.Round(y.Pages * 8 / 1024.0, 1) : 0,
                        ForwardedRecords = s?.Forwarded,
                        ForwardedPct = s is { Forwarded: { } f, Records: > 0 } z ? Math.Round(100.0 * f / z.Records, 1) : (double?)null,
                        Scans = u?.UserScans, Lookups = u?.UserLookups, Updates = u?.UserUpdates,
                    };
                }).OrderByDescending(h => h.ForwardedPct ?? -1).ThenByDescending(h => h.SizeMb).ToList();
                if (rows.Count == 0)
                {
                    continue;
                }

                heaps += rows.Count;
                list.Add(new { Instance = instance, Database = db, Heaps = rows.Count, Tables = rows.Take(top).ToList() });
            }
        }

        if (list.Count == 0)
        {
            return Unavailable(request.Database is null ? "No heaps found, or index and fragmentation data has not been collected yet."
                : $"No heaps found in database \"{request.Database}\", or its data has not been collected.");
        }

        var notes = new List<string> { "Data comes from the collector's periodic, size-limited scan; nothing is scanned when this check runs." };
        if (!anyForwarded)
        {
            notes.Add("Forwarded-record counts are only available from a sampled or detailed scan; the last scan did not include them.");
        }

        return Ok(string.Create(CultureInfo.InvariantCulture, $"{heaps} heap table(s) in {list.Count} database(s)."), new { Databases = list }, notes);
    }
}

/// <summary><c>sql_config</c>: instance and database settings, with the risky ones called out.</summary>
internal sealed class SqlConfigCheck(ToolboxContext context) : SqlCheck(context)
{
    public override string Name => "sql_config";

    public override string Description => "MAXDOP, cost threshold, memory, tempdb, Query Store per database, recovery models, file sizes and growth, and risky settings.";

    public override IReadOnlyList<CheckParameter> Parameters => [];

    public override async Task<CheckResult> RunAsync(CheckRequest request, CancellationToken cancellationToken)
    {
        var list = new List<object>();
        var flagged = 0;
        foreach (var instance in await Context.SqlInstancesAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await Context.SqlConfigAsync(instance, cancellationToken).ConfigureAwait(false) is not { } c)
            {
                continue;
            }

            var review = SqlConfigReview.Review(c);
            flagged += review.Count;
            list.Add(new
            {
                Instance = instance, c.Edition, c.Version, c.ProductLevel, c.CpuCount, PhysicalMemoryMb = c.PhysicalMemoryKb / 1024, c.TempdbDataFiles, SnapshotUtc = c.TimestampUtc,
                Settings = new
                {
                    MaxDop = SqlConfigReview.Setting(c, "max degree of parallelism"),
                    CostThresholdForParallelism = SqlConfigReview.Setting(c, "cost threshold for parallelism"),
                    MaxServerMemoryMb = SqlConfigReview.Setting(c, "max server memory (MB)"),
                    MinServerMemoryMb = SqlConfigReview.Setting(c, "min server memory (MB)"),
                    OptimizeForAdHocWorkloads = SqlConfigReview.Setting(c, "optimize for ad hoc workloads"),
                },
                Flagged = review,
                QueryStoreAdvice = QueryStoreAdvice.ForInstance(c),
                Databases = c.Databases.Select(d => new
                {
                    d.Name, d.IsSystem, d.State, d.RecoveryModel, d.CompatibilityLevel, d.QueryStoreState, d.PageVerify, d.IsAutoShrinkOn, d.IsAutoCloseOn, d.IsReadOnly,
                    Files = d.Files.Select(f => new { f.LogicalName, f.Type, f.SizeMb, f.MaxSizeMb, f.GrowthMb, f.GrowthPercent }).ToList(),
                }).ToList(),
            });
        }

        return list.Count == 0
            ? Unavailable("The SQL Server configuration has not been collected yet.")
            : Ok(string.Create(CultureInfo.InvariantCulture, $"{list.Count} instance(s); {flagged} setting(s) worth a look."), new { Instances = list });
    }
}
