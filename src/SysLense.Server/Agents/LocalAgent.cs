using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SysLense.Contracts;
using SysLense.Server.Configuration;

namespace SysLense.Server.Agents;

/// <summary>The local Agent's connection, or why the App cannot import from it yet.</summary>
/// <param name="Agent">Connection settings; always set, so the UI can show the server even before the first import.</param>
/// <param name="Problem">Why importing is not possible (Agent not installed, config not readable…); null if it is.</param>
internal sealed record LocalAgentStatus(AgentConfig Agent, string? Problem)
{
    /// <summary>True if the App should import from the Agent.</summary>
    public bool CanPull => Problem is null && Agent.Enabled;
}

/// <summary>
/// Finds the Agent installed on the same server (SPEC §2): reads its agent.json for the API port, certificate and the
/// API key stored for the App (<see cref="LocalAgentLink"/>). Settings in <see cref="LocalAgentOptions"/> override
/// what is read. The file is read again only when it changes.
/// </summary>
internal static class LocalAgent
{
    /// <summary>Key of the local Agent's data in the store.</summary>
    public const string Id = "local";

    private static readonly Lock s_gate = new();
    private static (string Path, DateTime WriteUtc, long Length, AgentFile? File, string? Error) s_cache;

    /// <summary>What was read from agent.json.</summary>
    internal sealed record AgentFile(int Port, string? CertificateThumbprint, string? ApiKeyProtected, bool ApiEnabled);

    /// <summary>The Agent's configuration file: SysLense:Agent:ConfigFile, else %ProgramData%\SysLense\agent.json.</summary>
    public static string ConfigPath(LocalAgentOptions options) =>
        string.IsNullOrWhiteSpace(options?.ConfigFile) ? LocalAgentLink.DefaultConfigFile : Environment.ExpandEnvironmentVariables(options.ConfigFile);

    public static LocalAgentStatus Resolve(LocalAgentOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var path = ConfigPath(options);
        var overridesComplete = !string.IsNullOrWhiteSpace(options.Url) && !string.IsNullOrWhiteSpace(options.CertificateThumbprint)
                                && !string.IsNullOrWhiteSpace(options.ApiKeyProtected);
        var (file, error) = overridesComplete ? (null, null) : Read(path);

        var agent = new AgentConfig
        {
            Id = Id,
            Name = Environment.MachineName,
            Url = Pick(options.Url, file is null ? null : string.Create(CultureInfo.InvariantCulture, $"https://127.0.0.1:{file.Port}")),
            CertificateThumbprint = AgentConfigRules.NormalizeThumbprint(Pick(options.CertificateThumbprint, file?.CertificateThumbprint)),
            ApiKeyProtected = Pick(options.ApiKeyProtected, file?.ApiKeyProtected),
            PullIntervalSeconds = options.PullIntervalSeconds,
            Enabled = options.Enabled,
        };

        string? problem = null;
        if (agent.Url.Length == 0 || agent.CertificateThumbprint.Length == 0 || agent.ApiKeyProtected.Length == 0)
        {
            problem = error
                ?? (file is { ApiEnabled: false } ? "The SysLense Agent's API is disabled (SysLense:Api:Enabled in agent.json)."
                    : "The SysLense Agent on this server is not fully set up (no certificate or API key yet). Run 'syslense-agent install' from an elevated prompt.");
        }

        return new LocalAgentStatus(agent, problem);
    }

    internal static (AgentFile? File, string? Error) Read(string path)
    {
        lock (s_gate)
        {
            DateTime writeUtc;
            long length;
            try
            {
                if (!File.Exists(path))
                {
                    return (null, $"The SysLense Agent is not installed on this server ({path} not found). Install it with 'syslense-agent install'.");
                }

                var info = new FileInfo(path);
                writeUtc = info.LastWriteTimeUtc;
                length = info.Length;
                if (string.Equals(s_cache.Path, path, StringComparison.OrdinalIgnoreCase) && s_cache.WriteUtc == writeUtc && s_cache.Length == length)
                {
                    return (s_cache.File, s_cache.Error);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return (null, $"Cannot read {path}: {ex.Message}");
            }

            (AgentFile? File, string? Error) result;
            try
            {
                result = (Parse(File.ReadAllText(path)), null);
            }
            catch (UnauthorizedAccessException)
            {
                result = (null, $"Cannot read {path}: only Administrators and SYSTEM can. Run the App as its service (or elevated).");
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                result = (null, $"Cannot read {path}: {ex.Message}");
            }

            s_cache = (path, writeUtc, length, result.File, result.Error);
            return result;
        }
    }

    internal static AgentFile Parse(string json)
    {
        var root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var api = root?["SysLense"]?["Api"];
        return new AgentFile(
            api?["Port"] is JsonValue p && p.TryGetValue<int>(out var port) ? port : LocalAgentLink.DefaultPort,
            Text(api?["CertificateThumbprint"]),
            Text(api?[LocalAgentLink.ProtectedKeySetting]),
            api?["Enabled"] is not JsonValue e || !e.TryGetValue<bool>(out var enabled) || enabled);
    }

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static string Pick(string? overrideValue, string? fromFile) =>
        !string.IsNullOrWhiteSpace(overrideValue) ? overrideValue.Trim() : fromFile ?? string.Empty;
}
