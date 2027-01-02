using Unhost.Application;
using Microsoft.EntityFrameworkCore;

namespace Unhost.Database;

public sealed class LocalSwarmStore(UnhostDbContext context) : ILocalSwarmStore
{
    public Task<bool> AnyLocalAsync(CancellationToken cancellationToken)
    {
        var database = context;
        var cancellation = cancellationToken;
        return database.LocalSwarms.AnyAsync(swarm => !swarm.IsRemote, cancellation);
    }

    public Task<bool> ContainsAsync(string id, CancellationToken cancellationToken, bool? isRemote = false)
    {
        var database = context;
        var swarmId = id;
        var cancellation = cancellationToken;
        return isRemote is { } remoteFlag
            ? database.LocalSwarms.AnyAsync(swarm => swarm.Id == swarmId && swarm.IsRemote == remoteFlag, cancellation)
            : database.LocalSwarms.AnyAsync(swarm => swarm.Id == swarmId, cancellation);
    }

    public async Task<bool> RegisterAsync(string id, CancellationToken cancellationToken)
    {
        await context.Database.ExecuteSqlAsync(
            $"INSERT INTO LocalSwarms (Id, IsRemote) VALUES ({id}, 0) ON CONFLICT (Id) DO NOTHING", cancellationToken);
        return await ContainsAsync(id, cancellationToken, isRemote: false);
    }

    public Task RemoveUnreferencedLocalAsync(string id, CancellationToken cancellationToken) =>
        context.Database.ExecuteSqlAsync(
            $"DELETE FROM LocalSwarms WHERE Id = {id} AND IsRemote = 0 AND NOT EXISTS (SELECT 1 FROM SwarmApplications WHERE SwarmId = {id})",
            cancellationToken);
}
