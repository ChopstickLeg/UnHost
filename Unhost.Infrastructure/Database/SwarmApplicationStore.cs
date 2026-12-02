using Microsoft.EntityFrameworkCore;

namespace Unhost.Infrastructure.Database;

public sealed class SwarmApplicationStore(UnhostDbContext context)
{
    public Task<SwarmApplication?> FindAsync(string swarmId, string name, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var applicationName = name;
        var cancellation = cancellationToken;
        return database.Set<SwarmApplication>().SingleOrDefaultAsync(
            application => application.SwarmId == cluster && application.Name == applicationName, cancellation);
    }

    public Task<SwarmApplication?> FindByServiceIdAsync(
        string swarmId, string serviceId, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var id = serviceId;
        var cancellation = cancellationToken;
        return database.Set<SwarmApplication>().SingleOrDefaultAsync(
            application => application.SwarmId == cluster && application.ServiceId == id, cancellation);
    }

    public Task<SwarmApplication?> FindByIntentIdAsync(
        string swarmId, string intentId, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var id = intentId;
        var cancellation = cancellationToken;
        return database.Set<SwarmApplication>().SingleOrDefaultAsync(
            application => application.SwarmId == cluster && application.IntentId == id, cancellation);
    }

    public Task<SwarmApplication[]> ListAsync(string swarmId, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var cancellation = cancellationToken;
        return database.Set<SwarmApplication>().Where(application => application.SwarmId == cluster)
            .ToArrayAsync(cancellation);
    }

    public Task<bool> HasPendingAsync(CancellationToken cancellationToken)
    {
        var database = context;
        var cancellation = cancellationToken;
        return database.Set<SwarmApplication>()
            .AnyAsync(application => application.ServiceId == null || application.Removing, cancellation);
    }

    public Task<SwarmApplication[]> PendingAsync(string swarmId, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var cancellation = cancellationToken;
        return database.Set<SwarmApplication>().Where(application =>
            application.SwarmId == cluster && (application.ServiceId == null || application.Removing))
            .ToArrayAsync(cancellation);
    }

    public void Add(SwarmApplication application) => context.Add(application);

    public void Remove(SwarmApplication application) => context.Remove(application);

    public Task SaveAsync(CancellationToken cancellationToken) => context.SaveChangesAsync(cancellationToken);

    public async Task<ulong> MaxRestartForceUpdateAsync(
        string swarmId, string serviceId, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var id = serviceId;
        var cancellation = cancellationToken;
        var restarts = await database.Set<SwarmRestart>()
            .Where(restart => restart.SwarmId == cluster && restart.ServiceId == id)
            .ToArrayAsync(cancellation);
        ulong max = 0;
        foreach (var restart in restarts)
        {
            if (restart.ForceUpdate > max) max = restart.ForceUpdate;
        }
        return max;
    }

    public Task<SwarmRestart?> FindRestartAsync(
        string swarmId, string serviceId, string key, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var id = serviceId;
        var requestKey = key;
        var cancellation = cancellationToken;
        return database.Set<SwarmRestart>().SingleOrDefaultAsync(
            restart => restart.SwarmId == cluster && restart.ServiceId == id && restart.RequestKey == requestKey,
            cancellation);
    }

    public async Task FinishRemovalAsync(SwarmApplication application, CancellationToken cancellationToken)
    {
        if (application.ServiceId is { } id)
        {
            var database = context;
            var cluster = application.SwarmId;
            var cancellation = cancellationToken;
            var restarts = await database.Set<SwarmRestart>()
                .Where(restart => restart.SwarmId == cluster && restart.ServiceId == id)
                .ToArrayAsync(cancellation);
            context.RemoveRange(restarts);
        }

        Remove(application);
        await SaveAsync(cancellationToken);
    }

    public void Add(SwarmRestart restart) => context.Add(restart);
}

// EF 11 precompiled materializers cast entity instances to an internal interface.
public class SwarmApplication
{
    public required string SwarmId { get; init; }
    public required string Name { get; init; }
    public required string IntentId { get; init; }
    public required string RequestHash { get; init; }
    public required string PinnedSpec { get; init; }
    public string? ServiceId { get; set; }
    public bool Removing { get; set; }
}

public class SwarmRestart
{
    public required string SwarmId { get; init; }
    public required string ServiceId { get; init; }
    public required string RequestKey { get; init; }
    public ulong ForceUpdate { get; init; }
}
