using System.Globalization;

namespace SysLense.Core.HealthCheck;

/// <summary>
/// Health check settings (SPEC §6): business hours, the thresholds of the rules, and the optional daily run.
/// Bound from the App's configuration section <c>SysLense:Health</c> and edited on the Settings page.
/// </summary>
public sealed class HealthSettings
{
    /// <summary>Working days, in the server's local time: a range ("Mon-Fri") or a list ("Mon,Tue,Sat").</summary>
    public string BusinessDays { get; set; } = "Mon-Fri";

    /// <summary>Start of business hours, server local time.</summary>
    public TimeOnly BusinessStart { get; set; } = new(8, 0);

    /// <summary>End of business hours, server local time.</summary>
    public TimeOnly BusinessEnd { get; set; } = new(18, 0);

    /// <summary>A CPU burst is a run of minutes at or above this CPU %, …</summary>
    public int CpuBurstPct { get; set; } = 60;

    /// <summary>… lasting at least this many minutes.</summary>
    public int CpuBurstMinutes { get; set; } = 5;

    /// <summary>A page life expectancy drop of at least this % (from the highest value of the 30 minutes before) is a collapse.</summary>
    public int PageLifeDropPct { get; set; } = 75;

    /// <summary>Memory is overcommitted when committed memory reaches this % of physical RAM.</summary>
    public int MemoryCommitPct { get; set; } = 100;

    /// <summary>"SQL Server holds almost all RAM": its memory reaches this % of physical RAM.</summary>
    public int SqlMemorySharePct { get; set; } = 75;

    /// <summary>A disk that fills up within this many days is a warning …</summary>
    public int DiskFullWarnDays { get; set; } = 90;

    /// <summary>… and within this many days, urgent.</summary>
    public int DiskFullUrgentDays { get; set; } = 30;

    /// <summary>A query is slow when its average duration is at least this many milliseconds.</summary>
    public int SlowQueryMs { get; set; } = 1000;

    /// <summary>A job run of at least this many minutes is heavy (overlaps and business hours matter).</summary>
    public int HeavyJobMinutes { get; set; } = 15;

    /// <summary>A heap needs attention with at least this % of forwarded records.</summary>
    public int ForwardedRecordsPct { get; set; } = 10;

    /// <summary>A table scanned at least this many times a day is "scanned constantly".</summary>
    public int TableScansPerDay { get; set; } = 500;

    /// <summary>An index read at least this many times a day is "heavily used".</summary>
    public int IndexReadsPerDay { get; set; } = 1000;

    /// <summary>Of two URLs called together, one is "much slower" when it takes at least this many times as long.</summary>
    public int SlowerRatio { get; set; } = 3;

    /// <summary>SQL Agent job history should reach back at least this many days.</summary>
    public int JobHistoryMinDays { get; set; } = 14;

    /// <summary>Run the health check every day, by itself.</summary>
    public bool DailyRun { get; set; }

    /// <summary>When the daily run starts, server local time.</summary>
    public TimeOnly DailyAt { get; set; } = new(6, 0);

    /// <summary>How many days the daily run looks back.</summary>
    public int DailyPeriodDays { get; set; } = 1;

    /// <summary>The business hours these settings describe.</summary>
    public BusinessHours Hours => BusinessHours.TryParse(BusinessDays, BusinessStart, BusinessEnd, out var hours, out _) ? hours : BusinessHours.Default;

    /// <summary>A copy (settings are edited on a copy, then saved).</summary>
    public HealthSettings Clone() => (HealthSettings)MemberwiseClone();

    /// <summary>Problems with these settings, one line each, prefixed with the setting's name.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        void Range(string name, int value, int min, int max)
        {
            if (value < min || value > max)
            {
                errors.Add(string.Create(CultureInfo.InvariantCulture, $"Health:{name} must be between {min} and {max} (was {value})."));
            }
        }

        if (!BusinessHours.TryParse(BusinessDays, BusinessStart, BusinessEnd, out _, out var error))
        {
            errors.Add("Health:" + error);
        }

        Range(nameof(CpuBurstPct), CpuBurstPct, 10, 100);
        Range(nameof(CpuBurstMinutes), CpuBurstMinutes, 1, 240);
        Range(nameof(PageLifeDropPct), PageLifeDropPct, 10, 100);
        Range(nameof(MemoryCommitPct), MemoryCommitPct, 50, 400);
        Range(nameof(SqlMemorySharePct), SqlMemorySharePct, 10, 100);
        Range(nameof(DiskFullUrgentDays), DiskFullUrgentDays, 1, 3650);
        Range(nameof(DiskFullWarnDays), DiskFullWarnDays, DiskFullUrgentDays, 3650);
        Range(nameof(SlowQueryMs), SlowQueryMs, 10, 3_600_000);
        Range(nameof(HeavyJobMinutes), HeavyJobMinutes, 1, 1440);
        Range(nameof(ForwardedRecordsPct), ForwardedRecordsPct, 1, 100);
        Range(nameof(TableScansPerDay), TableScansPerDay, 1, 100_000_000);
        Range(nameof(IndexReadsPerDay), IndexReadsPerDay, 1, 100_000_000);
        Range(nameof(SlowerRatio), SlowerRatio, 2, 1000);
        Range(nameof(JobHistoryMinDays), JobHistoryMinDays, 1, 365);
        Range(nameof(DailyPeriodDays), DailyPeriodDays, 1, 45);
        return errors;
    }
}

/// <summary>Business hours in the server's local time: the days of the week, and a start and end time on each.</summary>
public sealed record BusinessHours(IReadOnlySet<DayOfWeek> Days, TimeOnly Start, TimeOnly End)
{
    private static readonly string[] s_names = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];

    /// <summary>Monday to Friday, 08:00–18:00.</summary>
    public static BusinessHours Default { get; } =
        new(new HashSet<DayOfWeek> { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday }, new(8, 0), new(18, 0));

    /// <summary>Parses days like "Mon-Fri" or "Mon,Wed,Sat" (English three-letter names, case-insensitive).</summary>
    public static bool TryParse(string? days, TimeOnly start, TimeOnly end, out BusinessHours hours, out string error)
    {
        hours = Default;
        error = string.Empty;
        if (end <= start)
        {
            error = "BusinessEnd must be after BusinessStart.";
            return false;
        }

        var set = new HashSet<DayOfWeek>();
        foreach (var part in (days ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var range = part.Split('-', StringSplitOptions.TrimEntries);
            if (range.Length is < 1 or > 2 || Day(range[0]) is not { } first || Day(range[^1]) is not { } last)
            {
                error = $"BusinessDays: \"{part}\" is not a day or a range of days such as Mon-Fri.";
                return false;
            }

            for (var d = (int)first; ; d = (d + 1) % 7)
            {
                set.Add((DayOfWeek)d);
                if (d == (int)last)
                {
                    break;
                }
            }
        }

        if (set.Count == 0)
        {
            error = "BusinessDays must name at least one day, e.g. Mon-Fri.";
            return false;
        }

        hours = new BusinessHours(set, start, end);
        return true;
    }

    /// <summary>True when <paramref name="local"/> (server local time) is within business hours.</summary>
    public bool Contains(DateTime local) => Days.Contains(local.DayOfWeek) && TimeOnly.FromDateTime(local) >= Start && TimeOnly.FromDateTime(local) < End;

    /// <summary>How much of [<paramref name="fromLocal"/>, <paramref name="toLocal"/>) falls in business hours.</summary>
    public TimeSpan Overlap(DateTime fromLocal, DateTime toLocal)
    {
        var total = TimeSpan.Zero;
        for (var day = fromLocal.Date; day < toLocal; day = day.AddDays(1))
        {
            if (!Days.Contains(day.DayOfWeek))
            {
                continue;
            }

            var open = day + Start.ToTimeSpan();
            var close = day + End.ToTimeSpan();
            var from = fromLocal > open ? fromLocal : open;
            var to = toLocal < close ? toLocal : close;
            if (to > from)
            {
                total += to - from;
            }
        }

        return total;
    }

    /// <summary>"Mon–Fri 08:00–18:00".</summary>
    public override string ToString()
    {
        var ordered = Enumerable.Range(1, 7).Select(i => (DayOfWeek)(i % 7)).Where(Days.Contains).ToList();
        var contiguous = ordered.Count > 2 && ordered.Zip(ordered.Skip(1)).All(p => ((int)p.First + 1) % 7 == (int)p.Second);
        var days = contiguous ? $"{s_names[(int)ordered[0]]}–{s_names[(int)ordered[^1]]}" : string.Join(", ", ordered.Select(d => s_names[(int)d]));
        return string.Create(CultureInfo.InvariantCulture, $"{days} {Start:HH:mm}–{End:HH:mm}");
    }

    private static DayOfWeek? Day(string text)
    {
        var i = Array.FindIndex(s_names, n => n.Equals(text.Length >= 3 ? text[..3] : text, StringComparison.OrdinalIgnoreCase));
        return i < 0 ? null : (DayOfWeek)i;
    }
}
