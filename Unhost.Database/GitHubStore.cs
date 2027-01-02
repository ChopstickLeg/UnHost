using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Unhost.Application;
using Unhost.Application.Models.Database;

namespace Unhost.Database;

public sealed class GitHubStore(UnhostDbContext context) : IGitHubStore
{
    public Task<GitHubAppConnection[]> ListAppsAsync(CancellationToken cancellationToken)
    {
        var database = context;
        var cancellation = cancellationToken;
        return database.GitHubApps
            .AsNoTracking()
            .OrderBy(app => app.Name)
            .ToArrayAsync(cancellation);
    }

    public Task<GitHubAppConnection?> FindAppAsync(string id, CancellationToken cancellationToken)
    {
        var database = context;
        var appId = id;
        var cancellation = cancellationToken;
        return database.GitHubApps.SingleOrDefaultAsync(app => app.Id == appId, cancellation);
    }

    public Task<GitHubAppConnection?> FindAppByGitHubIdAsync(long gitHubAppId, CancellationToken cancellationToken)
    {
        var database = context;
        var ghAppId = gitHubAppId;
        var cancellation = cancellationToken;
        return database.GitHubApps.SingleOrDefaultAsync(app => app.GitHubAppId == ghAppId, cancellation);
    }

    public Task<int> CountLinkedApplicationsAsync(string appConnectionId, CancellationToken cancellationToken)
    {
        var database = context;
        var id = appConnectionId;
        var cancellation = cancellationToken;
        return database.ApplicationGitSources.CountAsync(source => source.GitHubAppId == id, cancellation);
    }

    public async Task<Dictionary<string, int>> CountLinkedApplicationsByAppAsync(CancellationToken cancellationToken)
    {
        var database = context;
        var cancellation = cancellationToken;
        var linkedAppIds = await database.ApplicationGitSources
            .AsNoTracking()
            .Where(source => source.GitHubAppId != null)
            .Select(source => source.GitHubAppId!)
            .ToArrayAsync(cancellation);

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in linkedAppIds)
        {
            counts[id] = counts.TryGetValue(id, out var current) ? current + 1 : 1;
        }

        return counts;
    }

    public void AddApp(GitHubAppConnection connection) => context.Add(connection);

    public void RemoveApp(GitHubAppConnection connection) => context.Remove(connection);

    public Task<GitHubAppInstallation[]> ListInstallationsAsync(string appConnectionId, CancellationToken cancellationToken)
    {
        var database = context;
        var id = appConnectionId;
        var cancellation = cancellationToken;
        return database.GitHubAppInstallations
            .AsNoTracking()
            .Where(item => item.GitHubAppConnectionId == id)
            .OrderBy(item => item.AccountLogin)
            .ToArrayAsync(cancellation);
    }

    public Task<GitHubAppInstallation[]> ListAllInstallationsAsync(CancellationToken cancellationToken)
    {
        var database = context;
        var cancellation = cancellationToken;
        return database.GitHubAppInstallations
            .AsNoTracking()
            .OrderBy(item => item.AccountLogin)
            .ToArrayAsync(cancellation);
    }

    public Task<GitHubAppInstallation?> FindInstallationAsync(
        string appConnectionId, long installationId, CancellationToken cancellationToken)
    {
        var database = context;
        var id = appConnectionId;
        var installId = installationId;
        var cancellation = cancellationToken;
        return database.GitHubAppInstallations
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.GitHubAppConnectionId == id && item.InstallationId == installId,
                cancellation);
    }

    public async Task ReplaceInstallationsAsync(
        string appConnectionId,
        GitHubAppInstallation[] installations,
        CancellationToken cancellationToken)
    {
        var database = context;
        var id = appConnectionId;
        var cancellation = cancellationToken;
        var existing = await database.GitHubAppInstallations
            .Where(item => item.GitHubAppConnectionId == id)
            .ToArrayAsync(cancellation);

        var incomingById = installations.ToDictionary(x => x.InstallationId);
        foreach (var current in existing)
        {
            if (incomingById.TryGetValue(current.InstallationId, out var updated))
            {
                current.AccountLogin = updated.AccountLogin;
                current.AccountType = updated.AccountType;
                current.RepositorySelection = updated.RepositorySelection;
                current.HtmlUrl = updated.HtmlUrl;
                current.SuspendedAt = updated.SuspendedAt;
                current.SyncedAt = updated.SyncedAt;
                incomingById.Remove(current.InstallationId);
            }
            else
            {
                database.Remove(current);
            }
        }

        foreach (var added in incomingById.Values)
        {
            database.Add(added);
        }
    }

    public void AddManifestSession(GitHubManifestSession session) => context.Add(session);

    public Task<GitHubManifestSession?> FindManifestSessionAsync(string state, CancellationToken cancellationToken)
    {
        var database = context;
        var token = state;
        var cancellation = cancellationToken;
        return database.GitHubManifestSessions.SingleOrDefaultAsync(s => s.State == token, cancellation);
    }

    public void RemoveManifestSession(GitHubManifestSession session) => context.Remove(session);

    public async Task PruneExpiredManifestSessionsAsync(long nowMs, CancellationToken cancellationToken)
    {
        var database = context;
        var cutoff = nowMs;
        var cancellation = cancellationToken;
        var expired = await database.GitHubManifestSessions
            .Where(s => s.ExpiresAt <= cutoff)
            .ToArrayAsync(cancellation);
        if (expired.Length > 0)
        {
            database.RemoveRange(expired);
        }
    }

    public async Task<GitHubWebhookDelivery?> TryRecordOrReclaimDeliveryAsync(
        GitHubWebhookDelivery delivery,
        long staleProcessingCutoffMs,
        CancellationToken cancellationToken)
    {
        var database = context;
        var cancellation = cancellationToken;
        database.Add(delivery);
        try
        {
            await database.SaveChangesAsync(cancellation);
            return delivery;
        }
        catch (DbUpdateException error) when (error.InnerException is SqliteException { SqliteExtendedErrorCode: 2067 or 1555 })
        {
            database.Entry(delivery).State = EntityState.Detached;
        }

        var appId = delivery.GitHubAppConnectionId;
        var deliveryId = delivery.DeliveryId;
        var cutoff = staleProcessingCutoffMs;
        var nowMs = delivery.ReceivedAt;

        // Atomically reclaim deliveries that were interrupted on crash/cancel, exceeded the stale
        // processing window, or finished with failed/partial dispatch before every matched app succeeded.
        var reclaimed = await database.Database.ExecuteSqlAsync(
            $"""
            UPDATE GitHubWebhookDeliveries
            SET Outcome = 'processing', Detail = NULL, ReceivedAt = {nowMs}
            WHERE GitHubAppConnectionId = {appId}
              AND DeliveryId = {deliveryId}
              AND (Outcome IN ('interrupted', 'failed', 'partial_failure')
                   OR (Outcome = 'processing' AND ReceivedAt <= {cutoff}))
            """,
            cancellation);

        if (reclaimed == 0)
            return null;

        return await database.GitHubWebhookDeliveries
            .SingleOrDefaultAsync(d => d.GitHubAppConnectionId == appId && d.DeliveryId == deliveryId, cancellation);
    }

    public Task<int> MarkStaleProcessingDeliveriesInterruptedAsync(
        long staleProcessingCutoffMs,
        CancellationToken cancellationToken)
    {
        const string detail = "UnHost restarted before webhook processing completed; redelivery will be accepted.";
        return context.Database.ExecuteSqlAsync(
            $"""
            UPDATE GitHubWebhookDeliveries
            SET Outcome = 'interrupted', Detail = {detail}
            WHERE Outcome = 'processing' AND ReceivedAt <= {staleProcessingCutoffMs}
            """,
            cancellationToken);
    }

    public Task MarkDeliveryInterruptedAsync(
        string deliveryRowId,
        string detail,
        CancellationToken cancellationToken) =>
        context.Database.ExecuteSqlAsync(
            $"""
            UPDATE GitHubWebhookDeliveries
            SET Outcome = 'interrupted', Detail = {detail}
            WHERE Id = {deliveryRowId} AND Outcome = 'processing'
            """,
            cancellationToken);

    public Task<GitHubWebhookDelivery?> FindDeliveryAsync(string id, CancellationToken cancellationToken)
    {
        var database = context;
        var deliveryId = id;
        var cancellation = cancellationToken;
        return database.GitHubWebhookDeliveries.SingleOrDefaultAsync(d => d.Id == deliveryId, cancellation);
    }

    public Task<GitHubWebhookDelivery[]> ListDeliveriesAsync(
        string appConnectionId, int limit, CancellationToken cancellationToken)
    {
        var database = context;
        var id = appConnectionId;
        var take = limit;
        var cancellation = cancellationToken;
        return database.GitHubWebhookDeliveries
            .AsNoTracking()
            .Where(d => d.GitHubAppConnectionId == id)
            .OrderByDescending(d => d.ReceivedAt)
            .Take(take)
            .ToArrayAsync(cancellation);
    }

    public Task<bool> HasDeliveryDispatchAsync(
        string appConnectionId,
        string deliveryId,
        string swarmId,
        string applicationName,
        CancellationToken cancellationToken)
    {
        var database = context;
        var appId = appConnectionId;
        var delId = deliveryId;
        var cluster = swarmId;
        var appName = applicationName;
        var cancellation = cancellationToken;
        return database.GitHubWebhookDeliveryDispatches
            .AsNoTracking()
            .AnyAsync(
                d => d.GitHubAppConnectionId == appId &&
                    d.DeliveryId == delId &&
                    d.SwarmId == cluster &&
                    d.ApplicationName == appName,
                cancellation);
    }

    public void AddDeliveryDispatch(GitHubWebhookDeliveryDispatch dispatch) => context.Add(dispatch);

    public async Task<ApplicationGitSource[]> FindAutoDeploySourcesAsync(
        string appConnectionId,
        long repositoryId,
        string repositoryFullName,
        string branchName,
        CancellationToken cancellationToken)
    {
        var database = context;
        var appId = appConnectionId;
        var cancellation = cancellationToken;
        var candidates = await database.ApplicationGitSources
            .AsNoTracking()
            .Where(source => source.GitHubAppId == appId && source.AutoDeployEnabled)
            .ToArrayAsync(cancellation);

        return candidates
            .Where(source =>
            {
                // When an immutable GitHub repository ID is stored, match strictly on ID so a renamed
                // repository's old name cannot be hijacked by a different repository on the same app.
                var repoMatches = source.GitHubRepositoryId is { } savedRepoId
                    ? savedRepoId == repositoryId
                    : (!string.IsNullOrWhiteSpace(source.GitHubRepositoryFullName) &&
                       string.Equals(source.GitHubRepositoryFullName, repositoryFullName, StringComparison.OrdinalIgnoreCase));
                if (!repoMatches)
                    return false;

                var watchedBranch = string.IsNullOrWhiteSpace(source.AutoDeployBranch)
                    ? source.DefaultRef
                    : source.AutoDeployBranch;
                return string.Equals(watchedBranch, branchName, StringComparison.Ordinal);
            })
            .ToArray();
    }

    public Task<ApplicationGitSource[]> ListSourcesWithWebhookStateAsync(CancellationToken cancellationToken)
    {
        var database = context;
        var cancellation = cancellationToken;
        return database.ApplicationGitSources
            .AsNoTracking()
            .Where(source => source.PendingWebhookPushJson != null || source.LastAcceptedWebhookSequence != null)
            .ToArrayAsync(cancellation);
    }

    public async Task<string?> FindActiveClusterIdForSwarmAsync(string swarmId, CancellationToken cancellationToken)
    {
        var database = context;
        var cluster = swarmId;
        var cancellation = cancellationToken;
        var swarm = await database.LocalSwarms
            .AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == cluster, cancellation);
        if (swarm is null || !swarm.IsRemote)
            return null;

        var agent = await database.RemoteAgents
            .AsNoTracking()
            .SingleOrDefaultAsync(a => a.SwarmId == cluster && a.RevokedAt == null, cancellation);
        return agent?.ClusterId;
    }

    public Task SaveAsync(CancellationToken cancellationToken) => context.SaveChangesAsync(cancellationToken);
}
