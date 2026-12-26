namespace Unhost.Application.Models.Database;

public class ApplicationDeployment
{
    public required string Id { get; init; }
    public required string SwarmId { get; init; }
    public required string ApplicationName { get; init; }
    public required string IntentId { get; init; }
    public string? ServiceId { get; set; }
    public string? ClusterId { get; init; }
    public int ConfigVersion { get; init; }
    public required string Trigger { get; init; }
    public string? Image { get; set; }
    public string? ImageDigest { get; set; }
    public string? GitCommit { get; set; }
    public string? GitRef { get; set; }
    public string? GitBuildId { get; set; }
    public string? RegistryCredentialId { get; set; }
    public string? SourceDeploymentId { get; init; }
    public int? SourceConfigVersion { get; init; }
    public required string SpecSnapshotJson { get; set; }
    public long DesiredReplicas { get; set; }
    public long? PreviousServiceVersion { get; set; }
    public long? BaselineUpdateStartedAt { get; set; }
    public required string Status { get; set; }
    public string? FailureReason { get; set; }
    public required string RecoveryStatus { get; set; }
    public string? RecoveryTargetDeploymentId { get; set; }
    public int? RecoveryTargetConfigVersion { get; set; }
    public string? RecoveryMessage { get; set; }
    public long? RecoveryServiceVersion { get; set; }
    public long? RecoveryBaselineUpdateStartedAt { get; set; }
    public long? RecoveryStartedAt { get; set; }
    public string? Notes { get; set; }
    public long CreatedAt { get; init; }
    public long? FinishedAt { get; set; }
    public long? RecoveredAt { get; set; }
}
