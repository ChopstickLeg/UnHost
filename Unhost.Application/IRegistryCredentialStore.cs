using Unhost.Application.Models.Database;

namespace Unhost.Application;

public interface IRegistryCredentialStore
{
    Task<RegistryCredential[]> ListAsync(CancellationToken cancellationToken);
    Task<Dictionary<string, int>> CountApplicationsByCredentialAsync(CancellationToken cancellationToken);
    Task<RegistryCredential?> FindByIdAsync(string id, CancellationToken cancellationToken);
    Task<RegistryCredential?> FindByNameAsync(string name, CancellationToken cancellationToken);
    void Add(RegistryCredential credential);
    void Remove(RegistryCredential credential);
    Task<RegistryCredential?> ReloadAsync(RegistryCredential credential, CancellationToken cancellationToken);
    Task SaveAsync(CancellationToken cancellationToken);
}
