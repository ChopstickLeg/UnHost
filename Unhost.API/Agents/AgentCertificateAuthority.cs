using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Unhost.API.Agents;

public enum AgentCaRotationPhase
{
    Steady,
    Staged,
    Transitioning
}

public sealed class AgentPkiOptions
{
    public TimeSpan ServerCertificateLifetime { get; init; } = TimeSpan.FromDays(365 * 2);
    public TimeSpan ServerCertificateRenewalWindow { get; init; } = TimeSpan.FromDays(30);
    public TimeSpan CaCertificateLifetime { get; init; } = TimeSpan.FromDays(365 * 10);
    public TimeSpan CaCertificateRenewalWindow { get; init; } = TimeSpan.FromDays(365);
    public TimeSpan RotationCheckInterval { get; init; } = TimeSpan.FromHours(24);
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

public sealed record AgentPkiSnapshot(
    long TrustBundleGeneration,
    AgentCaRotationPhase RotationPhase,
    string ActiveCaFingerprintSha256,
    DateTimeOffset ActiveCaExpiresAt,
    string ActiveCaCertificatePem,
    string? NextCaFingerprintSha256,
    DateTimeOffset? NextCaExpiresAt,
    string? PreviousCaFingerprintSha256,
    DateTimeOffset? PreviousCaExpiresAt,
    string ServerCertificateSerial,
    DateTimeOffset ServerCertificateExpiresAt,
    IReadOnlyList<string> ServerCertificateSans,
    IReadOnlyList<string> TrustedCaFingerprints,
    string TrustBundlePem);

public sealed class AgentCertificateAuthority : IDisposable
{
    public const string AgentCnPrefix = "unhost-agent-";
    private const string ClientAuthOid = "1.3.6.1.5.5.7.3.2";
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";
    private static readonly TimeSpan RetiredCertificateGracePeriod = TimeSpan.FromMinutes(5);

    public const string ActiveCaCertFileName = "ca.crt";
    public const string ActiveCaKeyFileName = "ca.key";
    public const string NextCaCertFileName = "ca-next.crt";
    public const string NextCaKeyFileName = "ca-next.key";
    public const string PreviousCaCertFileName = "ca-prev.crt";
    public const string ServerBundleFileName = "server.pem";
    public const string ServerSansFileName = "server.sans";

    private readonly string _pkiDirectory;
    private readonly AgentPkiOptions _options;
    private readonly object _pkiLock = new();
    private readonly HashSet<string> _extraSans;
    private readonly List<(X509Certificate2 Cert, DateTimeOffset RetiredAt)> _retiredCertificates = [];

    private X509Certificate2 _activeCaCertificate;
    private X509Certificate2? _nextCaCertificate;
    private X509Certificate2? _previousCaCertificate;
    private X509Certificate2 _serverCertificate;
    private SslStreamCertificateContext _serverCertificateContext;
    private long _trustBundleGeneration = 1;

    public AgentCertificateAuthority(
        string dataDirectory,
        IEnumerable<string>? extraServerHostnames = null,
        AgentPkiOptions? options = null)
    {
        _pkiDirectory = Path.Combine(dataDirectory, "agent-pki");
        _options = options ?? new AgentPkiOptions();
        Directory.CreateDirectory(_pkiDirectory);

        RecoverInterruptedRotation(_pkiDirectory);

        _activeCaCertificate = LoadOrCreateCa(_pkiDirectory, _options);
        _nextCaCertificate = TryLoadStagedNextCa(_pkiDirectory);
        _previousCaCertificate = _nextCaCertificate is null
            ? TryLoadPreviousCa(_pkiDirectory)
            : null;

        _extraSans = LoadPersistedSans(_pkiDirectory);
        foreach (var host in extraServerHostnames ?? [])
        {
            if (TryNormalizeHostname(host, out var normalized))
            {
                _extraSans.Add(normalized);
            }
        }

        _serverCertificate = LoadOrCreateServerCertificate(_pkiDirectory, _activeCaCertificate, _extraSans, _options);
        _serverCertificateContext = CreateServerContext(_serverCertificate, _activeCaCertificate);
    }

    public X509Certificate2 CaCertificate
    {
        get
        {
            lock (_pkiLock)
            {
                return _activeCaCertificate;
            }
        }
    }

    public X509Certificate2 ServerCertificate
    {
        get
        {
            lock (_pkiLock)
            {
                return _serverCertificate;
            }
        }
    }

    public SslStreamCertificateContext ServerCertificateContext
    {
        get
        {
            lock (_pkiLock)
            {
                return _serverCertificateContext;
            }
        }
    }

    public string CaCertificatePem
    {
        get
        {
            lock (_pkiLock)
            {
                return _activeCaCertificate.ExportCertificatePem();
            }
        }
    }

    public string CaFingerprintSha256
    {
        get
        {
            lock (_pkiLock)
            {
                return ComputeSha256Fingerprint(_activeCaCertificate);
            }
        }
    }

    public string TrustBundlePem
    {
        get
        {
            lock (_pkiLock)
            {
                return BuildTrustBundlePemLocked();
            }
        }
    }

    public IReadOnlyList<string> TrustedCaFingerprints
    {
        get
        {
            lock (_pkiLock)
            {
                return GetTrustedCaFingerprintsLocked();
            }
        }
    }

    public AgentCaRotationPhase RotationPhase
    {
        get
        {
            lock (_pkiLock)
            {
                return GetRotationPhaseLocked();
            }
        }
    }

    public byte[] ExportActiveCaRawData()
    {
        lock (_pkiLock)
        {
            return _activeCaCertificate.RawData.ToArray();
        }
    }

    public (string FingerprintSha256, byte[] RawData) ExportActiveCaMaterial()
    {
        lock (_pkiLock)
        {
            var rawData = _activeCaCertificate.RawData.ToArray();
            var fingerprint = Convert.ToHexStringLower(SHA256.HashData(rawData));
            return (fingerprint, rawData);
        }
    }

    public long TrustBundleGeneration
    {
        get
        {
            lock (_pkiLock)
            {
                return _trustBundleGeneration;
            }
        }
    }

    public AgentPkiSnapshot GetSnapshot()
    {
        lock (_pkiLock)
        {
            var sans = new List<string> { "localhost", "unhost", "127.0.0.1", "::1" };
            sans.AddRange(_extraSans.OrderBy(static h => h, StringComparer.Ordinal));

            return new AgentPkiSnapshot(
                TrustBundleGeneration: _trustBundleGeneration,
                RotationPhase: GetRotationPhaseLocked(),
                ActiveCaFingerprintSha256: ComputeSha256Fingerprint(_activeCaCertificate),
                ActiveCaExpiresAt: _activeCaCertificate.NotAfter.ToUniversalTime(),
                ActiveCaCertificatePem: _activeCaCertificate.ExportCertificatePem(),
                NextCaFingerprintSha256: _nextCaCertificate is null ? null : ComputeSha256Fingerprint(_nextCaCertificate),
                NextCaExpiresAt: _nextCaCertificate?.NotAfter.ToUniversalTime(),
                PreviousCaFingerprintSha256: _previousCaCertificate is null ? null : ComputeSha256Fingerprint(_previousCaCertificate),
                PreviousCaExpiresAt: _previousCaCertificate?.NotAfter.ToUniversalTime(),
                ServerCertificateSerial: _serverCertificate.SerialNumber,
                ServerCertificateExpiresAt: _serverCertificate.NotAfter.ToUniversalTime(),
                ServerCertificateSans: sans,
                TrustedCaFingerprints: GetTrustedCaFingerprintsLocked(),
                TrustBundlePem: BuildTrustBundlePemLocked());
        }
    }

    public bool NeedsServerCertificateRenewal()
    {
        lock (_pkiLock)
        {
            return IsServerCertificateDueForRenewalLocked();
        }
    }

    public bool NeedsCaRotation()
    {
        lock (_pkiLock)
        {
            var now = _options.TimeProvider.GetUtcNow();
            return _activeCaCertificate.NotAfter.ToUniversalTime() <= now.Add(_options.CaCertificateRenewalWindow);
        }
    }

    public bool NeedsPreviousCaRetirement()
    {
        lock (_pkiLock)
        {
            if (_previousCaCertificate is null)
            {
                return false;
            }

            var now = _options.TimeProvider.GetUtcNow();
            return _previousCaCertificate.NotAfter.ToUniversalTime() <= now.Add(_options.CaCertificateRenewalWindow);
        }
    }

    public bool RenewServerCertificateIfNeeded(bool force = false)
    {
        lock (_pkiLock)
        {
            if (!force && !IsServerCertificateDueForRenewalLocked())
            {
                return false;
            }

            RotateServerCertificateLocked(_activeCaCertificate, _extraSans);
            return true;
        }
    }

    public bool StageNextCa()
    {
        lock (_pkiLock)
        {
            if (_previousCaCertificate is not null)
            {
                throw new InvalidOperationException(
                    "Cannot stage a new CA while a previous CA is still transitioning. Retire the previous CA first.");
            }

            if (_nextCaCertificate is not null)
            {
                return false;
            }

            var nextCertPath = Path.Combine(_pkiDirectory, NextCaCertFileName);
            var nextKeyPath = Path.Combine(_pkiDirectory, NextCaKeyFileName);

            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var cert = CreateSelfSignedCaCertificate(key, _options);

            // Write key first, then cert; startup recovery cleans up an orphan key if a crash happens in between.
            WriteAtomicFile(nextKeyPath, key.ExportPkcs8PrivateKeyPem(), isSecret: true);
            WriteAtomicFile(nextCertPath, cert.ExportCertificatePem(), isSecret: false);

            _nextCaCertificate = LoadPemWithKey(nextCertPath, nextKeyPath);
            _trustBundleGeneration++;
            return true;
        }
    }

    public bool PromoteNextCa(Action<string>? onPhase = null)
    {
        lock (_pkiLock)
        {
            if (_nextCaCertificate is null)
            {
                throw new InvalidOperationException("No staged next CA is present. Stage a new CA before promoting.");
            }

            var activeCertPath = Path.Combine(_pkiDirectory, ActiveCaCertFileName);
            var activeKeyPath = Path.Combine(_pkiDirectory, ActiveCaKeyFileName);
            var nextCertPath = Path.Combine(_pkiDirectory, NextCaCertFileName);
            var nextKeyPath = Path.Combine(_pkiDirectory, NextCaKeyFileName);
            var prevCertPath = Path.Combine(_pkiDirectory, PreviousCaCertFileName);

            var oldCertPem = _activeCaCertificate.ExportCertificatePem();
            var nextCertPem = File.ReadAllText(nextCertPath);
            var nextKeyPem = File.ReadAllText(nextKeyPath);

            // Prepare and validate the replacement server certificate and SSL context under the staged CA
            // BEFORE modifying disk or in-memory state so a failure cannot leave live credentials out of sync.
            var preparedServer = PrepareServerCertificate(_nextCaCertificate, _extraSans, _options);
            X509Certificate2? newActive = null;
            X509Certificate2? previousPublicOnly = null;
            try
            {
                // Crash-safe, retryable promotion order:
                // 1. Persist old public CA cert into ca-prev.crt.
                // 2. Overwrite active ca.crt and ca.key from ca-next.*.
                // 3. Persist the new server.pem + server.sans signed by the new active CA.
                // 4. Reload the promoted active and previous CA certificates from disk.
                // 5. Only after every write and reload succeeds, delete ca-next.* and commit in memory.
                //    If any step 1-4 fails, ca-next.* remain intact on disk and in memory so both
                //    immediate retry (without restart) and restart recovery succeed cleanly.
                WriteAtomicFile(prevCertPath, oldCertPem, isSecret: false);
                WriteAtomicFile(activeCertPath, nextCertPem, isSecret: false);
                WriteAtomicFile(activeKeyPath, nextKeyPem, isSecret: true);
                onPhase?.Invoke("before-server-persist");
                PersistPreparedServerCertificate(_pkiDirectory, preparedServer);

                newActive = LoadPemWithKey(activeCertPath, activeKeyPath);
                previousPublicOnly = X509CertificateLoader.LoadCertificateFromFile(prevCertPath);

                DeleteIfExists(nextKeyPath);
                DeleteIfExists(nextCertPath);
            }
            catch
            {
                preparedServer.Certificate.Dispose();
                newActive?.Dispose();
                previousPublicOnly?.Dispose();
                throw;
            }

            // Commit in-memory swap atomically after every disk write and reload has succeeded.
            RetireCertificateLocked(_activeCaCertificate);
            RetireCertificateLocked(_nextCaCertificate);
            RetireCertificateLocked(_serverCertificate);

            _activeCaCertificate = newActive;
            _nextCaCertificate = null;
            _previousCaCertificate = previousPublicOnly;
            _serverCertificate = preparedServer.Certificate;
            _serverCertificateContext = preparedServer.Context;
            _trustBundleGeneration++;
            return true;
        }
    }

    public bool RetirePreviousCa()
    {
        lock (_pkiLock)
        {
            if (_previousCaCertificate is null)
            {
                throw new InvalidOperationException("No previous CA is active in a transition phase.");
            }

            var now = _options.TimeProvider.GetUtcNow();
            if (!ChainsToCa(_serverCertificate, _activeCaCertificate, now))
            {
                throw new InvalidOperationException(
                    "Cannot retire the previous CA while the active server TLS certificate does not chain to the active CA.");
            }

            var prevCertPath = Path.Combine(_pkiDirectory, PreviousCaCertFileName);
            DeleteIfExists(prevCertPath);

            RetireCertificateLocked(_previousCaCertificate);
            _previousCaCertificate = null;
            _trustBundleGeneration++;
            return true;
        }
    }

    public void CopyPkiSnapshotTo(string destinationDirectory)
    {
        Directory.CreateDirectory(destinationDirectory);

        lock (_pkiLock)
        {
            string[] allFiles =
            [
                ActiveCaCertFileName,
                ActiveCaKeyFileName,
                NextCaCertFileName,
                NextCaKeyFileName,
                PreviousCaCertFileName,
                ServerBundleFileName,
                ServerSansFileName
            ];

            foreach (var fileName in allFiles)
            {
                var sourcePath = Path.Combine(_pkiDirectory, fileName);
                if (!File.Exists(sourcePath))
                {
                    continue;
                }

                var isSecret = fileName is ActiveCaKeyFileName or NextCaKeyFileName or ServerBundleFileName;
                var content = File.ReadAllText(sourcePath);
                WriteAtomicFile(Path.Combine(destinationDirectory, fileName), content, isSecret);
            }
        }
    }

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

        lock (_pkiLock)
        {
            if (_extraSans.Contains(normalized))
            {
                return true;
            }

            var candidateSans = _extraSans.Append(normalized).ToArray();
            RotateServerCertificateLocked(_activeCaCertificate, candidateSans);
            _extraSans.Add(normalized);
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

        lock (_pkiLock)
        {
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
                _activeCaCertificate, includeKeyIdentifier: true, includeIssuerAndSerial: false));

            var (notBefore, notAfter) = ComputeBoundedLeafValidity(
                _activeCaCertificate,
                _options.TimeProvider.GetUtcNow(),
                lifetime ?? TimeSpan.FromDays(90));
            var serial = RandomNumberGenerator.GetBytes(16);
            serial[0] &= 0x7F; // Ensure positive ASN.1 integer.

            using var signed = request.Create(_activeCaCertificate, notBefore, notAfter, serial);
            return new SignedAgentCertificate(
                signed.ExportCertificatePem(),
                signed.SerialNumber,
                notAfter,
                ComputeSha256Fingerprint(_activeCaCertificate));
        }
    }

    public bool ValidateClientCertificate(X509Certificate2? certificate, out string clusterId, out string? error) =>
        ValidateClientCertificate(certificate, out clusterId, out _, out error);

    public bool ValidateClientCertificate(
        X509Certificate2? certificate,
        out string clusterId,
        out string issuerCaFingerprint,
        out string? error)
    {
        clusterId = string.Empty;
        issuerCaFingerprint = string.Empty;
        error = null;

        if (certificate is null)
        {
            error = "Client certificate is required.";
            return false;
        }

        var now = _options.TimeProvider.GetUtcNow();
        if (now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
        {
            error = "Client certificate is expired or not yet valid.";
            return false;
        }

        X509Certificate2[] trustedCas;
        lock (_pkiLock)
        {
            trustedCas = GetTrustedCaCertificatesLocked();
        }

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        foreach (var caCert in trustedCas)
        {
            chain.ChainPolicy.CustomTrustStore.Add(caCert);
        }
        chain.ChainPolicy.VerificationTime = now.UtcDateTime;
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

        if (chain.ChainElements.Count > 0)
        {
            var root = chain.ChainElements[^1].Certificate;
            issuerCaFingerprint = ComputeSha256Fingerprint(root);
        }

        return true;
    }

    public static string ComputeSha256Fingerprint(X509Certificate2 certificate) =>
        Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));

    public void Dispose()
    {
        lock (_pkiLock)
        {
            _serverCertificate.Dispose();
            _activeCaCertificate.Dispose();
            _nextCaCertificate?.Dispose();
            _nextCaCertificate = null;
            _previousCaCertificate?.Dispose();
            _previousCaCertificate = null;

            foreach (var (retired, _) in _retiredCertificates)
            {
                retired.Dispose();
            }
            _retiredCertificates.Clear();
        }
    }

    private void RetireCertificateLocked(X509Certificate2 cert)
    {
        var now = _options.TimeProvider.GetUtcNow();
        _retiredCertificates.Add((cert, now));

        // Dispose certificates retired well past any in-flight TLS handshake timeout so long-lived
        // processes do not accumulate retired certs across repeated rotations or SAN updates.
        for (var i = _retiredCertificates.Count - 1; i >= 0; i--)
        {
            if (now - _retiredCertificates[i].RetiredAt >= RetiredCertificateGracePeriod)
            {
                _retiredCertificates[i].Cert.Dispose();
                _retiredCertificates.RemoveAt(i);
            }
        }
    }

    private AgentCaRotationPhase GetRotationPhaseLocked()
    {
        if (_nextCaCertificate is not null)
        {
            return AgentCaRotationPhase.Staged;
        }

        if (_previousCaCertificate is not null)
        {
            return AgentCaRotationPhase.Transitioning;
        }

        return AgentCaRotationPhase.Steady;
    }

    private X509Certificate2[] GetTrustedCaCertificatesLocked()
    {
        if (_nextCaCertificate is not null)
        {
            return [_activeCaCertificate, _nextCaCertificate];
        }

        if (_previousCaCertificate is not null)
        {
            return [_activeCaCertificate, _previousCaCertificate];
        }

        return [_activeCaCertificate];
    }

    private IReadOnlyList<string> GetTrustedCaFingerprintsLocked() =>
        GetTrustedCaCertificatesLocked()
            .Select(ComputeSha256Fingerprint)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private string BuildTrustBundlePemLocked()
    {
        var sb = new StringBuilder();
        foreach (var cert in GetTrustedCaCertificatesLocked())
        {
            sb.Append(cert.ExportCertificatePem().TrimEnd());
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private bool IsServerCertificateDueForRenewalLocked()
    {
        var now = _options.TimeProvider.GetUtcNow();
        if (!ChainsToCa(_serverCertificate, _activeCaCertificate, now))
        {
            return true;
        }

        var caNotAfter = _activeCaCertificate.NotAfter.ToUniversalTime();
        var serverNotAfter = _serverCertificate.NotAfter.ToUniversalTime();
        // If the server cert is already capped at the issuer CA's expiry, renewing under the same CA
        // cannot extend its lifetime until the CA itself rotates.
        if (serverNotAfter >= caNotAfter.AddSeconds(-1) &&
            caNotAfter <= now.Add(_options.ServerCertificateRenewalWindow))
        {
            return false;
        }

        return serverNotAfter <= now.Add(_options.ServerCertificateRenewalWindow);
    }

    private void RotateServerCertificateLocked(X509Certificate2 signingCa, IEnumerable<string> sans)
    {
        // Build & validate cert + SslStreamCertificateContext in memory before persisting to disk.
        var prepared = PrepareServerCertificate(signingCa, sans, _options);
        try
        {
            PersistPreparedServerCertificate(_pkiDirectory, prepared);
        }
        catch
        {
            prepared.Certificate.Dispose();
            throw;
        }

        RetireCertificateLocked(_serverCertificate);
        _serverCertificate = prepared.Certificate;
        _serverCertificateContext = prepared.Context;
    }

    private static (DateTimeOffset NotBefore, DateTimeOffset NotAfter) ComputeBoundedLeafValidity(
        X509Certificate2 issuerCa,
        DateTimeOffset now,
        TimeSpan requestedLifetime)
    {
        var issuerNotBefore = issuerCa.NotBefore.ToUniversalTime();
        var issuerNotAfter = issuerCa.NotAfter.ToUniversalTime();
        if (issuerNotAfter <= now)
        {
            throw new InvalidOperationException(
                "Active root CA has expired and cannot issue new certificates. Rotate the root CA.");
        }

        var notBefore = now.AddMinutes(-5);
        if (notBefore < issuerNotBefore)
        {
            notBefore = issuerNotBefore;
        }
        if (notBefore >= issuerNotAfter)
        {
            notBefore = now;
        }

        var requestedNotAfter = now.Add(requestedLifetime);
        var notAfter = requestedNotAfter <= issuerNotAfter ? requestedNotAfter : issuerNotAfter;
        if (notAfter <= notBefore)
        {
            throw new InvalidOperationException(
                "Active root CA has insufficient remaining validity to issue a certificate. Rotate the root CA.");
        }

        return (notBefore, notAfter);
    }

    private static SslStreamCertificateContext CreateServerContext(X509Certificate2 serverCert, X509Certificate2 caCert) =>
        SslStreamCertificateContext.Create(
            serverCert,
            new X509Certificate2Collection { caCert },
            offline: true);

    private static bool IsBuiltInSan(string normalized) =>
        normalized is "localhost" or "unhost" or "127.0.0.1" or "::1";

    private static void RecoverInterruptedRotation(string pkiDirectory)
    {
        var activeCertPath = Path.Combine(pkiDirectory, ActiveCaCertFileName);
        var activeKeyPath = Path.Combine(pkiDirectory, ActiveCaKeyFileName);
        var nextCertPath = Path.Combine(pkiDirectory, NextCaCertFileName);
        var nextKeyPath = Path.Combine(pkiDirectory, NextCaKeyFileName);
        var prevCertPath = Path.Combine(pkiDirectory, PreviousCaCertFileName);

        var hasNextCert = File.Exists(nextCertPath);
        var hasNextKey = File.Exists(nextKeyPath);
        var hasPrevCert = File.Exists(prevCertPath);

        if (hasPrevCert && hasNextCert && hasNextKey)
        {
            // PromoteNextCa crashed after writing ca-prev.crt and before removing ca-next.*; finish promotion cleanly.
            var nextCertPem = File.ReadAllText(nextCertPath);
            var nextKeyPem = File.ReadAllText(nextKeyPath);
            WriteAtomicFile(activeCertPath, nextCertPem, isSecret: false);
            WriteAtomicFile(activeKeyPath, nextKeyPem, isSecret: true);
            DeleteIfExists(nextKeyPath);
            DeleteIfExists(nextCertPath);
            return;
        }

        if (hasNextCert ^ hasNextKey)
        {
            // StageNextCa crashed between writing ca-next.key and ca-next.crt; discard the incomplete pair.
            DeleteIfExists(nextKeyPath);
            DeleteIfExists(nextCertPath);
        }
    }

    private static X509Certificate2 LoadOrCreateCa(string pkiDirectory, AgentPkiOptions options)
    {
        var certPath = Path.Combine(pkiDirectory, ActiveCaCertFileName);
        var keyPath = Path.Combine(pkiDirectory, ActiveCaKeyFileName);

        if (File.Exists(certPath) && File.Exists(keyPath))
        {
            return LoadPemWithKey(certPath, keyPath);
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cert = CreateSelfSignedCaCertificate(key, options);

        WriteAtomicFile(keyPath, key.ExportPkcs8PrivateKeyPem(), isSecret: true);
        WriteAtomicFile(certPath, cert.ExportCertificatePem(), isSecret: false);

        return LoadPemWithKey(certPath, keyPath);
    }

    private static X509Certificate2? TryLoadStagedNextCa(string pkiDirectory)
    {
        var nextCertPath = Path.Combine(pkiDirectory, NextCaCertFileName);
        var nextKeyPath = Path.Combine(pkiDirectory, NextCaKeyFileName);
        if (!File.Exists(nextCertPath) || !File.Exists(nextKeyPath))
        {
            return null;
        }

        return LoadPemWithKey(nextCertPath, nextKeyPath);
    }

    private static X509Certificate2? TryLoadPreviousCa(string pkiDirectory)
    {
        var prevCertPath = Path.Combine(pkiDirectory, PreviousCaCertFileName);
        if (!File.Exists(prevCertPath))
        {
            return null;
        }

        return X509CertificateLoader.LoadCertificateFromFile(prevCertPath);
    }

    private static X509Certificate2 CreateSelfSignedCaCertificate(ECDsa key, AgentPkiOptions options)
    {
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

        var now = options.TimeProvider.GetUtcNow();
        return request.CreateSelfSigned(now.AddMinutes(-5), now.Add(options.CaCertificateLifetime));
    }

    private static HashSet<string> LoadPersistedSans(string pkiDirectory)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var sanFilePath = Path.Combine(pkiDirectory, ServerSansFileName);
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
        IEnumerable<string> extraHostnames,
        AgentPkiOptions options)
    {
        var bundlePath = Path.Combine(pkiDirectory, ServerBundleFileName);
        var sanFilePath = Path.Combine(pkiDirectory, ServerSansFileName);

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
                var now = options.TimeProvider.GetUtcNow();
                var caNotAfter = caCert.NotAfter.ToUniversalTime();
                var alreadyCappedAtCaExpiry = existing.NotAfter.ToUniversalTime() >= caNotAfter.AddSeconds(-1) &&
                                              caNotAfter > now;
                if (existing.HasPrivateKey &&
                    (existing.NotAfter.ToUniversalTime() > now.Add(options.ServerCertificateRenewalWindow) || alreadyCappedAtCaExpiry) &&
                    string.Equals(existingSans, sanSignature, StringComparison.Ordinal) &&
                    ChainsToCa(existing, caCert, now))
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

        var prepared = PrepareServerCertificate(caCert, normalizedSans, options);
        try
        {
            PersistPreparedServerCertificate(pkiDirectory, prepared);
            return prepared.Certificate;
        }
        catch
        {
            prepared.Certificate.Dispose();
            throw;
        }
    }

    private static bool ChainsToCa(X509Certificate2 leaf, X509Certificate2 caCert, DateTimeOffset now)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(caCert);
        chain.ChainPolicy.VerificationTime = now.UtcDateTime;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        return chain.Build(leaf);
    }

    private sealed record PreparedServerCertificate(
        X509Certificate2 Certificate,
        SslStreamCertificateContext Context,
        string BundlePem,
        string SanSignature);

    private static PreparedServerCertificate PrepareServerCertificate(
        X509Certificate2 caCert,
        IEnumerable<string> extraHostnames,
        AgentPkiOptions options)
    {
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

        var (notBefore, notAfter) = ComputeBoundedLeafValidity(
            caCert,
            options.TimeProvider.GetUtcNow(),
            options.ServerCertificateLifetime);
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;

        using var signed = request.Create(caCert, notBefore, notAfter, serial);
        var bundlePem = signed.ExportCertificatePem().TrimEnd() + "\n" + key.ExportPkcs8PrivateKeyPem().TrimEnd() + "\n";

        var loaded = LoadPemBundleFromText(bundlePem);
        try
        {
            var context = CreateServerContext(loaded, caCert);
            return new PreparedServerCertificate(loaded, context, bundlePem, sanSignature);
        }
        catch
        {
            loaded.Dispose();
            throw;
        }
    }

    private static void PersistPreparedServerCertificate(
        string pkiDirectory,
        PreparedServerCertificate prepared)
    {
        var bundlePath = Path.Combine(pkiDirectory, ServerBundleFileName);
        var sanFilePath = Path.Combine(pkiDirectory, ServerSansFileName);
        WriteAtomicFile(bundlePath, prepared.BundlePem, isSecret: true);
        WriteAtomicFile(sanFilePath, prepared.SanSignature, isSecret: false);
    }

    private static X509Certificate2 LoadPemBundle(string bundlePath) =>
        LoadPemBundleFromText(File.ReadAllText(bundlePath));

    private static X509Certificate2 LoadPemBundleFromText(string bundlePem)
    {
        if (OperatingSystem.IsWindows())
        {
            using var pemCert = X509Certificate2.CreateFromPem(bundlePem, bundlePem);
            var pfx = pemCert.Export(X509ContentType.Pkcs12);
            return X509CertificateLoader.LoadPkcs12(pfx, password: null, X509KeyStorageFlags.UserKeySet);
        }

        return X509Certificate2.CreateFromPem(bundlePem, bundlePem);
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

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static void WriteAtomicFile(string path, string content, bool isSecret)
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
}

public sealed record SignedAgentCertificate(
    string CertificatePem,
    string SerialNumber,
    DateTimeOffset ExpiresAt,
    string IssuerCaFingerprintSha256);
