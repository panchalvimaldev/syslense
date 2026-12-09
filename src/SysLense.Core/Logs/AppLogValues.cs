using System.Globalization;
using System.Text.RegularExpressions;
using SysLense.Contracts.Payloads;

namespace SysLense.Core.Logs;

/// <summary>Parses the values custom log patterns capture: levels, timestamps, durations, sizes and speeds.</summary>
public static partial class AppLogValues
{
    /// <summary>Normalised level (<see cref="AppLogLevels"/>), or null if <paramref name="text"/> is not a known level.</summary>
    public static string? Level(string? text) => text?.Trim().ToUpperInvariant() switch
    {
        null or "" => null,
        "TRACE" or "VERBOSE" or "VRB" or "TRC" or "FINEST" or "FINER" => AppLogLevels.Trace,
        "DEBUG" or "DBG" or "FINE" => AppLogLevels.Debug,
        "INFO" or "INFORMATION" or "INF" or "NOTICE" or "I" => AppLogLevels.Information,
        "WARN" or "WARNING" or "WRN" or "W" => AppLogLevels.Warning,
        "ERROR" or "ERR" or "FAIL" or "FAILURE" or "SEVERE" or "E" => AppLogLevels.Error,
        "FATAL" or "CRITICAL" or "CRIT" or "FTL" or "ALERT" or "EMERG" or "EMERGENCY" or "PANIC" or "F" or "C" => AppLogLevels.Critical,
        _ => null,
    };

    /// <summary>
    /// Parses a timestamp to UTC. With <paramref name="formats"/>, only those exact formats are accepted; otherwise
    /// ISO 8601 and "yyyy-MM-dd HH:mm:ss[.,fff]". Text without an offset is in <paramref name="zone"/>.
    /// </summary>
    public static bool TryTimestamp(string? text, IReadOnlyList<string> formats, TimeZoneInfo zone, out DateTime utc)
    {
        utc = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var t = text.Trim();
        const DateTimeStyles styles = DateTimeStyles.RoundtripKind | DateTimeStyles.AllowWhiteSpaces;
        DateTime value;
        if (formats.Count > 0)
        {
            if (!DateTime.TryParseExact(t, [.. formats], CultureInfo.InvariantCulture, styles, out value))
            {
                return false;
            }
        }
        else
        {
            // "2025-11-25 04:00:01,123" (log4net/NLog) → "2025-11-25 04:00:01.123".
            t = CommaFraction().Replace(t, ".$1");
            if (!IsoLike().IsMatch(t) || !DateTime.TryParse(t, CultureInfo.InvariantCulture, styles, out value))
            {
                return false;
            }
        }

        utc = value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => ToUtc(value, zone),
        };
        return true;
    }

    /// <summary>Converts a wall-clock time in <paramref name="zone"/> to UTC; times skipped by a DST change use the standard offset.</summary>
    public static DateTime ToUtc(DateTime wallClock, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        if (zone == TimeZoneInfo.Utc)
        {
            return DateTime.SpecifyKind(unspecified, DateTimeKind.Utc);
        }

        try
        {
            return TimeZoneInfo.ConvertTimeToUtc(unspecified, zone);
        }
        catch (ArgumentException)
        {
            return DateTime.SpecifyKind(unspecified - zone.BaseUtcOffset, DateTimeKind.Utc);
        }
    }

    /// <summary>Resolves "Local" (or empty), "UTC" or a Windows / IANA time zone id; null if unknown.</summary>
    public static TimeZoneInfo? Zone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Equals("Local", StringComparison.OrdinalIgnoreCase))
        {
            return TimeZoneInfo.Local;
        }

        if (id.Equals("UTC", StringComparison.OrdinalIgnoreCase) || id.Equals("Z", StringComparison.OrdinalIgnoreCase))
        {
            return TimeZoneInfo.Utc;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return null;
        }
    }

    /// <summary>
    /// Duration in milliseconds: "1500" (in <paramref name="bareUnitMs"/>), "250ms", "1.5s", "2m 3s", "1h 13m 29s",
    /// "3.2 seconds", "12 minutes", "00:21:42", "00:21:42.250", "21:42" (minutes:seconds).
    /// </summary>
    public static double? DurationMs(string? text, double bareUnitMs = 1)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var t = text.Trim();
        if (Number(t) is { } bare)
        {
            return bare * bareUnitMs;
        }

        var clock = Clock().Match(t);
        if (clock.Success)
        {
            var parts = clock.Groups["parts"].Captures.Select(c => double.Parse(c.Value, CultureInfo.InvariantCulture)).ToList();
            var seconds = Number(clock.Groups["last"].Value) ?? 0;
            var total = parts.Count == 2 ? (parts[0] * 3600) + (parts[1] * 60) + seconds : (parts[0] * 60) + seconds;
            if (clock.Groups["days"].Success)
            {
                total += double.Parse(clock.Groups["days"].Value, CultureInfo.InvariantCulture) * 86400;
            }

            return total * 1000;
        }

        var units = UnitParts().Matches(t);
        if (units.Count == 0 || UnitParts().Replace(t, string.Empty).Trim(' ', ',').Length > 0)
        {
            return null;
        }

        double ms = 0;
        foreach (Match m in units)
        {
            var n = Number(m.Groups["n"].Value) ?? 0;
            ms += n * m.Groups["u"].Value.ToLowerInvariant() switch
            {
                "ms" or "msec" or "msecs" or "millisecond" or "milliseconds" => 1,
                "s" or "sec" or "secs" or "second" or "seconds" => 1000,
                "m" or "min" or "mins" or "minute" or "minutes" => 60_000,
                "h" or "hr" or "hrs" or "hour" or "hours" => 3_600_000,
                _ => 86_400_000,
            };
        }

        return ms;
    }

    /// <summary>Size in bytes: "12345", "12,345 bytes", "350MB", "1.2 GB", "1.5 GiB" (K/M/G/T are binary multiples, as Windows shows them).</summary>
    public static long? SizeBytes(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var m = Size().Match(text.Trim());
        if (!m.Success || Number(m.Groups["n"].Value) is not { } n)
        {
            return null;
        }

        var factor = Multiplier(m.Groups["p"].Value);
        return (long)Math.Round(n * factor);
    }

    /// <summary>Throughput in bytes per second: "2.28 MB/s", "800 KB/sec", "100 Mbps" / "100 Mbit/s" (bits, decimal).</summary>
    public static double? BytesPerSecond(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var m = Speed().Match(text.Trim());
        if (!m.Success || Number(m.Groups["n"].Value) is not { } n)
        {
            return null;
        }

        if (m.Groups["bits"].Success)
        {
            var p = m.Groups["bp"].Value.ToUpperInvariant();
            var bits = p switch { "K" => 1e3, "M" => 1e6, "G" => 1e9, _ => 1 };
            return n * bits / 8;
        }

        return n * Multiplier(m.Groups["p"].Value);
    }

    /// <summary>A plain number with '.' decimals and optional ',' thousands separators ("12,345.6").</summary>
    public static double? Number(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var t = text.Trim();
        if (PlainNumber().IsMatch(t))
        {
            return double.Parse(t.Replace(",", string.Empty, StringComparison.Ordinal), NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        // "41,3" (decimal comma, no thousands grouping).
        return DecimalComma().IsMatch(t) ? double.Parse(t.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture) : null;
    }

    private static double Multiplier(string prefix) => prefix.ToUpperInvariant() switch
    {
        "K" => 1024d,
        "M" => 1024d * 1024,
        "G" => 1024d * 1024 * 1024,
        "T" => 1024d * 1024 * 1024 * 1024,
        _ => 1,
    };

    [GeneratedRegex(@"(?<=:\d{2}),(\d{1,7})\b", RegexOptions.CultureInvariant)]
    private static partial Regex CommaFraction();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}[T ]\d{1,2}:\d{2}", RegexOptions.CultureInvariant)]
    private static partial Regex IsoLike();

    [GeneratedRegex(@"^(?:(?<days>\d+)\.)?(?:(?<parts>\d{1,2}):){1,2}(?<last>\d{1,2}(?:[.,]\d+)?)$", RegexOptions.CultureInvariant)]
    private static partial Regex Clock();

    [GeneratedRegex(@"(?<n>\d+(?:[.,]\d+)?)\s*(?<u>milliseconds?|msecs?|ms|seconds?|secs?|s|minutes?|mins?|m|hours?|hrs?|h|days?|d)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnitParts();

    [GeneratedRegex(@"^(?<n>\d+(?:,\d{3})*(?:\.\d+)?|\d+,\d+)\s*(?:(?<p>[KMGT])i?B|B|bytes?)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Size();

    [GeneratedRegex(@"^(?<n>\d+(?:,\d{3})*(?:\.\d+)?|\d+,\d+)\s*(?:(?<p>[KkMGT]?)i?B(?:/s|/sec|ps)|(?<bits>(?<bp>[KkMG]?)(?:bit/s|bps|b/s)))$", RegexOptions.CultureInvariant)]
    private static partial Regex Speed();

    [GeneratedRegex(@"^-?\d+(?:,\d{3})*(?:\.\d+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex PlainNumber();

    [GeneratedRegex(@"^-?\d+,\d{1,2}$|^-?\d+,\d{4,}$", RegexOptions.CultureInvariant)]
    private static partial Regex DecimalComma();
}
