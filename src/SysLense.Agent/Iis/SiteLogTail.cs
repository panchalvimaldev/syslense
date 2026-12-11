using SysLense.Contracts.Payloads;

namespace SysLense.Agent.Iis;

/// <summary>Outcome of one tail pass over a site's log folder.</summary>
internal sealed record TailPassResult(
    IisFlushResult Output,
    IisTailState State,
    int LinesRead,
    string? Problem,
    bool Degraded = false);

/// <summary>
/// Incrementally reads one site's W3C logs (SPEC §5.2): resumes from a persisted byte offset, follows rollover to
/// the next file, re-reads a file that was truncated or replaced, and handles <c>#Fields</c> changes mid-file.
/// File names (<c>u_exYYMMDD[HH].log</c>) sort chronologically, so "next file" means next by name.
/// </summary>
internal sealed class SiteLogTail
{
    private readonly IisMinuteAggregator _aggregator;
    private IisTailState _state;
    private IisTailState? _readState;
    private W3CFields? _fields;

    public SiteLogTail(int siteId, string directory, IisTailState? state, IisAggregationLimits limits, IisRedactor redactor)
    {
        SiteId = siteId;
        Directory = directory;
        _state = state ?? new IisTailState(null, 0, null, null);
        _fields = _state.Fields is null ? null : W3CFields.TryParse(_state.Fields);
        _aggregator = new IisMinuteAggregator(siteId, limits, redactor);
    }

    public int SiteId { get; }

    public string Directory { get; }

    public long LinesParsed { get; private set; }

    public long LinesRejected { get; private set; }

    /// <summary>Fields of the most recent <c>#Fields</c> directive.</summary>
    public IReadOnlyList<string> ObservedFields => _fields?.Names ?? [];

    public string? CurrentFile => _state.File;

    public DateTime? LastLogWriteUtc { get; private set; }

    public long? BytesBehind { get; private set; }

    /// <summary>Reads up to <paramref name="maxLines"/> new lines and flushes completed minutes.</summary>
    public TailPassResult Process(DateTime nowUtc, TimeSpan backfill, TimeSpan flushDelay, int maxLines, long maxBytes)
    {
        if (!System.IO.Directory.Exists(Directory))
        {
            return new TailPassResult(IisFlushResult.Empty, _state, 0,
                "Log folder not found; IIS creates it at the first logged request.");
        }

        var files = new DirectoryInfo(Directory).GetFiles("*.log")
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        LastLogWriteUtc = files.Count == 0 ? null : files.Max(f => f.LastWriteTimeUtc);

        if (_state.SkipBeforeUtc is null && _state.File is null)
        {
            // First run for this site: backfill a limited window only.
            _state = _state with { SkipBeforeUtc = nowUtc - backfill };
        }

        if (_state.File is null)
        {
            var first = files.FirstOrDefault(f => f.LastWriteTimeUtc >= _state.SkipBeforeUtc);
            if (first is null)
            {
                return new TailPassResult(IisFlushResult.Empty, _state, 0, null);
            }

            _state = _state with { File = first.Name, Offset = 0, Fields = null };
            _fields = null;
        }

        var outputs = new List<IisFlushResult>();
        var linesRead = 0;
        string? problem = null;
        var degraded = false;
        var offset = _state.Offset;
        var file = _state.File!;

        while (linesRead < maxLines)
        {
            var path = Path.Combine(Directory, file);
            if (!File.Exists(path))
            {
                // Deleted by log cleanup before we finished: continue with the next file.
                var next = NextFile(files, file);
                if (next is null)
                {
                    break;
                }

                outputs.Add(_aggregator.Flush(nowUtc, flushDelay, all: true));
                (file, offset, _fields) = (next, 0, null);
                continue;
            }

            LogReadResult read;
            try
            {
                read = LogFileReader.Read(path, offset, maxLines - linesRead, maxBytes);
            }
            catch (IOException ex)
            {
                problem = $"Could not read {file}: {ex.Message}";
                degraded = true;
                break;
            }

            if (read.Truncated)
            {
                // Replaced or truncated in place: start the file again.
                outputs.Add(_aggregator.Flush(nowUtc, flushDelay, all: true));
                (offset, _fields) = (0, null);
                continue;
            }

            foreach (var line in read.Lines)
            {
                Consume(line);
            }

            linesRead += read.Lines.Count;
            offset = read.EndOffset;

            // Finished with this file only if nothing complete is left and IIS has moved on to a newer one.
            var newer = NextFile(files, file);
            if (read.ReachedEnd && newer is not null)
            {
                outputs.Add(_aggregator.Flush(nowUtc, flushDelay, all: true));
                (file, offset, _fields) = (newer, 0, null);
                continue;
            }

            break;
        }

        outputs.Add(_aggregator.Flush(nowUtc, flushDelay));

        // Commit position: the first line of the earliest still-open minute, else where reading stopped.
        _state = _aggregator.EarliestOpen is { } open
            ? _state with { File = file, Offset = open.Offset, Fields = open.Fields }
            : _state with { File = file, Offset = offset, Fields = _fields?.Directive };
        _readState = _state with { File = file, Offset = offset, Fields = _fields?.Directive };
        BytesBehind = Behind(files, file, offset);

        return new TailPassResult(Merge(outputs), _state, linesRead, problem, degraded);

        void Consume(LogLine line)
        {
            if (line.Text.StartsWith('#'))
            {
                _fields = W3CFields.TryParse(line.Text) ?? _fields;
                return;
            }

            if (line.Text.Length == 0)
            {
                return;
            }

            if (_fields is null || !W3CLogParser.TryParse(line.Text, _fields, out var entry))
            {
                LinesRejected++;
                return;
            }

            if (entry.TimestampUtc < _state.SkipBeforeUtc)
            {
                return;
            }

            LinesParsed++;
            _aggregator.Add(entry, line.Offset, _fields.Directive);
        }
    }

    /// <summary>Flushes every open minute (agent shutdown); the committed position moves past them.</summary>
    public (IisFlushResult Output, IisTailState State) FlushAll(DateTime nowUtc)
    {
        var output = _aggregator.Flush(nowUtc, TimeSpan.Zero, all: true);
        return (output, _readState ?? _state);
    }

    private static string? NextFile(List<FileInfo> files, string current) =>
        files.FirstOrDefault(f => string.Compare(f.Name, current, StringComparison.OrdinalIgnoreCase) > 0)?.Name;

    private static long Behind(List<FileInfo> files, string current, long offset)
    {
        long behind = 0;
        foreach (var f in files)
        {
            var cmp = string.Compare(f.Name, current, StringComparison.OrdinalIgnoreCase);
            if (cmp == 0)
            {
                behind += Math.Max(0, f.Length - offset);
            }
            else if (cmp > 0)
            {
                behind += f.Length;
            }
        }

        return behind;
    }

    private static IisFlushResult Merge(List<IisFlushResult> parts)
    {
        var nonEmpty = parts.Where(p => !p.IsEmpty).ToList();
        return nonEmpty.Count switch
        {
            0 => IisFlushResult.Empty,
            1 => nonEmpty[0],
            _ => new IisFlushResult(
                nonEmpty.SelectMany(p => p.Requests).ToList(),
                nonEmpty.SelectMany(p => p.Clients).ToList(),
                nonEmpty.SelectMany(p => p.Samples).ToList()),
        };
    }

    /// <summary>For the sites payload.</summary>
    public IReadOnlyList<string> MissingUseful(IReadOnlyList<string> configured) =>
        IisConfigReader.MissingUseful(ObservedFields.Count > 0 ? [.. ObservedFields] : [.. configured]);

    internal static IisSiteInfo Describe(IisSiteConfig site, SiteLogTail? tail, string? problem) => new(
        site.Id, site.Name, site.LogDirectory, site.LogFormat, site.LoggingEnabled, site.ConfiguredFields,
        tail?.ObservedFields ?? [], tail?.MissingUseful(site.ConfiguredFields) ?? IisConfigReader.MissingUseful([.. site.ConfiguredFields]),
        tail?.CurrentFile, tail?.LastLogWriteUtc, tail?.BytesBehind, tail?.LinesParsed ?? 0, tail?.LinesRejected ?? 0,
        site.Problem ?? problem, site.Bindings, site.RequestFiltering);
}
