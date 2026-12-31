using System.Security.Cryptography;
using System.Text;
using Unhost.Application.Models.Database;
using Unhost.Application.Models.DTO.Request;
using Unhost.Application.Models.DTO.Response;

namespace Unhost.Application;

public sealed record ValidatedOperatorApiKey(
    string KeyId,
    string KeyName,
    string UserId,
    string? UserEmail,
    string Scope);

public sealed class OperatorApiKeys(IOperatorApiKeyStore store, TimeProvider? timeProvider = null)
{
    public const string TokenPrefix = "unhost_";
    public const string ReadScope = "read";
    public const string WriteScope = "write";
    public const int MaxNameLength = 100;
    public const int MaxExpirationDays = 3650;
    private const int KeyPrefixDisplayLength = 15;
    private const long ReadTouchMinIntervalMs = 60_000;

    private TimeProvider Clock => timeProvider ?? TimeProvider.System;

    public static string HashToken(string rawToken) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));

    public async Task<ValidatedOperatorApiKey?> ValidateTokenAsync(
        string rawToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken) ||
            !rawToken.StartsWith(TokenPrefix, StringComparison.Ordinal) ||
            rawToken.Length <= TokenPrefix.Length)
        {
            return null;
        }

        var keyHash = HashToken(rawToken);
        var match = await store.FindByHashWithUserAsync(keyHash, cancellationToken);
        if (match is null)
            return null;

        var record = match.ApiKey;
        var user = match.User;

        var now = Clock.GetUtcNow();
        var nowMs = now.ToUnixTimeMilliseconds();

        if (record.RevokedAt is not null)
            return null;

        if (record.ExpiresAt is { } expiresAt && expiresAt <= nowMs)
            return null;

        if (user.LockoutEnabled &&
            user.LockoutEnd is { } lockoutEnd &&
            lockoutEnd > now)
        {
            return null;
        }

        var scope = NormalizeStoredScope(record.Scope);
        if (scope is null)
            return null;

        return new ValidatedOperatorApiKey(
            record.Id,
            record.Name,
            record.UserId,
            user.Email,
            scope);
    }

    public async Task<OperatorApiKeyResponse[]> ListAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        var nowMs = Clock.GetUtcNow().ToUnixTimeMilliseconds();
        var keys = await store.ListByUserAsync(userId, cancellationToken);
        return keys
            .OrderByDescending(k => k.CreatedAt)
            .ThenBy(k => k.Name, StringComparer.OrdinalIgnoreCase)
            .Select(k => ToResponse(k, nowMs))
            .ToArray();
    }

    public async Task<CreateOperatorApiKeyResponse> CreateAsync(
        string userId,
        CreateOperatorApiKeyRequest request,
        CancellationToken cancellationToken = default)
    {
        var name = ValidateName(request.Name);
        var scope = ValidateScope(request.Scope);

        var now = Clock.GetUtcNow();
        var nowMs = now.ToUnixTimeMilliseconds();
        long? expiresAtMs = null;

        if (request.ExpiresInDays is { } days)
        {
            if (days is < 1 or > MaxExpirationDays)
                throw new ApplicationProblem(400, $"Expiration must be between 1 and {MaxExpirationDays} days, or omitted for no expiration.");

            expiresAtMs = now.AddDays(days).ToUnixTimeMilliseconds();
        }

        var rawSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        var rawToken = TokenPrefix + rawSecret;
        var keyPrefix = rawToken.Length >= KeyPrefixDisplayLength
            ? rawToken[..KeyPrefixDisplayLength]
            : rawToken;

        var entity = new OperatorUserApiKey
        {
            Id = Guid.CreateVersion7().ToString("N"),
            UserId = userId,
            Name = name,
            KeyPrefix = keyPrefix,
            KeyHash = HashToken(rawToken),
            Scope = scope,
            CreatedAt = nowMs,
            ExpiresAt = expiresAtMs
        };

        await store.AddAsync(entity, cancellationToken);
        return new CreateOperatorApiKeyResponse(ToResponse(entity, nowMs), rawToken);
    }

    public async Task<OperatorApiKeyResponse> RevokeAsync(
        string userId,
        string id,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new ApplicationProblem(404, "The API key was not found.");

        var nowMs = Clock.GetUtcNow().ToUnixTimeMilliseconds();
        await store.RevokeAsync(userId, id, nowMs, cancellationToken);

        var updated = await store.FindByIdForUserAsync(userId, id, cancellationToken)
            ?? throw new ApplicationProblem(404, "The API key was not found.");

        return ToResponse(updated, nowMs);
    }

    public async Task DeleteAsync(
        string userId,
        string id,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new ApplicationProblem(404, "The API key was not found.");

        var nowMs = Clock.GetUtcNow().ToUnixTimeMilliseconds();
        if (await store.DeleteInactiveAsync(userId, id, nowMs, cancellationToken))
            return;

        var existing = await store.FindByIdForUserAsync(userId, id, cancellationToken);
        if (existing is null)
            throw new ApplicationProblem(404, "The API key was not found.");

        throw new ApplicationProblem(409, "Revoke this API key before deleting it.");
    }

    public Task TouchLastUsedAsync(
        string keyId,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        var nowMs = Clock.GetUtcNow().ToUnixTimeMilliseconds();
        var minIntervalMs = force ? 0 : ReadTouchMinIntervalMs;
        return store.TouchLastUsedAsync(keyId, nowMs, minIntervalMs, cancellationToken);
    }

    private static string ValidateName(string? raw)
    {
        var trimmed = raw?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            throw new ApplicationProblem(400, "Enter a descriptive name for the API key.");
        if (trimmed.Length > MaxNameLength)
            throw new ApplicationProblem(400, $"API key name must be {MaxNameLength} characters or fewer.");
        if (trimmed.Any(char.IsControl))
            throw new ApplicationProblem(400, "API key name cannot contain control characters.");
        return trimmed;
    }

    private static string ValidateScope(string? raw)
    {
        var normalized = NormalizeStoredScope(raw?.Trim());
        if (normalized is null)
            throw new ApplicationProblem(400, "Choose API key scope 'read' or 'write'.");
        return normalized;
    }

    private static string? NormalizeStoredScope(string? raw)
    {
        if (string.Equals(raw, ReadScope, StringComparison.OrdinalIgnoreCase))
            return ReadScope;
        if (string.Equals(raw, WriteScope, StringComparison.OrdinalIgnoreCase))
            return WriteScope;
        return null;
    }

    private static OperatorApiKeyResponse ToResponse(OperatorUserApiKey key, long nowMs)
    {
        var status = key.RevokedAt is not null
            ? "revoked"
            : key.ExpiresAt is { } exp && exp <= nowMs
                ? "expired"
                : "active";

        return new OperatorApiKeyResponse(
            key.Id,
            key.Name,
            key.KeyPrefix,
            key.Scope,
            status,
            DateTimeOffset.FromUnixTimeMilliseconds(key.CreatedAt),
            key.ExpiresAt is { } e ? DateTimeOffset.FromUnixTimeMilliseconds(e) : null,
            key.RevokedAt is { } r ? DateTimeOffset.FromUnixTimeMilliseconds(r) : null,
            key.LastUsedAt is { } u ? DateTimeOffset.FromUnixTimeMilliseconds(u) : null);
    }
}
