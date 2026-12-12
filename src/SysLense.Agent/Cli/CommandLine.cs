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
        ["install"] = new(new HashSet<string> { "port" }, new HashSet<string> { "new-api-key" }),
        ["uninstall"] = new(new HashSet<string>(), new HashSet<string> { "purge" }),
        ["install-all"] = new(new HashSet<string> { "port" }, new HashSet<string> { "new-api-key" }),
        ["uninstall-all"] = new(new HashSet<string>(), new HashSet<string> { "keep-data", "yes" }),
        ["status"] = new(new HashSet<string>(), new HashSet<string>()),
        ["api-key"] = new(new HashSet<string>(), new HashSet<string>()),
        ["sql-setup"] = new(new HashSet<string> { "login" }, new HashSet<string> { "sql-login" }),
        ["sql-add"] = new(new HashSet<string> { "name", "server", "auth", "user", "encrypt" }, new HashSet<string> { "password-stdin", "trust-server-certificate" }),
        ["sql-remove"] = new(new HashSet<string> { "name" }, new HashSet<string>()),
        ["sql-list"] = new(new HashSet<string>(), new HashSet<string>()),
        ["sql-test"] = new(new HashSet<string> { "name" }, new HashSet<string>()),
        ["applog-test"] = new(new HashSet<string> { "source", "file", "show" }, new HashSet<string>()),
        ["applog-add"] = new(new HashSet<string> { "file" }, new HashSet<string>()),
        ["applog-remove"] = new(new HashSet<string> { "name" }, new HashSet<string>()),
        ["help"] = new(new HashSet<string>(), new HashSet<string>()),
    };

    public const string Usage = """
        SysLense Agent

        Usage:
          syslense-agent [run] [host options]     Run the agent (also how the Windows service starts it).
          syslense-agent install [--port <n>] [--new-api-key]
                                                  Create/update the service, TLS certificate, API key and
                                                  configuration. The API listens on this server only (127.0.0.1);
                                                  the SysLense App here connects by itself. Requires elevation.
          syslense-agent status                   Show service, configuration and buffer status.
          syslense-agent api-key                  Replace the API key (the App picks up the new one). Requires elevation.
          syslense-agent uninstall [--purge]      Remove the service; --purge also deletes the certificate and
                                                  %ProgramData%\SysLense. Requires elevation.
          syslense-agent install-all [--port <n>] [--new-api-key]
                                                  Install or update the Agent and the App from the release zip.
                                                  Use 'syslense install'. Requires elevation.
          syslense-agent uninstall-all [--keep-data] [--yes]
                                                  Remove both, with their data unless --keep-data.
                                                  Use 'syslense uninstall'. Requires elevation.
          syslense-agent sql-setup [--login <name>] [--sql-login]
                                                  Print the T-SQL that creates the read-only monitoring login
                                                  (default NT SERVICE\SysLenseAgent). Review and run it yourself.
          syslense-agent sql-add --name <n> --server <tcp:host,port | host\inst | np:pipe>
                                 [--auth windows|sql --user <login> --password-stdin]
                                 [--encrypt optional|mandatory|strict] [--trust-server-certificate]
                                                  Monitor a SQL Server instance. Requires elevation.
          syslense-agent sql-remove --name <n>    Stop monitoring a configured instance. Requires elevation.
          syslense-agent sql-list                 List configured and discovered instances.
          syslense-agent sql-test [--name <n>]    Connect (as the current user) and check permissions.
          syslense-agent applog-test --source <name> [--file <path>] [--show <n>]
                                                  Show how a custom log source reads its newest file (or --file).
          syslense-agent applog-add [--file <source.json>]
                                                  Add or replace a custom log source from a JSON definition
                                                  (e.g. from the Server's log source wizard; stdin if no --file).
          syslense-agent applog-remove --name <n> Remove a custom log source.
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
