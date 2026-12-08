using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using SysLense.Agent.Configuration;

namespace SysLense.Agent.Api;

/// <summary>Outcome of API endpoint setup, logged at start.</summary>
internal sealed record ApiStatus(bool Listening, string Description);

/// <summary>Configures Kestrel for the pull API: HTTPS only, pinned certificate, optional mTLS, tight limits.</summary>
internal static class ApiHosting
{
    public static ApiStatus Configure(WebApplicationBuilder builder, AgentOptions options)
    {
        var api = options.Api;
        if (!api.Enabled)
        {
            UseNoServer(builder);
            return new ApiStatus(false, "Pull API disabled in configuration (SysLense:Api:Enabled = false).");
        }

        X509Certificate2? cert;
        string certSource;
        try
        {
            (cert, certSource) = LoadCertificate(api);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or InvalidOperationException)
        {
            cert = null;
            certSource = ex.Message;
        }

        if (cert is null)
        {
            UseNoServer(builder);
            return new ApiStatus(false,
                $"Pull API not started: no usable TLS certificate ({certSource}). Run 'syslense-agent install' to create one.");
        }

        var allowed = api.ClientCertificateThumbprints.ToHashSet(StringComparer.OrdinalIgnoreCase);
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxConcurrentConnections = 32;
            k.Limits.MaxRequestBodySize = 1024;
            k.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
            k.Listen(IPAddress.Parse(api.BindAddress), api.Port, listen =>
            {
                listen.UseHttps(new HttpsConnectionAdapterOptions
                {
                    ServerCertificate = cert,
                    SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    ClientCertificateMode = allowed.Count > 0 ? ClientCertificateMode.RequireCertificate : ClientCertificateMode.NoCertificate,
                    // Client certificates are self-signed and pinned by thumbprint, so chain errors are expected.
                    ClientCertificateValidation = (c, _, _) => allowed.Count == 0 || allowed.Contains(c.Thumbprint),
                });
            });
        });

        var mtls = allowed.Count > 0 ? $", client certificate required ({allowed.Count} pinned)" : string.Empty;
        return new ApiStatus(true,
            $"Pull API listening on https://{api.BindAddress}:{api.Port}{ContractVersion()} (certificate {cert.Thumbprint}, {certSource}{mtls}).");
    }

    private static string ContractVersion() => Contracts.ContractVersion.ApiPrefix;

    private static (X509Certificate2? Cert, string Source) LoadCertificate(ApiOptions api)
    {
        if (!string.IsNullOrWhiteSpace(api.CertificateThumbprint))
        {
            using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            var found = store.Certificates.Find(X509FindType.FindByThumbprint, api.CertificateThumbprint.Trim(), validOnly: false);
            var cert = found.FirstOrDefault(c => c.HasPrivateKey);
            foreach (var other in found.Where(c => !ReferenceEquals(c, cert)))
            {
                other.Dispose();
            }

            return cert is null
                ? (null, $"certificate {api.CertificateThumbprint} with private key not found in LocalMachine\\My")
                : (cert, "LocalMachine\\My");
        }

        if (api.AllowEphemeralCertificate)
        {
            return (AgentCertificate.CreateEphemeral(), "ephemeral development certificate");
        }

        return (null, "SysLense:Api:CertificateThumbprint is not set");
    }

    private static void UseNoServer(WebApplicationBuilder builder) =>
        builder.Services.AddSingleton<IServer, NoServer>();

    /// <summary>Replaces Kestrel when the API must not listen; collectors keep running.</summary>
    private sealed class NoServer : IServer
    {
        public IFeatureCollection Features { get; } = new FeatureCollection();

        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken)
            where TContext : notnull => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void Dispose()
        {
        }
    }
}
