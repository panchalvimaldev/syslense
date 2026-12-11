using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SysLense.Core.Logs;

namespace SysLense.Server.Agents;

/// <summary>The outcome of a change to the Agent's configuration: success, or why nothing was written.</summary>
internal sealed record ConfigChangeResult(bool Saved, IReadOnlyList<string> Errors)
{
    public static ConfigChangeResult Ok { get; } = new(true, []);

    public static ConfigChangeResult Failed(params string[] errors) => new(false, errors);
}

/// <summary>
/// Custom log sources in the Agent's configuration file (agent.json), edited from the App's Settings page. This is
/// SysLense's own configuration; the monitored server, IIS and SQL Server are never changed.
/// <list type="bullet">
///   <item>A source is checked with the same rules the Agent applies (<see cref="AppLogSourceRules"/>) before anything is written.
///     The Agent checks again when it reloads the file and keeps its previous settings if the change is invalid.</item>
///   <item>Only <c>SysLense:Collectors:AppLogs:Sources</c> changes; every other setting (API key, certificate, SQL instances) is kept.</item>
///   <item>The file is written through a temporary file in the same folder and replaced in one step, with an ACL that lets only
///     Administrators and SYSTEM (the Agent service account) read or change it.</item>
/// </list>
/// </summary>
internal sealed class AgentConfigWriter(string path, bool secure)
{
    private const string Section = "SysLense";
    private static readonly JsonSerializerOptions s_write = new() { WriteIndented = true };
    private static readonly JsonDocumentOptions s_read = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>The writer for the real Agent: the file gets the protected ACL.</summary>
    public static AgentConfigWriter ForAgent(string path) => new(path, secure: OperatingSystem.IsWindows());

    public string Path { get; } = path;

    /// <summary>The configured sources (empty if none), or why the file cannot be read.</summary>
    public (IReadOnlyList<AppLogSourceOptions> Sources, string? Error) ReadSources()
    {
        try
        {
            if (!File.Exists(Path))
            {
                return ([], NotInstalled());
            }

            return (Sources(Load()).OfType<JsonObject>().Select(Bind).ToList(), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return ([], $"Cannot read {Path}: {ex.Message}");
        }
    }

    /// <summary>Adds the source, or replaces the one with the same name.</summary>
    public ConfigChangeResult Save(AppLogSourceOptions source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var errors = AppLogSourceRules.Validate(source);
        if (errors.Count > 0)
        {
            return new ConfigChangeResult(false, errors);
        }

        return Change(list =>
        {
            Remove(list, source.Name);
            list.Add(JsonNode.Parse(LogSourceWizard.ToJson(source)));
            return true;
        });
    }

    /// <summary>Removes the source with this name (collected data is kept until retention removes it).</summary>
    public ConfigChangeResult Remove(string name)
    {
        var result = Change(list => Remove(list, name) > 0);
        return result is { Saved: false, Errors.Count: 0 } ? ConfigChangeResult.Failed($"There is no log source named '{name}'.") : result;
    }

    private ConfigChangeResult Change(Func<JsonArray, bool> edit)
    {
        try
        {
            if (!File.Exists(Path))
            {
                return ConfigChangeResult.Failed(NotInstalled());
            }

            var root = Load();
            if (!edit(Sources(root)))
            {
                return new ConfigChangeResult(false, []);
            }

            Write(root);
            return ConfigChangeResult.Ok;
        }
        catch (UnauthorizedAccessException)
        {
            return ConfigChangeResult.Failed(
                $"Access to {Path} was denied. Only Administrators and the SysLense service account may change it: run the App as a service or from an elevated prompt.");
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return ConfigChangeResult.Failed($"Could not update {Path}: {ex.Message}");
        }
    }

    private JsonObject Load() =>
        JsonNode.Parse(File.ReadAllText(Path), documentOptions: s_read) as JsonObject
        ?? throw new JsonException("the file does not contain a JSON object.");

    private void Write(JsonObject root)
    {
        var temp = Path + ".tmp";
        File.WriteAllText(temp, root.ToJsonString(s_write), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        if (secure && OperatingSystem.IsWindows())
        {
            new FileInfo(temp).SetAccessControl(ProtectedFileSecurity());
        }

        File.Move(temp, Path, overwrite: true);
    }

    /// <summary>Full control for Administrators and SYSTEM only; nothing inherited from the folder.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static FileSecurity ProtectedFileSecurity()
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
        {
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        }

        return security;
    }

    private string NotInstalled() =>
        $"The SysLense Agent is not installed on this server ({Path} not found). Install it with 'syslense-agent install' first.";

    private static int Remove(JsonArray list, string name)
    {
        var matches = list.Where(n => n is JsonObject o && string.Equals(o["Name"]?.GetValue<string>(), name, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var m in matches)
        {
            list.Remove(m);
        }

        return matches.Count;
    }

    private static JsonArray Sources(JsonObject root)
    {
        var appLogs = Child(Child(Child(root, Section), "Collectors"), "AppLogs");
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

    /// <summary>Binds a source exactly as the Agent's configuration binding does.</summary>
    private static AppLogSourceOptions Bind(JsonObject node)
    {
        var wrapper = new JsonObject { ["Source"] = node.DeepClone() };
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(wrapper.ToJsonString()));
        var config = new ConfigurationBuilder().AddJsonStream(stream).Build();
        return config.GetSection("Source").Get<AppLogSourceOptions>() ?? new AppLogSourceOptions();
    }
}
