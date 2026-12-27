using Unhost.Application.Models.Database;

namespace Unhost.Application;

public interface ISwarmApplicationStore
{
    Task<SwarmApplication?> FindAsync(string swarmId, string name, CancellationToken cancellationToken);
    Task<SwarmApplication?> FindByServiceIdAsync(
        string swarmId, string serviceId, CancellationToken cancellationToken);
    Task<SwarmApplication?> FindByIntentIdAsync(
        string swarmId, string intentId, CancellationToken cancellationToken);
    Task<SwarmApplication[]> ListAsync(string swarmId, CancellationToken cancellationToken);
    Task<bool> HasPendingAsync(CancellationToken cancellationToken);
    Task<SwarmApplication[]> PendingAsync(string swarmId, CancellationToken cancellationToken);
    void Add(SwarmApplication application);
    void Remove(SwarmApplication application);
    Task<SwarmApplication?> ReloadAsync(SwarmApplication application, CancellationToken cancellationToken);
    Task SaveAsync(CancellationToken cancellationToken);
    Task<ulong> MaxRestartForceUpdateAsync(
        string swarmId, string serviceId, CancellationToken cancellationToken);
    Task<SwarmRestart?> FindRestartAsync(
        string swarmId, string serviceId, string key, CancellationToken cancellationToken);
    Task FinishRemovalAsync(SwarmApplication application, CancellationToken cancellationToken);
    void Add(SwarmRestart restart);
    void Remove(SwarmRestart restart);
}
