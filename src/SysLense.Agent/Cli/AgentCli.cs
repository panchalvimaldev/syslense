using System.Globalization;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.ServiceProcess;
using Microsoft.Extensions.Configuration;
using SysLense.Agent.Api;
using SysLense.Agent.Configuration;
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
                _ => Help(Console.Out),
            };
        }
        catch (Exception ex) when (cmd.Name != "run" && ex is not OutOfMemoryException)
        {
            await Console.Error.WriteLineAsync($"{cmd.Name} failed: {ex.Message}").ConfigureAwait(false);
            return 1;
        }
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

        if (!Cidr.TryParse(cmd.Get("server-subnet"), out var subnet, out var subnetError))
        {
            output.WriteLine($"--server-subnet: {subnetError}");
            return 2;
        }

        var root = AgentConfigFile.Load(AgentPaths.MachineConfigFile);
        var port = 7444;
        if (cmd.Get("port") is { } portText
            && (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535))
        {
            output.WriteLine("--port must be between 1 and 65535.");
            return 2;
        }

        var bind = cmd.Get("bind") ?? AgentConfigFile.GetString(root, "Api", "BindAddress") ?? "0.0.0.0";
        if (!IPAddress.TryParse(bind, out _))
        {
            output.WriteLine("--bind must be an IP address.");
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
            output.WriteLine($"  Certificate:   created {thumbprint} in LocalMachine\\My (pin this on the server)");
        }
        else
        {
            output.WriteLine($"  Certificate:   reusing {thumbprint}");
        }

        string? newKey = null;
        if (cmd.Has("new-api-key") || string.IsNullOrEmpty(AgentConfigFile.GetString(root, "Api", "ApiKeySha256")))
        {
            newKey = ApiKey.Generate();
            AgentConfigFile.Set(root, "Api", "ApiKeySha256", ApiKey.Hash(newKey));
        }

        AgentConfigFile.Set(root, "Api", "Enabled", true);
        AgentConfigFile.Set(root, "Api", "Port", port);
        AgentConfigFile.Set(root, "Api", "BindAddress", bind);
        AgentConfigFile.Set(root, "Api", "CertificateThumbprint", thumbprint);
        AgentConfigFile.Set(root, "Install", "ServerSubnet", subnet!.ToString());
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
        RunChecked(SystemCommands.ServiceRecovery(), output);
        RunTolerant(SystemCommands.DeleteFirewallRule(), output);
        RunChecked(SystemCommands.AddFirewallRule(exe, port, subnet), output);
        output.WriteLine($"  Firewall:      TCP {port} inbound from {subnet} only (rule {SystemCommands.FirewallRuleName})");
        RunChecked(SystemCommands.StartService(), output);
        output.WriteLine($"  Service:       {AgentInfo.ServiceName} started (LocalSystem, delayed auto-start)");

        output.WriteLine();
        output.WriteLine($"Agent URL:   https://{Environment.MachineName}:{port}{Contracts.ContractVersion.ApiPrefix}");
        output.WriteLine($"Thumbprint:  {thumbprint}");
        if (newKey is not null)
        {
            output.WriteLine($"API key:     {newKey}");
            output.WriteLine("             Store it in the SysLense server now; it is not saved on this machine and cannot be shown again.");
        }

        return 0;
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

        RunTolerant(SystemCommands.DeleteFirewallRule(), output);
        output.WriteLine($"Firewall rule {SystemCommands.FirewallRuleName} removed.");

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
        var key = ApiKey.Generate();
        AgentConfigFile.Set(root, "Api", "ApiKeySha256", ApiKey.Hash(key));
        AgentConfigFile.Save(AgentPaths.MachineConfigFile, root);
        output.WriteLine($"New API key: {key}");
        output.WriteLine("The previous key no longer works. The running service picks up the change automatically.");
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
        output.WriteLine($"  API key:       {(string.IsNullOrEmpty(options.Api.ApiKeySha256) ? "NOT configured (all requests refused)" : "configured")}");
        output.WriteLine($"  Remote subnet: {config["SysLense:Install:ServerSubnet"] ?? "(unknown)"}");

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
