using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using SysLense.Server.Agents;
using SysLense.Server.Components;
using SysLense.Server.Configuration;
using SysLense.Server.Dashboard;
using SysLense.Server.HealthCheck;
using SysLense.Server.Ingest;
using SysLense.Server.Security;
using SysLense.Server.Storage;
using SysLense.Server.Toolbox;

namespace SysLense.Server.Hosting;

/// <summary>Composition root of the Server: DuckDB store, pull scheduler, retention and the Blazor UI.</summary>
internal static partial class ServerHost
{
    public const string ServiceName = "SysLenseServer";

    public static async Task<int> RunAsync(IReadOnlyList<string> args)
    {
        WebApplication app;
        try
        {
            app = Build(args);
        }
        catch (OptionsValidationException ex)
        {
            await Console.Error.WriteLineAsync("Invalid configuration:" + Environment.NewLine + string.Join(Environment.NewLine, ex.Failures))
                .ConfigureAwait(false);
            return 3;
        }

        await using (app.ConfigureAwait(false))
        {
            await app.RunAsync().ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>
    /// Builds the application. <paramref name="configure"/> lets tests replace services or the server
    /// (for example with a TestServer) before the app is built.
    /// </summary>
    internal static WebApplication Build(IReadOnlyList<string> args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [.. args],
            ContentRootPath = AppContext.BaseDirectory,

            // Explicit, so static-asset manifests and Razor components resolve when hosted by another entry assembly (tests).
            ApplicationName = typeof(ServerHost).Assembly.GetName().Name,
        });

        var dataDirectory = ServerPaths.ResolveDataDirectory(builder.Configuration[$"{ServerOptions.SectionName}:DataDirectory"]);
        PrepareDataDirectory(dataDirectory);
        AddServerConfigFile(builder.Configuration, dataDirectory);

        var section = builder.Configuration.GetSection(ServerOptions.SectionName);
        var options = section.Get<ServerOptions>() ?? new ServerOptions();
        var errors = ServerOptionsValidator.Validate(options);
        if (errors.Count > 0)
        {
            throw new OptionsValidationException(ServerOptions.SectionName, typeof(ServerOptions), errors);
        }

        builder.Services.AddWindowsService(o => o.ServiceName = ServiceName);
        builder.Services.AddOptions<ServerOptions>().Bind(section);
        builder.Services.AddSingleton<IValidateOptions<ServerOptions>, ServerOptionsValidator>();
        builder.Services.AddSingleton(new ServerDataDirectory(dataDirectory));
        AddServerServices(builder.Services, options, dataDirectory);
        builder.Services.AddUiAccess(options.Ui);
        var devToolbox = new DevToolboxGate(builder.Environment.IsDevelopment() || options.Ui.DevToolbox);
        builder.Services.AddSingleton(devToolbox);

        builder.Services.AddRazorComponents().AddInteractiveServerComponents();

        var protector = SecretProtectorFactory.Create();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            var certificate = UiCertificate.Load(options.Ui, dataDirectory, protector);
            kestrel.Listen(IPAddress.Parse(options.Ui.BindAddress), options.Ui.Port, listen =>
            {
                listen.Protocols = UiAccess.Protocols(options.Ui);
                listen.UseHttps(certificate);
            });
        });

        configure?.Invoke(builder);

        var app = builder.Build();
        if (!app.Environment.IsDevelopment())
        {
            app.UseExceptionHandler("/not-found", createScopeForErrors: true);
            app.UseHsts();
        }

        app.Use(async (context, next) =>
        {
            var headers = context.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            headers["Referrer-Policy"] = "no-referrer";

            // Everything is served locally: no third-party origins are allowed (SPEC §12, no CDNs).
            headers.ContentSecurityPolicy =
                "default-src 'self'; img-src 'self' data:; style-src 'self' 'unsafe-inline'; script-src 'self'; connect-src 'self'; frame-ancestors 'none'";
            await next(context).ConfigureAwait(false);
        });
        if (!devToolbox.Enabled)
        {
            // The developer page does not exist unless enabled (Development, or Ui:DevToolbox).
            app.Use(async (context, next) =>
            {
                if (context.Request.Path.StartsWithSegments(DevToolboxGate.Path, StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                await next(context).ConfigureAwait(false);
            });
        }

        // After the developer-page gate, so /dev/toolbox is a 404 for everyone when it is off.
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseAntiforgery();
        app.MapStaticAssets();
        // Our CSP above already sets frame-ancestors; without this Blazor would send a second CSP header.
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode(o => o.ContentSecurityFrameAncestorsPolicy = null);
        app.MapGet("/healthz", () => Results.Ok(new { status = "ok", product = "SysLense" })).AllowAnonymous();
        app.MapHealthReportExport();

        LogStarting(app.Logger, dataDirectory, options.Ui.BindAddress, options.Ui.Port);
        return app;
    }

    internal static void AddServerServices(IServiceCollection services, ServerOptions options, string dataDirectory)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(SecretProtectorFactory.Create());
        services.AddSingleton(_ => new DuckDbStore(ServerPaths.DatabaseFile(dataDirectory), options.Storage.MemoryLimitMb, options.Storage.Threads));
        services.AddSingleton(sp => new AgentClientFactory(
            sp.GetRequiredService<ISecretProtector>(), sp.GetRequiredService<IOptionsMonitor<ServerOptions>>()));
        services.AddSingleton<AgentPuller>();
        services.AddSingleton<PullScheduler>();
        services.AddHostedService(sp => sp.GetRequiredService<PullScheduler>());
        services.AddHostedService<RetentionService>();
        services.AddSingleton<DashboardQueries>();
        services.AddToolbox();
        services.AddSingleton<HealthCheckRunner>();
        services.AddSingleton<HealthScheduler>();
        services.AddHostedService(sp => sp.GetRequiredService<HealthScheduler>());
        services.AddSingleton<HealthSettingsWriter>();
    }

    /// <summary>
    /// Adds &lt;data&gt;\server.json right after the appsettings files, so environment variables and command-line
    /// arguments still override it. Reloaded on change.
    /// </summary>
    internal static void AddServerConfigFile(IConfigurationBuilder configuration, string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
#pragma warning disable CA2000 // The file provider lives as long as the configuration (process lifetime).
        var source = new JsonConfigurationSource
        {
            Path = Path.GetFileName(ServerPaths.ConfigFile(dataDirectory)),
            Optional = true,
            ReloadOnChange = true,
            FileProvider = new PhysicalFileProvider(dataDirectory),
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

        // ConfigurationManager only loads sources as they are added; make sure the new one is read.
        if (configuration is IConfigurationRoot root)
        {
            root.Reload();
        }
    }

    /// <summary>
    /// Creates the default data folder (which holds API keys, if protected) with an Administrators + SYSTEM ACL
    /// when running elevated. Other folders (development, custom) are created as-is.
    /// </summary>
    internal static void PrepareDataDirectory(string dataDirectory)
    {
        if (Directory.Exists(dataDirectory))
        {
            return;
        }

        if (OperatingSystem.IsWindows()
            && string.Equals(dataDirectory, ServerPaths.MachineDirectory, StringComparison.OrdinalIgnoreCase)
            && IsElevated())
        {
            CreateSecured(dataDirectory);
            return;
        }

        Directory.CreateDirectory(dataDirectory);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.IsSystem || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void CreateSecured(string path)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
        {
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(sid, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }

        new DirectoryInfo(path).Create(security);
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "SysLense App starting; data folder {DataDirectory}; web page on https://{Bind}:{Port}/; importing from the SysLense Agent on this server.")]
    private static partial void LogStarting(ILogger logger, string dataDirectory, string bind, int port);
}

/// <summary>The resolved data folder, for components that need to show or use it.</summary>
internal sealed record ServerDataDirectory(string Path);
