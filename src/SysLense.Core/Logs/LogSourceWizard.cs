using System.Text;
using System.Text.Json;
using SysLense.Contracts.Payloads;
using SysLense.Core.Text;

namespace SysLense.Core.Logs;

/// <summary>What a draft source makes of pasted sample lines.</summary>
/// <param name="Error">Why the definition is invalid, or null.</param>
/// <param name="Entries">Entries parsed from the sample, redacted.</param>
/// <param name="Rejected">Non-empty lines that start no entry (and continue none).</param>
/// <param name="Lines">Sample lines considered (after the size limits).</param>
/// <param name="Notable">Entries the agent would send (the rest are only counted).</param>
/// <param name="Runs">Job runs found in the sample.</param>
public sealed record LogSourceTestResult(
    string? Error,
    IReadOnlyList<AppLogEntry> Entries,
    int Rejected,
    int Lines,
    int Notable,
    IReadOnlyList<AppLogJobRun> Runs);

/// <summary>
/// The log source wizard's logic (SPEC §5.5): tests a draft definition against sample lines the user pasted, suggests
/// a preset, and writes the definition as JSON for <c>syslense-agent applog-add</c>. Pure; samples are never stored.
/// </summary>
public static class LogSourceWizard
{
    /// <summary>Most sample lines read.</summary>
    public const int MaxSampleLines = 2000;

    /// <summary>Most sample characters read.</summary>
    public const int MaxSampleChars = 512 * 1024;

    private static readonly JsonWriterOptions s_writerOptions = new() { Indented = true };

    /// <summary>Splits pasted text into lines, within <see cref="MaxSampleChars"/> and <see cref="MaxSampleLines"/>.</summary>
    public static IReadOnlyList<string> SampleLines(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var limited = text.Length > MaxSampleChars ? text[..MaxSampleChars] : text;
        return [.. limited.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Take(MaxSampleLines)];
    }

    /// <summary>Parses the sample with <paramref name="source"/> as the agent would (same parser, same redaction).</summary>
    public static LogSourceTestResult Test(AppLogSourceOptions source, string? sample, TextRedactor? redactor = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var lines = SampleLines(sample);
        AppLogFormat format;
        try
        {
            format = AppLogFormat.Create(source);
        }
        catch (ArgumentException ex)
        {
            return new LogSourceTestResult(ex.Message, [], 0, lines.Count, 0, []);
        }

        var (entries, rejected) = format.ParseLines(lines, "sample", redactor ?? new TextRedactor(source.Redact, maskEmails: true), 200, 4000);
        return new LogSourceTestResult(null, entries, rejected, lines.Count, entries.Count(format.IsNotable), AppLogJobs.Runs(entries));
    }

    /// <summary>
    /// The definition as a JSON object for <c>applog-add</c> or for <c>SysLense:Collectors:AppLogs:Sources</c> in
    /// agent.json. Settings left at their defaults are omitted.
    /// </summary>
    public static string ToJson(AppLogSourceOptions source)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, s_writerOptions))
        {
            w.WriteStartObject();
            w.WriteString("Name", source.Name);
            w.WriteString("Folder", source.Folder);
            w.WriteString("FilePattern", source.FilePattern);
            if (source.Recursive)
            {
                w.WriteBoolean("Recursive", true);
            }

            Optional(w, "Preset", source.Preset);
            Optional(w, "Format", source.Format);
            Optional(w, "Pattern", source.Pattern);
            Strings(w, "TimestampFormats", source.TimestampFormats);
            Optional(w, "TimeZone", source.TimeZone);
            if (source.Multiline is { } multiline)
            {
                w.WriteBoolean("Multiline", multiline);
            }

            Optional(w, "MinLevel", source.MinLevel);
            if (source.Fields.Count > 0)
            {
                w.WriteStartObject("Fields");
                foreach (var (role, property) in source.Fields.Where(kv => !string.IsNullOrWhiteSpace(kv.Value)))
                {
                    w.WriteString(role, property);
                }

                w.WriteEndObject();
            }

            Optional(w, "DurationUnit", source.DurationUnit);
            if (source.Jobs.Count > 0)
            {
                w.WriteStartArray("Jobs");
                foreach (var j in source.Jobs)
                {
                    w.WriteStartObject();
                    w.WriteString("Name", j.Name);
                    Optional(w, "Start", j.Start);
                    Optional(w, "End", j.End);
                    Optional(w, "Failed", j.Failed);
                    w.WriteEndObject();
                }

                w.WriteEndArray();
            }

            if (source.Events.Count > 0)
            {
                w.WriteStartArray("Events");
                foreach (var e in source.Events)
                {
                    w.WriteStartObject();
                    w.WriteString("Name", e.Name);
                    w.WriteString("Pattern", e.Pattern);
                    Optional(w, "Level", e.Level);
                    w.WriteEndObject();
                }

                w.WriteEndArray();
            }

            if (source.ReplacePresetEvents)
            {
                w.WriteBoolean("ReplacePresetEvents", true);
            }

            Strings(w, "Redact", source.Redact);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void Optional(Utf8JsonWriter w, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            w.WriteString(name, value);
        }
    }

    private static void Strings(Utf8JsonWriter w, string name, IEnumerable<string> values)
    {
        var list = values.Where(v => !string.IsNullOrWhiteSpace(v)).ToList();
        if (list.Count == 0)
        {
            return;
        }

        w.WriteStartArray(name);
        foreach (var v in list)
        {
            w.WriteStringValue(v);
        }

        w.WriteEndArray();
    }
}
