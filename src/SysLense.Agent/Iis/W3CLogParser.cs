using System.Globalization;

namespace SysLense.Agent.Iis;

/// <summary>Column layout from a <c>#Fields:</c> directive. Field names are matched case-insensitively.</summary>
internal sealed class W3CFields
{
    private W3CFields(string directive, IReadOnlyList<string> names)
    {
        Directive = directive;
        Names = names;
        int Find(params string[] candidates)
        {
            foreach (var c in candidates)
            {
                for (var i = 0; i < names.Count; i++)
                {
                    if (string.Equals(names[i], c, StringComparison.OrdinalIgnoreCase))
                    {
                        return i;
                    }
                }
            }

            return -1;
        }

        Date = Find("date");
        Time = Find("time");
        Method = Find("cs-method");
        Stem = Find("cs-uri-stem");
        Query = Find("cs-uri-query");
        User = Find("cs-username");
        ClientIp = Find("c-ip");
        ForwardedFor = Find("x-forwarded-for", "cs(x-forwarded-for)", "cf-connecting-ip", "cs(cf-connecting-ip)");
        UserAgent = Find("cs(user-agent)");
        Host = Find("cs-host");
        Status = Find("sc-status");
        SubStatus = Find("sc-substatus");
        Win32Status = Find("sc-win32-status");
        BytesSent = Find("sc-bytes");
        BytesReceived = Find("cs-bytes");
        TimeTaken = Find("time-taken");
    }

    /// <summary>The directive line as read (persisted with the tail position).</summary>
    public string Directive { get; }

    public IReadOnlyList<string> Names { get; }

    public int Date { get; }

    public int Time { get; }

    public int Method { get; }

    public int Stem { get; }

    public int Query { get; }

    public int User { get; }

    public int ClientIp { get; }

    public int ForwardedFor { get; }

    public int UserAgent { get; }

    public int Host { get; }

    public int Status { get; }

    public int SubStatus { get; }

    public int Win32Status { get; }

    public int BytesSent { get; }

    public int BytesReceived { get; }

    public int TimeTaken { get; }

    /// <summary>True when every field needed to aggregate a request is present.</summary>
    public bool IsUsable => Date >= 0 && Time >= 0 && Stem >= 0 && Status >= 0;

    /// <summary>Parses <c>#Fields: date time …</c>; null if the line is not a Fields directive.</summary>
    public static W3CFields? TryParse(string line)
    {
        const string Prefix = "#Fields:";
        if (!line.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var names = line[Prefix.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new W3CFields(line.TrimEnd(), names);
    }
}

/// <summary>One parsed request line. Strings are as logged except that <c>-</c> becomes null.</summary>
internal readonly record struct W3CEntry(
    DateTime TimestampUtc,
    string Method,
    string Stem,
    string? Query,
    string? User,
    string? ClientIp,
    string? UserAgent,
    string? Host,
    int Status,
    int SubStatus,
    int Win32Status,
    long? BytesSent,
    long? BytesReceived,
    int? TimeTakenMs);

/// <summary>Allocation-light W3C extended log line parser (IIS writes timestamps in UTC).</summary>
internal static class W3CLogParser
{
    private const int MaxFields = 64;

    /// <summary>Parses a request line. Returns false for malformed lines (wrong column count, bad date or status).</summary>
    public static bool TryParse(string line, W3CFields fields, out W3CEntry entry)
    {
        entry = default;
        if (!fields.IsUsable || line.Length == 0 || line[0] == '#')
        {
            return false;
        }

        Span<Range> parts = stackalloc Range[MaxFields];
        var span = line.AsSpan().TrimEnd();
        var count = span.Split(parts, ' ');
        if (count != fields.Names.Count)
        {
            return false;
        }

        ReadOnlySpan<char> Field(Span<Range> p, int index, ReadOnlySpan<char> s) => index < 0 ? "-" : s[p[index]];

        if (!TryParseTimestamp(Field(parts, fields.Date, span), Field(parts, fields.Time, span), out var ts)
            || !int.TryParse(Field(parts, fields.Status, span), NumberStyles.None, CultureInfo.InvariantCulture, out var status))
        {
            return false;
        }

        var stem = Text(Field(parts, fields.Stem, span));
        if (stem is null)
        {
            return false;
        }

        var forwarded = FirstForwardedIp(Field(parts, fields.ForwardedFor, span));
        entry = new W3CEntry(
            ts,
            Text(Field(parts, fields.Method, span)) ?? "-",
            stem,
            Text(Field(parts, fields.Query, span)),
            Text(Field(parts, fields.User, span)),
            forwarded ?? Text(Field(parts, fields.ClientIp, span)),
            Text(Field(parts, fields.UserAgent, span))?.Replace('+', ' '),
            Text(Field(parts, fields.Host, span)),
            status,
            Int(Field(parts, fields.SubStatus, span)) ?? 0,
            Int(Field(parts, fields.Win32Status, span)) ?? 0,
            fields.BytesSent < 0 ? null : Long(Field(parts, fields.BytesSent, span)),
            fields.BytesReceived < 0 ? null : Long(Field(parts, fields.BytesReceived, span)),
            fields.TimeTaken < 0 ? null : Int(Field(parts, fields.TimeTaken, span)));
        return true;
    }

    internal static bool TryParseTimestamp(ReadOnlySpan<char> date, ReadOnlySpan<char> time, out DateTime utc)
    {
        utc = default;
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            || !TimeOnly.TryParseExact(time, ["HH:mm:ss", "HH:mm:ss.fff"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
        {
            return false;
        }

        utc = d.ToDateTime(t, DateTimeKind.Utc);
        return true;
    }

    private static string? Text(ReadOnlySpan<char> value) => value is "-" || value.IsEmpty ? null : value.ToString();

    private static int? Int(ReadOnlySpan<char> value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static long? Long(ReadOnlySpan<char> value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;

    /// <summary>First address of an X-Forwarded-For style value (<c>10.0.0.5,+10.0.0.1</c>); null if absent.</summary>
    private static string? FirstForwardedIp(ReadOnlySpan<char> value)
    {
        if (value is "-" || value.IsEmpty)
        {
            return null;
        }

        var comma = value.IndexOf(',');
        var first = (comma >= 0 ? value[..comma] : value).Trim().Trim('+');
        return first.IsEmpty ? null : first.ToString();
    }
}
