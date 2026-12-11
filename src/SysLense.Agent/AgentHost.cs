using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using SysLense.Agent.Api;
using SysLense.Agent.Collectors;
using SysLense.Agent.Configuration;
using SysLense.Agent.Sql;
using SysLense.Agent.Storage;
using SysLense.Agent.Windows;

namespace SysLense.Agent;

/// <summary>Composition root of the running agent: collectors, buffer, maintenance and the pull API.</summary>
internal static partial class AgentHost
{
    public static async Task<int> RunAsync(IReadOnlyList<string> args)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [.. args],
            ContentRootPath = AppContext.BaseDirectory,
        });
        AddMachineConfiguration(builder.Configuration);
        builder.Services.AddWindowsService(o => o.ServiceName = AgentInfo.ServiceName);

        var section = builder.Configuration.GetSection(AgentOptions.SectionName);
        var options = section.Get<AgentOptions>() ?? new AgentOptions();
        var errors = AgentOptionsValidator.Validate(options);
        if (errors.Count > 0)
        {
            await Console.Error.WriteLineAsync("Invalid configuration:" + Environment.NewLine + string.Join(Environment.NewLine, errors))
                .ConfigureAwait(false);
            return 3;
        }

        builder.Services.AddOptions<AgentOptions>().Bind(section);
        builder.Services.AddSingleton<IValidateOptions<AgentOptions>, AgentOptionsValidator>();
        builder.Services.AddSingleton(sp => new LiveAgentOptions(section, options, sp.GetRequiredService<ILogger<LiveAgentOptions>>()));

        var dataDirectory = AgentPaths.ResolveDataDirectory(options);
        AddAgentServices(builder.Services, options, dataDirectory);
        builder.Services.AddAgentApi(options);

        var apiStatus = ApiHosting.Configure(builder, options);
        builder.Services.AddSingleton(apiStatus);
        builder.Services.AddHostedService(sp => new StartupLog(apiStatus, dataDirectory, sp.GetRequiredService<ILogger<StartupLog>>()));

        await using var app = builder.Build();
        app.UseAgentApi();
        await app.RunAsync().ConfigureAwait(false);
        return 0;
    }

    internal static void AddAgentServices(IServiceCollection services, AgentOptions options, string dataDirectory)
    {
        if (string.Equals(dataDirectory, AgentPaths.MachineDirectory, StringComparison.OrdinalIgnoreCase)
            && !Directory.Exists(dataDirectory) && DataDirectorySecurity.IsElevated())
        {
            DataDirectorySecurity.EnsureSecured(dataDirectory);
        }

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IBatchStore>(_ => new SqliteBatchStore(
            AgentPaths.DatabaseFile(dataDirectory),
            TimeSpan.FromDays(options.Storage.RetentionDays),
            options.Storage.MaxSizeMb * 1024 * 1024));
        services.AddSingleton<StorageHealthState>();
        services.AddSingleton<CollectorHealthRegistry>();

        services.AddSingleton<ICounterSourceFactory, PdhCounterSourceFactory>();
        services.AddSingleton<INetworkSource, WindowsNetworkSource>();
        services.AddSingleton<IProcessSource, WindowsProcessSource>();
        services.AddSingleton<IVolumeSource, WindowsVolumeSource>();
        services.AddSingleton<IHostInfoSource, WindowsHostInfoSource>();

        services.AddSingleton<Collector, HostSnapshotCollector>();
        services.AddSingleton<Collector, PerfCountersCollector>();
        services.AddSingleton<Collector, NetworkCollector>();
        services.AddSingleton<Collector, ProcessesCollector>();
        services.AddSingleton<Collector, DiskSpaceCollector>();
        services.AddSingleton<Collector, IisCollector>();

        services.AddSingleton<ISqlDiscovery, RegistrySqlDiscovery>();
        services.AddSingleton<ISqlReader, SqlReader>();
        services.AddSingleton<SqlInstanceRegistry>();
        services.AddSingleton<Collector, SqlActivityCollector>();
        services.AddSingleton<Collector, SqlInventoryCollector>();
        services.AddSingleton<Collector, SqlIndexCollector>();

        services.AddSingleton<IEventLogSource, WindowsEventLogSource>();
        services.AddSingleton<Collector, EventLogCollector>();
        services.AddSingleton<Collector, AppLogCollector>();
        services.AddSingleton<IScheduledTaskSource, TaskSchedulerSource>();
        services.AddSingleton<Collector, ScheduledTasksCollector>();

        services.AddHostedService<CollectorRunner>();
        services.AddHostedService<StorageMaintenanceService>();
    }

    /// <summary>
    /// Adds %ProgramData%\SysLense\agent.json right after the appsettings files, so environment variables and
    /// command-line arguments still override it. Reloads on change (e.g. API key rotation).
    /// </summary>
    private static void AddMachineConfiguration(ConfigurationManager configuration)
    {
        if (!File.Exists(AgentPaths.MachineConfigFile))
        {
            return;
        }

#pragma warning disable CA2000 // The file provider lives as long as the configuration (process lifetime).
        var source = new JsonConfigurationSource
        {
            Path = Path.GetFileName(AgentPaths.MachineConfigFile),
            Optional = true,
            ReloadOnChange = true,
            FileProvider = new PhysicalFileProvider(AgentPaths.MachineDirectory),
        };
#pragma warning restore CA2000

        var sources = configuration.Sources;
        var lastJson = -1;
        for (var i = 0; i < sources.Count; i++)
        {
            if (sources[i] is JsonConfigurationSource)
            {
                lastJson = i;
            }
        }

        sources.Insert(lastJson + 1, source);
    }

    private sealed partial class StartupLog(ApiStatus api, string dataDirectory, ILogger<StartupLog> logger) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            LogStarting(logger, AgentInfo.DisplayName, WindowsHostInfoSource.AgentVersion, dataDirectory);
            if (api.Listening)
            {
                LogApi(logger, api.Description);
            }
            else
            {
                LogApiNotListening(logger, api.Description);
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        [LoggerMessage(Level = LogLevel.Information, Message = "{Name} {Version} starting; data folder {DataDirectory}.")]
        private static partial void LogStarting(ILogger logger, string name, string version, string dataDirectory);

        [LoggerMessage(Level = LogLevel.Information, Message = "{Description}")]
        private static partial void LogApi(ILogger logger, string description);

        [LoggerMessage(Level = LogLevel.Error, Message = "{Description}")]
        private static partial void LogApiNotListening(ILogger logger, string description);
    }
}
