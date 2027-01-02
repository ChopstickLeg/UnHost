namespace Unhost.Application.Models.Database;

public class ApplicationGitSource
{
    public required string SwarmId { get; init; }
    public required string ApplicationName { get; init; }
    public required string RepositoryUrl { get; set; }
    public required string DefaultRef { get; set; }
    public required string DockerfilePath { get; set; }
    public required string BuildContext { get; set; }
    public required string TargetRepository { get; set; }
    public bool UseInternalRegistry { get; set; }
    public string? RegistryCredentialId { get; set; }
    public string? GitUsername { get; set; }
    public string? EncryptedGitSecret { get; set; }
    public string? GitHubAppId { get; set; }
    public long? GitHubInstallationId { get; set; }
    public long? GitHubRepositoryId { get; set; }
    public string? GitHubRepositoryFullName { get; set; }
    public bool AutoDeployEnabled { get; set; }
    public string? AutoDeployBranch { get; set; }
    public string? PendingWebhookPushJson { get; set; }
    public long? LastAcceptedWebhookSequence { get; set; }
    public long CreatedAt { get; init; }
    public long UpdatedAt { get; set; }
}
