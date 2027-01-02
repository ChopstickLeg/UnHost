using Unhost.Application.Models.Database;

namespace Unhost.Application;

public interface IGitHubSecretProtector
{
    string Protect(string plaintext, string appConnectionId, string purpose);
    string Unprotect(string ciphertext, string appConnectionId, string purpose);
}

public interface IGitHubStore
{
    Task<GitHubAppConnection[]> ListAppsAsync(CancellationToken cancellationToken);
    Task<GitHubAppConnection?> FindAppAsync(string id, CancellationToken cancellationToken);
    Task<GitHubAppConnection?> FindAppByGitHubIdAsync(long gitHubAppId, CancellationToken cancellationToken);
    Task<int> CountLinkedApplicationsAsync(string appConnectionId, CancellationToken cancellationToken);
    Task<Dictionary<string, int>> CountLinkedApplicationsByAppAsync(CancellationToken cancellationToken);
    void AddApp(GitHubAppConnection connection);
    void RemoveApp(GitHubAppConnection connection);

    Task<GitHubAppInstallation[]> ListInstallationsAsync(string appConnectionId, CancellationToken cancellationToken);
    Task<GitHubAppInstallation[]> ListAllInstallationsAsync(CancellationToken cancellationToken);
    Task<GitHubAppInstallation?> FindInstallationAsync(string appConnectionId, long installationId, CancellationToken cancellationToken);
    Task ReplaceInstallationsAsync(string appConnectionId, GitHubAppInstallation[] installations, CancellationToken cancellationToken);

    void AddManifestSession(GitHubManifestSession session);
    Task<GitHubManifestSession?> FindManifestSessionAsync(string state, CancellationToken cancellationToken);
    void RemoveManifestSession(GitHubManifestSession session);
    Task PruneExpiredManifestSessionsAsync(long nowMs, CancellationToken cancellationToken);

    Task<GitHubWebhookDelivery?> TryRecordOrReclaimDeliveryAsync(
        GitHubWebhookDelivery delivery,
        long staleProcessingCutoffMs,
        CancellationToken cancellationToken);
    Task<int> MarkStaleProcessingDeliveriesInterruptedAsync(
        long staleProcessingCutoffMs,
        CancellationToken cancellationToken);
    Task MarkDeliveryInterruptedAsync(
        string deliveryRowId,
        string detail,
        CancellationToken cancellationToken);
    Task<GitHubWebhookDelivery?> FindDeliveryAsync(string id, CancellationToken cancellationToken);
    Task<GitHubWebhookDelivery[]> ListDeliveriesAsync(string appConnectionId, int limit, CancellationToken cancellationToken);
    Task<bool> HasDeliveryDispatchAsync(
        string appConnectionId,
        string deliveryId,
        string swarmId,
        string applicationName,
        CancellationToken cancellationToken);
    void AddDeliveryDispatch(GitHubWebhookDeliveryDispatch dispatch);

    Task<ApplicationGitSource[]> FindAutoDeploySourcesAsync(
        string appConnectionId,
        long repositoryId,
        string repositoryFullName,
        string branchName,
        CancellationToken cancellationToken);
    Task<ApplicationGitSource[]> ListSourcesWithWebhookStateAsync(CancellationToken cancellationToken);

    Task<string?> FindActiveClusterIdForSwarmAsync(string swarmId, CancellationToken cancellationToken);

    Task SaveAsync(CancellationToken cancellationToken);
}
