using Microsoft.Extensions.Options;
using SysLense.Core.HealthCheck;
using SysLense.Server.Configuration;
using SysLense.Server.Storage;

namespace SysLense.Server.HealthCheck;

/// <summary>
/// The optional daily health check (Settings → Health check → Run daily, off by default): once a day at
/// <see cref="HealthSettings.DailyAt"/> server local time, over the last <see cref="HealthSettings.DailyPeriodDays"/> days.
/// </summary>
internal sealed partial class HealthScheduler(HealthCheckRunner runner, DuckDbStore store, IOptionsMonitor<ServerOptions> options,
    TimeProvider time, ILogger<HealthScheduler> logger) : BackgroundService
{
    public const string Trigger = "daily";

    private static readonly TimeSpan s_tick = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(s_tick, time);
        do
        {
            try
            {
                await TickAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(logger, ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    /// <summary>Runs the daily check if it is due and has not run today.</summary>
    internal async Task<bool> TickAsync(CancellationToken ct)
    {
        var s = options.CurrentValue.Health;
        if (!s.DailyRun || runner.IsRunning)
        {
            return false;
        }

        var nowUtc = time.GetUtcNow().UtcDateTime;
        var zone = TimeZoneInfo.Local;
        var local = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone);
        if (TimeOnly.FromDateTime(local) < s.DailyAt)
        {
            return false;
        }

        var reports = await store.ListHealthReportsAsync(ct).ConfigureAwait(false);
        if (reports.Any(r => r.Trigger == Trigger && TimeZoneInfo.ConvertTimeFromUtc(r.CreatedUtc, zone).Date == local.Date))
        {
            return false;
        }

        await runner.RunAsync(nowUtc.AddDays(-Math.Max(1, s.DailyPeriodDays)), nowUtc, Trigger, ct).ConfigureAwait(false);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The daily health check failed.")]
    private static partial void LogFailed(ILogger logger, Exception ex);
}
