using SysLense.Core.Logs;
using SysLense.Core.Text;
using System.Text.Json.Serialization;
using SysLense.Agent.Collection;
using SysLense.Agent.Iis;
using SysLense.Contracts.Payloads;

namespace SysLense.Agent.AppLogs;

/// <summary>Read position of one file of a source.</summary>
/// <param name="Name">Path relative to the source folder.</param>
/// <param name="Fingerprint">Hash of the file's first line (identity across renames).</param>
/// <param name="Offset">Byte offset of the first line not yet turned into an entry.</param>
internal sealed record AppLogFileState(string Name, string Fingerprint, long Offset);

/// <summary>Persisted state of one source, committed with the entries read up to it.</summary>
/// <param name="SkipBeforeUtc">Backfill limit set when the source was first seen: older entries and files are ignored.</param>
internal sealed record AppLogSourceState(DateTime SkipBeforeUtc, IReadOnlyList<AppLogFileState> Files);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AppLogSourceState))]
internal sealed partial class AppLogStateJsonContext : JsonSerializerContext
{
}

/// <summary>Limits of one tail pass.</summary>
internal sealed record AppLogLimits(int MaxFiles, int MaxEntriesPerMinute, int MaxLinesPerEntry, int MaxMessageLength, int MaxBytesPerRead = 4 * 1024 * 1024);

/// <summary>Outcome of one pass over a source.</summary>
internal sealed record AppLogPassResult(
    IReadOnlyList<AppLogEntry> Entries,
    IReadOnlyList<AppLogMinute> Minutes,
    AppLogSourceState State,
    AppLogSourceStatus Status,
    int LinesRead);

/// <summary>
/// Follows the log files of one custom source (SPEC §5.5). Every recently written file matching the pattern is
/// followed independently from its own offset, so date-named files, size-rolled files and rename-rolling
/// (<c>app.log</c> → <c>app.log.1</c>) all work: a file keeps its position across a rename because it is identified by
/// its first line. Lines that do not start an entry continue the previous one (stack traces). The last entry of a file
/// is held back until the file has been quiet for one pass, as more continuation lines may follow.
/// </summary>
internal sealed class AppLogSourceTail(AppLogFormat format, string folder, string filePattern, bool recursive, TextRedactor redactor, AppLogLimits limits)
{
    private readonly Dictionary<string, (long Offset, long Length)> _heldBack = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<DateTime, int> _sentPerMinute = [];

    public string Name => format.Source;

    public long LinesParsed { get; private set; }

    public long LinesRejected { get; private set; }

    public AppLogPassResult Process(AppLogSourceState? saved, DateTime nowUtc, TimeSpan backfill, int maxLines)
    {
        var state = saved ?? new AppLogSourceState(nowUtc - backfill, []);
        if (!Directory.Exists(folder))
        {
            return Result([], [], state, Status(0, 0, null, 0, "Folder not found."), 0);
        }

        List<(FileInfo Info, string Name)> matched;
        try
        {
            matched = new DirectoryInfo(folder)
                .EnumerateFiles(filePattern, recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
                .Select(f => (f, Path.GetRelativePath(folder, f.FullName)))
                .ToList();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return Result([], [], state, Status(0, 0, null, 0, $"Cannot list the folder: {ex.Message}"), 0);
        }

        var recent = matched
            .Where(f => f.Info.LastWriteTimeUtc >= state.SkipBeforeUtc)
            .OrderByDescending(f => f.Info.LastWriteTimeUtc)
            .Take(limits.MaxFiles)
            .OrderBy(f => f.Info.LastWriteTimeUtc) // Older first: a renamed file is finished before its successor starts.
            .ToList();

        var files = Match(recent, state.Files, out var problem);
        var entries = new List<AppLogEntry>();
        var minutes = new Dictionary<DateTime, AppLogMinute>();
        var newStates = new List<AppLogFileState>();
        var linesRead = 0;
        long behind = 0;

        foreach (var (info, name, fingerprint, offset, readable) in files)
        {
            var budget = maxLines - linesRead;
            long next = offset;
            if (budget > 0 && readable)
            {
                try
                {
                    (next, var read) = ReadFile(info, name, offset, budget, state.SkipBeforeUtc, entries, minutes);
                    linesRead += read;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    problem ??= $"Could not read {name}: {ex.Message}";
                }
            }

            newStates.Add(new AppLogFileState(name, fingerprint, next));
            behind += Math.Max(0, SafeLength(info) - next);
        }

        PruneSentCounters();
        var lastWrite = matched.Count == 0 ? (DateTime?)null : matched.Max(f => f.Info.LastWriteTimeUtc);
        var newState = new AppLogSourceState(state.SkipBeforeUtc, newStates);
        return Result(entries, [.. minutes.Values.OrderBy(m => m.MinuteUtc)], newState, Status(matched.Count, newStates.Count, lastWrite, behind, problem), linesRead);
    }

    /// <summary>
    /// Pairs the files on disk with saved positions: same name and first line, else a renamed file, else new. A file
    /// that cannot be opened right now (locked) keeps its saved position and is not read this pass.
    /// </summary>
    private static List<(FileInfo Info, string Name, string Fingerprint, long Offset, bool Readable)> Match(
        List<(FileInfo Info, string Name)> recent, IReadOnlyList<AppLogFileState> saved, out string? problem)
    {
        problem = null;
        var byName = saved.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
        var result = new List<(FileInfo Info, string Name, string Fingerprint, long Offset, bool Readable)>();
        var used = new HashSet<AppLogFileState>();
        var withPrints = new List<(FileInfo Info, string Name, string Fingerprint)>();
        foreach (var (info, name) in recent)
        {
            try
            {
                if (TextLineReader.Fingerprint(info.FullName) is { } print)
                {
                    withPrints.Add((info, name, print));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problem ??= $"Could not open {name} (locked by its writer?): {ex.Message}";
                if (byName.TryGetValue(name, out var kept))
                {
                    result.Add((info, name, kept.Fingerprint, kept.Offset, false));
                    used.Add(kept);
                }
            }
        }

        var unmatched = new List<(FileInfo Info, string Name, string Fingerprint)>();
        foreach (var f in withPrints)
        {
            if (byName.TryGetValue(f.Name, out var s) && s.Fingerprint == f.Fingerprint)
            {
                result.Add((f.Info, f.Name, f.Fingerprint, s.Offset, true));
                used.Add(s);
            }
            else
            {
                unmatched.Add(f);
            }
        }

        foreach (var f in unmatched)
        {
            // Rename-rolling: the content we were reading now lives under another name.
            // A shorter file cannot hold what was already read (same header line, different file).
            var renamed = saved.FirstOrDefault(s => !used.Contains(s) && s.Fingerprint == f.Fingerprint && SafeLength(f.Info) >= s.Offset);
            if (renamed is not null)
            {
                used.Add(renamed);
            }

            result.Add((f.Info, f.Name, f.Fingerprint, renamed?.Offset ?? 0, true));
        }

        return [.. result.OrderBy(r => r.Info.LastWriteTimeUtc)];
    }

    private (long Next, int Read) ReadFile(FileInfo info, string name, long offset, int budget, DateTime skipBefore,
        List<AppLogEntry> entries, Dictionary<DateTime, AppLogMinute> minutes)
    {
        var read = TextLineReader.Read(info.FullName, offset, budget, limits.MaxBytesPerRead);
        if (read.Truncated)
        {
            _heldBack.Remove(name);
            read = TextLineReader.Read(info.FullName, 0, budget, limits.MaxBytesPerRead);
        }

        AppLogLineStart? open = null;
        long openOffset = 0;
        var dropping = false;
        var continuation = new List<string>();
        var committed = read.Lines.Count > 0 ? read.Lines[0].Offset : read.EndOffset;

        void Complete(long nextOffset)
        {
            if (open is not null)
            {
                Emit(open, continuation, name, skipBefore, entries, minutes);
                open = null;
                continuation.Clear();
            }

            committed = nextOffset;
        }

        foreach (var line in read.Lines)
        {
            if (format.TryParseStart(line.Text, out var start))
            {
                Complete(line.Offset);
                LinesParsed++;
                dropping = false;
                open = start;
                openOffset = line.Offset;
                committed = line.Offset;
                continue;
            }

            if (open is not null && format.Multiline && continuation.Count < limits.MaxLinesPerEntry)
            {
                continuation.Add(line.Text);
                continue;
            }

            if ((open is not null && format.Multiline) || dropping)
            {
                // Over the continuation cap: finish the entry here and drop the rest of the trace.
                Complete(line.NextOffset);
                dropping = true;
                continue;
            }

            if (line.Text.Trim().Length > 0)
            {
                LinesRejected++;
            }

            Complete(line.NextOffset);
        }

        if (open is not null)
        {
            // The last entry may still grow. Emit it only once the file stopped changing since the previous pass.
            var length = read.Length;
            var quiet = read.ReachedEnd && _heldBack.TryGetValue(name, out var held) && held.Offset == openOffset && held.Length == length;
            if (quiet || !format.Multiline)
            {
                _heldBack.Remove(name);
                Complete(read.EndOffset);
            }
            else if (read.ReachedEnd)
            {
                _heldBack[name] = (openOffset, length);
                committed = openOffset;
            }
            else
            {
                committed = openOffset; // Budget ran out mid-entry: re-read it next pass.
            }
        }
        else
        {
            _heldBack.Remove(name);
            committed = read.Lines.Count > 0 ? Math.Max(committed, read.EndOffset) : read.EndOffset;
        }

        return (committed, read.Lines.Count);
    }

    private void Emit(AppLogLineStart start, List<string> continuation, string file, DateTime skipBefore, List<AppLogEntry> entries,
        Dictionary<DateTime, AppLogMinute> minutes)
    {
        if (start.TimestampUtc < skipBefore)
        {
            return;
        }

        var entry = format.Finish(start, continuation, Path.GetFileName(file), redactor, limits.MaxMessageLength);
        var minute = MinuteAggregator.FloorToMinute(entry.TimestampUtc);
        var row = minutes.GetValueOrDefault(minute) ?? new AppLogMinute(format.Source, minute, 0, 0, 0, 0);
        var rank = AppLogLevels.Rank(entry.Level);
        row = row with
        {
            Total = row.Total + 1,
            Warnings = row.Warnings + (entry.Level == AppLogLevels.Warning ? 1 : 0),
            Errors = row.Errors + (rank >= AppLogLevels.Rank(AppLogLevels.Error) ? 1 : 0),
        };

        if (format.IsNotable(entry))
        {
            var sent = _sentPerMinute.GetValueOrDefault(minute);
            if (sent < limits.MaxEntriesPerMinute)
            {
                entries.Add(entry);
                _sentPerMinute[minute] = sent + 1;
            }
            else
            {
                row = row with { Dropped = row.Dropped + 1 };
            }
        }

        minutes[minute] = row;
    }

    private void PruneSentCounters()
    {
        if (_sentPerMinute.Count <= 4096)
        {
            return;
        }

        foreach (var key in _sentPerMinute.Keys.OrderBy(k => k).Take(_sentPerMinute.Count - 2048).ToList())
        {
            _sentPerMinute.Remove(key);
        }
    }

    private static long SafeLength(FileInfo info)
    {
        try
        {
            info.Refresh();
            return info.Exists ? info.Length : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private AppLogSourceStatus Status(int matched, int tracked, DateTime? lastWrite, long behind, string? problem) =>
        new(format.Source, folder, filePattern, format.FormatName, format.Preset, matched, tracked, lastWrite, behind, LinesParsed, LinesRejected, problem);

    private static AppLogPassResult Result(IReadOnlyList<AppLogEntry> entries, IReadOnlyList<AppLogMinute> minutes, AppLogSourceState state,
        AppLogSourceStatus status, int lines) => new(entries, minutes, state, status, lines);
}
