namespace SysLense.Server.Cli;

/// <summary>A parsed command (<c>run</c>, <c>status</c> or <c>help</c>), its options and pass-through host arguments.</summary>
internal sealed record ServerCommand(
    string Name,
    IReadOnlyDictionary<string, string?> Options,
    IReadOnlyList<string> PassThrough)
{
    public string? Get(string option) => Options.TryGetValue(option, out var v) ? v : null;

    public bool Has(string option) => Options.ContainsKey(option);
}

/// <summary>Minimal, dependency-free parser for the server CLI.</summary>
internal static class ServerCommandLine
{
    private static readonly HashSet<string> s_statusOptions = new(StringComparer.OrdinalIgnoreCase) { "data-dir" };

    public const string Usage = """
        SysLense Server (the App)

        Usage:
          syslense-server [run] [host options]    Run the App and web page (default https://127.0.0.1:7443).
          syslense-server status [--data-dir <path>]
                                                  Show how the App finds the SysLense Agent on this server and
                                                  check the connection.
          syslense-server help                    Show this help.

        The App imports from the Agent installed on the same server; it finds it by itself (SPEC §2).
        """;

    public static bool TryParse(IReadOnlyList<string> args, out ServerCommand? command, out string error)
    {
        command = null;
        error = string.Empty;
        var empty = new Dictionary<string, string?>();

        if (args.Count > 0 && args[0] is "-h" or "--help" or "/?" or "-?" || args.Count > 0 && string.Equals(args[0], "help", StringComparison.OrdinalIgnoreCase))
        {
            command = new ServerCommand("help", empty, []);
            return true;
        }

        if (args.Count == 0 || args[0].StartsWith('-'))
        {
            command = new ServerCommand("run", empty, [.. args]);
            return true;
        }

        if (string.Equals(args[0], "run", StringComparison.OrdinalIgnoreCase))
        {
            command = new ServerCommand("run", empty, [.. args.Skip(1)]);
            return true;
        }

        if (!string.Equals(args[0], "status", StringComparison.OrdinalIgnoreCase))
        {
            error = $"Unknown command '{args[0]}'.";
            return false;
        }

        var options = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < args.Count; i++)
        {
            var token = args[i];
            var key = token.StartsWith("--", StringComparison.Ordinal) ? token[2..] : string.Empty;
            if (!s_statusOptions.Contains(key))
            {
                error = $"Unexpected argument '{token}'.";
                return false;
            }

            if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                error = $"Option '--{key}' needs a value.";
                return false;
            }

            options[key] = args[++i];
        }

        command = new ServerCommand("status", options, []);
        return true;
    }
}
