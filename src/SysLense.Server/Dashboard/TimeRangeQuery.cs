using System.Globalization;
using SysLense.Core.Timeline;

namespace SysLense.Server.Dashboard;

/// <summary>The from/to query-string format shared by the Timeline and Requests pages.</summary>
internal static class TimeRangeQuery
{
    public static string Format(DateTime utc) => utc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    public static TimeRange? TryParse(string? from, string? to)
    {
        const DateTimeStyles styles = DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal;
        if (DateTime.TryParse(from, CultureInfo.InvariantCulture, styles, out var f)
            && DateTime.TryParse(to, CultureInfo.InvariantCulture, styles, out var t) && t > f)
        {
            return new TimeRange(f, t);
        }

        return null;
    }

    public static string Label(TimeRange r, TimeZoneInfo zone)
    {
        var from = TimeZoneInfo.ConvertTimeFromUtc(r.FromUtc, zone);
        var to = TimeZoneInfo.ConvertTimeFromUtc(r.ToUtc, zone);
        var toFormat = from.Date == to.Date ? "HH:mm" : "dd MMM yyyy HH:mm";
        return $"{from.ToString("dd MMM yyyy HH:mm", CultureInfo.InvariantCulture)} – {to.ToString(toFormat, CultureInfo.InvariantCulture)}, {DisplayTimeZone.Label(zone, r.ToUtc)}";
    }
}
