using Microsoft.EntityFrameworkCore;
using Unhost.Application;
using Unhost.Application.Models.Database;

namespace Unhost.Database;

public sealed class InternalRegistryStore(UnhostDbContext context) : IInternalRegistryStore
{
    public Task<InternalRegistryConfig?> FindAsync(CancellationToken cancellationToken)
    {
        var database = context;
        var cancellation = cancellationToken;
        return database.InternalRegistrySettings.SingleOrDefaultAsync(x => x.Id == 1, cancellation);
    }

    public Task<InternalRegistryConfig?> ReloadAsync(InternalRegistryConfig? tracked, CancellationToken cancellationToken)
    {
        if (tracked is not null)
        {
            context.Entry(tracked).State = EntityState.Detached;
        }
        else
        {
            var local = context.InternalRegistrySettings.Local.FirstOrDefault(x => x.Id == 1);
            if (local is not null)
                context.Entry(local).State = EntityState.Detached;
        }
        return FindAsync(cancellationToken);
    }

    public void Add(InternalRegistryConfig config) => context.InternalRegistrySettings.Add(config);

    public Task SaveAsync(CancellationToken cancellationToken) => context.SaveChangesAsync(cancellationToken);

    public async Task<string[]> ListAllTrackedApplicationSpecsAsync(CancellationToken cancellationToken)
    {
        var database = context;
        var cancellation = cancellationToken;
        var apps = await database.SwarmApplications
            .AsNoTracking()
            .Where(a => !a.Removing)
            .ToArrayAsync(cancellation);
        var specs = new List<string>(apps.Length * 2);
        foreach (var app in apps)
        {
            specs.Add(app.PinnedSpec);
            if (!string.IsNullOrWhiteSpace(app.PreservedPreviousSpec))
                specs.Add(app.PreservedPreviousSpec);
        }
        return specs.ToArray();
    }

    public async Task<InternalRegistryDeploymentDigestRecord[]> ListAllDeploymentImagesAsync(CancellationToken cancellationToken)
    {
        var database = context;
        var cancellation = cancellationToken;
        var deployments = await database.ApplicationDeployments
            .AsNoTracking()
            .Where(d => d.Image != null && d.Image != "")
            .ToArrayAsync(cancellation);
        return deployments
            .Select(d => new InternalRegistryDeploymentDigestRecord(
                d.SwarmId,
                d.ApplicationName,
                d.Image!,
                d.Status,
                d.ConfigVersion,
                d.CreatedAt))
            .ToArray();
    }

    public async Task<InternalRegistryBuildDigestRecord[]> ListAllPushedBuildDigestsAsync(CancellationToken cancellationToken)
    {
        var database = context;
        var cancellation = cancellationToken;
        var builds = await database.GitBuilds
            .AsNoTracking()
            .Where(b => b.ImageDigest != null && b.ImageDigest != "")
            .OrderByDescending(b => b.CreatedAt)
            .ToArrayAsync(cancellation);
        return builds
            .Select(b => new InternalRegistryBuildDigestRecord(
                b.SwarmId,
                b.ApplicationName,
                b.TargetRepository,
                b.ImageDigest!,
                b.CreatedAt))
            .ToArray();
    }
}
