using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Unhost.Application;
using Unhost.Application.Models.Database;

namespace Unhost.Database;

public sealed class GitBuildStore(UnhostDbContext context) : IGitBuildStore
{
    public Task<ApplicationGitSource?> FindSourceAsync(
        string swarmId, string applicationName, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var appName = applicationName;
        var cancellation = cancellationToken;
        return database.ApplicationGitSources.SingleOrDefaultAsync(
            source => source.SwarmId == cluster && source.ApplicationName == appName,
            cancellation);
    }

    public Task<ApplicationGitSource?> FindSourceReadOnlyAsync(
        string swarmId, string applicationName, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var appName = applicationName;
        var cancellation = cancellationToken;
        return database.ApplicationGitSources
            .AsNoTracking()
            .SingleOrDefaultAsync(
                source => source.SwarmId == cluster && source.ApplicationName == appName,
                cancellation);
    }

    public Task<ApplicationGitSource?> ReloadSourceAsync(
        ApplicationGitSource source, CancellationToken cancellationToken)
    {
        context.Entry(source).State = EntityState.Detached;
        return FindSourceAsync(source.SwarmId, source.ApplicationName, cancellationToken);
    }

    public Task<ApplicationGitSource[]> ListSourcesAsync(string swarmId, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var cancellation = cancellationToken;
        return database.ApplicationGitSources
            .Where(source => source.SwarmId == cluster)
            .ToArrayAsync(cancellation);
    }

    public void AddSource(ApplicationGitSource source) => context.Add(source);

    public void RemoveSource(ApplicationGitSource source) => context.Remove(source);

    public Task<GitBuild?> FindBuildAsync(string buildId, CancellationToken cancellationToken)
    {
        var database = context;
        var id = buildId;
        var cancellation = cancellationToken;
        return database.GitBuilds.SingleOrDefaultAsync(build => build.Id == id, cancellation);
    }

    public Task<GitBuild?> FindBuildInSwarmAsync(string swarmId, string buildId, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var id = buildId;
        var cancellation = cancellationToken;
        return database.GitBuilds.SingleOrDefaultAsync(
            build => build.SwarmId == cluster && build.Id == id,
            cancellation);
    }

    public Task<GitBuild[]> ListBuildsAsync(
        string swarmId, string applicationName, int limit, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var appName = applicationName;
        var take = limit;
        var cancellation = cancellationToken;
        return database.GitBuilds
            .AsNoTracking()
            .Where(build => build.SwarmId == cluster && build.ApplicationName == appName)
            .OrderByDescending(build => build.CreatedAt)
            .Take(take)
            .ToArrayAsync(cancellation);
    }

    public void AddBuild(GitBuild build) => context.Add(build);

    public async Task<GitBuild[]> MarkInterruptedBuildsFailedAsync(long finishedAt, CancellationToken cancellationToken)
    {
        var database = context;
        var cancellation = cancellationToken;
        var active = await database.GitBuilds
            .Where(build => build.Status == "queued" || build.Status == "running")
            .ToArrayAsync(cancellation);

        if (active.Length == 0)
            return [];

        foreach (var build in active)
        {
            build.Status = "failed";
            build.FailedStage = build.CurrentStage is "clone" or "build" or "push" or "deploy"
                ? build.CurrentStage
                : "clone";
            build.ErrorMessage = "The build was interrupted when UnHost restarted.";
            build.FinishedAt = finishedAt;
        }

        await database.SaveChangesAsync(cancellation);
        return active;
    }

    public async Task SaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException error) when (error.InnerException is SqliteException { SqliteExtendedErrorCode: 787 or 1811 })
        {
            throw new ApplicationProblem(422, "The selected registry credential or GitHub App connection is no longer available.");
        }
    }
}
