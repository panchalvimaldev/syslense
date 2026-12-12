using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using SysLense.Agent.Configuration;
using SysLense.Agent.Sql;
using SysLense.Core.Sql;

namespace SysLense.Agent.Cli;

/// <summary>
/// SQL Server commands: print the read-only login script, add/remove/list monitored instances in agent.json and test
/// connections. SysLense never runs the setup script itself (read-only towards monitored systems).
/// </summary>
internal static class SqlCli
{
    public static int Setup(ParsedCommand cmd, TextWriter output)
    {
        var sqlLogin = cmd.Has("sql-login");
        var login = cmd.Get("login") ?? (sqlLogin ? "syslense_reader" : SqlSetupScript.ServiceLogin);
        output.Write(SqlSetupScript.Generate(login, sqlLogin));
        output.WriteLine();
        output.WriteLine(sqlLogin
            ? "-- Then: syslense-agent sql-add --name <name> --server <server> --auth sql --user " + login + " --password-stdin"
            : "-- The agent service connects as " + SqlSetupScript.ServiceLogin + " (service SID, enabled by 'syslense-agent install').");
        return 0;
    }

    /// <summary>Adds or replaces an instance in the configuration file.</summary>
    public static int Add(ParsedCommand cmd, string configPath, TextReader input, TextWriter output)
    {
        var name = cmd.Get("name");
        var server = cmd.Get("server");
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128)
        {
            output.WriteLine("--name is required (at most 128 characters).");
            return 2;
        }

        if (SqlTarget.Validate(server) is { } problem)
        {
            output.WriteLine("--server: " + problem);
            return 2;
        }

        var auth = (cmd.Get("auth") ?? "windows").ToLowerInvariant() switch
        {
            "windows" => "Windows",
            "sql" => "Sql",
            _ => null,
        };
        var encrypt = (cmd.Get("encrypt") ?? "optional").ToLowerInvariant() switch
        {
            "optional" => "Optional",
            "mandatory" => "Mandatory",
            "strict" => "Strict",
            _ => null,
        };
        if (auth is null || encrypt is null)
        {
            output.WriteLine("--auth must be windows or sql; --encrypt must be optional, mandatory or strict.");
            return 2;
        }

        var instance = new JsonObject
        {
            ["Name"] = name,
            ["Server"] = server!.Trim(),
            ["Enabled"] = true,
            ["Authentication"] = auth,
            ["Encrypt"] = encrypt,
            ["TrustServerCertificate"] = cmd.Has("trust-server-certificate"),
        };

        if (auth == "Sql")
        {
            var user = cmd.Get("user");
            if (string.IsNullOrWhiteSpace(user) || !cmd.Has("password-stdin"))
            {
                output.WriteLine("SQL authentication needs --user <login> and --password-stdin (the password is read from standard input).");
                return 2;
            }

            var password = input.ReadLine()?.TrimEnd('\r', '\n');
            if (string.IsNullOrEmpty(password))
            {
                output.WriteLine("No password on standard input.");
                return 2;
            }

            instance["UserName"] = user;
            instance["PasswordProtected"] = SqlTarget.ProtectPassword(password);
        }

        var root = AgentConfigFile.Load(configPath);
        var list = Instances(root);
        var existing = list.Where(n => string.Equals(n?["Name"]?.GetValue<string>(), name, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var e in existing)
        {
            list.Remove(e);
        }

        list.Add(instance);
        AgentConfigFile.Save(configPath, root);
        output.WriteLine($"{(existing.Count > 0 ? "Updated" : "Added")} SQL Server instance '{name}' ({server!.Trim()}, {auth} authentication).");
        output.WriteLine("The running service picks up the change automatically. Check it with: syslense-agent sql-test --name " + name);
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
        var list = Instances(root);
        var matches = list.Where(n => string.Equals(n?["Name"]?.GetValue<string>(), name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
        {
            output.WriteLine($"No configured instance named '{name}'.");
            return 1;
        }

        foreach (var m in matches)
        {
            list.Remove(m);
        }

        AgentConfigFile.Save(configPath, root);
        output.WriteLine($"Removed '{name}'. If it is installed on this machine and auto-discovery is on, it is still monitored;"
            + " to stop that, add it back with \"Enabled\": false or set Collectors:Sql:AutoDiscover to false.");
        return 0;
    }

    public static int List(AgentOptions options, ISqlDiscovery discovery, TextWriter output)
    {
        var targets = SqlTarget.Resolve(options.Collectors.Sql, discovery);
        output.WriteLine($"SQL collector: {(options.Collectors.Sql.Enabled ? "enabled" : "disabled")}, auto-discovery {(options.Collectors.Sql.AutoDiscover ? "on" : "off")}");
        if (targets.Count == 0)
        {
            output.WriteLine("  No instances configured or found on this machine.");
            return 0;
        }

        foreach (var t in targets)
        {
            output.WriteLine($"  {t.Name,-20} {(t.Configured ? "configured" : "discovered"),-11} {(t.Server.Length > 0 ? t.Server : "-"),-40} {t.Options.Authentication}");
            if (t.Problem is not null)
            {
                output.WriteLine($"  {string.Empty,-20} ! {t.Problem}");
            }
        }

        return 0;
    }

    /// <summary>Connects to each (or the named) instance as the current user and reports identity and permissions.</summary>
    public static async Task<int> TestAsync(ParsedCommand cmd, AgentOptions options, ISqlDiscovery discovery, ISqlReader reader, TextWriter output,
        CancellationToken cancellationToken)
    {
        var name = cmd.Get("name");
        var targets = SqlTarget.Resolve(options.Collectors.Sql, discovery)
            .Where(t => name is null || string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (targets.Count == 0)
        {
            await output.WriteLineAsync(name is null ? "No SQL Server instances configured or found." : $"No instance named '{name}'.").ConfigureAwait(false);
            return 1;
        }

        var failures = 0;
        foreach (var t in targets)
        {
            await output.WriteLineAsync($"{t.Name} ({(t.Server.Length > 0 ? t.Server : "no usable address")})").ConfigureAwait(false);
            if (t.Problem is not null)
            {
                await output.WriteLineAsync("  ! " + t.Problem).ConfigureAwait(false);
                failures++;
                continue;
            }

            try
            {
                var p = await reader.ProbeAsync(t, cancellationToken).ConfigureAwait(false);
                await output.WriteLineAsync($"  Connected as {p.LoginName}, SQL Server {p.Version}").ConfigureAwait(false);
                await output.WriteLineAsync($"  Readable databases: {p.Databases.Count}" + (p.DatabasesWithoutAccess.Count > 0
                    ? $"; without access: {string.Join(", ", p.DatabasesWithoutAccess)}" : string.Empty)).ConfigureAwait(false);
                await output.WriteLineAsync(p.MissingPermissions.Count == 0 ? "  Permissions: all granted" : "  Missing: " + string.Join("; ", p.MissingPermissions)).ConfigureAwait(false);
                if (t.Options.Authentication == "Windows")
                {
                    await output.WriteLineAsync($"  Note: this test ran as {Environment.UserDomainName}\\{Environment.UserName}; the service connects as {SqlSetupScript.ServiceLogin}.").ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (SqlInstanceRegistry.IsSqlFailure(ex))
            {
                await output.WriteLineAsync("  ! " + SqlInstanceRegistry.Describe(ex)).ConfigureAwait(false);
                failures++;
            }
        }

        return failures == 0 ? 0 : 1;
    }

    /// <summary>The effective options: appsettings.json next to the executable, then the machine configuration file.</summary>
    public static AgentOptions LoadOptions(string configPath)
    {
        var config = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: true)
            .AddJsonFile(configPath, optional: true)
            .Build();
        return config.GetSection(AgentOptions.SectionName).Get<AgentOptions>() ?? new AgentOptions();
    }

    private static JsonArray Instances(JsonObject root)
    {
        var sysLense = Child(root, AgentOptions.SectionName);
        var sql = Child(Child(sysLense, "Collectors"), "Sql");
        if (sql["Instances"] is JsonArray array)
        {
            return array;
        }

        var created = new JsonArray();
        sql["Instances"] = created;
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
}
