using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Sql;

/// <summary>A raw ERRORLOG line: server local time, source (spid / Server / Logon) and text.</summary>
internal readonly record struct ErrorLogLine(DateTime Local, string Source, string Text);

/// <summary>
/// Parses SQL Server ERRORLOG text and keeps the entries worth keeping (SPEC §5.3): errors with severity ≥ 16,
/// I/O problems, deadlocks, restarts, memory paging and failed logins. Failed logins keep only the reason:
/// user names and client addresses are dropped (SPEC §12). Deadlock graphs are reduced to one entry each.
/// </summary>
internal static partial class SqlErrorLogParser
{
    /// <summary>Parses complete lines; continuation lines (no timestamp) are appended to the previous line.</summary>
    public static IReadOnlyList<ErrorLogLine> ParseLines(string text)
    {
        var lines = new List<ErrorLogLine>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var m = LinePattern().Match(line);
            if (m.Success && DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd HH:mm:ss.ff", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
            {
                lines.Add(new ErrorLogLine(t, m.Groups[2].Value, m.Groups[3].Value.Trim()));
            }
            else if (lines.Count > 0 && line.Length > 0)
            {
                var last = lines[^1];
                lines[^1] = last with { Text = last.Text + " " + line.Trim() };
            }
        }

        return lines;
    }

    /// <summary>Turns lines into categorised entries; times are converted with <paramref name="toUtc"/>.</summary>
    public static IReadOnlyList<SqlErrorLogEntry> Classify(IReadOnlyList<ErrorLogLine> lines, Func<DateTime, DateTime> toUtc)
    {
        var entries = new List<SqlErrorLogEntry>();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var error = ErrorHeader().Match(line.Text);
            if (error.Success)
            {
                var number = int.Parse(error.Groups[1].Value, CultureInfo.InvariantCulture);
                var severity = int.Parse(error.Groups[2].Value, CultureInfo.InvariantCulture);

                // The message is the next line from the same source at the same time.
                var message = string.Empty;
                if (i + 1 < lines.Count && lines[i + 1].Source == line.Source && lines[i + 1].Local == line.Local && !ErrorHeader().IsMatch(lines[i + 1].Text))
                {
                    message = lines[++i].Text;
                }

                var entry = FromError(line, number, severity, message, toUtc);
                if (entry is not null)
                {
                    entries.Add(entry);
                }

                continue;
            }

            var category = CategoryOf(line.Text);
            if (category is not null)
            {
                var text = category == SqlErrorLogCategories.LoginFailed ? LoginFailedText(line.Text)
                    : category == SqlErrorLogCategories.Deadlock ? "Deadlock detected (deadlock graph written to the error log)."
                    : Truncate(line.Text);
                entries.Add(new SqlErrorLogEntry(toUtc(line.Local), line.Source, category, null, null, text));
            }
        }

        return entries;
    }

    private static SqlErrorLogEntry? FromError(ErrorLogLine header, int number, int severity, string message, Func<DateTime, DateTime> toUtc)
    {
        string? category = number is 823 or 824 or 825 or 833 ? SqlErrorLogCategories.Io
            : number == 1205 ? SqlErrorLogCategories.Deadlock
            : number == 18456 ? SqlErrorLogCategories.LoginFailed
            : number is 701 or 802 or 8645 or 17890 ? SqlErrorLogCategories.Memory
            : severity >= 16 ? SqlErrorLogCategories.Error
            : CategoryOf(message);
        if (category is null)
        {
            return null;
        }

        var text = category == SqlErrorLogCategories.LoginFailed ? LoginFailedText(message) : Truncate(message.Length > 0 ? message : header.Text);
        return new SqlErrorLogEntry(toUtc(header.Local), header.Source, category, number, severity, text);
    }

    private static string? CategoryOf(string text)
    {
        if (text.StartsWith("deadlock-list", StringComparison.OrdinalIgnoreCase))
        {
            return SqlErrorLogCategories.Deadlock;
        }

        if (text.Contains("I/O requests taking longer than 15 seconds", StringComparison.OrdinalIgnoreCase)
            || text.Contains("stalled I/O", StringComparison.OrdinalIgnoreCase))
        {
            return SqlErrorLogCategories.Io;
        }

        if (text.StartsWith("SQL Server is starting", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("SQL Server is terminating", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("SQL Server shutdown", StringComparison.OrdinalIgnoreCase))
        {
            return SqlErrorLogCategories.Restart;
        }

        if (text.Contains("significant part of sql server process memory has been paged out", StringComparison.OrdinalIgnoreCase))
        {
            return SqlErrorLogCategories.Memory;
        }

        return text.StartsWith("Login failed", StringComparison.OrdinalIgnoreCase) ? SqlErrorLogCategories.LoginFailed : null;
    }

    /// <summary>"Login failed for user 'x'. Reason: Password did not match… [CLIENT: 10.0.0.1]" → "Login failed. Reason: Password did not match…".</summary>
    internal static string LoginFailedText(string text)
    {
        var reason = text.IndexOf("Reason:", StringComparison.OrdinalIgnoreCase);
        var r = reason >= 0 ? text[reason..] : string.Empty;
        r = ClientSuffix().Replace(r, string.Empty);
        r = QuotedName().Replace(r, "'?'").Trim();
        return r.Length == 0 ? "Login failed." : Truncate("Login failed. " + r);
    }

    private static string Truncate(string text) => text.Length <= 2000 ? text : text[..2000];

    [GeneratedRegex(@"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{2})\s+(\S+)\s+(.*)$")]
    private static partial Regex LinePattern();

    [GeneratedRegex(@"^Error:\s*(\d+),\s*Severity:\s*(\d+),\s*State:\s*\d+\.?$")]
    private static partial Regex ErrorHeader();

    [GeneratedRegex(@"\s*\[CLIENT:[^\]]*\]")]
    private static partial Regex ClientSuffix();

    [GeneratedRegex(@"'[^']*'")]
    private static partial Regex QuotedName();
}

/// <summary>Where the error log tail stopped. The creation time identifies the file across log cycling.</summary>
internal sealed record ErrorLogTailState(string Path, long Position, long CreatedTicks);

[JsonSerializable(typeof(ErrorLogTailState))]
internal sealed partial class SqlStateJsonContext : JsonSerializerContext;

/// <summary>
/// Reads new lines of a local ERRORLOG file (UTF-16 with BOM, or UTF-8), sharing it with SQL Server. When the log was
/// cycled (<c>sp_cycle_errorlog</c> or a restart) the rest of the previous file, now ERRORLOG.1, is read first.
/// </summary>
internal static class SqlErrorLogTail
{
    /// <summary>Reads at most this many bytes per call; the rest follows on the next call.</summary>
    public const int MaxBytesPerRead = 4 * 1024 * 1024;

    /// <summary>Reads lines appended since <paramref name="state"/> (from the start of the file if null).</summary>
    public static (IReadOnlyList<ErrorLogLine> Lines, ErrorLogTailState State) Read(string path, ErrorLogTailState? state)
    {
        var info = new FileInfo(path);
        var created = info.CreationTimeUtc.Ticks;
        var lines = new List<ErrorLogLine>();

        if (state is not null && string.Equals(state.Path, path, StringComparison.OrdinalIgnoreCase))
        {
            if (state.CreatedTicks == created && state.Position <= info.Length)
            {
                var (text, position) = ReadFrom(path, state.Position);
                return (SqlErrorLogParser.ParseLines(text), state with { Position = position });
            }

            // Cycled: finish the previous file if it is still recognisable.
            var previous = new FileInfo(path + ".1");
            if (previous.Exists && previous.CreationTimeUtc.Ticks == state.CreatedTicks && state.Position <= previous.Length)
            {
                lines.AddRange(SqlErrorLogParser.ParseLines(ReadFrom(previous.FullName, state.Position).Text));
            }
        }

        var (current, end) = ReadFrom(path, 0);
        lines.AddRange(SqlErrorLogParser.ParseLines(current));
        return (lines, new ErrorLogTailState(path, end, created));
    }

    /// <summary>Text of complete lines from <paramref name="position"/>, and the position after them.</summary>
    internal static (string Text, long Position) ReadFrom(string path, long position, int maxBytes = MaxBytesPerRead)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> bom = stackalloc byte[3];
        var bomLength = stream.Read(bom);
        var (encoding, preamble, unit) = bomLength >= 2 && bom[0] == 0xFF && bom[1] == 0xFE ? (Encoding.Unicode, 2, 2)
            : bomLength >= 3 && bom[0] == 0xEF && bom[1] == 0xBB && bom[2] == 0xBF ? (Encoding.UTF8, 3, 1)
            : (Encoding.UTF8, 0, 1);

        position = Math.Max(position, preamble);
        if (unit == 2 && position % 2 != 0)
        {
            position++;
        }

        var available = stream.Length - position;
        if (available <= 0)
        {
            return (string.Empty, position);
        }

        var buffer = new byte[(int)Math.Min(available, maxBytes)];
        stream.Position = position;
        stream.ReadExactly(buffer);

        // Consume only up to the last complete line.
        var newline = unit == 2 ? LastUtf16Newline(buffer) : Array.LastIndexOf(buffer, (byte)'\n');
        if (newline < 0)
        {
            return (string.Empty, position);
        }

        var length = newline + unit;
        return (encoding.GetString(buffer, 0, length), position + length);
    }

    private static int LastUtf16Newline(byte[] buffer)
    {
        for (var i = (buffer.Length & ~1) - 2; i >= 0; i -= 2)
        {
            if (buffer[i] == (byte)'\n' && buffer[i + 1] == 0)
            {
                return i;
            }
        }

        return -1;
    }
}
