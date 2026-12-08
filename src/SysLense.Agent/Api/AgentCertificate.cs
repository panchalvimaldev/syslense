using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SysLense.Agent.Api;

/// <summary>Self-signed TLS certificate for the Agent API. The Server pins its thumbprint.</summary>
internal static class AgentCertificate
{
    public const string FriendlyName = "SysLense Agent API";
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";

    /// <summary>Creates a certificate and stores it, with a non-exportable machine key, in LocalMachine\My.</summary>
    public static X509Certificate2 CreateInMachineStore(int validYears = 5)
    {
        using var temp = CreateSelfSigned(validYears);
        var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        var pfx = temp.Export(X509ContentType.Pkcs12, password);
        var persisted = X509CertificateLoader.LoadPkcs12(pfx, password,
            X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.PersistKeySet);
        CryptographicOperations.ZeroMemory(pfx);
        persisted.FriendlyName = FriendlyName;

        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadWrite);
        store.Add(persisted);
        return persisted;
    }

    /// <summary>Removes the certificate (and its key) from LocalMachine\My. Returns false if not found.</summary>
    public static bool RemoveFromMachineStore(string thumbprint)
    {
        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadWrite);
        var found = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
        foreach (var c in found)
        {
            store.Remove(c);
            c.Dispose();
        }

        return found.Count > 0;
    }

    /// <summary>
    /// Development only: an in-memory certificate. Re-imported from PKCS#12 because SChannel cannot use the
    /// ephemeral keys produced by <see cref="CertificateRequest.CreateSelfSigned"/>.
    /// </summary>
    public static X509Certificate2 CreateEphemeral()
    {
        using var temp = CreateSelfSigned(validYears: 1);
        var pfx = temp.Export(X509ContentType.Pkcs12, string.Empty);
        return X509CertificateLoader.LoadPkcs12(pfx, string.Empty);
    }

    private static X509Certificate2 CreateSelfSigned(int validYears)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var host = Environment.MachineName;
        var request = new CertificateRequest($"CN={host}, O=SysLense Agent", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new System.Security.Cryptography.Oid(ServerAuthOid)], false));

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(host);
        var domain = IPGlobalProperties.GetIPGlobalProperties().DomainName;
        if (!string.IsNullOrEmpty(domain))
        {
            san.AddDnsName($"{host}.{domain}");
        }

        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());

        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddDays(-1), now.AddYears(validYears));
    }
}
