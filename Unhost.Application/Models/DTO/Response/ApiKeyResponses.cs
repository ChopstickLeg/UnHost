namespace Unhost.Application.Models.DTO.Response;

public sealed record OperatorApiKeyResponse(
    string Id,
    string Name,
    string KeyPrefix,
    string Scope,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? RevokedAt,
    DateTimeOffset? LastUsedAt);

public sealed record CreateOperatorApiKeyResponse(
    OperatorApiKeyResponse Key,
    string Token)
{
    public override string ToString() => nameof(CreateOperatorApiKeyResponse);
}
