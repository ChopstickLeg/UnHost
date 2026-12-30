using Unhost.Application.Models.Database;

namespace Unhost.Application;

public sealed record OperatorApiKeyWithUser(OperatorUserApiKey ApiKey, OperatorUser User);

public interface IOperatorApiKeyStore
{
    Task<OperatorApiKeyWithUser?> FindByHashWithUserAsync(string keyHash, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OperatorUserApiKey>> ListByUserAsync(string userId, CancellationToken cancellationToken = default);
    Task<OperatorUserApiKey?> FindByIdForUserAsync(string userId, string id, CancellationToken cancellationToken = default);
    Task AddAsync(OperatorUserApiKey apiKey, CancellationToken cancellationToken = default);
    Task<bool> RevokeAsync(string userId, string id, long revokedAtMs, CancellationToken cancellationToken = default);
    Task<bool> DeleteInactiveAsync(string userId, string id, long nowMs, CancellationToken cancellationToken = default);
    Task TouchLastUsedAsync(string id, long nowMs, long minIntervalMs, CancellationToken cancellationToken = default);
}
