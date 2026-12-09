using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Options;
using SysLense.Server.Configuration;
using SysLense.Server.Security;

namespace SysLense.Server.Agents;

/// <summary>
/// Creates one pinned, gzip-enabled <see cref="HttpClient"/> per agent configuration and reuses it until the
/// configuration (URL, thumbprint, key) changes. These clients are the only outbound connections the Server makes
/// to monitored machines (SPEC §12).
/// </summary>
internal sealed class AgentClientFactory(
    ISecretProtector protector,
    IOptionsMonitor<ServerOptions> options,
    Func<AgentConfig, HttpMessageHandler>? handlerFactory = null) : IDisposable
{
    private readonly ConcurrentDictionary<string, (string Fingerprint, HttpClient Client)> _clients = new(StringComparer.Ordinal);

    public AgentClient Get(AgentConfig agent)
    {
        var fingerprint = string.Join('|', agent.Url, agent.CertificateThumbprint, agent.ApiKeyProtected,
            options.CurrentValue.Ingest.RequestTimeoutSeconds);
        if (_clients.TryGetValue(agent.Id, out var existing) && existing.Fingerprint == fingerprint)
        {
            return new AgentClient(existing.Client);
        }

        var client = Create(agent);
        _clients[agent.Id] = (fingerprint, client);
        existing.Client?.Dispose();
        return new AgentClient(client);
    }

    public void Dispose()
    {
        foreach (var (_, client) in _clients.Values)
        {
            client.Dispose();
        }

        _clients.Clear();
    }

    private HttpClient Create(AgentConfig agent)
    {
        var apiKey = protector.UnprotectString(agent.ApiKeyProtected);
        var handler = handlerFactory?.Invoke(agent) ?? CreatePinnedHandler(agent.CertificateThumbprint);
        var client = new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = new Uri(agent.Url),
            Timeout = TimeSpan.FromSeconds(options.CurrentValue.Ingest.RequestTimeoutSeconds),
        };
        client.DefaultRequestHeaders.Add(AgentClient.ApiKeyHeader, apiKey);
        client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("gzip");
        return client;
    }

    internal static SocketsHttpHandler CreatePinnedHandler(string thumbprint) => new()
    {
        AutomaticDecompression = DecompressionMethods.GZip,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        UseProxy = false,
        SslOptions =
        {
            // Self-signed agent certificates: trust exactly the pinned thumbprint, ignore chain/name errors.
            RemoteCertificateValidationCallback = (_, certificate, _, _) => ThumbprintPin.Matches(certificate, thumbprint),
        },
    };
}
