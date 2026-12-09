namespace SysLense.Core.Timeline;

/// <summary>A half-open UTC time window [<see cref="FromUtc"/>, <see cref="ToUtc"/>).</summary>
public readonly record struct TimeRange
{
    /// <summary>Smallest window the UI can zoom into.</summary>
    public static readonly TimeSpan MinimumDuration = TimeSpan.FromMinutes(5);

    /// <summary>Creates a range; both ends are treated as UTC and must be ordered.</summary>
    public TimeRange(DateTime fromUtc, DateTime toUtc)
    {
        if (toUtc <= fromUtc)
        {
            throw new ArgumentException("The end of a time range must be after its start.", nameof(toUtc));
        }

        FromUtc = DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc);
        ToUtc = DateTime.SpecifyKind(toUtc, DateTimeKind.Utc);
    }

    /// <summary>Start (inclusive), UTC.</summary>
    public DateTime FromUtc { get; }

    /// <summary>End (exclusive), UTC.</summary>
    public DateTime ToUtc { get; }

    /// <summary>Length of the window.</summary>
    public TimeSpan Duration => ToUtc - FromUtc;

    /// <summary>The window of length <paramref name="duration"/> ending at <paramref name="nowUtc"/>.</summary>
    public static TimeRange Last(TimeSpan duration, DateTime nowUtc) => new(nowUtc - duration, nowUtc);

    /// <summary>A window between two fractions (0..1) of this one, at least <see cref="MinimumDuration"/> long.</summary>
    public TimeRange Zoom(double fromFraction, double toFraction)
    {
        var a = Math.Clamp(Math.Min(fromFraction, toFraction), 0, 1);
        var b = Math.Clamp(Math.Max(fromFraction, toFraction), 0, 1);
        var from = FromUtc + (Duration * a);
        var to = FromUtc + (Duration * b);
        if (to - from < MinimumDuration)
        {
            var mid = from + ((to - from) / 2);
            from = mid - (MinimumDuration / 2);
            to = mid + (MinimumDuration / 2);
        }

        return new TimeRange(from, to);
    }

    /// <summary>The window <paramref name="factor"/> times longer around the same centre, not extending past <paramref name="nowUtc"/>.</summary>
    public TimeRange ZoomOut(double factor, DateTime nowUtc)
    {
        var half = Duration * factor / 2;
        var mid = FromUtc + (Duration / 2);
        var to = mid + half;
        var from = mid - half;
        if (to > nowUtc)
        {
            from -= to - nowUtc;
            to = nowUtc;
        }

        return new TimeRange(from, to);
    }

    /// <summary>The window moved by <paramref name="fraction"/> of its length (negative = earlier), not past <paramref name="nowUtc"/>.</summary>
    public TimeRange Shift(double fraction, DateTime nowUtc)
    {
        var delta = Duration * fraction;
        var to = ToUtc + delta;
        if (to > nowUtc)
        {
            delta -= to - nowUtc;
        }

        return new TimeRange(FromUtc + delta, ToUtc + delta);
    }

    /// <summary>Fraction (0..1, unclamped) of the window at which <paramref name="timeUtc"/> lies.</summary>
    public double FractionOf(DateTime timeUtc) => (timeUtc - FromUtc) / Duration;

    /// <summary>The time at a fraction of the window.</summary>
    public DateTime TimeAt(double fraction) => FromUtc + (Duration * fraction);
}
