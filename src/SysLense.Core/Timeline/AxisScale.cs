using System.Globalization;

namespace SysLense.Core.Timeline;

/// <summary>A "nice" linear value axis: rounded upper bound and tick step.</summary>
/// <param name="Max">Rounded axis maximum (the axis starts at 0).</param>
/// <param name="Step">Tick step.</param>
public sealed record AxisScale(double Max, double Step)
{
    /// <summary>Tick values from 0 to <see cref="Max"/>.</summary>
    public IReadOnlyList<double> Ticks
    {
        get
        {
            var ticks = new List<double>();
            for (var v = 0.0; v <= Max + (Step / 1000); v += Step)
            {
                ticks.Add(Math.Round(v, 10));
            }

            return ticks;
        }
    }

    /// <summary>
    /// Axis from 0 covering <paramref name="dataMax"/> with about <paramref name="targetTicks"/> ticks. A
    /// <paramref name="floorMax"/> keeps e.g. percent axes at 100 even when values are low.
    /// </summary>
    public static AxisScale Nice(double dataMax, int targetTicks = 4, double floorMax = 0)
    {
        var max = Math.Max(double.IsFinite(dataMax) ? dataMax : 0, floorMax);
        if (max <= 0)
        {
            return new AxisScale(1, 0.25);
        }

        var rawStep = max / Math.Max(1, targetTicks);
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(rawStep)));
        var normalized = rawStep / magnitude;
        var nice = normalized switch
        {
            <= 1 => 1,
            <= 2 => 2,
            <= 2.5 => 2.5,
            <= 5 => 5,
            _ => 10,
        };
        var step = nice * magnitude;
        return new AxisScale(Math.Ceiling((max / step) - 1e-9) * step, step);
    }
}

/// <summary>A labelled tick on the time axis.</summary>
/// <param name="TimeUtc">Tick time, UTC.</param>
/// <param name="Label">Label in the display time zone.</param>
public sealed record TimeTick(DateTime TimeUtc, string Label);

/// <summary>Generates time-axis ticks aligned to round local times in the display time zone.</summary>
public static class TimeTicks
{
    private static readonly TimeSpan[] s_steps =
    [
        TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10),
        TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30), TimeSpan.FromHours(1), TimeSpan.FromHours(2),
        TimeSpan.FromHours(3), TimeSpan.FromHours(6), TimeSpan.FromHours(12), TimeSpan.FromDays(1),
        TimeSpan.FromDays(2), TimeSpan.FromDays(7),
    ];

    /// <summary>At most <paramref name="maxTicks"/> ticks inside <paramref name="range"/>.</summary>
    public static IReadOnlyList<TimeTick> Generate(TimeRange range, TimeZoneInfo zone, int maxTicks = 8)
    {
        var step = s_steps.FirstOrDefault(s => range.Duration / s <= maxTicks, s_steps[^1]);
        var localFrom = TimeZoneInfo.ConvertTimeFromUtc(range.FromUtc, zone);
        var start = Align(localFrom, step);
        var withDate = range.Duration > TimeSpan.FromHours(20) || localFrom.Date != TimeZoneInfo.ConvertTimeFromUtc(range.ToUtc, zone).Date;
        var format = step >= TimeSpan.FromDays(1) ? "dd MMM" : withDate ? "dd MMM HH:mm" : "HH:mm";

        var ticks = new List<TimeTick>();
        for (var local = start; ticks.Count < 100; local += step)
        {
            if (zone.IsInvalidTime(local))
            {
                continue;
            }

            var utc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone);
            if (utc >= range.ToUtc)
            {
                break;
            }

            if (utc >= range.FromUtc)
            {
                ticks.Add(new TimeTick(utc, local.ToString(format, CultureInfo.InvariantCulture)));
            }
        }

        return ticks;
    }

    private static DateTime Align(DateTime local, TimeSpan step)
    {
        if (step >= TimeSpan.FromDays(1))
        {
            return local.Date;
        }

        var ticks = local.Ticks - (local.Ticks % step.Ticks);
        return new DateTime(ticks, DateTimeKind.Unspecified);
    }
}
