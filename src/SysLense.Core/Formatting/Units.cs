using System.Globalization;

namespace SysLense.Core.Formatting;

/// <summary>Culture-invariant formatting for UI and reports.</summary>
public static class Units
{
    private static readonly string[] s_byteUnits = ["B", "KB", "MB", "GB", "TB", "PB"];

    /// <summary>Bytes with binary multiples (1 KB = 1024 B), e.g. "31.4 GB".</summary>
    public static string Bytes(double bytes)
    {
        if (!double.IsFinite(bytes))
        {
            return "–";
        }

        var unit = 0;
        var value = Math.Abs(bytes);
        while (value >= 1024 && unit < s_byteUnits.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        var sign = bytes < 0 ? "-" : string.Empty;
        return string.Create(CultureInfo.InvariantCulture, $"{sign}{value.ToString(unit == 0 ? "0" : "0.0", CultureInfo.InvariantCulture)} {s_byteUnits[unit]}");
    }

    /// <summary>A number with an appropriate number of decimals and an optional unit, e.g. "4.2 ms".</summary>
    public static string Number(double value, string? unit = null)
    {
        if (!double.IsFinite(value))
        {
            return "–";
        }

        var abs = Math.Abs(value);
        var format = abs >= 100 ? "0" : abs >= 10 ? "0.0" : "0.##";
        var text = value.ToString(format, CultureInfo.InvariantCulture);
        return string.IsNullOrEmpty(unit) ? text : unit == "%" ? text + "%" : $"{text} {unit}";
    }

    /// <summary>A whole count with thousands separators, e.g. "12,345".</summary>
    public static string Count(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>
    /// An event rate in the most readable unit: per second when at least 1/s, else per minute, else per hour
    /// (e.g. "3.5 req/s", "12 req/min", "0.63 req/h"). <paramref name="noun"/> is the counted thing ("req").
    /// </summary>
    public static string Rate(double perSecond, string noun)
    {
        if (!double.IsFinite(perSecond))
        {
            return "–";
        }

        return perSecond >= 1 || perSecond == 0 ? Number(perSecond, noun + "/s")
            : perSecond * 60 >= 1 ? Number(perSecond * 60, noun + "/min")
            : Number(perSecond * 3600, noun + "/h");
    }

    /// <summary>A time in milliseconds: "830 ms" below a second, else a duration ("11.3 s", "4 min").</summary>
    public static string Milliseconds(double ms) =>
        !double.IsFinite(ms) ? "–"
        : Math.Abs(ms) < 1000 ? Number(ms, "ms")
        : Math.Abs(ms) < 60_000 ? Number(ms / 1000, "s")
        : Duration(TimeSpan.FromMilliseconds(ms));

    /// <summary>An axis tick label with as many decimals as the tick step needs, so labels line up ("0", "2.5", "5.0").</summary>
    public static string Tick(double value, double step, string? unit = null)
    {
        if (!double.IsFinite(value) || !double.IsFinite(step) || step <= 0)
        {
            return Number(value, unit);
        }

        // The fewest decimals that represent the step exactly (25 → 0, 2.5 → 1, 0.25 → 2).
        var decimals = 0;
        while (decimals < 6 && Math.Abs((step * Math.Pow(10, decimals)) - Math.Round(step * Math.Pow(10, decimals))) > 1e-6)
        {
            decimals++;
        }
        var text = value.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        return string.IsNullOrEmpty(unit) ? text : unit == "%" ? text + "%" : $"{text} {unit}";
    }

    /// <summary>A compact duration such as "45 s", "12 min", "3 h 5 min", "2 d 4 h".</summary>
    public static string Duration(TimeSpan span)
    {
        var d = span.Duration();
        return d.TotalSeconds < 60 ? string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalSeconds} s")
            : d.TotalMinutes < 90 ? string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalMinutes} min")
            : d.TotalHours < 48 ? string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalHours} h {d.Minutes} min")
            : string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalDays} d {d.Hours} h");
    }

    /// <summary>"3 min ago", or "never".</summary>
    public static string Ago(DateTime? utc, DateTime nowUtc) =>
        utc is { } t ? Duration(nowUtc - t) + " ago" : "never";
}
