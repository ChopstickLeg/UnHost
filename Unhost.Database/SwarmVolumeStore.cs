using Microsoft.EntityFrameworkCore;
using Unhost.Application;
using Unhost.Application.Models.Database;

namespace Unhost.Database;

public sealed class SwarmVolumeStore(UnhostDbContext context) : ISwarmVolumeStore
{
    public Task<SwarmVolume?> FindAsync(string swarmId, string name, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var volumeName = name;
        var cancellation = cancellationToken;
        return database.SwarmVolumes.SingleOrDefaultAsync(
            volume => volume.SwarmId == cluster && volume.Name == volumeName,
            cancellation);
    }

    public Task<SwarmVolume[]> ListAsync(string swarmId, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var cancellation = cancellationToken;
        return database.SwarmVolumes
            .AsNoTracking()
            .Where(volume => volume.SwarmId == cluster)
            .OrderBy(volume => volume.Name)
            .ToArrayAsync(cancellation);
    }

    public void Add(SwarmVolume volume) => context.Add(volume);

    public void Remove(SwarmVolume volume) => context.Remove(volume);

    public Task SaveAsync(CancellationToken cancellationToken) => context.SaveChangesAsync(cancellationToken);
}
