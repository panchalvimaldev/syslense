namespace SysLense.Core.Logs;

/// <summary>One custom log source: a folder, a file pattern and how to read the lines.</summary>
public sealed class AppLogSourceOptions
{
    /// <summary>Name used in all data, e.g. "OrderService".</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>False to keep the definition without reading it.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Folder holding the log files (environment variables are expanded).</summary>
    public string Folder { get; set; } = string.Empty;

    /// <summary>File name pattern (wildcards, no path).</summary>
    public string FilePattern { get; set; } = "*.log";

    /// <summary>Also follow matching files in subfolders.</summary>
    public bool Recursive { get; set; }

    /// <summary>Built-in preset (see <see cref="AppLogFormat.Presets"/>); settings below override it.</summary>
    public string? Preset { get; set; }

    /// <summary>"regex" (default) or "jsonl".</summary>
    public string? Format { get; set; }

    /// <summary>
    /// Regex for the first line of an entry, with named groups: <c>timestamp</c> (required), and optionally
    /// <c>level</c>, <c>message</c>, <c>entity</c>, <c>duration</c>, <c>size</c>, <c>speed</c>; other groups become attributes.
    /// </summary>
    public string? Pattern { get; set; }

    /// <summary>Exact timestamp formats (.NET custom format strings); empty means ISO 8601 and common variants.</summary>
    public IList<string> TimestampFormats { get; } = [];

    /// <summary>Time zone of timestamps without an offset: "Local" (default), "UTC" or a time zone id.</summary>
    public string? TimeZone { get; set; }

    /// <summary>Lines that do not start an entry continue the previous one (stack traces). Default true.</summary>
    public bool? Multiline { get; set; }

    /// <summary>Lowest level sent as an entry (default Warning); entries matching an event rule are always sent.</summary>
    public string? MinLevel { get; set; }

    /// <summary>
    /// Field mapping for JSON lines: role → property name (roles: timestamp, level, message, exception, entity,
    /// duration, size, speed, event). Defaults cover Serilog CLEF, NLog and common names.
    /// </summary>
    public IDictionary<string, string> Fields { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Unit of bare duration numbers: "ms" (default) or "s".</summary>
    public string? DurationUnit { get; set; }

    /// <summary>
    /// Message rules tagging entries with an event name and extracting values (named groups as in <see cref="Pattern"/>).
    /// The first matching rule wins. Rules of a preset apply unless <see cref="ReplacePresetEvents"/> is set.
    /// </summary>
    public IList<AppLogEventRuleOptions> Events { get; } = [];

    /// <summary>Use only <see cref="Events"/>, not the preset's rules.</summary>
    public bool ReplacePresetEvents { get; set; }

    /// <summary>
    /// Batch jobs written to this log (SPEC §5.5 "job extraction"): start/end/failed patterns turn matching entries
    /// into job runs that appear next to SQL Agent jobs and scheduled tasks.
    /// </summary>
    public IList<AppLogJobOptions> Jobs { get; } = [];

    /// <summary>Regular expressions whose matches are replaced with *** in this source's messages.</summary>
    public IList<string> Redact { get; } = [];
}

/// <summary>A message rule of a custom log source.</summary>
public sealed class AppLogEventRuleOptions
{
    /// <summary>Event name stored with matching entries, e.g. "cache_cleared".</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Regex matched against the message (case-insensitive).</summary>
    public string Pattern { get; set; } = string.Empty;

    /// <summary>Optional level to assign (e.g. Error for a "failed" rule when the line has no level).</summary>
    public string? Level { get; set; }
}

/// <summary>
/// A kind of batch job recognised in a custom log. Patterns are regexes matched against the message
/// (case-insensitive) with optional named groups: <c>job</c> (the instance, e.g. a database or file set, which pairs a
/// start with its end), <c>duration</c>, <c>size</c>, <c>speed</c>, <c>entity</c>; other groups become attributes.
/// </summary>
public sealed class AppLogJobOptions
{
    /// <summary>Job name, e.g. "nightly_export". Letters, digits, '_', '-' and '.'.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Message pattern of the line that starts a run.</summary>
    public string? Start { get; set; }

    /// <summary>Message pattern of the line that ends a run successfully.</summary>
    public string? End { get; set; }

    /// <summary>Message pattern of the line that ends a run with a failure (checked before <see cref="End"/>).</summary>
    public string? Failed { get; set; }
}
