using System.Globalization;
using SysLense.Contracts.Payloads;

namespace SysLense.Core.Toolbox;

/// <summary>A setting worth a look, with why (SPEC §5 <c>sql_config</c>: risky settings).</summary>
/// <param name="Database">Null for an instance-wide setting.</param>
/// <param name="Setting">The option, as SQL Server names it.</param>
/// <param name="Value">Its current value.</param>
/// <param name="Why">Why it is worth a look.</param>
public sealed record SqlSettingNote(string? Database, string Setting, string Value, string Why);

/// <summary>Generic review of SQL Server configuration: well-known defaults that are usually wrong on a busy server.</summary>
public static class SqlConfigReview
{
    /// <summary>The value SQL Server uses when max server memory was never set.</summary>
    public const long MaxServerMemoryNotSet = 2_147_483_647;

    /// <summary>The value in use of a configuration option (sys.configurations name), or null if not reported.</summary>
    public static long? Setting(SqlConfigPayload config, string name)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.Configurations.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))?.ValueInUse;
    }

    /// <summary>Settings to review, instance-wide first, then per database.</summary>
    public static IReadOnlyList<SqlSettingNote> Review(SqlConfigPayload config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var notes = new List<SqlSettingNote>();
        void Add(string setting, object value, string why) =>
            notes.Add(new SqlSettingNote(null, setting, Convert.ToString(value, CultureInfo.InvariantCulture)!, why));

        if (Setting(config, "max server memory (MB)") is MaxServerMemoryNotSet)
        {
            Add("max server memory (MB)", "not set", "SQL Server can take almost all RAM and starve Windows and other services.");
        }

        if (Setting(config, "max degree of parallelism") is 0 && config.CpuCount > 8)
        {
            Add("max degree of parallelism", 0, $"0 lets one query use all {config.CpuCount} CPUs; Microsoft recommends at most 8 for most servers.");
        }

        if (Setting(config, "cost threshold for parallelism") is { } cost and <= 5)
        {
            Add("cost threshold for parallelism", cost, "The default of 5 sends small queries parallel; 30–50 is a common starting point.");
        }

        if (Setting(config, "priority boost") is 1)
        {
            Add("priority boost", 1, "Deprecated; can starve the operating system.");
        }

        if (Setting(config, "lightweight pooling") is 1)
        {
            Add("lightweight pooling", 1, "Fiber mode; rarely helps and breaks several features.");
        }

        if (Setting(config, "xp_cmdshell") is 1)
        {
            Add("xp_cmdshell", 1, "Lets SQL Server run operating system commands; enable only if needed.");
        }

        if (config.TempdbDataFiles == 1 && config.CpuCount > 1)
        {
            Add("tempdb data files", 1, "One tempdb data file on a multi-CPU server causes allocation contention; use one per CPU up to 8.");
        }

        foreach (var db in config.Databases.Where(d => !d.IsReadOnly && d.State == "ONLINE"))
        {
            void AddDb(string setting, object value, string why) =>
                notes.Add(new SqlSettingNote(db.Name, setting, Convert.ToString(value, CultureInfo.InvariantCulture)!, why));

            if (db.IsAutoShrinkOn)
            {
                AddDb("auto shrink", "on", "Shrinking and regrowing fragments indexes and wastes I/O.");
            }

            if (db.IsAutoCloseOn)
            {
                AddDb("auto close", "on", "The database closes when idle and every next connection pays to reopen it.");
            }

            if (db.PageVerify is { } pv && !string.Equals(pv, "CHECKSUM", StringComparison.OrdinalIgnoreCase))
            {
                AddDb("page verify", pv, "CHECKSUM detects corrupted pages; other options miss most corruption.");
            }

            foreach (var f in db.Files.Where(f => f.GrowthPercent is > 0))
            {
                AddDb($"file growth ({f.LogicalName})", $"{f.GrowthPercent}%", "Percent growth gets larger and slower as the file grows; use a fixed size in MB.");
            }

            foreach (var f in db.Files.Where(f => f.GrowthMb is > 0 and < 64 && f.SizeMb >= 1024))
            {
                AddDb($"file growth ({f.LogicalName})", $"{f.GrowthMb} MB", $"Small growth steps on a {f.SizeMb:N0} MB file cause many slow growth events.");
            }
        }

        return notes;
    }
}
