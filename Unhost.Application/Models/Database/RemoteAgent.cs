namespace Unhost.Application.Models.Database;

// Timestamps use Unix milliseconds, matching the atomic enrollment and revocation SQL.
public class RemoteAgent
{
    public string ClusterId { get; set; } = string.Empty;
    public string? SwarmId { get; set; }
    public string? Label { get; set; }
    public string Hostname { get; set; } = string.Empty;
    public string AgentVersion { get; set; } = string.Empty;
    public string ImageDigest { get; set; } = string.Empty;
    public string CertificateSerial { get; set; } = string.Empty;
    public long CertificateExpiresAt { get; set; }
    public string? CertificateIssuerFingerprint { get; set; }
    public string? PendingCertificateSerial { get; set; }
    public long? PendingCertificateExpiresAt { get; set; }
    public string? PendingCertificateIssuerFingerprint { get; set; }
    public string? TrustedCaFingerprints { get; set; }
    public long EnrolledAt { get; set; }
    public long? RevokedAt { get; set; }
}
