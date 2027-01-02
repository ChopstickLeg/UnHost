using Unhost.Application.Models.Database;

namespace Unhost.Application;

public interface IApplicationDeploymentStore
{
    Task<ApplicationDeployment?> FindAsync(string id, CancellationToken cancellationToken);
    Task<ApplicationDeployment?> FindForApplicationAsync(
        string swarmId, string applicationName, string deploymentId, CancellationToken cancellationToken);
    Task<ApplicationDeployment[]> ListAsync(
        string swarmId, string applicationName, int limit, CancellationToken cancellationToken);
    Task<ApplicationDeployment?> FindLatestAsync(
        string swarmId, string applicationName, CancellationToken cancellationToken);
    Task<ApplicationDeployment?> FindLastWorkingAsync(
        string swarmId, string applicationName, string? intentId, int? beforeConfigVersion, CancellationToken cancellationToken);
    Task<int> MaxConfigVersionAsync(
        string swarmId, string applicationName, CancellationToken cancellationToken);
    Task<bool> HasRealSnapshotAsync(
        string swarmId, string applicationName, CancellationToken cancellationToken);
    Task<bool> HasActiveAsync(CancellationToken cancellationToken);
    Task<bool> HasActiveForApplicationAsync(
        string swarmId, string applicationName, CancellationToken cancellationToken);
    Task<ApplicationDeployment?> FindLatestForIntentAsync(
        string swarmId, string applicationName, string intentId, CancellationToken cancellationToken);
    Task<string?[]> ListActiveClusterIdsAsync(CancellationToken cancellationToken);
    Task<ApplicationDeployment[]> ListActiveForSwarmAsync(
        string swarmId, CancellationToken cancellationToken);
    Task<ApplicationDeployment[]> ListActiveForApplicationAsync(
        string swarmId, string applicationName, CancellationToken cancellationToken);
    void Add(ApplicationDeployment deployment);
    void Remove(ApplicationDeployment deployment);
    Task SaveAsync(CancellationToken cancellationToken);
}
