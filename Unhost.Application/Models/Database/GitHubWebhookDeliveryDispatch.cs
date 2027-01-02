namespace Unhost.Application.Models.Database;

public class GitHubWebhookDeliveryDispatch
{
    public required string GitHubAppConnectionId { get; init; }
    public required string DeliveryId { get; init; }
    public required string SwarmId { get; init; }
    public required string ApplicationName { get; init; }
    public string? BuildId { get; init; }
    public long DispatchedAt { get; init; }
}
