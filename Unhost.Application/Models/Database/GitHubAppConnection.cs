namespace Unhost.Application.Models.Database;

public class GitHubAppConnection
{
    public required string Id { get; init; }
    public required long GitHubAppId { get; init; }
    public required string Name { get; set; }
    public required string Slug { get; set; }
    public required string OwnerLogin { get; set; }
    public required string OwnerType { get; set; }
    public required string HtmlUrl { get; set; }
    public required string PublicBaseUrl { get; set; }
    public required string ClientId { get; set; }
    public required string EncryptedClientSecret { get; set; }
    public required string EncryptedPrivateKeyPem { get; set; }
    public required string EncryptedWebhookSecret { get; set; }
    public long CreatedAt { get; init; }
    public long UpdatedAt { get; set; }
}
