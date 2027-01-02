namespace Unhost.Application.Models.Database;

public class GitHubAppInstallation
{
    public required long InstallationId { get; init; }
    public required string GitHubAppConnectionId { get; init; }
    public required string AccountLogin { get; set; }
    public required string AccountType { get; set; }
    public required string RepositorySelection { get; set; }
    public string? HtmlUrl { get; set; }
    public long? SuspendedAt { get; set; }
    public long SyncedAt { get; set; }
}
