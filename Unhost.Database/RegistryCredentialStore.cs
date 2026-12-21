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
        var referenced = await database.SwarmApplications
            .AsNoTracking()
            .Where(application =>
                application.RegistryCredentialId != null ||
                application.PreviousRegistryCredentialId != null ||
                application.PendingRegistryCredentialId != null)
            .Select(application => new ApplicationCredentialRef(
                application.RegistryCredentialId,
                application.PreviousRegistryCredentialId,
                application.PendingRegistryCredentialId))
            .ToArrayAsync(cancellation);

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in referenced)
        {
            if (row.RegistryCredentialId is { } current)
            {
                counts[current] = counts.TryGetValue(current, out var existing) ? existing + 1 : 1;
            }
            if (row.PreviousRegistryCredentialId is { } previous &&
                !string.Equals(previous, row.RegistryCredentialId, StringComparison.Ordinal))
            {
                counts[previous] = counts.TryGetValue(previous, out var existing) ? existing + 1 : 1;
            }
            if (row.PendingRegistryCredentialId is { } pending &&
                !string.Equals(pending, row.RegistryCredentialId, StringComparison.Ordinal) &&
                !string.Equals(pending, row.PreviousRegistryCredentialId, StringComparison.Ordinal))
            {
                counts[pending] = counts.TryGetValue(pending, out var existing) ? existing + 1 : 1;
            }
        }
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
