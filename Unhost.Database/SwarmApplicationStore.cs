using Unhost.Application;
using Microsoft.EntityFrameworkCore;
using Unhost.Application.Models.Database;

namespace Unhost.Database;

public sealed class SwarmApplicationStore(UnhostDbContext context) : ISwarmApplicationStore
{
    public Task<SwarmApplication?> FindAsync(string swarmId, string name, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var applicationName = name;
        var cancellation = cancellationToken;
        return database.SwarmApplications.SingleOrDefaultAsync(
            application => application.SwarmId == cluster && application.Name == applicationName, cancellation);
    }

    public Task<SwarmApplication?> FindReadOnlyAsync(string swarmId, string name, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var applicationName = name;
        var cancellation = cancellationToken;
        return database.SwarmApplications
            .AsNoTracking()
            .SingleOrDefaultAsync(
                application => application.SwarmId == cluster && application.Name == applicationName, cancellation);
    }

    public Task<SwarmApplication?> FindByServiceIdAsync(
        string swarmId, string serviceId, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var id = serviceId;
        var cancellation = cancellationToken;
        return database.SwarmApplications.SingleOrDefaultAsync(
            application => application.SwarmId == cluster && application.ServiceId == id, cancellation);
    }

    public Task<SwarmApplication?> FindByServiceIdReadOnlyAsync(
        string swarmId, string serviceId, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var id = serviceId;
        var cancellation = cancellationToken;
        return database.SwarmApplications
            .AsNoTracking()
            .SingleOrDefaultAsync(
                application => application.SwarmId == cluster && application.ServiceId == id, cancellation);
    }

    public Task<SwarmApplication?> FindByIntentIdAsync(
        string swarmId, string intentId, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var id = intentId;
        var cancellation = cancellationToken;
        return database.SwarmApplications.SingleOrDefaultAsync(
            application => application.SwarmId == cluster && application.IntentId == id, cancellation);
    }

    public Task<SwarmApplication?> FindByIntentIdReadOnlyAsync(
        string swarmId, string intentId, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var id = intentId;
        var cancellation = cancellationToken;
        return database.SwarmApplications
            .AsNoTracking()
            .SingleOrDefaultAsync(
                application => application.SwarmId == cluster && application.IntentId == id, cancellation);
    }

    public Task<SwarmApplication[]> ListAsync(string swarmId, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var cancellation = cancellationToken;
        return database.SwarmApplications.Where(application => application.SwarmId == cluster)
            .ToArrayAsync(cancellation);
    }

    public Task<SwarmApplication[]> ListReadOnlyAsync(string swarmId, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var cancellation = cancellationToken;
        return database.SwarmApplications
            .AsNoTracking()
            .Where(application => application.SwarmId == cluster)
            .ToArrayAsync(cancellation);
    }

    public Task<bool> HasPendingAsync(CancellationToken cancellationToken)
    {
        var database = context;
        var cancellation = cancellationToken;
        return database.SwarmApplications
            .AnyAsync(application =>
                application.ServiceId == null ||
                application.Removing ||
                application.PreviousRegistryCredentialId != null ||
                application.PendingRegistryCredentialId != null ||
                application.PendingUpdateVersion != null ||
                application.SecretHoldExpiresAt != null, cancellation);
    }

    public Task<SwarmApplication[]> PendingAsync(string swarmId, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var cancellation = cancellationToken;
        return database.SwarmApplications.Where(application =>
            application.SwarmId == cluster &&
            (application.ServiceId == null ||
             application.Removing ||
             application.PreviousRegistryCredentialId != null ||
             application.PendingRegistryCredentialId != null ||
             application.PendingUpdateVersion != null ||
             application.SecretHoldExpiresAt != null))
            .ToArrayAsync(cancellation);
    }

    public void Add(SwarmApplication application) => context.Add(application);

    public void Remove(SwarmApplication application) => context.Remove(application);

    public Task<SwarmApplication?> ReloadAsync(SwarmApplication application, CancellationToken cancellationToken)
    {
        context.Entry(application).State = EntityState.Detached;
        return FindAsync(application.SwarmId, application.Name, cancellationToken);
    }

    public Task SaveAsync(CancellationToken cancellationToken) => context.SaveChangesAsync(cancellationToken);

    public async Task<ulong> MaxRestartForceUpdateAsync(
        string swarmId, string serviceId, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var id = serviceId;
        var cancellation = cancellationToken;
        var restarts = await database.SwarmRestarts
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
        return database.SwarmRestarts.SingleOrDefaultAsync(
            restart => restart.SwarmId == cluster && restart.ServiceId == id && restart.RequestKey == requestKey,
            cancellation);
    }

    public async Task FinishRemovalAsync(SwarmApplication application, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = application.SwarmId;
        var appName = application.Name;
        var cancellation = cancellationToken;

        if (application.ServiceId is { } id)
        {
            var restarts = await database.SwarmRestarts
                .Where(restart => restart.SwarmId == cluster && restart.ServiceId == id)
                .ToArrayAsync(cancellation);
            context.RemoveRange(restarts);
        }

        var gitSource = await database.ApplicationGitSources
            .SingleOrDefaultAsync(source => source.SwarmId == cluster && source.ApplicationName == appName, cancellation);
        if (gitSource is not null)
            context.Remove(gitSource);

        var deployments = await database.ApplicationDeployments
            .Where(deployment => deployment.SwarmId == cluster && deployment.ApplicationName == appName)
            .ToArrayAsync(cancellation);
        if (deployments.Length > 0)
            context.RemoveRange(deployments);

        Remove(application);
        await SaveAsync(cancellationToken);
    }

    public void Add(SwarmRestart restart) => context.Add(restart);

    public void Remove(SwarmRestart restart) => context.Remove(restart);
}
