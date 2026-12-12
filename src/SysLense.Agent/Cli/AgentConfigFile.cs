using System.Text.Json;
using System.Text.Json.Nodes;
using SysLense.Agent.Configuration;

namespace SysLense.Agent.Cli;

/// <summary>Reads and updates the machine configuration file (agent.json), preserving settings it does not touch.</summary>
internal static class AgentConfigFile
{
    private static readonly JsonSerializerOptions s_writeOptions = new() { WriteIndented = true };

    public static JsonObject Load(string path)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        var text = File.ReadAllText(path);
        return JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        }) as JsonObject ?? [];
    }

    public static void Save(string path, JsonObject root)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var temp = path + ".tmp";
        File.WriteAllText(temp, root.ToJsonString(s_writeOptions));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Sets <c>SysLense:{section}:{key}</c>, creating objects as needed.</summary>
    public static void Set(JsonObject root, string section, string key, JsonNode? value)
    {
        var sysLense = GetOrAdd(root, AgentOptions.SectionName);
        var target = GetOrAdd(sysLense, section);
        target[key] = value;
    }

    public static string? GetString(JsonObject root, string section, string key) =>
        root[AgentOptions.SectionName]?[section]?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary><c>SysLense:{section}:Port</c>, or null when it is not set.</summary>
    public static int? GetPort(JsonObject root, string section) =>
        root[AgentOptions.SectionName]?[section]?["Port"] is JsonValue v && v.TryGetValue<int>(out var port) ? port : null;

    private static JsonObject GetOrAdd(JsonObject parent, string name)
    {
        if (parent[name] is JsonObject existing)
        {
            return existing;
        }

        var created = new JsonObject();
        parent[name] = created;
        return created;
    }
}
