using Unhost.Application.Models.Database;

namespace Unhost.Application;

public interface ISwarmVolumeStore
{
    Task<SwarmVolume?> FindAsync(string swarmId, string name, CancellationToken cancellationToken);
    Task<SwarmVolume[]> ListAsync(string swarmId, CancellationToken cancellationToken);
    void Add(SwarmVolume volume);
    void Remove(SwarmVolume volume);
    Task SaveAsync(CancellationToken cancellationToken);
}
