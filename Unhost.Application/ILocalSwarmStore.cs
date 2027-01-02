namespace Unhost.Application;

public interface ILocalSwarmStore
{
    Task<bool> AnyLocalAsync(CancellationToken cancellationToken);
    Task<bool> ContainsAsync(string id, CancellationToken cancellationToken, bool? isRemote = false);
    Task<bool> RegisterAsync(string id, CancellationToken cancellationToken);
    Task RemoveUnreferencedLocalAsync(string id, CancellationToken cancellationToken);
}
