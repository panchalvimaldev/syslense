using System.Text;
using System.Text.Json.Serialization;

namespace SysLense.Agent.Iis;

/// <summary>One complete line and where it starts and ends (byte offsets).</summary>
internal readonly record struct LogLine(long Offset, long NextOffset, string Text);

/// <summary>Result of reading a log file from an offset.</summary>
/// <param name="Lines">Complete lines read (a trailing partial line is left for next time).</param>
/// <param name="EndOffset">Offset after the last complete line returned.</param>
/// <param name="Length">File length when read.</param>
/// <param name="Truncated">The file is shorter than the requested offset: it was replaced or truncated.</param>
/// <param name="ReachedEnd">Reading stopped at the end of the file (not at a line or byte limit).</param>
internal sealed record LogReadResult(IReadOnlyList<LogLine> Lines, long EndOffset, long Length, bool Truncated, bool ReachedEnd = false);

/// <summary>
/// Reads complete lines from a log that another process is writing. Opens with
/// <see cref="FileShare.ReadWrite"/> | <see cref="FileShare.Delete"/> so IIS can keep writing (and rotating).
/// </summary>
internal static class LogFileReader
{
    private const int ChunkSize = 256 * 1024;
    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    public static LogReadResult Read(string path, long offset, int maxLines, long maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1, FileOptions.SequentialScan);
        var length = stream.Length;
        if (length < offset)
        {
            return new LogReadResult([], 0, length, Truncated: true, ReachedEnd: false);
        }

        var lines = new List<LogLine>();
        var position = offset;
        stream.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[ChunkSize];
        var pending = new MemoryStream();
        var pendingStart = offset;
        long consumed = 0;
        var reachedEnd = false;

        while (lines.Count < maxLines && consumed < maxBytes)
        {
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read == 0)
            {
                reachedEnd = true;
                break;
            }

            var start = 0;
            for (var i = 0; i < read && lines.Count < maxLines; i++)
            {
                if (buffer[i] != (byte)'\n')
                {
                    continue;
                }

                pending.Write(buffer, start, i - start + 1);
                var lineBytes = pending.GetBuffer().AsSpan(0, (int)pending.Length);
                var next = pendingStart + lineBytes.Length;
                lines.Add(new LogLine(pendingStart, next, Decode(lineBytes, pendingStart == 0)));
                consumed += lineBytes.Length;
                position = next;
                pendingStart = next;
                pending.SetLength(0);
                start = i + 1;
            }

            if (lines.Count >= maxLines)
            {
                break;
            }

            pending.Write(buffer, start, read - start);
            if (pending.Length > 1024 * 1024)
            {
                // A "line" over 1 MB is not a W3C log line: skip it rather than buffer without bound.
                position = pendingStart + pending.Length;
                pendingStart = position;
                pending.SetLength(0);
            }
        }

        return new LogReadResult(lines, position, length, Truncated: false, reachedEnd);
    }

    private static string Decode(ReadOnlySpan<byte> line, bool atStart)
    {
        if (atStart && line.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            line = line[3..];
        }

        var end = line.Length;
        while (end > 0 && (line[end - 1] == (byte)'\n' || line[end - 1] == (byte)'\r'))
        {
            end--;
        }

        return s_utf8.GetString(line[..end]);
    }
}

/// <summary>Persisted tail position of one site, written in the same transaction as the batches read up to it.</summary>
/// <param name="File">File name (within the site's log folder).</param>
/// <param name="Offset">Byte offset of the first line not yet emitted.</param>
/// <param name="Fields">The <c>#Fields</c> directive in effect at <see cref="Offset"/>.</param>
/// <param name="SkipBeforeUtc">Initial backfill limit: older lines are ignored.</param>
internal sealed record IisTailState(string? File, long Offset, string? Fields, DateTime? SkipBeforeUtc);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(IisTailState))]
internal sealed partial class AgentStateJsonContext : JsonSerializerContext
{
}
