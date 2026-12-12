using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using SysLense.Agent.Configuration;

namespace SysLense.Agent.Cli;

/// <summary>
/// What SysLense-Setup.exe runs around copying and deleting the program files (SPEC §9): services, certificate,
/// configuration and data. It opens no port to other machines and adds no firewall rule or scheduled task: both
/// services listen on 127.0.0.1 only.
/// </summary>
internal static class ProductSetup
{
    /// <summary>Event sources that Windows service logging registers: the two application names.</summary>
    private static readonly string[] s_eventSources = ["syslense-agent", "syslense-server"];

    /// <summary>The App's folder, next to the Agent's.</summary>
    private static string AppFolder => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", ProductFiles.AppFolder));

    public static int Install(ParsedCommand cmd, TextWriter output)
    {
        var app = Path.Combine(AppFolder, ProductFiles.AppExe);
        if (!File.Exists(app))
        {
            output.WriteLine($"The SysLense App was not found ({app}). Install SysLense with SysLense-Setup.exe.");
            return 1;
        }

        var agentConfig = AgentConfigFile.Load(AgentPaths.MachineConfigFile);
        if (!AgentCli.TryGetPort(cmd, agentConfig, output, out var port))
        {
            return 2;
        }

        // First install: if another program has a default port, take the next free one. An update keeps the ports.
        var used = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(e => e.Port).ToHashSet();
        if (cmd.Get("port") is null && AgentConfigFile.GetPort(agentConfig, "Api") is null)
        {
            port = FreePort(port, used);
        }

        used.Add(port);
        var appPort = AppPort(Path.Combine(AgentPaths.MachineDirectory, "Server", "server.json"), used);

        AgentCli.InstallAgent(Environment.ProcessPath ?? throw new InvalidOperationException("Cannot determine the executable path."),
            port, cmd.Has("new-api-key"), output);
        WindowsServices.InstallAndStart(ServiceDefinition.App, app, ownSid: false);
        var failed = new[] { ServiceDefinition.Agent, ServiceDefinition.App }
            .Where(s => !WindowsServices.StaysRunning(s, TimeSpan.FromSeconds(5))).ToList();
        if (failed.Count > 0)
        {
            output.WriteLine($"Installed, but not running: {string.Join(", ", failed.Select(s => s.Name))}. The reason is in the Windows event log (Application).");
            return 1;
        }

        File.WriteAllText(Path.Combine(Path.GetDirectoryName(AppFolder)!, ProductFiles.Shortcut),
            string.Create(CultureInfo.InvariantCulture, $"[InternetShortcut]\r\nURL=https://127.0.0.1:{appPort}/\r\n"));
        output.WriteLine($"Web page:        https://127.0.0.1:{appPort}/");
        output.WriteLine($"App:             service {ServiceDefinition.App.Name} started (LocalSystem, delayed auto-start)");
        return 0;
    }

    /// <summary>The first port from <paramref name="preferred"/> on that is not in <paramref name="used"/>.</summary>
    internal static int FreePort(int preferred, IReadOnlySet<int> used) =>
        Enumerable.Range(preferred, 100).FirstOrDefault(p => !used.Contains(p), preferred);

    /// <summary>The web page's port: the configured one, else the first free one, saved in server.json if it is not the default.</summary>
    internal static int AppPort(string settingsFile, IReadOnlySet<int> used)
    {
        const int Default = 7443;
        var settings = AgentConfigFile.Load(settingsFile);
        if (AgentConfigFile.GetPort(settings, "Ui") is { } configured)
        {
            return configured;
        }

        var port = FreePort(Default, used);
        if (port != Default)
        {
            AgentConfigFile.Set(settings, "Ui", "Port", port);
            AgentConfigFile.Save(settingsFile, settings);
        }

        return port;
    }

    /// <summary>Stops both services, so that Setup can replace their files.</summary>
    public static int Stop(TextWriter output)
    {
        WindowsServices.Stop(ServiceDefinition.App);
        WindowsServices.Stop(ServiceDefinition.Agent);
        output.WriteLine("The SysLense services are stopped.");
        return 0;
    }

    public static int Uninstall(ParsedCommand cmd, TextReader input, TextWriter output)
    {
        var keepData = cmd.Has("keep-data");
        if (!keepData && !cmd.Has("yes"))
        {
            output.WriteLine("This removes SysLense and all the data it collected, including health check reports and settings.");
            output.Write("Type yes to continue (or run it with --keep-data): ");
            if (!string.Equals(input.ReadLine()?.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
            {
                output.WriteLine("Nothing was changed.");
                return 1;
            }
        }

        // Read before anything is deleted.
        var agentData = ProductFiles.ConfiguredDataDirectory(AgentPaths.MachineConfigFile, AppContext.BaseDirectory);
        var appData = Environment.GetEnvironmentVariable("SysLense__DataDirectory", EnvironmentVariableTarget.Machine) is { Length: > 0 } fromEnvironment
            ? Path.GetFullPath(Environment.ExpandEnvironmentVariables(fromEnvironment), AppFolder)
            : ProductFiles.ConfiguredDataDirectory(Path.Combine(AppFolder, "appsettings.json"), AppFolder);

        foreach (var service in new[] { ServiceDefinition.App, ServiceDefinition.Agent })
        {
            if (WindowsServices.Remove(service))
            {
                output.WriteLine($"Service {service.Name} removed.");
            }
        }

        foreach (var source in s_eventSources.Where(EventLog.SourceExists))
        {
            EventLog.DeleteEventSource(source);
        }

        if (keepData)
        {
            output.WriteLine($"Data and settings kept in {AgentPaths.MachineDirectory}.");
        }
        else
        {
            AgentCli.RemoveCertificate(output);
            foreach (var folder in ProductFiles.RemoveData(AgentPaths.MachineDirectory, agentData, appData))
            {
                output.WriteLine($"Data deleted from {folder}.");
            }
        }

        return 0;
    }
}
