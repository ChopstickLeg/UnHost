using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Unhost.API.Agents;

public sealed class AgentCertificateAuthority : IDisposable
{
    public const string AgentCnPrefix = "unhost-agent-";
    private const string ClientAuthOid = "1.3.6.1.5.5.7.3.2";
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";

    private readonly string _pkiDirectory;
    private readonly X509Certificate2 _caCertificate;
    private readonly object _serverCertLock = new();
    private readonly HashSet<string> _extraSans;
    private readonly List<X509Certificate2> _retiredServerCertificates = [];
    private X509Certificate2 _serverCertificate;
    private SslStreamCertificateContext _serverCertificateContext;

    public AgentCertificateAuthority(string dataDirectory, IEnumerable<string>? extraServerHostnames = null)
    {
        _pkiDirectory = Path.Combine(dataDirectory, "agent-pki");
        Directory.CreateDirectory(_pkiDirectory);

        _caCertificate = LoadOrCreateCa(_pkiDirectory);
        _extraSans = LoadPersistedSans(_pkiDirectory);
        foreach (var host in extraServerHostnames ?? [])
        {
            if (TryNormalizeHostname(host, out var normalized))
            {
                _extraSans.Add(normalized);
            }
        }

        _serverCertificate = LoadOrCreateServerCertificate(_pkiDirectory, _caCertificate, _extraSans);
        _serverCertificateContext = CreateServerContext(_serverCertificate, _caCertificate);

        CaCertificatePem = _caCertificate.ExportCertificatePem();
        CaFingerprintSha256 = Convert.ToHexStringLower(SHA256.HashData(_caCertificate.RawData));
    }

    public X509Certificate2 CaCertificate => _caCertificate;

    public X509Certificate2 ServerCertificate
    {
        get
        {
            lock (_serverCertLock)
            {
                return _serverCertificate;
            }
        }
    }

    public SslStreamCertificateContext ServerCertificateContext
    {
        get
        {
            lock (_serverCertLock)
            {
                return _serverCertificateContext;
            }
        }
    }

    public string CaCertificatePem { get; }
    public string CaFingerprintSha256 { get; }

    public bool EnsureServerHostname(string? rawHost)
    {
        if (!TryNormalizeHostname(rawHost, out var normalized))
        {
            return false;
        }

        if (IsBuiltInSan(normalized))
        {
            return true;
        }

        lock (_serverCertLock)
        {
            if (_extraSans.Contains(normalized))
            {
                return true;
            }

            var candidateSans = _extraSans.Append(normalized).ToArray();
            var replacement = CreateServerCertificate(_pkiDirectory, _caCertificate, candidateSans);
            var replacementContext = CreateServerContext(replacement, _caCertificate);
            _extraSans.Add(normalized);
            _retiredServerCertificates.Add(_serverCertificate);
            _serverCertificate = replacement;
            _serverCertificateContext = replacementContext;
            return true;
        }
    }

    public static bool TryNormalizeHostname(string? rawHost, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(rawHost))
        {
            return false;
        }

        var trimmed = rawHost.Trim();
        if (trimmed.StartsWith('[') && trimmed.EndsWith(']') && trimmed.Length > 2)
        {
            trimmed = trimmed[1..^1];
        }

        if (trimmed.Length == 0 || trimmed.Length > 253)
        {
            return false;
        }

        if (IPAddress.TryParse(trimmed, out var ip))
        {
            normalized = ip.ToString();
            return true;
        }

        if (Uri.CheckHostName(trimmed) == UriHostNameType.Dns &&
            !trimmed.Any(char.IsWhiteSpace) &&
            !trimmed.Any(char.IsControl))
        {
            var candidate = trimmed.TrimEnd('.').ToLowerInvariant();
            if (candidate.Length == 0)
            {
                return false;
            }

            // Validate against SubjectAlternativeNameBuilder so invalid DNS/IDN labels (e.g. "foo-.com")
            // are rejected cleanly before certificate generation.
            try
            {
                var probe = new SubjectAlternativeNameBuilder();
                probe.AddDnsName(candidate);
                normalized = candidate;
                return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        return false;
    }

    private static SslStreamCertificateContext CreateServerContext(X509Certificate2 serverCert, X509Certificate2 caCert) =>
        SslStreamCertificateContext.Create(
            serverCert,
            new X509Certificate2Collection { caCert },
            offline: true);

    private static bool IsBuiltInSan(string normalized) =>
        normalized is "localhost" or "unhost" or "127.0.0.1" or "::1";

    public CertificateRequest ParseAndValidateCsr(ReadOnlySpan<byte> csrDer)
    {
        if (csrDer.IsEmpty || csrDer.Length > 16 * 1024)
        {
            throw new ArgumentException("CSR payload is empty or exceeds the 16 KiB limit.", nameof(csrDer));
        }

        CertificateRequest csr;
        try
        {
            csr = CertificateRequest.LoadSigningRequest(
                csrDer.ToArray(),
                HashAlgorithmName.SHA256,
                CertificateRequestLoadOptions.Default);
        }
        catch (CryptographicException ex)
        {
            throw new ArgumentException($"Invalid PKCS#10 certificate signing request: {ex.Message}", nameof(csrDer), ex);
        }

        using var ecdsa = csr.PublicKey.GetECDsaPublicKey();
        if (ecdsa is null || ecdsa.KeySize < 256)
        {
            throw new ArgumentException("CSR must use an ECDSA public key of at least 256 bits.", nameof(csrDer));
        }

        return csr;
    }

    public SignedAgentCertificate SignAgentCsr(ReadOnlySpan<byte> csrDer, string clusterId, TimeSpan? lifetime = null)
    {
        var csr = ParseAndValidateCsr(csrDer);
        return SignValidatedCsr(csr, clusterId, lifetime);
    }

    public SignedAgentCertificate SignValidatedCsr(CertificateRequest csr, string clusterId, TimeSpan? lifetime = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clusterId);

        // Ignore any subject or extensions supplied by the caller; bind identity strictly to clusterId.
        var subject = new X500DistinguishedName($"CN={AgentCnPrefix}{clusterId}");
        var request = new CertificateRequest(subject, csr.PublicKey, HashAlgorithmName.SHA256);

        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new(ClientAuthOid) },
            critical: true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(csr.PublicKey, critical: false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(
            _caCertificate, includeKeyIdentifier: true, includeIssuerAndSerial: false));

        var now = DateTimeOffset.UtcNow;
        var notBefore = now.AddMinutes(-5);
        var notAfter = now.Add(lifetime ?? TimeSpan.FromDays(90));
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F; // Ensure positive ASN.1 integer.

        using var signed = request.Create(_caCertificate, notBefore, notAfter, serial);
        return new SignedAgentCertificate(
            signed.ExportCertificatePem(),
            signed.SerialNumber,
            notAfter);
    }

    public bool ValidateClientCertificate(X509Certificate2? certificate, out string clusterId, out string? error)
    {
        clusterId = string.Empty;
        error = null;

        if (certificate is null)
        {
            error = "Client certificate is required.";
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        if (now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
        {
            error = "Client certificate is expired or not yet valid.";
            return false;
        }

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(_caCertificate);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ClientAuthOid));

        if (!chain.Build(certificate))
        {
            var statuses = string.Join(", ", chain.ChainStatus.Select(s => s.Status.ToString()));
            error = $"Client certificate chain validation failed: {statuses}.";
            return false;
        }

        var cn = certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
        if (string.IsNullOrWhiteSpace(cn) || !cn.StartsWith(AgentCnPrefix, StringComparison.Ordinal))
        {
            error = "Client certificate subject does not match an UnHost agent identity.";
            return false;
        }

        clusterId = cn[AgentCnPrefix.Length..];
        if (string.IsNullOrWhiteSpace(clusterId))
        {
            error = "Client certificate is missing a cluster ID.";
            return false;
        }

        return true;
    }

    public void Dispose()
    {
        lock (_serverCertLock)
        {
            _serverCertificate.Dispose();
            foreach (var retired in _retiredServerCertificates)
            {
                retired.Dispose();
            }
            _retiredServerCertificates.Clear();
        }
        _caCertificate.Dispose();
    }

    private static X509Certificate2 LoadOrCreateCa(string pkiDirectory)
    {
        var certPath = Path.Combine(pkiDirectory, "ca.crt");
        var keyPath = Path.Combine(pkiDirectory, "ca.key");

        if (File.Exists(certPath) && File.Exists(keyPath))
        {
            return LoadPemWithKey(certPath, keyPath);
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var caId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        var request = new CertificateRequest(
            new X500DistinguishedName($"CN=UnHost Control Plane Root CA ({caId})"),
            key,
            HashAlgorithmName.SHA256);

        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
            critical: true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));

        var now = DateTimeOffset.UtcNow;
        using var cert = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(10));

        WritePemFile(certPath, cert.ExportCertificatePem(), isSecret: false);
        WritePemFile(keyPath, key.ExportPkcs8PrivateKeyPem(), isSecret: true);

        return LoadPemWithKey(certPath, keyPath);
    }

    private static HashSet<string> LoadPersistedSans(string pkiDirectory)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var sanFilePath = Path.Combine(pkiDirectory, "server.sans");
        if (!File.Exists(sanFilePath))
        {
            return result;
        }

        foreach (var entry in File.ReadAllText(sanFilePath).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (TryNormalizeHostname(entry, out var normalized) && !IsBuiltInSan(normalized))
            {
                result.Add(normalized);
            }
        }

        return result;
    }

    private static X509Certificate2 LoadOrCreateServerCertificate(
        string pkiDirectory,
        X509Certificate2 caCert,
        IEnumerable<string> extraHostnames)
    {
        var bundlePath = Path.Combine(pkiDirectory, "server.pem");
        var sanFilePath = Path.Combine(pkiDirectory, "server.sans");

        var normalizedSans = extraHostnames
            .Where(h => !IsBuiltInSan(h))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(h => h, StringComparer.Ordinal)
            .ToArray();
        var sanSignature = string.Join(",", normalizedSans);

        if (File.Exists(bundlePath))
        {
            try
            {
                var existing = LoadPemBundle(bundlePath);
                var existingSans = File.Exists(sanFilePath) ? File.ReadAllText(sanFilePath).Trim() : string.Empty;
                if (existing.HasPrivateKey &&
                    existing.NotAfter.ToUniversalTime() > DateTimeOffset.UtcNow.AddDays(30) &&
                    string.Equals(existingSans, sanSignature, StringComparison.Ordinal))
                {
                    return existing;
                }

                existing.Dispose();
            }
            catch (Exception ex) when (ex is CryptographicException or ArgumentException or IOException)
            {
                // Corrupt or incomplete server bundle on disk; regenerate cleanly from the existing CA.
            }
        }

        return CreateServerCertificate(pkiDirectory, caCert, normalizedSans);
    }

    private static X509Certificate2 CreateServerCertificate(
        string pkiDirectory,
        X509Certificate2 caCert,
        IEnumerable<string> extraHostnames)
    {
        var bundlePath = Path.Combine(pkiDirectory, "server.pem");
        var sanFilePath = Path.Combine(pkiDirectory, "server.sans");

        var normalizedSans = extraHostnames
            .Where(h => !IsBuiltInSan(h))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(h => h, StringComparer.Ordinal)
            .ToArray();
        var sanSignature = string.Join(",", normalizedSans);

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(
            new X500DistinguishedName("CN=UnHost Control Plane"),
            key,
            HashAlgorithmName.SHA256);

        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new(ServerAuthOid) },
            critical: true));

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddDnsName("unhost");
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.IPv6Loopback);

        foreach (var entry in normalizedSans)
        {
            if (IPAddress.TryParse(entry, out var ip))
            {
                san.AddIpAddress(ip);
            }
            else
            {
                san.AddDnsName(entry);
            }
        }

        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(
            caCert, includeKeyIdentifier: true, includeIssuerAndSerial: false));

        var now = DateTimeOffset.UtcNow;
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;

        using var signed = request.Create(caCert, now.AddMinutes(-5), now.AddYears(2), serial);
        var bundlePem = signed.ExportCertificatePem().TrimEnd() + "\n" + key.ExportPkcs8PrivateKeyPem().TrimEnd() + "\n";
        WriteAtomicFile(bundlePath, bundlePem, isSecret: true);
        WriteAtomicFile(sanFilePath, sanSignature, isSecret: false);

        return LoadPemBundle(bundlePath);
    }

    private static X509Certificate2 LoadPemBundle(string bundlePath)
    {
        if (OperatingSystem.IsWindows())
        {
            using var pemCert = X509Certificate2.CreateFromPemFile(bundlePath);
            var pfx = pemCert.Export(X509ContentType.Pkcs12);
            return X509CertificateLoader.LoadPkcs12(pfx, password: null, X509KeyStorageFlags.UserKeySet);
        }

        return X509Certificate2.CreateFromPemFile(bundlePath);
    }

    private static X509Certificate2 LoadPemWithKey(string certPath, string keyPath)
    {
        if (OperatingSystem.IsWindows())
        {
            // SChannel on Windows requires a persisted CNG key (UserKeySet), not EphemeralKeySet.
            using var pemCert = X509Certificate2.CreateFromPemFile(certPath, keyPath);
            var pfx = pemCert.Export(X509ContentType.Pkcs12);
            return X509CertificateLoader.LoadPkcs12(pfx, password: null, X509KeyStorageFlags.UserKeySet);
        }

        return X509Certificate2.CreateFromPemFile(certPath, keyPath);
    }

    private static void WritePemFile(string path, string content, bool isSecret) =>
        WriteAtomicFile(path, content, isSecret);

    private static void WriteAtomicFile(string path, string content, bool isSecret)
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
}

public sealed record SignedAgentCertificate(
    string CertificatePem,
    string SerialNumber,
    DateTimeOffset ExpiresAt);
