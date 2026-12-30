using Microsoft.EntityFrameworkCore;
using Unhost.Application;
using Unhost.Application.Models.Database;

namespace Unhost.Database;

public sealed class OperatorApiKeyStore(UnhostDbContext context) : IOperatorApiKeyStore
{
    public async Task<OperatorApiKeyWithUser?> FindByHashWithUserAsync(
        string keyHash,
        CancellationToken cancellationToken = default)
    {
        var database = context;
        var hash = keyHash;
        var cancellation = cancellationToken;
        var apiKey = await database.OperatorUserApiKeys
            .AsNoTracking()
            .FirstOrDefaultAsync(k => k.KeyHash == hash, cancellation);
        if (apiKey is null)
            return null;

        var ownerId = apiKey.UserId;
        var user = await database.Operators
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == ownerId, cancellation);
        return user is null ? null : new OperatorApiKeyWithUser(apiKey, user);
    }

    public async Task<IReadOnlyList<OperatorUserApiKey>> ListByUserAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        var database = context;
        var ownerId = userId;
        var cancellation = cancellationToken;
        return await database.OperatorUserApiKeys
            .AsNoTracking()
            .Where(k => k.UserId == ownerId)
            .ToListAsync(cancellation);
    }

    public Task<OperatorUserApiKey?> FindByIdForUserAsync(
        string userId,
        string id,
        CancellationToken cancellationToken = default)
    {
        var database = context;
        var ownerId = userId;
        var keyId = id;
        var cancellation = cancellationToken;
        return database.OperatorUserApiKeys
            .AsNoTracking()
            .FirstOrDefaultAsync(k => k.Id == keyId && k.UserId == ownerId, cancellation);
    }

    public async Task AddAsync(
        OperatorUserApiKey apiKey,
        CancellationToken cancellationToken = default)
    {
        context.OperatorUserApiKeys.Add(apiKey);
        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> RevokeAsync(
        string userId,
        string id,
        long revokedAtMs,
        CancellationToken cancellationToken = default)
    {
        var rows = await context.Database.ExecuteSqlAsync(
            $"UPDATE OperatorUserApiKeys SET RevokedAt = {revokedAtMs} WHERE Id = {id} AND UserId = {userId} AND RevokedAt IS NULL",
            cancellationToken);
        return rows > 0;
    }

    public async Task<bool> DeleteInactiveAsync(
        string userId,
        string id,
        long nowMs,
        CancellationToken cancellationToken = default)
    {
        var rows = await context.Database.ExecuteSqlAsync(
            $"DELETE FROM OperatorUserApiKeys WHERE Id = {id} AND UserId = {userId} AND (RevokedAt IS NOT NULL OR (ExpiresAt IS NOT NULL AND ExpiresAt <= {nowMs}))",
            cancellationToken);
        return rows > 0;
    }

    public async Task TouchLastUsedAsync(
        string id,
        long nowMs,
        long minIntervalMs,
        CancellationToken cancellationToken = default)
    {
        if (minIntervalMs <= 0)
        {
            await context.Database.ExecuteSqlAsync(
                $"UPDATE OperatorUserApiKeys SET LastUsedAt = {nowMs} WHERE Id = {id} AND RevokedAt IS NULL AND (LastUsedAt IS NULL OR LastUsedAt < {nowMs})",
                cancellationToken);
            return;
        }

        var cutoffMs = nowMs - minIntervalMs;
        await context.Database.ExecuteSqlAsync(
            $"UPDATE OperatorUserApiKeys SET LastUsedAt = {nowMs} WHERE Id = {id} AND RevokedAt IS NULL AND (LastUsedAt IS NULL OR (LastUsedAt < {nowMs} AND LastUsedAt <= {cutoffMs}))",
            cancellationToken);
    }
}
