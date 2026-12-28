using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Unhost.Application;
using Unhost.Application.Models.Database;

namespace Unhost.Database;

public sealed class BackupLocationStore(UnhostDbContext context) : IBackupLocationStore
{
    public Task<BackupLocation[]> ListAsync(CancellationToken cancellationToken)
    {
        var database = context;
        var cancellation = cancellationToken;
        return database.BackupLocations
            .OrderBy(location => location.Name)
            .ToArrayAsync(cancellation);
    }

    public Task<BackupLocation?> FindByIdAsync(string id, CancellationToken cancellationToken)
    {
        var database = context;
        var locationId = id;
        var cancellation = cancellationToken;
        return database.BackupLocations.SingleOrDefaultAsync(
            location => location.Id == locationId, cancellation);
    }

    public Task<BackupLocation?> FindByNameAsync(string name, CancellationToken cancellationToken)
    {
        var database = context;
        var locationName = name;
        var cancellation = cancellationToken;
        return database.BackupLocations.SingleOrDefaultAsync(
            location => location.Name == locationName, cancellation);
    }

    public void Add(BackupLocation location) => context.Add(location);

    public void Remove(BackupLocation location) => context.Remove(location);

    public Task<BackupLocation?> ReloadAsync(BackupLocation location, CancellationToken cancellationToken)
    {
        context.Entry(location).State = EntityState.Detached;
        return FindByIdAsync(location.Id, cancellationToken);
    }

    public async Task SaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ApplicationProblem(404, "The backup location was not found.");
        }
        catch (DbUpdateException error) when (error.InnerException is SqliteException { SqliteExtendedErrorCode: 2067 })
        {
            throw new ApplicationProblem(409, "A backup location with this name already exists. Choose another name.");
        }
    }
}
