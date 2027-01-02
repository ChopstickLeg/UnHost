namespace Unhost.Application.Models.Database;

public class GitHubManifestSession
{
    public required string State { get; init; }
    public required string OperatorUserId { get; init; }
    public required string AppName { get; init; }
    public string? Organization { get; init; }
    public required string PublicBaseUrl { get; init; }
    public required string WebhookRouteId { get; init; }
    public long CreatedAt { get; init; }
    public long ExpiresAt { get; init; }
}
