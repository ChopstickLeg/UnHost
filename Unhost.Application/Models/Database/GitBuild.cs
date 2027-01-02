namespace Unhost.Application.Models.Database;

public class GitBuild
{
    public required string Id { get; init; }
    public required string SwarmId { get; init; }
    public required string ApplicationName { get; init; }
    public string? ClusterId { get; init; }
    public required string RepositoryUrl { get; init; }
    public required string RequestedRef { get; init; }
    public string? DisplayGitRef { get; init; }
    public string? ResolvedCommit { get; set; }
    public required string DockerfilePath { get; init; }
    public required string BuildContext { get; init; }
    public required string TargetRepository { get; init; }
    public string? RegistryCredentialId { get; init; }
    public string? RegistryCredentialName { get; init; }
    public string Trigger { get; init; } = "git_deploy";
    public string? WebhookDeliveryId { get; init; }
    public string? TriggerSummary { get; init; }
    public required string Status { get; set; }
    public required string CurrentStage { get; set; }
    public string? FailedStage { get; set; }
    public string? ImageDigest { get; set; }
    public string? ImageReference { get; set; }
    public string? ServiceId { get; set; }
    public string? ErrorMessage { get; set; }
    public required string LogText { get; set; }
    public bool LogTruncated { get; set; }
    public long CreatedAt { get; init; }
    public long? StartedAt { get; set; }
    public long? FinishedAt { get; set; }
}
