using Unhost.GitHub.Models;

namespace Unhost.GitHub;

public interface IGitHubClient
{
    string WebBaseUrl { get; }

    Task<GitHubAppManifestConversionResponse> ConvertAppManifestAsync(
        string code,
        CancellationToken cancellationToken);

    Task<GitHubAppInfo> GetAppAsync(
        long appId,
        string privateKeyPem,
        CancellationToken cancellationToken);

    Task<GitHubInstallation[]> ListAppInstallationsAsync(
        long appId,
        string privateKeyPem,
        CancellationToken cancellationToken);

    Task<GitHubInstallationAccessTokenResponse> CreateInstallationAccessTokenAsync(
        long appId,
        string privateKeyPem,
        long installationId,
        long[]? repositoryIds,
        CancellationToken cancellationToken);

    Task<GitHubRepository[]> ListInstallationRepositoriesAsync(
        string installationToken,
        CancellationToken cancellationToken);

    Task<GitHubBranch[]> ListRepositoryBranchesAsync(
        string installationToken,
        string owner,
        string repo,
        CancellationToken cancellationToken);

    Task<GitHubDockerfileDiscoveryResult> ListRepositoryDockerfilesAsync(
        string installationToken,
        string owner,
        string repo,
        string gitRef,
        CancellationToken cancellationToken);
}
