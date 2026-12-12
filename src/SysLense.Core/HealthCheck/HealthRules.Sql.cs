using System.Globalization;
using System.Text;
using System.Text.Json;
using SysLense.Core.Toolbox;

namespace SysLense.Core.HealthCheck;

/// <summary>SQL Server rules: memory, page life, queries, indexes, heaps and maintenance.</summary>
public static partial class HealthRules
{
    /// <summary>Rule id: SQL Server max server memory not set.</summary>
    public const string MaxMemoryRule = "sql-max-memory";
    /// <summary>Rule id: page life expectancy collapses.</summary>
    public const string PageLifeRule = "sql-page-life-drop";
    /// <summary>Rule id: slow queries.</summary>
    public const string SlowQueryRule = "sql-slow-query";
    /// <summary>Rule id: Query Store off.</summary>
    public const string QueryStoreRule = "sql-query-store-off";
    /// <summary>Rule id: a table scanned constantly where a sibling database has an index for it.</summary>
    public const string SiblingIndexRule = "sql-sibling-index";
    /// <summary>Rule id: a heavily used index with a temporary-looking name.</summary>
    public const string TempIndexRule = "sql-temp-named-index";
    /// <summary>Rule id: unused indexes.</summary>
    public const string UnusedIndexRule = "sql-unused-index";
    /// <summary>Rule id: heaps with many forwarded records.</summary>
    public const string HeapRule = "sql-heap-forwarded";
    /// <summary>Rule id: index maintenance doing too much.</summary>
    public const string MaintenanceRule = "sql-maintenance-too-much";
    /// <summary>Rule id: full backup during or before index maintenance.</summary>
    public const string BackupMaintenanceRule = "sql-full-backup-with-maintenance";

    private const double Mb = 1024 * 1024;

    /// <summary>
    /// A max server memory value: RAM minus a reserve for Windows (4 GB or 10 %, the larger) minus what other processes
    /// use, rounded down to 512 MB; at least 1 GB.
    /// </summary>
    public static long RecommendedMaxServerMemoryMb(long ramMb, long otherProcessesMb)
    {
        var reserve = Math.Max(4096, ramMb / 10);
        var others = Math.Clamp(otherProcessesMb, 0, ramMb / 2);
        var value = (ramMb - reserve - others) / 512 * 512;
        return Math.Max(1024, Math.Min(value, ramMb - 1024));
    }

    private static IEnumerable<Finding> SqlMaxMemory(HealthContext ctx)
    {
        if (ctx.Data(CheckKeys.SqlMemory) is not { } data)
        {
            yield break;
        }

        var othersBytes = data.A("otherProcesses").Sum(p => p.N("privateBytes") ?? 0);
        var biggest = data.A("otherProcesses").OrderByDescending(p => p.N("privateBytes") ?? 0).Take(3)
            .Select(p => $"{p.S("name")}{(p.S("appPool") is { } pool ? $" ({pool})" : string.Empty)} {B(p.N("privateBytes") ?? 0)}").ToList();
        foreach (var inst in data.A("instances").Where(i => i.B("maxServerMemorySet") == false))
        {
            var name = inst.S("instance") ?? "SQL Server";
            var ramMb = inst.L("ramMb") ?? (long)((data.N("ramBytes") ?? 0) / Mb);
            if (ramMb <= 0)
            {
                continue;
            }

            var heldMb = inst.N("heldMb");
            var recommended = RecommendedMaxServerMemoryMb(ramMb, (long)(othersBytes / Mb));
            var share = heldMb is { } h ? 100 * h / ramMb : 0;
            var evidence = new List<string>
            {
                "Max server memory is not set (SQL Server's default: unlimited).",
                heldMb is { } held
                    ? Inv($"SQL Server holds {B(held * Mb)} of {B(ramMb * Mb)} RAM ({share:0}%), target {B((inst.N("targetMb") ?? held) * Mb)}.")
                    : Inv($"The server has {B(ramMb * Mb)} RAM."),
            };
            if (biggest.Count > 0)
            {
                evidence.Add($"Other processes use about {B(othersBytes)} (largest: {string.Join(", ", biggest)}).");
            }

            yield return new Finding(MaxMemoryRule, Key(MaxMemoryRule, name), share >= ctx.Settings.SqlMemorySharePct ? Severity.High : Severity.Medium,
                $"SQL Server max server memory is not set on {name}",
                evidence,
                "Without a cap SQL Server grows its cache until Windows signals memory pressure, so Windows, IIS and other processes are squeezed, start paging and slow down.",
                Inv($"Set max server memory on {name} to {recommended} MB ({B(recommended * Mb)})."),
                [
                    Inv($"{recommended} MB leaves {B(Math.Max(4096, ramMb / 10) * Mb)} for Windows and {B(Math.Min(othersBytes, ramMb * Mb / 2))} for the other processes seen on this server."),
                    "The change applies at once without a restart; SQL Server gives memory back gradually.",
                    "Afterwards watch page life expectancy: if it stays low, SQL Server needs more memory than the server can give, so add RAM.",
                ],
                $"""
                -- Review first. Caps SQL Server's memory on {name} so Windows and other processes keep {B((ramMb - recommended) * Mb)}.
                EXEC sys.sp_configure N'show advanced options', 1;
                RECONFIGURE;
                EXEC sys.sp_configure N'max server memory (MB)', {recommended};
                RECONFIGURE;
                """, "sql");
        }
    }

    private static IEnumerable<Finding> PageLifeDrops(HealthContext ctx)
    {
        if (ctx.Data(CheckKeys.SpikesPle) is not { } data)
        {
            yield break;
        }

        foreach (var inst in data.A("instances"))
        {
            var name = inst.S("instance") ?? "SQL Server";
            var drops = inst.A("drops").Where(d => d.N("dropPct") >= ctx.Settings.PageLifeDropPct).OrderByDescending(d => d.N("dropPct")).ToList();
            if (drops.Count == 0)
            {
                continue;
            }

            var worst = drops[0];
            var at = worst.T("minuteUtc") ?? ctx.FromUtc;
            var evidence = new List<string>
            {
                Inv($"Page life fell from {N(worst.N("before") ?? 0)} s to {N(worst.N("after") ?? 0)} s ({worst.N("dropPct"):0}% drop) at {ctx.At(at)}."),
            };
            if (drops.Count > 1)
            {
                evidence.Add($"{Plural(drops.Count, "such drop", "such drops")} in the period; the others at "
                    + List(drops.Skip(1).Take(4).Select(d => ctx.At(d.T("minuteUtc") ?? at))) + ".");
            }

            if (inst.P("lowest") is { } lowest && lowest.N("seconds") is { } low)
            {
                evidence.Add(Inv($"Lowest page life in the period: {N(low)} s at {ctx.At(lowest.T("minuteUtc") ?? at)}."));
            }

            var running = MomentRunning(ctx, MomentKinds.PageLifeDrop, at, name);
            if (running.Count > 0)
            {
                evidence.Add("Running just before: " + string.Join("; ", running.Take(4).Select(r => r.Text)) + ".");
            }

            yield return new Finding(PageLifeRule, Key(PageLifeRule, name), ctx.BusinessOverlap(at, at.AddMinutes(1)) > TimeSpan.Zero ? Severity.High : Severity.Medium,
                $"SQL Server page life collapsed on {name}",
                evidence,
                "Page life expectancy is how long a data page stays in SQL Server's memory. A collapse means something read a large amount of data and pushed the working set out, so the queries after it read from disk and slow down.",
                running.Count > 0
                    ? $"Make the work that ran just before {ctx.Clock(at)} read less data ({Clip(running[0].Text, 80)}), or run it at another time."
                    : $"Find what ran just before {ctx.At(at)} and make it read less data, or run it at another time.",
                [
                    "Big scans are the usual cause: a report or job without a suitable index, index maintenance, or a backup tool reading the database.",
                    "If SQL Server's memory is not capped, set max server memory first: SQL Server and other processes may be fighting for RAM.",
                ]);
        }
    }

    private static IEnumerable<Finding> SlowQueries(HealthContext ctx)
    {
        if (ctx.Data(CheckKeys.SqlTopDuration) is not { } data)
        {
            yield break;
        }

        var queries = data.A("instances")
            .SelectMany(i => i.A("queries").Select(q => (Instance: i.S("instance") ?? "SQL Server", Q: q)))
            .Where(x => x.Q.N("avgDurationMs") >= ctx.Settings.SlowQueryMs && x.Q.L("executions") >= 2)
            .GroupBy(x => (x.Instance, Db: x.Q.S("database"), Hash: x.Q.S("queryHash") ?? x.Q.S("text")))
            .Select(g => g.OrderByDescending(x => x.Q.N("durationMs")).First())
            .OrderByDescending(x => x.Q.N("durationMs")).Take(3);
        foreach (var (instance, q) in queries)
        {
            var db = q.S("database") ?? "?";
            var avg = q.N("avgDurationMs") ?? 0;
            var runs = q.L("executions") ?? 0;
            var evidence = new List<string>
            {
                Inv($"{C(runs)} runs averaging {Ms(avg)} (slowest {Ms(q.N("maxDurationMs") ?? avg)}), {Ms(q.N("durationMs") ?? 0)} in total."),
                Inv($"CPU {Ms(q.N("cpuMs") ?? 0)}, {C(q.L("logicalReads") ?? 0)} logical reads in total ({q.S("source")})."),
                $"Query: {Clip(q.S("text"), 300)}",
            };
            if (q.S("objectName") is { } obj)
            {
                evidence.Insert(0, $"In {obj}.");
            }

            yield return new Finding(SlowQueryRule, Key(SlowQueryRule, instance, db, q.S("queryHash")), Severity.Medium,
                $"Slow query in {db}: {Ms(avg)} on average",
                evidence,
                "A slow query holds its connection, memory grant and locks for as long as it runs; callers wait, and other queries queue behind its locks.",
                $"Look at this query's plan (Query Store or the plan cache) in {db} and add the missing index or rewrite it.",
                [
                    "Many logical reads per run usually mean a scan: look for a missing index on the columns in its WHERE and JOIN clauses.",
                    "Literal values in the text are replaced by ? (SysLense never stores them).",
                ]);
        }
    }

    private static IEnumerable<Finding> QueryStoreOff(HealthContext ctx)
    {
        foreach (var inst in (ctx.Data(CheckKeys.SqlConfig)?.A("instances") ?? []))
        {
            if (inst.P("queryStoreAdvice") is not { } advice)
            {
                continue;
            }

            yield return new Finding(QueryStoreRule, Key(QueryStoreRule, inst.S("instance")), Severity.Low,
                advice.S("title") ?? "Query Store is off",
                advice.Strings("impact"),
                "Query Store keeps every query's plans and run times inside the database, so slow queries and plan changes can be found afterwards.",
                $"Turn on Query Store on the user databases of {inst.S("instance")}.",
                ["It uses a little space in each database (up to the size set in the script) and very little CPU."],
                advice.S("script"), "sql");
        }
    }

    private static IEnumerable<Finding> SiblingIndexMissing(HealthContext ctx)
    {
        foreach (var inst in (ctx.Data(CheckKeys.SqlIndexUsage)?.A("instances") ?? []))
        {
            foreach (var diff in inst.A("differencesAcrossDatabases"))
            {
                var table = diff.S("schema") + "." + diff.S("table");
                var present = diff.A("present").Where(p => p.N("readsPerDay") >= ctx.Settings.IndexReadsPerDay).OrderByDescending(p => p.N("readsPerDay")).ToList();
                if (present.Count == 0)
                {
                    continue;
                }

                foreach (var missing in diff.A("missing").Where(m => m.N("scansPerDay") >= ctx.Settings.TableScansPerDay))
                {
                    var db = missing.S("database") ?? "?";
                    var keys = diff.S("keyColumns") ?? string.Empty;
                    var includes = diff.S("includedColumns");
                    var names = present.Select(p => p.S("name")).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    var temporary = present.Any(p => p.B("looksTemporary") == true);
                    var name = temporary || names.Count == 0 ? IndexName(table, keys) : names[0];
                    var heap = missing.B("isHeap") == true;
                    var evidence = new List<string>
                    {
                        Inv($"In {db}, {table} ({C(missing.L("rows") ?? 0)} rows, {N(missing.N("sizeMb") ?? 0, "MB")}) {(heap ? "is a heap and " : string.Empty)}is scanned about {C((long)(missing.N("scansPerDay") ?? 0))} times a day."),
                    };
                    evidence.AddRange(present.Take(3).Select(p =>
                        Inv($"In {p.S("database")}, index {p.S("name")} ({keys}{(includes is null ? string.Empty : $" INCLUDE {includes}")}) is read about {C((long)(p.N("readsPerDay") ?? 0))} times a day.")));
                    var script = new StringBuilder()
                        .AppendLine(CultureInfo.InvariantCulture, $"-- Review first. Creates in {db} the index that {List(present.Select(p => p.S("database") ?? "?").Distinct())} already {(present.Count == 1 ? "has" : "have")}.")
                        .AppendLine("-- It reads the whole table: run it outside business hours (add ONLINE = ON on Enterprise edition).")
                        .AppendLine(CultureInfo.InvariantCulture, $"USE {Q(db)};")
                        .Append(CultureInfo.InvariantCulture, $"CREATE NONCLUSTERED INDEX {Q(name)} ON {QTable(table)} ({Columns(keys)})")
                        .Append(includes is null ? string.Empty : $" INCLUDE ({Columns(includes)})")
                        .AppendLine(";")
                        .ToString();
                    yield return new Finding(SiblingIndexRule, Key(SiblingIndexRule, db, table, keys), Severity.Medium,
                        $"{table} in {db} is scanned constantly; {List(present.Select(p => p.S("database") ?? "?").Distinct())} have an index for it",
                        evidence,
                        "The same table exists in several databases with the same schema. Where the index exists the queries seek; where it is missing every query reads the whole table.",
                        $"Create the same index on {table} in {db}.",
                        temporary ? ["The existing index has a temporary-looking name; the script uses a conventional name instead (see the related rename finding)."] : [],
                        script, "sql");
                }
            }
        }
    }

    private static IEnumerable<Finding> TemporaryNamedIndexes(HealthContext ctx)
    {
        var hits = (ctx.Data(CheckKeys.SqlIndexUsage)?.A("instances") ?? [])
            .SelectMany(i => i.A("databases"))
            .SelectMany(d => d.A("temporaryLooking").Select(ix => (Db: d.S("database") ?? "?", Ix: ix,
                PerDay: PerDay((ix.N("userSeeks") ?? 0) + (ix.N("userScans") ?? 0) + (ix.N("userLookups") ?? 0), d.T("usageSinceUtc"), d.T("snapshotUtc")))))
            .Where(x => x.PerDay >= ctx.Settings.IndexReadsPerDay)
            .GroupBy(x => (Name: x.Ix.S("name") ?? "?", Table: x.Ix.S("table") ?? "?"));
        foreach (var g in hits)
        {
            var keys = g.First().Ix.S("keyColumns") ?? string.Empty;
            var newName = IndexName(g.Key.Table, keys);
            var script = new StringBuilder().AppendLine(CultureInfo.InvariantCulture, $"-- Review first. Renames the index; queries and plans keep working (a rename does not rebuild it).");
            foreach (var x in g)
            {
                script.AppendLine(CultureInfo.InvariantCulture, $"USE {Q(x.Db)};")
                    .AppendLine(CultureInfo.InvariantCulture, $"EXEC sys.sp_rename {Lit(g.Key.Table + "." + g.Key.Name)}, {Lit(newName)}, N'INDEX';");
            }

            yield return new Finding(TempIndexRule, Key(TempIndexRule, g.Key.Table, g.Key.Name), Severity.Low,
                $"Heavily used index with a temporary-looking name: {g.Key.Name} on {g.Key.Table}",
                [.. g.Select(x => Inv($"In {x.Db}: read about {C((long)x.PerDay)} times a day ({C(x.Ix.L("userSeeks") ?? 0)} seeks, {C(x.Ix.L("userScans") ?? 0)} scans, {C(x.Ix.L("userLookups") ?? 0)} lookups since SQL Server started)."))],
                "The name suggests a test or a tuning-advisor leftover, so someone may drop it during a clean-up; in fact the queries depend on it.",
                $"Rename {g.Key.Name} to {newName} (do not drop it).",
                ["Check that no script or index hint refers to the old name before renaming."],
                script.ToString(), "sql");
        }
    }

    private static IEnumerable<Finding> UnusedIndexes(HealthContext ctx)
    {
        foreach (var inst in (ctx.Data(CheckKeys.SqlIndexUsage)?.A("instances") ?? []))
        {
            foreach (var db in inst.A("databases"))
            {
                var since = db.T("usageSinceUtc");
                var at = db.T("snapshotUtc") ?? ctx.NowUtc;
                if (since is null || (at - since.Value).TotalDays < 7)
                {
                    continue;
                }

                var unused = db.A("unused").Where(i => i.N("sizeMb") >= 10 && PerDay(i.N("userUpdates") ?? 0, since, at) >= 100)
                    .OrderByDescending(i => i.N("userUpdates")).Take(5).ToList();
                if (unused.Count == 0)
                {
                    continue;
                }

                var name = db.S("database") ?? "?";
                var script = new StringBuilder()
                    .AppendLine(Inv($"-- Review first. Usage counters start at the last SQL Server start ({ctx.At(since.Value)}); an index unused since then may still serve a monthly or yearly job."))
                    .AppendLine(CultureInfo.InvariantCulture, $"USE {Q(name)};");
                foreach (var ix in unused)
                {
                    var table = ix.S("table") ?? "?";
                    script.AppendLine(CultureInfo.InvariantCulture, $"DROP INDEX {Q(ix.S("name") ?? "?")} ON {QTable(table)};")
                        .AppendLine(Inv($"-- To recreate it: CREATE {(ix.B("isUnique") == true ? "UNIQUE " : string.Empty)}NONCLUSTERED INDEX {Q(ix.S("name") ?? "?")} ON {QTable(table)} ({Columns(ix.S("keyColumns") ?? string.Empty)})")
                            + (ix.S("includedColumns") is { } inc ? " INCLUDE (" + Columns(inc) + ")" : string.Empty) + ";");
                }

                yield return new Finding(UnusedIndexRule, Key(UnusedIndexRule, name), Severity.Low,
                    $"{Plural(unused.Count, "unused index", "unused indexes")} in {name} cost writes but are never read",
                    [.. unused.Select(i => Inv($"{i.S("table")}.{i.S("name")}: {N(i.N("sizeMb") ?? 0, "MB")}, {C(i.L("userUpdates") ?? 0)} updates and no reads since {ctx.At(since.Value)}."))],
                    "Every insert, update and delete also maintains these indexes, and they take space in memory, backups and maintenance, but no query reads them.",
                    $"Drop the unused indexes in {name} after checking that no rare job needs them.",
                    ["The script keeps a CREATE statement for each index as a comment, so it can be recreated."],
                    script.ToString(), "sql");
            }
        }
    }

    private static IEnumerable<Finding> ForwardedHeaps(HealthContext ctx)
    {
        foreach (var db in (ctx.Data(CheckKeys.SqlHeaps)?.A("databases") ?? []))
        {
            var bad = db.A("tables").Where(t => t.N("forwardedPct") >= ctx.Settings.ForwardedRecordsPct && t.N("rows") >= 10_000).Take(5).ToList();
            if (bad.Count == 0)
            {
                continue;
            }

            var name = db.S("database") ?? "?";
            var script = new StringBuilder().AppendLine("-- Review first. Rebuilding a heap removes forwarded records; it rewrites the table, so run it off-peak.")
                .AppendLine(CultureInfo.InvariantCulture, $"USE {Q(name)};");
            foreach (var t in bad)
            {
                script.AppendLine(CultureInfo.InvariantCulture, $"ALTER TABLE {QTable(t.S("table") ?? "?")} REBUILD;");
            }

            yield return new Finding(HeapRule, Key(HeapRule, name), Severity.Medium,
                $"Heaps with many forwarded records in {name}",
                [.. bad.Select(t => Inv($"{t.S("table")}: {C(t.L("rows") ?? 0)} rows, {N(t.N("forwardedPct") ?? 0)}% forwarded, {N(t.N("sizeMb") ?? 0, "MB")}."))],
                "A forwarded record is a row moved to another page after it grew; every read of it costs an extra page read, so scans of these tables do far more I/O than needed.",
                $"Rebuild these heaps in {name}, or better, give them a clustered index.",
                ["A clustered index stops forwarded records for good; a rebuild only removes the current ones."],
                script.ToString(), "sql");
        }
    }

    private static IEnumerable<Finding> MaintenanceTooMuch(HealthContext ctx)
    {
        foreach (var inst in (ctx.Data(CheckKeys.SqlMaintenance)?.A("instances") ?? []))
        {
            if (inst.P("profile") is not { } p || (p.N("nights") ?? 0) < 1)
            {
                continue;
            }

            var nights = Math.Max(1, p.N("nights") ?? 1);
            var rebuilds = p.N("rebuilds") ?? 0;
            var low = p.N("rebuildsBelow30Pct") ?? 0;
            var evidence = new List<string>();
            if (rebuilds >= 20 && low >= rebuilds / 2)
            {
                evidence.Add(Inv($"{C((long)rebuilds)} index rebuilds over {DaysText(nights)} (about {C((long)(rebuilds / nights))} a night, {N((p.N("rebuildMinutes") ?? 0) / nights)} min a night)."));
                evidence.Add(Inv($"{C((long)low)} of them ({100 * low / rebuilds:0}%) on indexes less than 30% fragmented, {C(p.L("rebuildsBelow5Pct") ?? 0)} less than 5%."));
            }

            var bigMinutes = (p.N("bigReorganizeMinutes") ?? 0) / nights;
            if ((p.N("bigReorganizes") ?? 0) >= 3 && bigMinutes >= 20 && p.N("bigReorganizeAvgFragmentationPct") is < 20 and var frag)
            {
                evidence.Add(Inv($"About {N(bigMinutes)} min a night reorganising {C(p.L("bigReorganizes") ?? 0)} large indexes (about {N(p.N("bigReorganizeAvgSizeMb") ?? 0, "MB")} each) that were only {N(frag)}% fragmented on average."));
            }

            if (evidence.Count == 0)
            {
                continue;
            }

            yield return new Finding(MaintenanceRule, Key(MaintenanceRule, inst.S("instance")), Severity.Medium,
                $"Index maintenance on {inst.S("instance")} does more than it needs to",
                evidence,
                "Rebuilding or reorganising indexes that are barely fragmented costs I/O, transaction log and time every night and makes differential backups bigger, for no measurable gain on modern storage.",
                "Raise the fragmentation thresholds, skip small indexes and update statistics instead.",
                [
                    "Common settings: ignore indexes under 30% fragmentation or under 1,000 pages; rebuild above 50%.",
                    "Statistics, not fragmentation, are what usually keep plans good: keep updating them.",
                ],
                """
                -- Example for Ola Hallengren's IndexOptimize (CommandLog). Review and adapt the job step that runs it.
                EXECUTE dbo.IndexOptimize
                    @Databases = 'USER_DATABASES',
                    @FragmentationLow = NULL,
                    @FragmentationMedium = NULL,
                    @FragmentationHigh = 'INDEX_REBUILD_ONLINE,INDEX_REBUILD_OFFLINE',
                    @FragmentationLevel1 = 30,
                    @FragmentationLevel2 = 50,
                    @MinNumberOfPages = 1000,
                    @UpdateStatistics = 'ALL',
                    @OnlyModifiedStatistics = 'Y',
                    @LogToTable = 'Y';
                """, "sql");
        }
    }

    private static IEnumerable<Finding> FullBackupWithMaintenance(HealthContext ctx)
    {
        var sessions = (ctx.Data(CheckKeys.SqlMaintenance)?.A("instances") ?? [])
            .SelectMany(i => i.A("sessions").Select(s => (Instance: i.S("instance"), Db: s.S("database"), From: s.T("startUtc"), To: s.T("endUtc"))))
            .Where(s => s.From is not null && s.To is not null).ToList();
        if (sessions.Count == 0)
        {
            yield break;
        }

        foreach (var inst in (ctx.Data(CheckKeys.SqlBackups)?.A("instances") ?? []))
        {
            var instance = inst.S("instance");
            var dbs = inst.A("databases").ToList();
            foreach (var db in dbs)
            {
                var name = db.S("database") ?? "?";
                var fulls = db.A("fulls").Select(f => (From: f.T("startUtc"), To: f.T("finishUtc"))).Where(f => f.From is not null && f.To is not null).ToList();
                if (fulls.Count == 0)
                {
                    continue;
                }

                // Maintenance that runs after the full backup started (during it, or up to 6 hours after it finished).
                var hits = fulls.Select(f => (Full: f, Session: sessions.FirstOrDefault(s => s.Instance == instance
                        && (s.Db is null || string.Equals(s.Db, name, StringComparison.OrdinalIgnoreCase))
                        && s.To > f.From && s.From <= f.To!.Value.AddHours(6))))
                    .Where(x => x.Session.From is not null).ToList();
                if (hits.Count < Math.Min(2, fulls.Count))
                {
                    continue;
                }

                var diff = db.N("differentialAvgBytes");
                var others = dbs.Where(o => o.S("database") != name).Select(o => o.N("differentialAvgBytes")).OfType<double>().Order().ToList();
                var median = others.Count > 0 ? others[others.Count / 2] : (double?)null;
                var fullSize = db.A("fulls").Select(f => f.N("sizeBytes")).OfType<double>().DefaultIfEmpty(0).Average();
                var large = diff is { } d && (median is { } m ? d >= 3 * Math.Max(m, 1) : fullSize > 0 && d >= 0.1 * fullSize);
                if (!large)
                {
                    continue;
                }

                var evidence = new List<string>
                {
                    $"Full backups of {name} started at {List(hits.Take(3).Select(h => ctx.At(h.Full.From!.Value)))}; index maintenance ran {List(hits.Take(3).Select(h => ctx.Span(h.Session.From!.Value, h.Session.To!.Value)))}.",
                    median is { } med
                        ? $"Differential backups of {name} average {B(diff!.Value)}, against {B(med)} for the other databases."
                        : $"Differential backups of {name} average {B(diff!.Value)}, {100 * diff.Value / fullSize:0}% of a full backup.",
                };
                yield return new Finding(BackupMaintenanceRule, Key(BackupMaintenanceRule, instance, name), Severity.Medium,
                    $"The full backup of {name} runs with index maintenance, so its differential backups stay large all day",
                    evidence,
                    "Index maintenance rewrites pages. When it runs after the full backup has started, every rewritten page counts as changed until the next full backup, so each differential that day carries them: bigger backups, longer backup windows and slower restores.",
                    $"Run index maintenance before the full backup of {name}: start the full backup after maintenance has finished.",
                    ["Moving either job is enough; keep the order maintenance → full backup → differentials."]);
            }
        }
    }

    /// <summary>The running items of the moment of <paramref name="kind"/> that covers <paramref name="atUtc"/> (and instance), or none.</summary>
    private static IReadOnlyList<RunningItem> MomentRunning(HealthContext ctx, string kind, DateTime atUtc, string? instance = null)
    {
        var moment = ctx.Moments.FirstOrDefault(m => m.Window.Kind == kind && m.Window.FromUtc <= atUtc && m.Window.ToUtc >= atUtc
            && (instance is null || m.Window.Instance is null || m.Window.Instance == instance));
        return moment is null ? [] : Moments.Running(moment, ctx);
    }

    private static bool IsHeavyName(string? name) => name is not null && HeavyJobName().IsMatch(name);

    [System.Text.RegularExpressions.GeneratedRegex(@"(?i)(index|reorg|rebuild|maint|optimi[sz]|statistic|backup|checkdb|integrity|dbcc)")]
    private static partial System.Text.RegularExpressions.Regex HeavyJobName();

}
