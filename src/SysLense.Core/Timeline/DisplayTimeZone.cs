using System.Globalization;

namespace SysLense.Core.Timeline;

/// <summary>Resolves the monitored server's time zone for display; falls back to UTC if unknown on this machine.</summary>
public static class DisplayTimeZone
{
    /// <summary>The time zone for <paramref name="timeZoneId"/>, or UTC if it is null or not known here.</summary>
    public static TimeZoneInfo Resolve(string? timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId))
        {
            return TimeZoneInfo.Utc;
        }

        return TimeZoneInfo.TryFindSystemTimeZoneById(timeZoneId, out var zone) ? zone : TimeZoneInfo.Utc;
    }

    /// <summary>Short label such as "GMT Standard Time (UTC+00:00)".</summary>
    public static string Label(TimeZoneInfo zone, DateTime atUtc)
    {
        var offset = zone.GetUtcOffset(atUtc);
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        return string.Create(CultureInfo.InvariantCulture,
            $"{(zone == TimeZoneInfo.Utc ? "UTC" : zone.Id)} (UTC{sign}{offset.Duration():hh\\:mm})");
    }
}
