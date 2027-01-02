using Microsoft.EntityFrameworkCore;
using Unhost.Application;
using Unhost.Application.Models.Database;

namespace Unhost.Database;

public sealed class ApplicationDeploymentStore(UnhostDbContext context) : IApplicationDeploymentStore
{
    public Task<ApplicationDeployment?> FindAsync(string id, CancellationToken cancellationToken)
    {
        var database = context;
        var deploymentId = id;
        var cancellation = cancellationToken;
        return database.ApplicationDeployments.SingleOrDefaultAsync(
            deployment => deployment.Id == deploymentId,
            cancellation);
    }

    public Task<ApplicationDeployment?> FindForApplicationAsync(
        string swarmId, string applicationName, string deploymentId, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var appName = applicationName;
        var id = deploymentId;
        var cancellation = cancellationToken;
        return database.ApplicationDeployments.SingleOrDefaultAsync(
            deployment => deployment.SwarmId == cluster &&
                deployment.ApplicationName == appName &&
                deployment.Id == id,
            cancellation);
    }

    public Task<ApplicationDeployment[]> ListAsync(
        string swarmId, string applicationName, int limit, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var appName = applicationName;
        var take = limit;
        var cancellation = cancellationToken;
        return database.ApplicationDeployments
            .AsNoTracking()
            .Where(deployment => deployment.SwarmId == cluster && deployment.ApplicationName == appName)
            .OrderByDescending(deployment => deployment.ConfigVersion)
            .Take(take)
            .ToArrayAsync(cancellation);
    }

    public Task<ApplicationDeployment?> FindLatestAsync(
        string swarmId, string applicationName, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var appName = applicationName;
        var cancellation = cancellationToken;
        return database.ApplicationDeployments
            .AsNoTracking()
            .Where(deployment => deployment.SwarmId == cluster && deployment.ApplicationName == appName)
            .OrderByDescending(deployment => deployment.ConfigVersion)
            .FirstOrDefaultAsync(cancellation);
    }

    public Task<ApplicationDeployment?> FindLastWorkingAsync(
        string swarmId, string applicationName, string? intentId, int? beforeConfigVersion, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var appName = applicationName;
        var cancellation = cancellationToken;

        if (!string.IsNullOrEmpty(intentId) && beforeConfigVersion is { } maxVersionWithIntent)
        {
            var intent = intentId;
            return database.ApplicationDeployments
                .AsNoTracking()
                .Where(deployment =>
                    deployment.SwarmId == cluster &&
                    deployment.ApplicationName == appName &&
                    deployment.IntentId == intent &&
                    deployment.Status == "succeeded" &&
                    deployment.ConfigVersion < maxVersionWithIntent)
                .OrderByDescending(deployment => deployment.ConfigVersion)
                .FirstOrDefaultAsync(cancellation);
        }

        if (!string.IsNullOrEmpty(intentId))
        {
            var intent = intentId;
            return database.ApplicationDeployments
                .AsNoTracking()
                .Where(deployment =>
                    deployment.SwarmId == cluster &&
                    deployment.ApplicationName == appName &&
                    deployment.IntentId == intent &&
                    deployment.Status == "succeeded")
                .OrderByDescending(deployment => deployment.ConfigVersion)
                .FirstOrDefaultAsync(cancellation);
        }

        if (beforeConfigVersion is { } maxVersion)
        {
            return database.ApplicationDeployments
                .AsNoTracking()
                .Where(deployment =>
                    deployment.SwarmId == cluster &&
                    deployment.ApplicationName == appName &&
                    deployment.Status == "succeeded" &&
                    deployment.ConfigVersion < maxVersion)
                .OrderByDescending(deployment => deployment.ConfigVersion)
                .FirstOrDefaultAsync(cancellation);
        }

        return database.ApplicationDeployments
            .AsNoTracking()
            .Where(deployment =>
                deployment.SwarmId == cluster &&
                deployment.ApplicationName == appName &&
                deployment.Status == "succeeded")
            .OrderByDescending(deployment => deployment.ConfigVersion)
            .FirstOrDefaultAsync(cancellation);
    }

    public async Task<int> MaxConfigVersionAsync(
        string swarmId, string applicationName, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var appName = applicationName;
        var cancellation = cancellationToken;
        var latest = await database.ApplicationDeployments
            .AsNoTracking()
            .Where(deployment => deployment.SwarmId == cluster && deployment.ApplicationName == appName)
            .OrderByDescending(deployment => deployment.ConfigVersion)
            .Select(deployment => deployment.ConfigVersion)
            .FirstOrDefaultAsync(cancellation);
        return latest;
    }

    public Task<bool> HasRealSnapshotAsync(
        string swarmId, string applicationName, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var appName = applicationName;
        var cancellation = cancellationToken;
        return database.ApplicationDeployments
            .AsNoTracking()
            .AnyAsync(
                deployment =>
                    deployment.SwarmId == cluster &&
                    deployment.ApplicationName == appName &&
                    deployment.SpecSnapshotJson != "{}",
                cancellation);
    }

    public Task<bool> HasActiveAsync(CancellationToken cancellationToken)
    {
        var database = context;
        var cancellation = cancellationToken;
        return database.ApplicationDeployments.AnyAsync(
            deployment => deployment.Status == "deploying" || deployment.RecoveryStatus == "recovering",
            cancellation);
    }

    public Task<bool> HasActiveForApplicationAsync(
        string swarmId, string applicationName, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var appName = applicationName;
        var cancellation = cancellationToken;
        return database.ApplicationDeployments.AnyAsync(
            deployment =>
                deployment.SwarmId == cluster &&
                deployment.ApplicationName == appName &&
                (deployment.Status == "deploying" || deployment.RecoveryStatus == "recovering"),
            cancellation);
    }

    public Task<ApplicationDeployment?> FindLatestForIntentAsync(
        string swarmId, string applicationName, string intentId, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var appName = applicationName;
        var intent = intentId;
        var cancellation = cancellationToken;
        return database.ApplicationDeployments
            .Where(deployment =>
                deployment.SwarmId == cluster &&
                deployment.ApplicationName == appName &&
                deployment.IntentId == intent)
            .OrderByDescending(deployment => deployment.ConfigVersion)
            .FirstOrDefaultAsync(cancellation);
    }

    public async Task<string?[]> ListActiveClusterIdsAsync(CancellationToken cancellationToken)
    {
        var database = context;
        var cancellation = cancellationToken;
        var activeDeployments = await database.ApplicationDeployments
            .AsNoTracking()
            .Where(deployment => deployment.Status == "deploying" || deployment.RecoveryStatus == "recovering")
            .ToArrayAsync(cancellation);

        if (activeDeployments.Length == 0)
            return [];

        var hasLocal = false;
        var clusterIds = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string>? remoteSwarmIds = null;

        foreach (var target in activeDeployments)
        {
            if (string.IsNullOrWhiteSpace(target.ClusterId))
            {
                hasLocal = true;
            }
            else
            {
                clusterIds.Add(target.ClusterId);
                remoteSwarmIds ??= new HashSet<string>(StringComparer.Ordinal);
                remoteSwarmIds.Add(target.SwarmId);
            }
        }

        // Also include the currently active remote agent owning any active deployment's SwarmId so
        // re-enrolling a revoked agent immediately resumes monitoring without waiting for a new deploy.
        if (remoteSwarmIds is { Count: > 0 })
        {
            var activeAgents = await database.RemoteAgents
                .AsNoTracking()
                .Where(agent => agent.RevokedAt == null && agent.SwarmId != null)
                .ToArrayAsync(cancellation);
            foreach (var owner in activeAgents)
            {
                if (owner.SwarmId is not null && remoteSwarmIds.Contains(owner.SwarmId))
                    clusterIds.Add(owner.ClusterId);
            }
        }

        var result = new List<string?>(clusterIds.Count + (hasLocal ? 1 : 0));
        if (hasLocal)
            result.Add(null);
        foreach (var clusterId in clusterIds)
            result.Add(clusterId);
        return result.ToArray();
    }

    public Task<ApplicationDeployment[]> ListActiveForSwarmAsync(
        string swarmId, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var cancellation = cancellationToken;
        return database.ApplicationDeployments
            .AsNoTracking()
            .Where(deployment =>
                deployment.SwarmId == cluster &&
                (deployment.Status == "deploying" || deployment.RecoveryStatus == "recovering"))
            .OrderBy(deployment => deployment.ConfigVersion)
            .ToArrayAsync(cancellation);
    }

    public Task<ApplicationDeployment[]> ListActiveForApplicationAsync(
        string swarmId, string applicationName, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var appName = applicationName;
        var cancellation = cancellationToken;
        return database.ApplicationDeployments
            .Where(deployment =>
                deployment.SwarmId == cluster &&
                deployment.ApplicationName == appName &&
                (deployment.Status == "deploying" || deployment.RecoveryStatus == "recovering"))
            .OrderBy(deployment => deployment.ConfigVersion)
            .ToArrayAsync(cancellation);
    }

    public void Add(ApplicationDeployment deployment) => context.Add(deployment);

    public void Remove(ApplicationDeployment deployment) => context.Remove(deployment);

    public Task SaveAsync(CancellationToken cancellationToken) => context.SaveChangesAsync(cancellationToken);
}
