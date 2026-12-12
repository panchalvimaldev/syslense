using System.Diagnostics;
using SysLense.Agent.Configuration;
using SysLense.Agent.Sql;

namespace SysLense.Agent.Cli;

/// <summary>
/// Installs, updates and removes all of SysLense (SPEC §9): program files, both services, certificate and data.
/// Run through <c>syslense.cmd</c> from the release zip or the program folder. It opens no port and adds no firewall
/// rule or scheduled task: both services listen on 127.0.0.1 only.
/// </summary>
internal static class ProductSetup
{
    /// <summary>
    /// Exit code of uninstall when everything is removed except the program folder it runs from; the launcher
    /// (<c>syslense.cmd</c>) then deletes that folder.
    /// </summary>
    public const int RemoveProgramFolder = 10;

    /// <summary>Event sources that Windows service logging registers: the two application names.</summary>
    private static readonly string[] s_eventSources = ["syslense-agent", "syslense-server"];

    public static int Install(ParsedCommand cmd, TextWriter output)
    {
        if (ProductFiles.FindPackage(AppContext.BaseDirectory) is not { } package)
        {
            output.WriteLine("The SysLense App was not found next to the Agent. Extract the whole release zip and run 'syslense install' from it.");
            return 1;
        }

        if (!AgentCli.TryGetPort(cmd, AgentConfigFile.Load(AgentPaths.MachineConfigFile), output, out var port))
        {
            return 2;
        }

        var target = ProductFiles.InstallDirectory;
        if (!ProductFiles.IsInside(package, target))
        {
            WindowsServices.Stop(ServiceDefinition.App);
            WindowsServices.Stop(ServiceDefinition.Agent);
            ProductFiles.Deploy(package, target);
        }

        output.WriteLine($"Program files:   {target}");
        AgentCli.InstallAgent(Path.Combine(target, ProductFiles.AgentFolder, ProductFiles.AgentExe), port, cmd.Has("new-api-key"), output);

        WindowsServices.InstallAndStart(ServiceDefinition.App, Path.Combine(target, ProductFiles.AppFolder, ProductFiles.AppExe), ownSid: false);
        var failed = new[] { ServiceDefinition.Agent, ServiceDefinition.App }
            .Where(s => !WindowsServices.StaysRunning(s, TimeSpan.FromSeconds(5))).ToList();
        if (failed.Count > 0)
        {
            output.WriteLine($"Installed, but not running: {string.Join(", ", failed.Select(s => s.Name))}. The reason is in the Windows event log (Application).");
            return 1;
        }

        output.WriteLine($"App:             service {ServiceDefinition.App.Name} started (LocalSystem, delayed auto-start)");
        if (new RegistrySqlDiscovery().Discover().Count > 0)
        {
            output.WriteLine();
            output.WriteLine("SQL Server was found. To let SysLense read it, review this script and run it yourself as a sysadmin");
            output.WriteLine("(to print it again: Agent\\syslense-agent.exe sql-setup):");
            output.WriteLine();
            output.WriteLine(SqlSetupScript.Generate(SqlSetupScript.ServiceLogin, sqlLogin: false));
        }

        output.WriteLine();
        output.WriteLine("SysLense is installed. Open https://127.0.0.1:7443/ on this server (unless you changed the port) and");
        output.WriteLine("sign in as a local administrator. The browser warns about the self-signed certificate.");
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
        var target = ProductFiles.InstallDirectory;
        var agentData = ProductFiles.ConfiguredDataDirectory(AgentPaths.MachineConfigFile, Path.Combine(target, ProductFiles.AgentFolder));
        var appFolder = Path.Combine(target, ProductFiles.AppFolder);
        var appData = Environment.GetEnvironmentVariable("SysLense__DataDirectory", EnvironmentVariableTarget.Machine) is { Length: > 0 } fromEnvironment
            ? Path.GetFullPath(Environment.ExpandEnvironmentVariables(fromEnvironment), appFolder)
            : ProductFiles.ConfiguredDataDirectory(Path.Combine(appFolder, "appsettings.json"), appFolder);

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

        output.WriteLine($"If you created the SQL Server login, remove it yourself: DROP LOGIN [{SqlSetupScript.ServiceLogin}];");
        if (ProductFiles.IsInside(AppContext.BaseDirectory, target))
        {
            return RemoveProgramFolder;
        }

        ProductFiles.RemoveProgram(target);
        output.WriteLine("SysLense is removed.");
        return 0;
    }
}
