using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Unhost.Agent;

public sealed record AgentCredentials(
    string ClusterId,
    X509Certificate2 ClientCertificate,
    IReadOnlyList<X509Certificate2> TrustedCaCertificates) : IDisposable
{
    public X509Certificate2 CaCertificate => TrustedCaCertificates[0];

    public IReadOnlyList<string> TrustedCaFingerprints =>
        TrustedCaCertificates
            .Select(AgentIdentity.ComputeSha256Fingerprint)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static f => f, StringComparer.Ordinal)
            .ToArray();

    public void Dispose()
    {
        ClientCertificate.Dispose();
        foreach (var ca in TrustedCaCertificates)
        {
            ca.Dispose();
        }
    }
}

public static class AgentIdentity
{
    private const string ClusterIdFile = "cluster-id.txt";
    private const string CaCertFile = "ca.crt";
    private const string AgentBundleFile = "agent.pem";
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";
    private const string AgentCnPrefix = "unhost-agent-";
    private const int MaxCaBundleBytes = 64 * 1024;
    private const int MaxCaBundleCerts = 4;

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

        var caCerts = ParseCaBundle(File.ReadAllText(caPath));
        try
        {
            var clientCert = LoadClientCertFromBundle(bundlePath);
            credentials = new AgentCredentials(clusterId, clientCert, caCerts);
            return true;
        }
        catch
        {
            foreach (var ca in caCerts)
            {
                ca.Dispose();
            }
            throw;
        }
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
        string? expectedCaFingerprintSha256 = null,
        string? caBundlePem = null,
        IReadOnlyCollection<string>? requiredOverlapFingerprints = null)
    {
        var effectiveBundlePem = string.IsNullOrWhiteSpace(caBundlePem) ? caCertificatePem : caBundlePem;
        var parsedCas = ParseCaBundle(effectiveBundlePem);
        try
        {
            if (!string.IsNullOrWhiteSpace(expectedCaFingerprintSha256))
            {
                var matchesPinned = parsedCas.Any(ca =>
                    FingerprintsEqual(ComputeSha256Fingerprint(ca), expectedCaFingerprintSha256));
                if (!matchesPinned)
                {
                    var actualList = string.Join(", ", parsedCas.Select(ComputeSha256Fingerprint));
                    throw new CryptographicException(
                        $"Enrolled CA bundle [{actualList}] does not contain pinned fingerprint '{NormalizeFingerprint(expectedCaFingerprintSha256)}'.");
                }
            }

            if (requiredOverlapFingerprints is { Count: > 0 })
            {
                var hasOverlap = parsedCas.Any(ca =>
                {
                    var fp = ComputeSha256Fingerprint(ca);
                    return requiredOverlapFingerprints.Any(existing => FingerprintsEqual(fp, existing));
                });
                if (!hasOverlap)
                {
                    throw new CryptographicException(
                        "Renewed CA trust bundle shares no root CA with the currently trusted bundle.");
                }
            }

            // Verify that the issued client certificate actually chains to the received CA bundle before persisting.
            using var parsedClient = X509Certificate2.CreateFromPem(clientCertificatePem);
            if (!ValidateCertificateChainsToBundle(parsedClient, parsedCas))
            {
                throw new CryptographicException("Issued client certificate does not chain to the supplied CA trust bundle.");
            }

            Directory.CreateDirectory(dataDirectory);

            var normalizedBundlePem = ExportCaBundlePem(parsedCas);
            // Store client cert and private key together in one 0600 PEM bundle so renewal swaps them atomically.
            var bundlePem = clientCertificatePem.TrimEnd() + "\n" + clientPrivateKeyPem.TrimEnd() + "\n";
            WriteAtomic(Path.Combine(dataDirectory, CaCertFile), normalizedBundlePem, isSecret: false);
            WriteAtomic(Path.Combine(dataDirectory, AgentBundleFile), bundlePem, isSecret: true);
            WriteAtomic(Path.Combine(dataDirectory, ClusterIdFile), clusterId.Trim(), isSecret: false);
        }
        finally
        {
            foreach (var ca in parsedCas)
            {
                ca.Dispose();
            }
        }

        if (!TryLoad(dataDirectory, out var loaded) || loaded is null)
        {
            throw new InvalidOperationException("Saved agent credentials could not be reloaded.");
        }

        return loaded;
    }

    public static AgentCredentials UpdateTrustBundle(
        string dataDirectory,
        AgentCredentials current,
        string caBundlePem)
    {
        var parsedCas = ParseCaBundle(caBundlePem);
        try
        {
            var currentFingerprints = current.TrustedCaFingerprints;
            var incomingFingerprints = parsedCas.Select(ComputeSha256Fingerprint).ToArray();

            // Safety invariant: every valid CA rotation phase shares at least one root CA with the current
            // trust store ([old] -> [old, new] -> [new, old] -> [new]). Reject a completely disjoint bundle
            // so a misconfigured or unexpected update can never sever trust in a single step.
            var hasOverlap = incomingFingerprints.Any(fp => currentFingerprints.Contains(fp, StringComparer.Ordinal));
            if (!hasOverlap)
            {
                throw new CryptographicException(
                    "Incoming CA trust bundle shares no root CA with the currently trusted bundle.");
            }

            Directory.CreateDirectory(dataDirectory);
            var normalizedBundlePem = ExportCaBundlePem(parsedCas);
            WriteAtomic(Path.Combine(dataDirectory, CaCertFile), normalizedBundlePem, isSecret: false);
        }
        finally
        {
            foreach (var ca in parsedCas)
            {
                ca.Dispose();
            }
        }

        if (!TryLoad(dataDirectory, out var reloaded) || reloaded is null)
        {
            throw new InvalidOperationException("Updated agent trust bundle could not be reloaded.");
        }

        return reloaded;
    }

    public static IReadOnlyList<X509Certificate2> ParseCaBundle(string caBundlePem)
    {
        if (string.IsNullOrWhiteSpace(caBundlePem))
        {
            throw new CryptographicException("CA trust bundle is empty.");
        }

        if (Encoding.UTF8.GetByteCount(caBundlePem) > MaxCaBundleBytes)
        {
            throw new CryptographicException($"CA trust bundle exceeds the {MaxCaBundleBytes} byte limit.");
        }

        var collection = new X509Certificate2Collection();
        collection.ImportFromPem(caBundlePem);
        if (collection.Count == 0)
        {
            throw new CryptographicException("CA trust bundle does not contain any PEM certificates.");
        }

        var result = new List<X509Certificate2>(collection.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var cert in collection)
            {
                var bc = cert.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault();
                if (bc is null || !bc.CertificateAuthority)
                {
                    cert.Dispose();
                    throw new CryptographicException("CA trust bundle contains a certificate without CA basic constraints.");
                }

                var fp = ComputeSha256Fingerprint(cert);
                if (!seen.Add(fp))
                {
                    cert.Dispose();
                    continue;
                }

                if (result.Count >= MaxCaBundleCerts)
                {
                    cert.Dispose();
                    throw new CryptographicException($"CA trust bundle exceeds the maximum of {MaxCaBundleCerts} certificates.");
                }

                result.Add(cert);
            }

            return result;
        }
        catch
        {
            foreach (var cert in result)
            {
                cert.Dispose();
            }
            throw;
        }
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
        SslPolicyErrors sslPolicyErrors = SslPolicyErrors.None) =>
        ValidateServerAgainstCas(serverCertificate, [caCertificate], sslPolicyErrors);

    public static bool ValidateServerAgainstCas(
        X509Certificate? serverCertificate,
        IReadOnlyList<X509Certificate2> trustedCas,
        SslPolicyErrors sslPolicyErrors = SslPolicyErrors.None)
    {
        if (serverCertificate is null || trustedCas.Count == 0)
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
        foreach (var caCertificate in trustedCas)
        {
            verifyChain.ChainPolicy.CustomTrustStore.Add(caCertificate);
        }
        verifyChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        verifyChain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        verifyChain.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthOid));
        return verifyChain.Build(leaf);
    }

    public static string ComputeSha256Fingerprint(X509Certificate2 certificate) =>
        Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));

    internal static bool FingerprintsEqual(string actualHex, string expectedHex)
    {
        var a = Encoding.ASCII.GetBytes(NormalizeFingerprint(actualHex));
        var b = Encoding.ASCII.GetBytes(NormalizeFingerprint(expectedHex));
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static bool ValidateCertificateChainsToBundle(
        X509Certificate2 leaf,
        IReadOnlyList<X509Certificate2> trustedCas)
    {
        using var verifyChain = new X509Chain();
        verifyChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        foreach (var ca in trustedCas)
        {
            verifyChain.ChainPolicy.CustomTrustStore.Add(ca);
        }
        verifyChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        verifyChain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        return verifyChain.Build(leaf);
    }

    private static string ExportCaBundlePem(IReadOnlyList<X509Certificate2> certs)
    {
        var sb = new StringBuilder();
        foreach (var cert in certs)
        {
            sb.Append(cert.ExportCertificatePem().TrimEnd());
            sb.Append('\n');
        }
        return sb.ToString();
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
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None
        };
        if (isSecret && !OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(tempPath, options))
        using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true))
        {
            writer.Write(content);
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }

        File.Move(tempPath, path, overwrite: true);
    }

    private static string SanitizeCn(string value)
    {
        var clean = value.Replace(",", string.Empty, StringComparison.Ordinal).Trim();
        return string.IsNullOrWhiteSpace(clean) ? "unhost-agent" : clean;
    }
}
