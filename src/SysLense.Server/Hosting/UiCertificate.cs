using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using SysLense.Server.Configuration;
using SysLense.Server.Security;

namespace SysLense.Server.Hosting;

/// <summary>
/// TLS certificate for the web UI: a configured one from the Windows certificate store, or a self-signed one
/// generated on first start and kept in the data folder as a DPAPI-protected PFX.
/// </summary>
internal static class UiCertificate
{
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";

    public static X509Certificate2 Load(UiOptions ui, string dataDirectory, ISecretProtector protector)
    {
        if (!string.IsNullOrWhiteSpace(ui.CertificateThumbprint))
        {
            return FindInStore(AgentConfigRules.NormalizeThumbprint(ui.CertificateThumbprint))
                ?? throw new InvalidOperationException(
                    $"SysLense:Ui:CertificateThumbprint {ui.CertificateThumbprint} was not found (with a private key) in LocalMachine\\My or CurrentUser\\My.");
        }

        var file = ServerPaths.UiCertificateFile(dataDirectory);
        if (File.Exists(file))
        {
            try
            {
                var pfx = protector.Unprotect(File.ReadAllBytes(file));
                try
                {
                    var existing = X509CertificateLoader.LoadPkcs12(pfx, string.Empty);
                    if (existing.NotAfter.ToUniversalTime() > DateTime.UtcNow.AddDays(14))
                    {
                        return existing;
                    }

                    existing.Dispose();
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(pfx);
                }
            }
            catch (CryptographicException)
            {
                // Unreadable (copied from another machine, or corrupt): replace it below.
            }
        }

        return CreateAndSave(file, protector);
    }

    private static X509Certificate2 CreateAndSave(string file, ISecretProtector protector)
    {
        using var temp = CreateSelfSigned();
        var pfx = temp.Export(X509ContentType.Pkcs12, string.Empty);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var tempFile = file + ".tmp";
            File.WriteAllBytes(tempFile, protector.Protect(pfx));
            File.Move(tempFile, file, overwrite: true);

            // Re-imported from PKCS#12 because SChannel cannot use the ephemeral key of CreateSelfSigned.
            return X509CertificateLoader.LoadPkcs12(pfx, string.Empty);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
        }
    }

    internal static X509Certificate2 CreateSelfSigned()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost, O=SysLense Server", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(ServerAuthOid)], false));

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddDnsName(Environment.MachineName);
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.IPv6Loopback);
        request.CertificateExtensions.Add(san.Build());

        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddDays(-1), now.AddYears(2));
    }

    private static X509Certificate2? FindInStore(string thumbprint)
    {
        foreach (var location in new[] { StoreLocation.LocalMachine, StoreLocation.CurrentUser })
        {
            using var store = new X509Store(StoreName.My, location);
            store.Open(OpenFlags.ReadOnly);
            var found = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
            X509Certificate2? match = null;
            foreach (var c in found)
            {
                if (match is null && c.HasPrivateKey)
                {
                    match = c;
                }
                else
                {
                    c.Dispose();
                }
            }

            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }
}
