using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using SysLense.Contracts;
using SysLense.Contracts.Api;
using SysLense.Server.Configuration;

namespace SysLense.Server.Agents;

/// <summary>Typed client for the Agent pull API (contract v1).</summary>
internal sealed class AgentClient(HttpClient http)
{
    public const string ApiKeyHeader = "X-Api-Key";

    public async Task<AgentHealth> GetHealthAsync(CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(new Uri($"{ContractVersion.ApiPrefix}/health", UriKind.Relative), cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync(ContractsJsonContext.Default.AgentHealth, cancellationToken).ConfigureAwait(false)
               ?? throw new InvalidDataException("Empty health response.");
    }

    public async Task<BatchPage> GetBatchesAsync(long since, int limit, CancellationToken cancellationToken)
    {
        var uri = new Uri(FormattableString.Invariant($"{ContractVersion.ApiPrefix}/batches?since={since}&limit={limit}"), UriKind.Relative);
        using var response = await http.GetAsync(uri, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync(ContractsJsonContext.Default.BatchPage, cancellationToken).ConfigureAwait(false)
               ?? throw new InvalidDataException("Empty batches response.");
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var hint = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => " (API key rejected — check it with 'syslense-server agent set-key')",
            HttpStatusCode.Forbidden => " (refused by the agent)",
            HttpStatusCode.TooManyRequests => " (rate limited by the agent)",
            _ => string.Empty,
        };
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (body.Length > 300)
        {
            body = body[..300];
        }

        throw new HttpRequestException($"Agent returned {(int)response.StatusCode} {response.ReasonPhrase}{hint}. {body}".Trim(),
            null, response.StatusCode);
    }
}

/// <summary>Certificate pinning: the agent's self-signed certificate is trusted only if its thumbprint matches.</summary>
internal static class ThumbprintPin
{
    public static bool Matches(X509Certificate? certificate, string pinned)
    {
        if (certificate is null)
        {
            return false;
        }

        var expected = AgentConfigRules.NormalizeThumbprint(pinned);
        var actual = expected.Length == 64
            ? certificate.GetCertHashString(HashAlgorithmName.SHA256)
            : certificate.GetCertHashString();
        return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
    }
}
