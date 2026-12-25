using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Unhost.Application;
using Unhost.Application.Models.Database;

namespace Unhost.Database;

public sealed class RegistryCredentialStore(UnhostDbContext context) : IRegistryCredentialStore
{
    public Task<RegistryCredential[]> ListAsync(CancellationToken cancellationToken)
    {
        var database = context;
        var cancellation = cancellationToken;
        return database.RegistryCredentials
            .OrderBy(credential => credential.Name)
            .ToArrayAsync(cancellation);
    }

    public async Task<Dictionary<string, int>> CountApplicationsByCredentialAsync(CancellationToken cancellationToken)
    {
        var database = context;
        var cancellation = cancellationToken;
        var appRefs = await database.SwarmApplications
            .AsNoTracking()
            .Where(application =>
                application.RegistryCredentialId != null ||
                application.PreviousRegistryCredentialId != null ||
                application.PendingRegistryCredentialId != null)
            .Select(application => new ApplicationCredentialRef(
                application.SwarmId,
                application.Name,
                application.RegistryCredentialId,
                application.PreviousRegistryCredentialId,
                application.PendingRegistryCredentialId))
            .ToArrayAsync(cancellation);

        var gitRefs = await database.ApplicationGitSources
            .AsNoTracking()
            .Where(source => source.RegistryCredentialId != null)
            .Select(source => new GitSourceCredentialRef(
                source.SwarmId,
                source.ApplicationName,
                source.RegistryCredentialId))
            .ToArrayAsync(cancellation);

        var activeBuildRefs = await database.GitBuilds
            .AsNoTracking()
            .Where(build => build.RegistryCredentialId != null &&
                (build.Status == "queued" || build.Status == "running"))
            .Select(build => new ActiveBuildCredentialRef(
                build.SwarmId,
                build.ApplicationName,
                build.RegistryCredentialId))
            .ToArrayAsync(cancellation);

        var appsByCredential = new Dictionary<string, HashSet<(string SwarmId, string Name)>>(StringComparer.Ordinal);
        void Record(string? credentialId, string swarmId, string appName)
        {
            if (credentialId is null)
                return;
            if (!appsByCredential.TryGetValue(credentialId, out var set))
            {
                set = [];
                appsByCredential[credentialId] = set;
            }
            set.Add((swarmId, appName));
        }

        foreach (var row in appRefs)
        {
            Record(row.RegistryCredentialId, row.SwarmId, row.Name);
            Record(row.PreviousRegistryCredentialId, row.SwarmId, row.Name);
            Record(row.PendingRegistryCredentialId, row.SwarmId, row.Name);
        }

        foreach (var row in gitRefs)
        {
            Record(row.RegistryCredentialId, row.SwarmId, row.ApplicationName);
        }

        foreach (var row in activeBuildRefs)
        {
            Record(row.RegistryCredentialId, row.SwarmId, row.ApplicationName);
        }

        var counts = new Dictionary<string, int>(appsByCredential.Count, StringComparer.Ordinal);
        foreach (var (credentialId, set) in appsByCredential)
            counts[credentialId] = set.Count;
        return counts;
    }

    public Task<RegistryCredential?> FindByIdAsync(string id, CancellationToken cancellationToken)
    {
        var database = context;
        var credentialId = id;
        var cancellation = cancellationToken;
        return database.RegistryCredentials.SingleOrDefaultAsync(
            credential => credential.Id == credentialId, cancellation);
    }

    public Task<RegistryCredential?> FindByNameAsync(string name, CancellationToken cancellationToken)
    {
        var database = context;
        var credentialName = name;
        var cancellation = cancellationToken;
        return database.RegistryCredentials.SingleOrDefaultAsync(
            credential => credential.Name == credentialName, cancellation);
    }

    public void Add(RegistryCredential credential) => context.Add(credential);

    public void Remove(RegistryCredential credential) => context.Remove(credential);

    public Task<RegistryCredential?> ReloadAsync(RegistryCredential credential, CancellationToken cancellationToken)
    {
        context.Entry(credential).State = EntityState.Detached;
        return FindByIdAsync(credential.Id, cancellationToken);
    }

    public async Task SaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ApplicationProblem(404, "The registry credential was not found.");
        }
        catch (DbUpdateException error) when (error.InnerException is SqliteException { SqliteExtendedErrorCode: 2067 })
        {
            throw new ApplicationProblem(409, "A registry credential with this name already exists. Choose another name.");
        }
        catch (DbUpdateException error) when (error.InnerException is SqliteException { SqliteExtendedErrorCode: 787 or 1811 })
        {
            throw new ApplicationProblem(409, "This registry credential is currently in use by an application. Switch those applications to another credential or public access before removing it.");
        }
    }
}
