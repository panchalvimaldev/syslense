using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using SysLense.Contracts;
using SysLense.Contracts.Api;
using SysLense.Contracts.Payloads;
using SysLense.Server.Cli;
using SysLense.Server.Configuration;
using SysLense.Server.Security;
using SysLense.Server.Storage;

namespace SysLense.Server.Tests.Support;

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "syslense-server-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
            // Best effort; the OS temp cleaner will get it.
        }
        catch (UnauthorizedAccessException)
        {
            // Same.
        }
    }
}

/// <summary>Reversible, obviously-not-secure protector so tests do not depend on DPAPI.</summary>
internal sealed class FakeProtector : ISecretProtector
{
    private static readonly byte[] s_prefix = "fake:"u8.ToArray();

    public byte[] Protect(byte[] plaintext) => [.. s_prefix, .. plaintext.Reverse()];

    public byte[] Unprotect(byte[] protectedData)
    {
        if (!protectedData.AsSpan().StartsWith(s_prefix))
        {
            throw new System.Security.Cryptography.CryptographicException("Not protected by FakeProtector.");
        }

        return [.. protectedData.Skip(s_prefix.Length).Reverse()];
    }
}

/// <summary>Decompresses gzip responses (the in-memory TestServer handler does not), exercising the agent's compression.</summary>
internal sealed class GzipDecompressingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    public int CompressedResponses { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if (response.Content.Headers.ContentEncoding.Contains("gzip"))
        {
            CompressedResponses++;
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            using var input = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
            using var output = new MemoryStream();
            await input.CopyToAsync(output, cancellationToken);
            var content = new ByteArrayContent(output.ToArray());
            content.Headers.ContentType = response.Content.Headers.ContentType;
            response.Content = content;
        }

        return response;
    }
}

internal static class TestData
{
    public static readonly DateTime Now = new(2025, 11, 25, 12, 0, 0, DateTimeKind.Utc);

    public static ManualClock Clock(DateTime? now = null) => new(now ?? Now);

    public static StaticOptionsMonitor<ServerOptions> Options(Action<ServerOptions>? configure = null)
    {
        var o = new ServerOptions();
        configure?.Invoke(o);
        return new StaticOptionsMonitor<ServerOptions>(o);
    }

    /// <summary>The local Agent as the App resolves it (SPEC §2: one server).</summary>
    public static AgentConfig NewAgent(string key = "test-key-0123456789", ISecretProtector? protector = null) => new()
    {
        Id = Agents.LocalAgent.Id,
        Name = Environment.MachineName,
        Url = "https://127.0.0.1:7444",
        CertificateThumbprint = new string('A', 40),
        ApiKeyProtected = (protector ?? new FakeProtector()).ProtectString(key),
    };

    /// <summary>
    /// Writes &lt;data&gt;\server.json so the App uses <paramref name="agent"/> (or finds no Agent), and never the real
    /// %ProgramData%\SysLense\agent.json of the machine running the tests.
    /// </summary>
    public static void WriteServerJson(string dataDirectory, AgentConfig? agent)
    {
        var section = new System.Text.Json.Nodes.JsonObject
        {
            ["ConfigFile"] = System.IO.Path.Combine(dataDirectory, "agent.json"),
        };
        if (agent is not null)
        {
            section["Enabled"] = agent.Enabled;
            section["Url"] = agent.Url;
            section["CertificateThumbprint"] = agent.CertificateThumbprint;
            section["ApiKeyProtected"] = agent.ApiKeyProtected;
        }

        var root = new System.Text.Json.Nodes.JsonObject { ["SysLense"] = new System.Text.Json.Nodes.JsonObject { ["Agent"] = section } };
        Directory.CreateDirectory(dataDirectory);
        System.IO.File.WriteAllText(ServerPaths.ConfigFile(dataDirectory), root.ToJsonString());
    }

    public static MetricPoint Point(string metric, string? instance, DateTime minute, double avg, double? min = null, double? max = null,
        int samples = 4, double? sum = null) =>
        new(metric, instance, minute, avg, min ?? avg, max ?? avg, samples, sum);

    public static BatchItem Item<T>(long cursor, string kind, T payload, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) =>
        new(cursor, kind, Now, JsonSerializer.SerializeToElement(payload, type));

    public static BatchItem Metrics(long cursor, params MetricPoint[] points) =>
        Item(cursor, BatchKinds.PerfCounters, new MetricsPayload(points), ContractsJsonContext.Default.MetricsPayload);

    public static BatchItem Raw(long cursor, string kind, string json) =>
        new(cursor, kind, Now, JsonDocument.Parse(json).RootElement.Clone());

    public static BatchPage Page(params BatchItem[] items) =>
        new(items, items.Length > 0 ? items[^1].Cursor : 0, false, items.Length > 0 ? items[0].Cursor : 0, items.Length > 0 ? items[^1].Cursor : 0);

    public static HostSnapshotPayload Host(DateTime? at = null, long ramBytes = 16L << 30) => new(
        at ?? Now, "WEB01", "Windows Server 2022 Standard", "10.0.20348", 20348, 2700, "21H2", "Test CPU", 8, ramBytes,
        Now.AddDays(-3), 3 * 86400, "UTC", 0, "0.0.1");

    public static DuckDbStore Store(TempDirectory dir) => new(dir.File("test.duckdb"), memoryLimitMb: 256, threads: 2);

    public static string Utf8(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    public static NullLogger<T> Log<T>() => NullLogger<T>.Instance;
}

/// <summary>A clock that only moves when told to (timers still use real time).</summary>
internal sealed class ManualClock(DateTime nowUtc) : TimeProvider
{
    public DateTime NowUtc { get; set; } = nowUtc;

    public override DateTimeOffset GetUtcNow() => new(NowUtc, TimeSpan.Zero);

    public void Advance(TimeSpan by) => NowUtc += by;
}
