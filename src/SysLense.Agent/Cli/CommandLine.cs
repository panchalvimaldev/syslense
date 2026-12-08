namespace SysLense.Agent.Cli;

/// <summary>A parsed command: name, options (<c>--name value</c> or flags) and raw pass-through arguments for <c>run</c>.</summary>
internal sealed record ParsedCommand(
    string Name,
    IReadOnlyDictionary<string, string?> Options,
    IReadOnlyList<string> PassThrough)
{
    public string? Get(string option) => Options.TryGetValue(option, out var v) ? v : null;

    public bool Has(string option) => Options.ContainsKey(option);
}

/// <summary>Minimal, dependency-free parser for the agent CLI (SPEC §13).</summary>
internal static class CommandLine
{
    private sealed record CommandDef(IReadOnlySet<string> ValueOptions, IReadOnlySet<string> Flags);

    private static readonly Dictionary<string, CommandDef> s_commands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["run"] = new(new HashSet<string>(), new HashSet<string>()),
        ["install"] = new(new HashSet<string> { "server-subnet", "port", "bind" }, new HashSet<string> { "new-api-key" }),
        ["uninstall"] = new(new HashSet<string>(), new HashSet<string> { "purge" }),
        ["status"] = new(new HashSet<string>(), new HashSet<string>()),
        ["api-key"] = new(new HashSet<string>(), new HashSet<string>()),
        ["help"] = new(new HashSet<string>(), new HashSet<string>()),
    };

    public const string Usage = """
        SysLense Agent

        Usage:
          syslense-agent [run] [host options]     Run the agent (also how the Windows service starts it).
          syslense-agent install --server-subnet <cidr> [--port <n>] [--bind <ip>] [--new-api-key]
                                                  Create/update the service, TLS certificate, API key,
                                                  configuration and LAN-only firewall rule. Requires elevation.
          syslense-agent status                   Show service, configuration and buffer status.
          syslense-agent api-key                  Generate a new API key (old key stops working). Requires elevation.
          syslense-agent uninstall [--purge]      Remove the service and firewall rule; --purge also deletes the
                                                  certificate and %ProgramData%\SysLense. Requires elevation.
          syslense-agent help                     Show this help.
        """;

    /// <summary>Parses <paramref name="args"/>. No arguments, or arguments starting with "--", mean <c>run</c>.</summary>
    public static bool TryParse(IReadOnlyList<string> args, out ParsedCommand? command, out string error)
    {
        command = null;
        error = string.Empty;

        if (args.Count > 0 && args[0] is "-h" or "--help" or "/?" or "-?")
        {
            command = new ParsedCommand("help", new Dictionary<string, string?>(), []);
            return true;
        }

        if (args.Count == 0 || args[0].StartsWith('-'))
        {
            command = new ParsedCommand("run", new Dictionary<string, string?>(), args.ToList());
            return true;
        }

        var name = args[0].ToLowerInvariant();

        if (!s_commands.TryGetValue(name, out var def))
        {
            error = $"Unknown command '{args[0]}'.";
            return false;
        }

        if (name == "run")
        {
            command = new ParsedCommand("run", new Dictionary<string, string?>(), args.Skip(1).ToList());
            return true;
        }

        var options = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < args.Count; i++)
        {
            var token = args[i];
            if (!token.StartsWith("--", StringComparison.Ordinal) || token.Length < 3)
            {
                error = $"Unexpected argument '{token}'.";
                return false;
            }

            var key = token[2..];
            if (def.Flags.Contains(key))
            {
                options[key] = null;
            }
            else if (def.ValueOptions.Contains(key))
            {
                if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    error = $"Option '--{key}' needs a value.";
                    return false;
                }

                options[key] = args[++i];
            }
            else
            {
                error = $"Unknown option '--{key}' for '{name}'.";
                return false;
            }
        }

        command = new ParsedCommand(name, options, []);
        return true;
    }
}
