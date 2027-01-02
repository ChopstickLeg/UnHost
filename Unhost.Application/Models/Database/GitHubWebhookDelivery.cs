namespace Unhost.Application.Models.Database;

public class GitHubWebhookDelivery
{
    public required string Id { get; init; }
    public required string GitHubAppConnectionId { get; init; }
    public required string DeliveryId { get; init; }
    public required string EventName { get; init; }
    public long ReceiptSequence { get; init; }
    public long? RepositoryId { get; set; }
    public string? RepositoryFullName { get; set; }
    public string? Ref { get; set; }
    public string? BranchName { get; set; }
    public string? CommitSha { get; set; }
    public string? Pusher { get; set; }
    public required string Outcome { get; set; }
    public string? Detail { get; set; }
    public string? TriggeredBuildIdsJson { get; set; }
    public long ReceivedAt { get; init; }
}
