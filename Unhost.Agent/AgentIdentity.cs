using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Unhost.Agent;

public sealed record AgentCredentials(
    string ClusterId,
    X509Certificate2 ClientCertificate,
    X509Certificate2 CaCertificate) : IDisposable
{
    public void Dispose()
    {
        ClientCertificate.Dispose();
        CaCertificate.Dispose();
    }
}

public static class AgentIdentity
{
    private const string ClusterIdFile = "cluster-id.txt";
    private const string CaCertFile = "ca.crt";
    private const string AgentBundleFile = "agent.pem";
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";
    private const string AgentCnPrefix = "unhost-agent-";

    public static bool NeedsRenewal(X509Certificate2 certificate, TimeSpan? threshold = null) =>
        certificate.NotAfter.ToUniversalTime() <= DateTimeOffset.UtcNow.Add(threshold ?? TimeSpan.FromDays(30));

    public static bool TryLoad(string dataDirectory, out AgentCredentials? credentials)
    {
        credentials = null;
        var clusterIdPath = Path.Combine(dataDirectory, ClusterIdFile);
        var caPath = Path.Combine(dataDirectory, CaCertFile);
        var bundlePath = Path.Combine(dataDirectory, AgentBundleFile);

        if (!File.Exists(clusterIdPath) || !File.Exists(caPath) || !File.Exists(bundlePath))
        {
            return false;
        }

        var clusterId = File.ReadAllText(clusterIdPath).Trim();
        if (string.IsNullOrWhiteSpace(clusterId))
        {
            return false;
        }

        var caCert = X509CertificateLoader.LoadCertificateFromFile(caPath);
        var clientCert = LoadClientCertFromBundle(bundlePath);
        credentials = new AgentCredentials(clusterId, clientCert, caCert);
        return true;
    }

    public static (byte[] CsrDer, string PrivateKeyPem) CreateCsr(string hostname)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var subject = new X500DistinguishedName($"CN={SanitizeCn(hostname)}");
        var csr = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        var csrDer = csr.CreateSigningRequest();
        return (csrDer, key.ExportPkcs8PrivateKeyPem());
    }

    public static AgentCredentials Save(
        string dataDirectory,
        string clusterId,
        string caCertificatePem,
        string clientCertificatePem,
        string clientPrivateKeyPem,
        string? expectedCaFingerprintSha256 = null)
    {
        using var parsedCa = X509Certificate2.CreateFromPem(caCertificatePem);
        if (!string.IsNullOrWhiteSpace(expectedCaFingerprintSha256))
        {
            var actual = ComputeSha256Fingerprint(parsedCa);
            if (!FingerprintsEqual(actual, expectedCaFingerprintSha256))
            {
                throw new CryptographicException(
                    $"Enrolled CA fingerprint '{actual}' does not match pinned fingerprint '{NormalizeFingerprint(expectedCaFingerprintSha256)}'.");
            }
        }

        Directory.CreateDirectory(dataDirectory);

        // Store client cert and private key together in one 0600 PEM bundle so renewal swaps them atomically.
        var bundlePem = clientCertificatePem.TrimEnd() + "\n" + clientPrivateKeyPem.TrimEnd() + "\n";
        WriteAtomic(Path.Combine(dataDirectory, CaCertFile), caCertificatePem, isSecret: false);
        WriteAtomic(Path.Combine(dataDirectory, AgentBundleFile), bundlePem, isSecret: true);
        WriteAtomic(Path.Combine(dataDirectory, ClusterIdFile), clusterId.Trim(), isSecret: false);

        if (!TryLoad(dataDirectory, out var loaded) || loaded is null)
        {
            throw new InvalidOperationException("Saved agent credentials could not be reloaded.");
        }

        return loaded;
    }

    public static bool ValidateServerAgainstPinnedCaFingerprint(
        X509Certificate? serverCertificate,
        X509Chain? chain,
        string pinnedCaFingerprintSha256,
        SslPolicyErrors sslPolicyErrors = SslPolicyErrors.None)
    {
        if (serverCertificate is null || chain is null)
        {
            return false;
        }

        X509Certificate2? pinnedCa = null;
        foreach (var element in chain.ChainElements)
        {
            if (FingerprintsEqual(ComputeSha256Fingerprint(element.Certificate), pinnedCaFingerprintSha256))
            {
                pinnedCa = element.Certificate;
                break;
            }
        }

        if (pinnedCa is null)
        {
            return false;
        }

        using var leaf = X509CertificateLoader.LoadCertificate(serverCertificate.GetRawCertData());
        return ValidateServerAgainstCa(leaf, pinnedCa, sslPolicyErrors);
    }

    public static bool ValidateServerAgainstCa(
        X509Certificate? serverCertificate,
        X509Certificate2 caCertificate,
        SslPolicyErrors sslPolicyErrors = SslPolicyErrors.None)
    {
        if (serverCertificate is null)
        {
            return false;
        }

        if ((sslPolicyErrors & (SslPolicyErrors.RemoteCertificateNotAvailable | SslPolicyErrors.RemoteCertificateNameMismatch)) != 0)
        {
            return false;
        }

        using var leaf = X509CertificateLoader.LoadCertificate(serverCertificate.GetRawCertData());
        var cn = leaf.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
        if (!string.IsNullOrWhiteSpace(cn) && cn.StartsWith(AgentCnPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        using var verifyChain = new X509Chain();
        verifyChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        verifyChain.ChainPolicy.CustomTrustStore.Add(caCertificate);
        verifyChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        verifyChain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        verifyChain.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthOid));
        return verifyChain.Build(leaf);
    }

    public static string ComputeSha256Fingerprint(X509Certificate2 certificate) =>
        Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));

    internal static bool FingerprintsEqual(string actualHex, string expectedHex)
    {
        var a = System.Text.Encoding.ASCII.GetBytes(NormalizeFingerprint(actualHex));
        var b = System.Text.Encoding.ASCII.GetBytes(NormalizeFingerprint(expectedHex));
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static string NormalizeFingerprint(string fingerprint) =>
        fingerprint.Replace(":", string.Empty, StringComparison.Ordinal).Trim().ToLowerInvariant();

    private static X509Certificate2 LoadClientCertFromBundle(string bundlePath)
    {
        if (OperatingSystem.IsWindows())
        {
            using var pemCert = X509Certificate2.CreateFromPemFile(bundlePath);
            var pfx = pemCert.Export(X509ContentType.Pkcs12);
            return X509CertificateLoader.LoadPkcs12(pfx, password: null, X509KeyStorageFlags.UserKeySet);
        }

        return X509Certificate2.CreateFromPemFile(bundlePath);
    }

    private static void WriteAtomic(string path, string content, bool isSecret)
    {
        var tempPath = path + ".tmp." + Guid.NewGuid().ToString("N");
        if (isSecret && !OperatingSystem.IsWindows())
        {
            using (var stream = new FileStream(tempPath, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            }))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(content);
            }
        }
        else
        {
            File.WriteAllText(tempPath, content);
        }

        File.Move(tempPath, path, overwrite: true);
    }

    private static string SanitizeCn(string value)
    {
        var clean = value.Replace(",", string.Empty, StringComparison.Ordinal).Trim();
        return string.IsNullOrWhiteSpace(clean) ? "unhost-agent" : clean;
    }
}
