namespace Unhost.Application;

public interface ILocalSwarmStore
{
    Task<bool> ContainsAsync(string id, CancellationToken cancellationToken);
    Task RegisterAsync(string id, CancellationToken cancellationToken);
}
