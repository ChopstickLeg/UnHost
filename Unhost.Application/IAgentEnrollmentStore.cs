using Unhost.Application.Models.Database;

namespace Unhost.Application;

public interface IAgentEnrollmentStore
{
    Task<IssuedJoinToken> CreateTokenAsync(string? label = null, TimeSpan? ttl = null, CancellationToken cancellationToken = default);
    Task<TokenConsumptionResult> TryConsumeTokenAsync(string? rawToken, CancellationToken cancellationToken = default);
    Task RecordEnrollmentAsync(
        string clusterId,
        string hostname,
        string agentVersion,
        string certificateSerial,
        DateTimeOffset certificateExpiresAt,
        string? label = null,
        CancellationToken cancellationToken = default,
        string? certificateIssuerFingerprint = null,
        IEnumerable<string>? trustedCaFingerprints = null);
    Task<bool> RenewCertificateAsync(
        string clusterId,
        string currentSerial,
        string newSerial,
        DateTimeOffset newExpiresAt,
        CancellationToken cancellationToken = default,
        string? newIssuerFingerprint = null);
    Task<bool> ActivateCertificateAsync(
        string clusterId,
        string certificateSerial,
        CancellationToken cancellationToken = default,
        string? certificateIssuerFingerprint = null);
    Task UpdateTrustedCaFingerprintsAsync(
        string clusterId,
        IEnumerable<string> trustedCaFingerprints,
        CancellationToken cancellationToken = default);
    Task ClearTrustedCaFingerprintsAsync(
        string clusterId,
        CancellationToken cancellationToken = default);
    Task UpdateMetadataAsync(
        string clusterId,
        string hostname,
        string agentVersion,
        string imageDigest,
        string? swarmId = null,
        CancellationToken cancellationToken = default);
    Task<bool> ClaimSwarmAsync(string clusterId, string swarmId, CancellationToken cancellationToken = default, bool allowLocalHandover = false);
    Task<bool> OwnsSwarmAsync(string clusterId, string swarmId, CancellationToken cancellationToken = default);
    Task<bool> IsSwarmOwnedByRemoteAsync(string swarmId, CancellationToken cancellationToken = default);
    Task<bool> RevokeClusterAsync(string clusterId, CancellationToken cancellationToken = default);
    Task<bool> DeleteRevokedAsync(string clusterId, CancellationToken cancellationToken = default);
    Task<bool> IsActiveCertificateAsync(string clusterId, string certificateSerial, CancellationToken cancellationToken = default);
    Task<bool> IsRevokedAsync(string clusterId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RemoteAgent>> ListEnrolledAsync(CancellationToken cancellationToken = default);
}

public sealed record IssuedJoinToken(
    string Token,
    string ClusterId,
    DateTimeOffset ExpiresAt);

public sealed record TokenConsumptionResult(
    bool Succeeded,
    string ClusterId,
    string? Label,
    string FailureReason);
