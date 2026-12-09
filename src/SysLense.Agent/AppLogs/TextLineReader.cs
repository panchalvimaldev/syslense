using System.Security.Cryptography;
using System.Text;
using SysLense.Agent.Iis;

namespace SysLense.Agent.AppLogs;

/// <summary>
/// Reads complete lines with byte offsets from a log another process is writing (shared read/write/delete).
/// Detects the encoding from the byte-order mark: UTF-16 LE, UTF-8 (BOM stripped) or, without a BOM, UTF-8.
/// A trailing partial line is left for the next read.
/// </summary>
internal static class TextLineReader
{
    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    public static LogReadResult Read(string path, long offset, int maxLines, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
        var length = stream.Length;
        if (length < offset)
        {
            return new LogReadResult([], 0, length, Truncated: true);
        }

        var (encoding, preamble, unit) = DetectEncoding(stream);
        offset = Math.Max(offset, preamble);
        if (unit == 2 && (offset - preamble) % 2 != 0)
        {
            offset++;
        }

        var available = length - offset;
        if (available <= 0 || maxLines <= 0)
        {
            return new LogReadResult([], offset, length, Truncated: false, ReachedEnd: available <= 0);
        }

        var buffer = new byte[(int)Math.Min(available, maxBytes)];
        stream.Position = offset;
        stream.ReadExactly(buffer);

        var lines = new List<LogLine>();
        var start = 0;
        for (var i = 0; i + unit - 1 < buffer.Length && lines.Count < maxLines; i += unit)
        {
            if (buffer[i] != (byte)'\n' || (unit == 2 && buffer[i + 1] != 0))
            {
                continue;
            }

            var end = i;
            if (end - unit >= start && buffer[end - unit] == (byte)'\r' && (unit == 1 || buffer[end - 1] == 0))
            {
                end -= unit;
            }

            lines.Add(new LogLine(offset + start, offset + i + unit, encoding.GetString(buffer, start, end - start)));
            start = i + unit;
        }

        var endOffset = offset + start;
        if (lines.Count == 0 && buffer.Length == maxBytes && available > maxBytes)
        {
            // One "line" longer than a whole read: not a log line. Skip it rather than stall here forever.
            return new LogReadResult([], offset + buffer.Length, length, Truncated: false);
        }

        // At the end when nothing complete is left behind what was returned.
        var reachedEnd = lines.Count < maxLines && buffer.Length == available;
        return new LogReadResult(lines, endOffset, length, Truncated: false, reachedEnd);
    }

    /// <summary>
    /// Identity of a file independent of its name: a hash of its first line (null until the first line is complete).
    /// Lets a renamed file (rolling by rename) keep its read position.
    /// </summary>
    public static string? Fingerprint(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
        Span<byte> head = stackalloc byte[512];
        var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        var newline = head[..read].IndexOf((byte)'\n');
        if (newline < 0)
        {
            return read == head.Length ? Convert.ToHexString(SHA256.HashData(head))[..16] : null;
        }

        return Convert.ToHexString(SHA256.HashData(head[..(newline + 1)]))[..16];
    }

    private static (Encoding Encoding, int Preamble, int Unit) DetectEncoding(FileStream stream)
    {
        Span<byte> bom = stackalloc byte[3];
        stream.Position = 0;
        var n = stream.ReadAtLeast(bom, 3, throwOnEndOfStream: false);
        if (n >= 2 && bom[0] == 0xFF && bom[1] == 0xFE)
        {
            return (Encoding.Unicode, 2, 2);
        }

        return n >= 3 && bom[0] == 0xEF && bom[1] == 0xBB && bom[2] == 0xBF ? (s_utf8, 3, 1) : (s_utf8, 0, 1);
    }
}
