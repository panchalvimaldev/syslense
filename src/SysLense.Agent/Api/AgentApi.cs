using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.Options;
using SysLense.Agent.Configuration;
using SysLense.Agent.Storage;
using SysLense.Contracts;

namespace SysLense.Agent.Api;

/// <summary>The read-only pull API (SPEC §5.7): <c>GET /v1/health</c> and <c>GET /v1/batches</c>.</summary>
internal static partial class AgentApi
{
    internal const string ItemsCountKey = "syslense.items";

    public static void AddAgentApi(this IServiceCollection services, AgentOptions options)
    {
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                RateLimitPartition.GetFixedWindowLimiter(
                    ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = options.Api.RequestsPerMinute,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                    }));
        });

        services.AddResponseCompression(o =>
        {
            // Responses contain no secrets reflected from the request, so compression over TLS is safe here.
            o.EnableForHttps = true;
            o.Providers.Add<GzipCompressionProvider>();
            o.MimeTypes = ["application/json"];
        });
        services.Configure<GzipCompressionProviderOptions>(o => o.Level = System.IO.Compression.CompressionLevel.Fastest);
        services.AddSingleton<HealthReporter>();
    }

    public static void UseAgentApi(this WebApplication app)
    {
        app.UseRateLimiter();
        app.Use(AuditAsync);
        app.Use(AuthenticateAsync);
        app.UseResponseCompression();

        var v1 = app.MapGroup(ContractVersion.ApiPrefix);
        v1.MapGet("/health", async (HealthReporter reporter, CancellationToken ct) =>
            Results.Json(await reporter.GetAsync(ct).ConfigureAwait(false), ContractsJsonContext.Default.AgentHealth));
        v1.MapGet("/batches", GetBatchesAsync);
    }

    /// <summary>Writes every request (after rate limiting) to the pull audit log.</summary>
    private static async Task AuditAsync(HttpContext context, Func<Task> next)
    {
        try
        {
            await next().ConfigureAwait(false);
        }
        finally
        {
            var store = context.RequestServices.GetRequiredService<IBatchStore>();
            var entry = new PullAuditEntry(
                DateTime.UtcNow,
                context.Connection.RemoteIpAddress?.ToString(),
                context.Request.Path.Value ?? string.Empty,
                context.Response.StatusCode,
                context.Items.TryGetValue(ItemsCountKey, out var n) && n is int i ? i : 0,
                context.Connection.ClientCertificate?.Thumbprint);
            try
            {
                await store.AppendAuditAsync(entry, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogAuditFailed(context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AgentApi)), ex);
            }
        }
    }

    /// <summary>Requires the API key on every request, and a pinned client certificate when configured.</summary>
    private static Task AuthenticateAsync(HttpContext context, Func<Task> next)
    {
        var api = context.RequestServices.GetRequiredService<IOptionsMonitor<AgentOptions>>().CurrentValue.Api;

        if (api.ClientCertificateThumbprints.Count > 0)
        {
            // Kestrel already rejects unknown certificates during the handshake; this is defence in depth.
            var thumb = context.Connection.ClientCertificate?.Thumbprint;
            if (thumb is null || !api.ClientCertificateThumbprints.Contains(thumb, StringComparer.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            }
        }

        if (!ApiKey.Verify(context.Request.Headers[ApiKey.HeaderName], api.ApiKeySha256))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }

        return next();
    }

    private static async Task GetBatchesAsync(HttpContext context, IBatchStore store, IOptionsMonitor<AgentOptions> options,
        CancellationToken cancellationToken)
    {
        var api = options.CurrentValue.Api;
        if (!TryParseQuery(context.Request.Query, api.DefaultPageSize, api.MaxPageSize, out var since, out var kinds, out var limit,
                out var error))
        {
            await Results.Problem(error, statusCode: StatusCodes.Status400BadRequest).ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        var page = await store.ReadAsync(since, kinds, limit, cancellationToken).ConfigureAwait(false);
        context.Items[ItemsCountKey] = page.Items.Count;
        context.Response.ContentType = "application/json; charset=utf-8";
        await BatchPageWriter.WriteAsync(context.Response.BodyWriter, since, page, cancellationToken).ConfigureAwait(false);
    }

    internal static bool TryParseQuery(IQueryCollection query, int defaultLimit, int maxLimit, out long since,
        out IReadOnlyCollection<string>? kinds, out int limit, out string error)
    {
        since = 0;
        kinds = null;
        limit = defaultLimit;
        error = string.Empty;

        var sinceRaw = query["since"].ToString();
        if (sinceRaw.Length > 0 && (!long.TryParse(sinceRaw, NumberStyles.None, CultureInfo.InvariantCulture, out since) || since < 0))
        {
            error = "'since' must be a non-negative integer cursor.";
            return false;
        }

        var limitRaw = query["limit"].ToString();
        if (limitRaw.Length > 0 && (!int.TryParse(limitRaw, NumberStyles.None, CultureInfo.InvariantCulture, out limit)
                                    || limit < 1 || limit > maxLimit))
        {
            error = string.Create(CultureInfo.InvariantCulture, $"'limit' must be between 1 and {maxLimit}.");
            return false;
        }

        var kindsRaw = query["kinds"].ToString();
        if (kindsRaw.Length > 0)
        {
            var list = kindsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal).ToList();
            if (list.Count is 0 or > 32 || !list.All(BatchKinds.IsWellFormed))
            {
                error = "'kinds' must be a comma-separated list of up to 32 batch kinds ([a-z0-9._-]).";
                return false;
            }

            kinds = list;
        }

        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not write the pull audit entry.")]
    private static partial void LogAuditFailed(ILogger logger, Exception exception);
}
