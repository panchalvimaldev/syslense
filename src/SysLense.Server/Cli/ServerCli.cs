using System.Globalization;
using Microsoft.Extensions.Options;
using SysLense.Contracts.Api;
using SysLense.Core.Formatting;
using SysLense.Server.Agents;
using SysLense.Server.Configuration;
using SysLense.Server.Hosting;
using SysLense.Server.Ingest;
using SysLense.Server.Security;

namespace SysLense.Server.Cli;

/// <summary>Entry point: dispatches CLI commands; <c>run</c> starts the server host.</summary>
internal static class ServerCli
{
    public static async Task<int> MainAsync(string[] args)
    {
        if (!ServerCommandLine.TryParse(args, out var command, out var error))
        {
            await Console.Error.WriteLineAsync(error).ConfigureAwait(false);
            await Console.Error.WriteLineAsync(ServerCommandLine.Usage).ConfigureAwait(false);
            return 2;
        }

        var cmd = command!;
        if (cmd.Name == "run")
        {
            return await ServerHost.RunAsync(cmd.PassThrough).ConfigureAwait(false);
        }

        if (cmd.Name == "help")
        {
            Console.WriteLine(ServerCommandLine.Usage);
            return 0;
        }

        try
        {
            var dataDirectory = ResolveDataDirectory(cmd, out var configuration);
            var options = configuration.GetSection(ServerOptions.SectionName).Get<ServerOptions>() ?? new ServerOptions();
            var context = new CliContext(dataDirectory, SecretProtectorFactory.Create(), Console.Out);
            return await StatusAsync(context, options, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await Console.Error.WriteLineAsync($"{cmd.Name} failed: {ex.Message}").ConfigureAwait(false);
            return 1;
        }
    }

    /// <summary>Everything a command touches, so the commands can be tested without a console.</summary>
    internal sealed record CliContext(string DataDirectory, ISecretProtector Protector, TextWriter Output);

    /// <summary>Shows how the local Agent is found and checks the connection (exit code 1 if it cannot be used).</summary>
    internal static async Task<int> StatusAsync(CliContext ctx, ServerOptions options, CancellationToken cancellationToken,
        Func<AgentConfig, HttpMessageHandler>? handlerFactory = null)
    {
        var local = LocalAgent.Resolve(options.Agent);
        var agent = local.Agent;
        await ctx.Output.WriteLineAsync($"Data folder:  {ctx.DataDirectory}").ConfigureAwait(false);
        await ctx.Output.WriteLineAsync($"Agent config: {(string.IsNullOrWhiteSpace(options.Agent.ConfigFile) ? Contracts.LocalAgentLink.DefaultConfigFile : options.Agent.ConfigFile)}").ConfigureAwait(false);
        await ctx.Output.WriteLineAsync($"Agent:        {(agent.Url.Length > 0 ? agent.Url : "(unknown)")}, certificate {(agent.CertificateThumbprint.Length > 0 ? agent.CertificateThumbprint : "(unknown)")}, " +
                             $"API key {(agent.ApiKeyProtected.Length > 0 ? "found" : "missing")}{(agent.Enabled ? string.Empty : ", importing disabled")}").ConfigureAwait(false);
        if (local.Problem is not null)
        {
            return Report(ctx, $"Not ready: {local.Problem}", 1);
        }

        options.Ingest.RequestTimeoutSeconds = 20;
        using var factory = new AgentClientFactory(ctx.Protector, new StaticOptionsMonitor<ServerOptions>(options), handlerFactory);
        AgentHealth health;
        try
        {
            await ctx.Output.WriteLineAsync($"Connecting to {agent.Url} ...").ConfigureAwait(false);
            health = await factory.Get(agent).GetHealthAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Report(ctx, $"Failed: {AgentPuller.Describe(ex)}", 1);
        }

        return ReportHealth(ctx, health);
    }

    private static int Report(CliContext ctx, string message, int exitCode)
    {
        ctx.Output.WriteLine(message);
        return exitCode;
    }

    private static int ReportHealth(CliContext ctx, AgentHealth health)
    {
        var skew = health.NowUtc - DateTime.UtcNow;
        ctx.Output.WriteLine($"OK: {health.MachineName}, agent {health.AgentVersion}, contract v{health.ContractVersion}, time zone {health.TimeZoneId}.");
        ctx.Output.WriteLine($"  Clock difference {skew.TotalSeconds.ToString("+0;-0", CultureInfo.InvariantCulture)} s; " +
                             $"buffer {Units.Bytes(health.Storage.SizeBytes)} of {Units.Bytes(health.Storage.MaxSizeBytes)}, " +
                             $"{health.Storage.BatchCount.ToString("N0", CultureInfo.InvariantCulture)} batches.");
        foreach (var c in health.Collectors)
        {
            ctx.Output.WriteLine($"  {c.Name,-20} {c.Status}{(c.Message is null ? string.Empty : " — " + c.Message)}");
        }

        return 0;
    }

    /// <summary>
    /// The data folder and the configuration the service would see: appsettings, then &lt;data&gt;\server.json, then
    /// environment variables.
    /// </summary>
    private static string ResolveDataDirectory(ServerCommand cmd, out IConfiguration configuration)
    {
        var environment = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
                          ?? Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Production";
        var appSettings = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile($"appsettings.{environment}.json", optional: true)
            .AddEnvironmentVariables()
            .Build();
        var dataDirectory = ServerPaths.ResolveDataDirectory(cmd.Get("data-dir") ?? appSettings[$"{ServerOptions.SectionName}:DataDirectory"]);
        configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile($"appsettings.{environment}.json", optional: true)
            .AddJsonFile(ServerPaths.ConfigFile(dataDirectory), optional: true)
            .AddEnvironmentVariables()
            .Build();
        return dataDirectory;
    }
}

/// <summary>An <see cref="IOptionsMonitor{T}"/> over a fixed value (CLI and tests).</summary>
internal sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue => value;

    public T Get(string? name) => value;

    public IDisposable? OnChange(Action<T, string?> listener) => null;
}
