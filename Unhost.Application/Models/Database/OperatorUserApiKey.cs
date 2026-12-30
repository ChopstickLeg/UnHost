namespace Unhost.Application.Models.Database;

// Non-sealed for EF Core 11 precompiled query materialization under Native AOT.
public class OperatorUserApiKey
{
    public string Id { get; set; } = string.Empty;
    public required string UserId { get; set; }

    public required string Name { get; set; }
    public required string KeyPrefix { get; set; }
    public required string KeyHash { get; set; }
    public required string Scope { get; set; }
    public long CreatedAt { get; set; }
    public long? ExpiresAt { get; set; }
    public long? RevokedAt { get; set; }
    public long? LastUsedAt { get; set; }
}
