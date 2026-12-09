using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SysLense.Core.Text;
using SysLense.Contracts.Payloads;

namespace SysLense.Core.Logs;

/// <summary>A message rule: entries whose message matches get the event name, captured values and optionally a level.</summary>
public sealed record AppLogEventRule(string Name, Regex Pattern, string? Level);

/// <summary>The first line of an entry, parsed.</summary>
/// <param name="TimestampUtc">Entry time (UTC).</param>
/// <param name="Level">Normalised level, or null if the line has none.</param>
/// <param name="Message">Message text of the first line.</param>
/// <param name="Values">Named captures (entity, duration, size, speed, event, exception and attributes).</param>
public sealed record AppLogLineStart(DateTime TimestampUtc, string? Level, string Message, IReadOnlyDictionary<string, string> Values);

/// <summary>A built-in source definition (SPEC §5.5).</summary>
public sealed record AppLogPreset(string Name, string Format, string? Pattern, IReadOnlyList<(string Name, string Pattern, string? Level)> Events,
    IReadOnlyDictionary<string, string>? Fields = null);

/// <summary>
/// How one custom log source is read: preset merged with the source's own settings, regexes compiled once. Parsing
/// is pure (no I/O) so every format is unit-tested with fixtures.
/// </summary>
public sealed partial class AppLogFormat
{
    /// <summary>Lines read with a regular expression.</summary>
    public const string RegexFormat = "regex";
    /// <summary>One JSON object per line.</summary>
    public const string JsonLinesFormat = "jsonl";
    private const int MaxAttributes = 20;
    private const int MaxAttributeLength = 200;
    private static readonly TimeSpan s_timeout = TimeSpan.FromMilliseconds(250);

    /// <summary>Captures with a meaning of their own; other named groups / properties become attributes.</summary>
    public static readonly IReadOnlySet<string> Roles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "timestamp", "level", "message", "exception", "entity", "duration", "size", "speed", "event",
    };

    private static readonly Dictionary<string, string[]> s_jsonDefaults = new(StringComparer.OrdinalIgnoreCase)
    {
        ["timestamp"] = ["@t", "timestamp", "Timestamp", "@timestamp", "time", "Time", "ts", "date", "datetime"],
        ["level"] = ["@l", "level", "Level", "severity", "Severity", "lvl", "loglevel", "log.level"],
        ["message"] = ["@m", "message", "Message", "msg", "RenderedMessage", "@mt", "MessageTemplate"],
        ["exception"] = ["@x", "exception", "Exception", "error.stack_trace", "stack", "stackTrace"],
        ["duration"] = ["ElapsedMilliseconds", "elapsedMs", "durationMs", "DurationMs", "elapsed_ms", "duration_ms"],
    };

    private AppLogFormat(string source, string? preset, bool json, Regex? line, IReadOnlyList<string> timestampFormats, TimeZoneInfo zone,
        bool multiline, int minLevelRank, IReadOnlyDictionary<string, string> fields, double bareDurationMs, IReadOnlyList<AppLogEventRule> events)
    {
        Source = source;
        Preset = preset;
        IsJson = json;
        Line = line;
        TimestampFormats = timestampFormats;
        Zone = zone;
        Multiline = multiline;
        MinLevelRank = minLevelRank;
        Fields = fields;
        BareDurationMs = bareDurationMs;
        Events = events;
    }

    /// <summary>Source name.</summary>
    public string Source { get; }

    /// <summary>Preset the source is based on, if any.</summary>
    public string? Preset { get; }

    /// <summary>True for JSON lines.</summary>
    public bool IsJson { get; }

    /// <summary><see cref="RegexFormat"/> or <see cref="JsonLinesFormat"/>.</summary>
    public string FormatName => IsJson ? JsonLinesFormat : RegexFormat;

    /// <summary>Pattern of the first line of an entry (regex format).</summary>
    public Regex? Line { get; }

    /// <summary>Exact timestamp formats; empty for ISO-like timestamps.</summary>
    public IReadOnlyList<string> TimestampFormats { get; }

    /// <summary>Time zone of timestamps without an offset.</summary>
    public TimeZoneInfo Zone { get; }

    /// <summary>Lines that start no entry continue the previous one.</summary>
    public bool Multiline { get; }

    /// <summary>Rank (<see cref="AppLogLevels.Rank"/>) of the lowest level sent.</summary>
    public int MinLevelRank { get; }

    /// <summary>JSON field mapping: role → property name.</summary>
    public IReadOnlyDictionary<string, string> Fields { get; }

    /// <summary>Milliseconds per unit of a bare duration number.</summary>
    public double BareDurationMs { get; }

    /// <summary>Job and event rules, in the order they are tried.</summary>
    public IReadOnlyList<AppLogEventRule> Events { get; }

    /// <summary>Built-in presets, by name (case-insensitive).</summary>
    public static IReadOnlyDictionary<string, AppLogPreset> Presets { get; } = BuildPresets();

    /// <summary>Compiles a source definition. Throws <see cref="ArgumentException"/> with a readable message if it is invalid.</summary>
    public static AppLogFormat Create(AppLogSourceOptions o)
    {
        AppLogPreset? preset = null;
        if (!string.IsNullOrWhiteSpace(o.Preset) && !Presets.TryGetValue(o.Preset, out preset))
        {
            throw new ArgumentException($"unknown preset '{o.Preset}' (known: {string.Join(", ", Presets.Keys)}).");
        }

        var format = (o.Format ?? preset?.Format ?? RegexFormat).ToLowerInvariant();
        if (format is not (RegexFormat or JsonLinesFormat))
        {
            throw new ArgumentException($"Format must be '{RegexFormat}' or '{JsonLinesFormat}' (was '{o.Format}').");
        }

        var json = format == JsonLinesFormat;
        Regex? line = null;
        if (!json)
        {
            var pattern = o.Pattern ?? preset?.Pattern ?? throw new ArgumentException("a regex source needs a Pattern (or a Preset).");
            line = Compile(pattern, "Pattern");
            if (!line.GetGroupNames().Contains("timestamp", StringComparer.Ordinal))
            {
                throw new ArgumentException("Pattern needs a named group 'timestamp', e.g. (?<timestamp>\\d{4}-\\d{2}-\\d{2} \\d{2}:\\d{2}:\\d{2}).");
            }
        }

        var zone = AppLogValues.Zone(o.TimeZone) ?? throw new ArgumentException($"unknown TimeZone '{o.TimeZone}'.");
        var minLevel = o.MinLevel is null ? AppLogLevels.Warning
            : AppLogValues.Level(o.MinLevel) ?? throw new ArgumentException($"unknown MinLevel '{o.MinLevel}'.");
        var unit = (o.DurationUnit ?? "ms").ToLowerInvariant() switch
        {
            "ms" => 1d,
            "s" => 1000d,
            _ => throw new ArgumentException($"DurationUnit must be 'ms' or 's' (was '{o.DurationUnit}')."),
        };

        // Job boundaries first (failed before end before start), then the source's own event rules, then the preset's.
        var rules = new List<AppLogEventRule>();
        var jobNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var j in o.Jobs)
        {
            if (!AppLogJobs.IsValidName(j.Name))
            {
                throw new ArgumentException($"Jobs: '{j.Name}' is not a valid job name (letters, digits, '_', '-' and '.', at most 64).");
            }

            if (!jobNames.Add(j.Name))
            {
                throw new ArgumentException($"Jobs: '{j.Name}' is defined twice.");
            }

            if (string.IsNullOrWhiteSpace(j.Start) && string.IsNullOrWhiteSpace(j.End) && string.IsNullOrWhiteSpace(j.Failed))
            {
                throw new ArgumentException($"Jobs '{j.Name}' needs at least one of Start, End or Failed.");
            }

            foreach (var (phase, pattern, level) in new[] { (AppLogJobs.Failed, j.Failed, AppLogLevels.Error), (AppLogJobs.End, j.End, (string?)null), (AppLogJobs.Start, j.Start, null) })
            {
                if (!string.IsNullOrWhiteSpace(pattern))
                {
                    rules.Add(new AppLogEventRule(AppLogJobs.EventName(j.Name, phase), Compile(pattern, $"Jobs '{j.Name}' {phase}", ignoreCase: true), level));
                }
            }
        }

        foreach (var r in o.Events)
        {
            if (string.IsNullOrWhiteSpace(r.Name) || string.IsNullOrWhiteSpace(r.Pattern))
            {
                throw new ArgumentException("every Events rule needs a Name and a Pattern.");
            }

            if (r.Name.Contains(AppLogJobs.Separator, StringComparison.Ordinal))
            {
                throw new ArgumentException($"Events '{r.Name}': '{AppLogJobs.Separator}' is reserved for job events (use Jobs).");
            }

            rules.Add(new AppLogEventRule(r.Name, Compile(r.Pattern, $"Events '{r.Name}'", ignoreCase: true), RuleLevel(r.Level, r.Name)));
        }

        if (preset is not null && !o.ReplacePresetEvents)
        {
            rules.AddRange(preset.Events.Select(e => new AppLogEventRule(e.Name, Compile(e.Pattern, $"preset rule '{e.Name}'", ignoreCase: true), e.Level)));
        }

        var fields = new Dictionary<string, string>(preset?.Fields ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var (role, property) in o.Fields)
        {
            fields[role] = property;
        }

        return new AppLogFormat(o.Name, preset?.Name, json, line, [.. o.TimestampFormats], zone, !json && (o.Multiline ?? true),
            AppLogLevels.Rank(minLevel), fields, unit, rules);
    }

    /// <summary>Readable error if <paramref name="o"/> is invalid, else null.</summary>
    public static string? Validate(AppLogSourceOptions o)
    {
        try
        {
            _ = Create(o);
            return null;
        }
        catch (ArgumentException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>Parses a line that starts an entry; false for continuation lines and lines in another format.</summary>
    public bool TryParseStart(string line, out AppLogLineStart start)
    {
        start = null!;
        if (line.Length == 0)
        {
            return false;
        }

        try
        {
            return IsJson ? TryParseJson(line, out start) : TryParseRegex(line, out start);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// Completes an entry: applies the first matching event rule to the first line's message, appends continuation
    /// lines, parses durations/sizes/speeds and redacts the message and attributes.
    /// </summary>
    public AppLogEntry Finish(AppLogLineStart start, IReadOnlyList<string> continuation, string file, TextRedactor redactor, int maxMessageLength)
    {
        var values = new Dictionary<string, string>(start.Values, StringComparer.OrdinalIgnoreCase);
        var level = start.Level;
        string? eventName = values.GetValueOrDefault("event");
        foreach (var rule in Events)
        {
            Match m;
            try
            {
                m = rule.Pattern.Match(start.Message);
            }
            catch (RegexMatchTimeoutException)
            {
                continue;
            }

            if (!m.Success)
            {
                continue;
            }

            eventName = rule.Name;
            foreach (Group g in m.Groups)
            {
                if (g.Success && g.Value.Length > 0 && !int.TryParse(g.Name, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                {
                    values[g.Name] = g.Value;
                }
            }

            if (rule.Level is { } l && AppLogLevels.Rank(l) > AppLogLevels.Rank(level))
            {
                level = l;
            }

            break;
        }

        var message = new StringBuilder(start.Message);
        if (values.TryGetValue("exception", out var exception))
        {
            message.Append('\n').Append(exception);
        }

        foreach (var c in continuation)
        {
            if (message.Length > maxMessageLength)
            {
                break;
            }

            message.Append('\n').Append(c);
        }

        var attributes = values
            .Where(kv => !Roles.Contains(kv.Key) && kv.Value.Length > 0)
            .OrderBy(kv => string.Equals(kv.Key, "file", StringComparison.OrdinalIgnoreCase) ? 0 : 1) // the file always survives the cap
            .Take(MaxAttributes)
            .ToDictionary(kv => kv.Key, kv => redactor.Redact(kv.Value.Trim(), MaxAttributeLength)!, StringComparer.Ordinal);
        var fileValue = values.GetValueOrDefault("file")?.Trim();

        var entity = values.GetValueOrDefault("entity")?.Trim().TrimEnd('.', ',', ';', ':', '\'', '"', ']') is { Length: > 0 } e ? e
            : values.GetValueOrDefault(AppLogJobs.InstanceGroup)?.Trim() is { Length: > 0 } job ? job
            : fileValue;
        return new AppLogEntry(
            Source,
            start.TimestampUtc,
            level ?? AppLogLevels.Information,
            redactor.Redact(message.ToString().TrimEnd(), maxMessageLength) ?? string.Empty,
            eventName,
            entity is null ? null : redactor.Redact(entity, MaxAttributeLength),
            AppLogValues.DurationMs(values.GetValueOrDefault("duration"), BareDurationMs),
            AppLogValues.SizeBytes(values.GetValueOrDefault("size")),
            AppLogValues.BytesPerSecond(values.GetValueOrDefault("speed")),
            attributes.Count == 0 ? null : attributes,
            file,
            1 + continuation.Count);
    }

    /// <summary>
    /// Groups lines into entries (continuation lines join the previous entry) without any file state: used by
    /// <c>applog-test</c> and the log source wizard. Returns the entries and the count of lines that start no entry.
    /// </summary>
    public (List<AppLogEntry> Entries, int Rejected) ParseLines(IEnumerable<string> lines, string file, TextRedactor redactor, int maxLinesPerEntry,
        int maxMessageLength)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var entries = new List<AppLogEntry>();
        var rejected = 0;
        AppLogLineStart? open = null;
        var continuation = new List<string>();
        foreach (var line in lines)
        {
            if (TryParseStart(line, out var start))
            {
                if (open is not null)
                {
                    entries.Add(Finish(open, continuation, file, redactor, maxMessageLength));
                }

                open = start;
                continuation.Clear();
            }
            else if (open is not null && Multiline)
            {
                if (continuation.Count < maxLinesPerEntry)
                {
                    continuation.Add(line);
                }
            }
            else if (line.Trim().Length > 0)
            {
                rejected++;
            }
        }

        if (open is not null)
        {
            entries.Add(Finish(open, continuation, file, redactor, maxMessageLength));
        }

        return (entries, rejected);
    }

    /// <summary>
    /// The presets that read <paramref name="lines"/>, best first: by the share of non-empty lines that start an
    /// entry (continuation lines count for multi-line formats). Presets that read nothing are left out.
    /// </summary>
    public static IReadOnlyList<(string Preset, double Share)> Detect(IReadOnlyList<string> lines, string? timeZone = null)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var nonEmpty = lines.Where(l => l.Trim().Length > 0).ToList();
        if (nonEmpty.Count == 0)
        {
            return [];
        }

        var results = new List<(string, double, int)>();
        foreach (var name in Presets.Keys)
        {
            var format = Create(new AppLogSourceOptions { Name = "detect", Preset = name, TimeZone = timeZone ?? "UTC" });
            var starts = nonEmpty.Count(l => format.TryParseStart(l, out _));
            if (starts == 0)
            {
                continue;
            }

            var (_, rejected) = format.ParseLines(nonEmpty, "sample", TextRedactor.Default, int.MaxValue, int.MaxValue);
            results.Add((name, (nonEmpty.Count - rejected) / (double)nonEmpty.Count, starts));
        }

        // Equal coverage: the preset that recognises more lines as entry starts is more specific.
        return [.. results.OrderByDescending(r => r.Item2).ThenByDescending(r => r.Item3).Select(r => (r.Item1, r.Item2))];
    }

    /// <summary>True if the entry is sent (not only counted): at or above the minimum level, or tagged by an event rule.</summary>
    public bool IsNotable(AppLogEntry entry) => entry.Event is not null || AppLogLevels.Rank(entry.Level) >= MinLevelRank;

    private bool TryParseRegex(string line, out AppLogLineStart start)
    {
        start = null!;
        var m = Line!.Match(line);
        if (!m.Success || !AppLogValues.TryTimestamp(m.Groups["timestamp"].Value, TimestampFormats, Zone, out var ts))
        {
            return false;
        }

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Group g in m.Groups)
        {
            if (g.Success && g.Value.Length > 0 && !int.TryParse(g.Name, NumberStyles.None, CultureInfo.InvariantCulture, out _)
                && g.Name is not ("timestamp" or "level" or "message"))
            {
                values[g.Name] = g.Value;
            }
        }

        var message = m.Groups["message"] is { Success: true } mg ? mg.Value : line[m.Length..];
        start = new AppLogLineStart(ts, AppLogValues.Level(m.Groups["level"].Value), message.Trim(), values);
        return true;
    }

    private bool TryParseJson(string line, out AppLogLineStart start)
    {
        start = null!;
        var trimmed = line.AsSpan().Trim();
        if (trimmed.Length < 2 || trimmed[0] != '{')
        {
            return false;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var used = new HashSet<string>(StringComparer.Ordinal);
            string? Field(string role)
            {
                IEnumerable<string> candidates = Fields.TryGetValue(role, out var mapped) ? [mapped] : s_jsonDefaults.GetValueOrDefault(role) ?? [];
                foreach (var name in candidates)
                {
                    if (root.TryGetProperty(name, out var v) && Scalar(v) is { } text)
                    {
                        used.Add(name);
                        return text;
                    }
                }

                return null;
            }

            var tsText = Field("timestamp");
            if (tsText is null || !TryJsonTimestamp(tsText, out var ts))
            {
                return false;
            }

            var levelText = Field("level");
            var message = Field("message") ?? string.Empty;
            if (used.Contains("@mt") || used.Contains("MessageTemplate"))
            {
                message = RenderTemplate(message, root);
            }

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var role in (ReadOnlySpan<string>)["exception", "entity", "duration", "size", "speed", "event"])
            {
                if (Field(role) is { } v)
                {
                    values[role] = v;
                }
            }

            foreach (var p in root.EnumerateObject())
            {
                if (values.Count >= MaxAttributes + 6)
                {
                    break;
                }

                if (!used.Contains(p.Name) && !p.Name.StartsWith('@') && Scalar(p.Value) is { } v && !Roles.Contains(p.Name))
                {
                    values[p.Name] = v;
                }
            }

            // Serilog CLEF omits @l for Information.
            start = new AppLogLineStart(ts, AppLogValues.Level(levelText) ?? (levelText is null ? AppLogLevels.Information : null), message.Trim(), values);
            return true;
        }
    }

    private bool TryJsonTimestamp(string text, out DateTime utc)
    {
        if (AppLogValues.TryTimestamp(text, TimestampFormats, Zone, out utc))
        {
            return true;
        }

        // Unix time in seconds or milliseconds.
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unix) && unix > 0)
        {
            utc = unix > 100_000_000_000 ? DateTime.UnixEpoch.AddMilliseconds(unix) : DateTime.UnixEpoch.AddSeconds(unix);
            return true;
        }

        return false;
    }

    private static string? Scalar(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString(),
        JsonValueKind.Number => v.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => null,
    };

    /// <summary>Fills a message template ("Uploaded {File} in {Elapsed} ms") with the entry's properties.</summary>
    private static string RenderTemplate(string template, JsonElement root) =>
        TemplateHole().Replace(template, m =>
            root.TryGetProperty(m.Groups[1].Value, out var v) && Scalar(v) is { } s ? s : m.Value);

    private static string? RuleLevel(string? level, string rule) =>
        level is null ? null : AppLogValues.Level(level) ?? throw new ArgumentException($"Events '{rule}': unknown Level '{level}'.");

    private static Regex Compile(string pattern, string what, bool ignoreCase = false)
    {
        try
        {
            return new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.Compiled | (ignoreCase ? RegexOptions.IgnoreCase : 0), s_timeout);
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException($"{what} is not a valid regular expression: {ex.Message}", ex);
        }
    }

    [GeneratedRegex(@"\{@?(\w+)(?:[,:][^}]*)?\}", RegexOptions.CultureInvariant)]
    private static partial Regex TemplateHole();

    private static Dictionary<string, AppLogPreset> BuildPresets()
    {
        // Only generic, widely used layouts (SPEC §5.5). Tool-specific formats are user configuration (docs/examples/).
        const string Iso = @"\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}:\d{2}(?:[.,]\d{1,7})?";
        const string Offset = @"(?:\s?(?:Z|[+-]\d{2}:?\d{2}))?";

        // [2025-11-25 10:29:01] [INFO] message
        var generic = new AppLogPreset("Generic", RegexFormat,
            @"^\[(?<timestamp>" + Iso + Offset + @")\]\s*\[(?<level>[A-Za-z]+)\]\s?(?<message>.*)$", []);

        // Serilog file/console default: {Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}
        var serilog = new AppLogPreset("Serilog", RegexFormat,
            @"^(?<timestamp>" + Iso + Offset + @")\s+\[(?<level>[A-Za-z]{3,11})\]\s(?<message>.*)$", []);

        // NLog default layout: ${longdate}|${level:uppercase=true}|${logger}|${message}
        var nlog = new AppLogPreset("NLog", RegexFormat,
            @"^(?<timestamp>" + Iso + @")\|(?<level>[A-Za-z]+)\|(?<logger>[^|]*)\|(?<message>.*)$", []);

        // log4net's usual PatternLayout: %date [%thread] %-5level %logger [%ndc] - %message%newline
        var log4net = new AppLogPreset("Log4Net", RegexFormat,
            @"^(?<timestamp>" + Iso + Offset + @")\s+\[(?<thread>[^\]]*)\]\s+(?<level>[A-Za-z]+)\s+(?<logger>\S+)(?:\s+(?:\(null\)|\[[^\]]*\]|\S+))?\s+-\s(?<message>.*)$", []);

        // Serilog compact JSON (CLEF): {"@t":"...","@l":"Warning","@mt":"...","@x":"..."}.
        var clef = new AppLogPreset("Clef", JsonLinesFormat, null, []);

        // Any JSON-lines log (NLog JsonLayout, log4net JSON, Microsoft.Extensions.Logging JSON console…): common property
        // names are recognised; others are mapped with Fields.
        var jsonLines = new AppLogPreset("JsonLines", JsonLinesFormat, null, []);

        return new Dictionary<string, AppLogPreset>(StringComparer.OrdinalIgnoreCase)
        {
            [generic.Name] = generic,
            [serilog.Name] = serilog,
            [nlog.Name] = nlog,
            [log4net.Name] = log4net,
            [clef.Name] = clef,
            [jsonLines.Name] = jsonLines,
        };
    }
}
