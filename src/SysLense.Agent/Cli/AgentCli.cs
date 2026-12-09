using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.ServiceProcess;
using Microsoft.Extensions.Configuration;
using SysLense.Agent.Api;
using SysLense.Agent.Configuration;
using SysLense.Agent.Sql;
using SysLense.Agent.Storage;
using SysLense.Agent.Windows;

namespace SysLense.Agent.Cli;

/// <summary>Entry point: dispatches CLI commands; <c>run</c> starts the agent host.</summary>
internal static class AgentCli
{
    public static async Task<int> MainAsync(string[] args)
    {
        if (!CommandLine.TryParse(args, out var command, out var error))
        {
            await Console.Error.WriteLineAsync(error).ConfigureAwait(false);
            await Console.Error.WriteLineAsync(CommandLine.Usage).ConfigureAwait(false);
            return 2;
        }

        var cmd = command!;
        try
        {
            return cmd.Name switch
            {
                "run" => await AgentHost.RunAsync(cmd.PassThrough).ConfigureAwait(false),
                "install" => Install(cmd, Console.Out),
                "uninstall" => Uninstall(cmd, Console.Out),
                "status" => Status(Console.Out),
                "api-key" => RotateApiKey(Console.Out),
                "sql-setup" => SqlCli.Setup(cmd, Console.Out),
                "sql-add" => RequireElevation(Console.Out) ? SqlCli.Add(cmd, AgentPaths.MachineConfigFile, Console.In, Console.Out) : 5,
                "sql-remove" => RequireElevation(Console.Out) ? SqlCli.Remove(cmd, AgentPaths.MachineConfigFile, Console.Out) : 5,
                "sql-list" => SqlCli.List(SqlCli.LoadOptions(AgentPaths.MachineConfigFile), new RegistrySqlDiscovery(), Console.Out),
                "sql-test" => await SqlTestAsync(cmd).ConfigureAwait(false),
                "applog-test" => AppLogCli.Test(cmd, SqlCli.LoadOptions(AgentPaths.MachineConfigFile), Console.Out),
                "applog-add" => RequireElevation(Console.Out) ? AppLogCli.Add(cmd, AgentPaths.MachineConfigFile, Console.In, Console.Out) : 5,
                "applog-remove" => RequireElevation(Console.Out) ? AppLogCli.Remove(cmd, AgentPaths.MachineConfigFile, Console.Out) : 5,
                _ => Help(Console.Out),
            };
        }
        catch (Exception ex) when (cmd.Name != "run" && ex is not OutOfMemoryException)
        {
            await Console.Error.WriteLineAsync($"{cmd.Name} failed: {ex.Message}").ConfigureAwait(false);
            return 1;
        }
    }

    private static Task<int> SqlTestAsync(ParsedCommand cmd)
    {
        var options = SqlCli.LoadOptions(AgentPaths.MachineConfigFile);
        return SqlCli.TestAsync(cmd, options, new RegistrySqlDiscovery(), new SqlReader(Microsoft.Extensions.Options.Options.Create(options)),
            Console.Out, CancellationToken.None);
    }

    private static int Help(TextWriter output)
    {
        output.WriteLine(CommandLine.Usage);
        return 0;
    }

    private static bool RequireElevation(TextWriter output)
    {
        if (DataDirectorySecurity.IsElevated())
        {
            return true;
        }

        output.WriteLine("This command must be run from an elevated (Administrator) prompt.");
        return false;
    }

    private static int Install(ParsedCommand cmd, TextWriter output)
    {
        if (!RequireElevation(output))
        {
            return 5;
        }

        var root = AgentConfigFile.Load(AgentPaths.MachineConfigFile);
        var port = Contracts.LocalAgentLink.DefaultPort;
        if (cmd.Get("port") is { } portText
            && (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535))
        {
            output.WriteLine("--port must be between 1 and 65535.");
            return 2;
        }

        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot determine the executable path.");
        output.WriteLine($"Installing {AgentInfo.DisplayName} from {exe}");

        DataDirectorySecurity.EnsureSecured(AgentPaths.MachineDirectory);
        output.WriteLine($"  Data folder:   {AgentPaths.MachineDirectory} (Administrators + SYSTEM only)");

        var thumbprint = AgentConfigFile.GetString(root, "Api", "CertificateThumbprint");
        if (!MachineCertificateExists(thumbprint))
        {
            using var cert = AgentCertificate.CreateInMachineStore();
            thumbprint = cert.Thumbprint;
            output.WriteLine($"  Certificate:   created {thumbprint} in LocalMachine\\My");
        }
        else
        {
            output.WriteLine($"  Certificate:   reusing {thumbprint}");
        }

        if (cmd.Has("new-api-key") || string.IsNullOrEmpty(AgentConfigFile.GetString(root, "Api", "ApiKeySha256"))
            || string.IsNullOrEmpty(AgentConfigFile.GetString(root, "Api", Contracts.LocalAgentLink.ProtectedKeySetting)))
        {
            SetNewKey(root);
            output.WriteLine("  API key:       created (stored for the SysLense App on this server; never shown)");
        }

        AgentConfigFile.Set(root, "Api", "Enabled", true);
        AgentConfigFile.Set(root, "Api", "Port", port);
        AgentConfigFile.Set(root, "Api", "BindAddress", "127.0.0.1");
        AgentConfigFile.Set(root, "Api", "CertificateThumbprint", thumbprint);
        AgentConfigFile.Save(AgentPaths.MachineConfigFile, root);
        output.WriteLine($"  Config:        {AgentPaths.MachineConfigFile}");

        if (ServiceExists())
        {
            RunTolerant(SystemCommands.StopService(), output);
            RunChecked(SystemCommands.ReconfigureService(exe), output);
        }
        else
        {
            RunChecked(SystemCommands.CreateService(exe), output);
        }

        RunChecked(SystemCommands.DescribeService(), output);
        RunChecked(SystemCommands.ServiceSidUnrestricted(), output);
        RunChecked(SystemCommands.ServiceRecovery(), output);
        RunChecked(SystemCommands.StartService(), output);
        output.WriteLine($"  Service:       {AgentInfo.ServiceName} started (LocalSystem, delayed auto-start)");
        output.WriteLine($"  API:           https://127.0.0.1:{port}{Contracts.ContractVersion.ApiPrefix} (this server only)");
        output.WriteLine($"  SQL Server:    the agent connects as {SqlSetupScript.ServiceLogin}; create that login with 'syslense-agent sql-setup'");
        output.WriteLine();
        output.WriteLine("The SysLense App on this server connects to the agent automatically.");
        return 0;
    }

    /// <summary>Stores a new API key: its hash for the Agent, and a DPAPI-protected copy for the App (SPEC §2).</summary>
    internal static void SetNewKey(System.Text.Json.Nodes.JsonObject root)
    {
        var key = ApiKey.Generate();
        AgentConfigFile.Set(root, "Api", "ApiKeySha256", ApiKey.Hash(key));
        AgentConfigFile.Set(root, "Api", Contracts.LocalAgentLink.ProtectedKeySetting, ApiKey.ProtectForLocalApp(key));
    }

    private static int Uninstall(ParsedCommand cmd, TextWriter output)
    {
        if (!RequireElevation(output))
        {
            return 5;
        }

        if (ServiceExists())
        {
            RunTolerant(SystemCommands.StopService(), output);
            WaitForStopped(TimeSpan.FromSeconds(30));
            RunChecked(SystemCommands.DeleteService(), output);
            output.WriteLine($"Service {AgentInfo.ServiceName} removed.");
        }

        if (cmd.Has("purge"))
        {
            var root = AgentConfigFile.Load(AgentPaths.MachineConfigFile);
            if (AgentConfigFile.GetString(root, "Api", "CertificateThumbprint") is { } thumb && AgentCertificate.RemoveFromMachineStore(thumb))
            {
                output.WriteLine($"Certificate {thumb} removed.");
            }

            if (Directory.Exists(AgentPaths.MachineDirectory))
            {
                Directory.Delete(AgentPaths.MachineDirectory, recursive: true);
                output.WriteLine($"Deleted {AgentPaths.MachineDirectory}.");
            }
        }
        else
        {
            output.WriteLine($"Data and configuration kept in {AgentPaths.MachineDirectory} (use --purge to delete).");
        }

        return 0;
    }

    private static int RotateApiKey(TextWriter output)
    {
        if (!RequireElevation(output))
        {
            return 5;
        }

        var root = AgentConfigFile.Load(AgentPaths.MachineConfigFile);
        SetNewKey(root);
        AgentConfigFile.Save(AgentPaths.MachineConfigFile, root);
        output.WriteLine("API key replaced. The previous key no longer works; the running agent and the SysLense App on this server");
        output.WriteLine("pick up the new one automatically.");
        return 0;
    }

    private static int Status(TextWriter output)
    {
        output.WriteLine($"{AgentInfo.DisplayName} {WindowsHostInfoSource.AgentVersion}");
        output.WriteLine($"  Service:       {ServiceState()}");
        output.WriteLine($"  Config file:   {AgentPaths.MachineConfigFile}{(File.Exists(AgentPaths.MachineConfigFile) ? string.Empty : " (not found or not readable)")}");

        var config = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: true)
            .AddJsonFile(AgentPaths.MachineConfigFile, optional: true)
            .Build();
        var options = config.GetSection(AgentOptions.SectionName).Get<AgentOptions>() ?? new AgentOptions();
        output.WriteLine($"  API:           {(options.Api.Enabled ? $"https://{options.Api.BindAddress}:{options.Api.Port}" : "disabled")}");
        output.WriteLine($"  Certificate:   {options.Api.CertificateThumbprint ?? "(not configured)"}");
        output.WriteLine($"  API key:       {(string.IsNullOrEmpty(options.Api.ApiKeySha256) ? "NOT configured (all requests refused)" : "configured")}" +
                         $"{(string.IsNullOrEmpty(options.Api.LocalApiKeyProtected) ? "; not stored for the App (run 'syslense-agent install')" : "; stored for the App")}");

        var db = AgentPaths.DatabaseFile(AgentPaths.ResolveDataDirectory(options));
        output.WriteLine($"  Buffer:        {db}");
        if (!File.Exists(db))
        {
            output.WriteLine("                 (not created yet, or not readable without elevation)");
            return 0;
        }

        try
        {
            using var store = new SqliteBatchStore(db, TimeSpan.FromDays(options.Storage.RetentionDays),
                options.Storage.MaxSizeMb * 1024 * 1024);
            var s = store.GetStatsAsync(CancellationToken.None).GetAwaiter().GetResult();
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"                 {s.BatchCount} batches, {s.UsedBytes / 1048576.0:F1} MB used of {options.Storage.MaxSizeMb} MB, cursors {s.OldestCursor}..{s.LatestCursor}"));
            output.WriteLine($"                 oldest {Format(s.OldestBatchUtc)}, newest {Format(s.NewestBatchUtc)}, last pull {Format(s.LastPullUtc)}");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            output.WriteLine($"                 cannot read: {ex.Message}");
        }

        return 0;
    }

    private static string Format(DateTime? utc) =>
        utc is { } t ? t.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture) : "never";

    private static bool MachineCertificateExists(string? thumbprint)
    {
        if (string.IsNullOrWhiteSpace(thumbprint))
        {
            return false;
        }

        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly);
        var found = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
        var ok = found.Any(c => c.HasPrivateKey);
        foreach (var c in found)
        {
            c.Dispose();
        }

        return ok;
    }

    private static bool ServiceExists() => ServiceState() != "not installed";

    private static string ServiceState()
    {
        try
        {
            using var sc = new ServiceController(AgentInfo.ServiceName);
            return sc.Status.ToString();
        }
        catch (InvalidOperationException)
        {
            return "not installed";
        }
    }

    private static void WaitForStopped(TimeSpan timeout)
    {
        try
        {
            using var sc = new ServiceController(AgentInfo.ServiceName);
            sc.WaitForStatus(ServiceControllerStatus.Stopped, timeout);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ServiceProcess.TimeoutException)
        {
            // Not installed or slow to stop; sc delete marks it for deletion anyway.
        }
    }

    private static void RunChecked(SystemCommand command, TextWriter output)
    {
        var (code, text) = ProcessRunner.Run(command);
        if (code != 0)
        {
            throw new InvalidOperationException($"'{command}' exited with {code}: {text}");
        }

        _ = output;
    }

    private static void RunTolerant(SystemCommand command, TextWriter output)
    {
        var (code, _) = ProcessRunner.Run(command);
        _ = code;
        _ = output;
    }
}
