using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using SysLense.Agent.AppLogs;
using SysLense.Agent.Configuration;
using SysLense.Contracts.Payloads;
using SysLense.Core.Logs;
using SysLense.Core.Text;

namespace SysLense.Agent.Cli;

/// <summary>
/// Custom log source commands: <c>applog-test</c> shows how a source reads a file; <c>applog-add</c> /
/// <c>applog-remove</c> change the sources in agent.json (e.g. with the definition the Server's log source wizard
/// generates).
/// </summary>
internal static class AppLogCli
{
    private const int TailBytes = 512 * 1024;

    public static int Test(ParsedCommand cmd, AgentOptions options, TextWriter output)
    {
        var o = options.Collectors.AppLogs;
        var name = cmd.Get("source");
        var source = o.Sources.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        if (source is null)
        {
            output.WriteLine(o.Sources.Count == 0
                ? "No custom log sources are configured (SysLense:Collectors:AppLogs:Sources)."
                : $"Unknown source '{name}'. Configured: {string.Join(", ", o.Sources.Select(s => s.Name))}.");
            return 2;
        }

        AppLogFormat format;
        try
        {
            format = AppLogFormat.Create(source);
        }
        catch (ArgumentException ex)
        {
            output.WriteLine($"Source '{source.Name}' is invalid: {ex.Message}");
            return 2;
        }

        var file = cmd.Get("file") ?? Newest(source);
        if (file is null || !File.Exists(file))
        {
            output.WriteLine(file is null
                ? $"No file matching {source.FilePattern} in {Environment.ExpandEnvironmentVariables(source.Folder)}."
                : $"File not found: {file}");
            return 2;
        }

        var maxShown = int.TryParse(cmd.Get("show"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 15;
        var length = new FileInfo(file).Length;
        var read = TextLineReader.Read(file, Math.Max(0, length - TailBytes), int.MaxValue, TailBytes + 4096);
        var redactor = new TextRedactor([.. o.Redact, .. source.Redact], o.MaskEmails);

        // Reading from the middle of a large file starts inside a line: drop that fragment.
        var lines = read.Lines.Skip(length > TailBytes ? 1 : 0).Select(l => l.Text).ToList();
        var (entries, rejected) = format.ParseLines(lines, Path.GetFileName(file), redactor, o.MaxLinesPerEntry, o.MaxMessageLength);

        output.WriteLine($"Source:   {source.Name} ({format.FormatName}{(format.Preset is null ? string.Empty : ", preset " + format.Preset)}, times in {format.Zone.Id})");
        output.WriteLine($"File:     {file} (last {Math.Min(length, TailBytes):N0} bytes)");
        output.WriteLine($"Lines:    {lines.Count:N0}; entries: {entries.Count:N0}; lines matching no entry: {rejected:N0}");
        var notable = entries.Where(format.IsNotable).ToList();
        output.WriteLine($"Sent:     {notable.Count:N0} entries (level {AppLogLevels.Ordered[format.MinLevelRank]} and above, or matched by a job or event rule); the rest are only counted.");
        foreach (var g in entries.Where(e => e.Event is not null).GroupBy(e => e.Event!).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            output.WriteLine($"  event {g.Key}: {g.Count()}");
        }

        foreach (var r in AppLogJobs.Runs(entries).Take(maxShown))
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  job {r.Job}{(r.Instance is null ? string.Empty : " (" + r.Instance + ")")}: {r.StartUtc ?? r.EndUtc:yyyy-MM-dd HH:mm:ss}Z, {r.Outcome}{(r.DurationMs is { } d ? $", {d / 1000:0.#} s" : string.Empty)}"));
        }

        output.WriteLine();
        foreach (var e in notable.TakeLast(maxShown))
        {
            var details = new List<string>();
            if (e.Event is not null) { details.Add("event=" + e.Event); }
            if (e.Entity is not null) { details.Add("entity=" + e.Entity); }
            if (e.DurationMs is { } d) { details.Add(string.Create(CultureInfo.InvariantCulture, $"duration={d:0}ms")); }
            if (e.SizeBytes is { } s) { details.Add(string.Create(CultureInfo.InvariantCulture, $"size={s:N0}B")); }
            if (e.BytesPerSecond is { } bps) { details.Add(string.Create(CultureInfo.InvariantCulture, $"speed={bps:N0}B/s")); }
            if (e.Attributes is { } a) { details.AddRange(a.Select(kv => $"{kv.Key}={kv.Value}")); }

            var first = e.Message.Split('\n')[0];
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{e.TimestampUtc:yyyy-MM-dd HH:mm:ss}Z {e.Level,-11} {(first.Length > 100 ? first[..100] + "…" : first)}{(e.Lines > 1 ? $" (+{e.Lines - 1} lines)" : string.Empty)}"));
            if (details.Count > 0)
            {
                output.WriteLine("    " + string.Join("  ", details));
            }
        }

        return entries.Count > 0 ? 0 : 1;
    }

    /// <summary>
    /// Adds (or replaces, by name) a source from a JSON object (<c>--file</c>, else standard input), after checking it
    /// exactly as the service will.
    /// </summary>
    public static int Add(ParsedCommand cmd, string configPath, TextReader input, TextWriter output)
    {
        var text = cmd.Get("file") is { } file ? File.ReadAllText(file) : input.ReadToEnd();
        JsonObject node;
        try
        {
            node = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
                as JsonObject ?? throw new JsonException("expected one JSON object: the source definition.");
        }
        catch (JsonException ex)
        {
            output.WriteLine($"The source definition is not valid JSON: {ex.Message}");
            return 2;
        }

        var source = Bind(node);
        var probe = new AgentOptions();
        probe.Collectors.AppLogs.Sources.Add(source);
        var errors = AgentOptionsValidator.Validate(probe);
        if (errors.Count > 0)
        {
            foreach (var e in errors)
            {
                output.WriteLine(e);
            }

            return 2;
        }

        var root = AgentConfigFile.Load(configPath);
        var list = Sources(root);
        var existing = list.Where(n => string.Equals(n?["Name"]?.GetValue<string>(), source.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var e in existing)
        {
            list.Remove(e);
        }

        list.Add(node.DeepClone());
        AgentConfigFile.Save(configPath, root);
        output.WriteLine($"{(existing.Count > 0 ? "Updated" : "Added")} log source '{source.Name}' ({Path.Combine(source.Folder, source.FilePattern)}).");
        output.WriteLine("The running service picks up the change automatically. Check it with: syslense-agent applog-test --source " + source.Name);
        return 0;
    }

    public static int Remove(ParsedCommand cmd, string configPath, TextWriter output)
    {
        var name = cmd.Get("name");
        if (string.IsNullOrWhiteSpace(name))
        {
            output.WriteLine("--name is required.");
            return 2;
        }

        var root = AgentConfigFile.Load(configPath);
        var list = Sources(root);
        var matches = list.Where(n => string.Equals(n?["Name"]?.GetValue<string>(), name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
        {
            output.WriteLine($"No configured log source named '{name}'.");
            return 1;
        }

        foreach (var m in matches)
        {
            list.Remove(m);
        }

        AgentConfigFile.Save(configPath, root);
        output.WriteLine($"Removed log source '{name}'. Data already collected stays on the Server until retention removes it.");
        return 0;
    }

    /// <summary>Binds a source object exactly as configuration binding does when the service reads agent.json.</summary>
    internal static AppLogSourceOptions Bind(JsonObject node)
    {
        var wrapper = new JsonObject { ["Source"] = node.DeepClone() };
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(wrapper.ToJsonString()));
        var config = new ConfigurationBuilder().AddJsonStream(stream).Build();
        return config.GetSection("Source").Get<AppLogSourceOptions>() ?? new AppLogSourceOptions();
    }

    private static JsonArray Sources(JsonObject root)
    {
        var sysLense = Child(root, AgentOptions.SectionName);
        var appLogs = Child(Child(sysLense, "Collectors"), "AppLogs");
        if (appLogs["Sources"] is JsonArray array)
        {
            return array;
        }

        var created = new JsonArray();
        appLogs["Sources"] = created;
        return created;
    }

    private static JsonObject Child(JsonObject parent, string name)
    {
        if (parent[name] is JsonObject existing)
        {
            return existing;
        }

        var created = new JsonObject();
        parent[name] = created;
        return created;
    }

    private static string? Newest(AppLogSourceOptions source)
    {
        var folder = Environment.ExpandEnvironmentVariables(source.Folder);
        if (!Directory.Exists(folder))
        {
            return null;
        }

        return new DirectoryInfo(folder)
            .EnumerateFiles(source.FilePattern, source.Recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .FirstOrDefault()?.FullName;
    }
}
