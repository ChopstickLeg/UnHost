namespace Unhost.Application.Models.DTO.Response;

public sealed record GitHubAppManifestResponse(
    string State,
    string SubmissionUrl,
    string ManifestJson,
    string WebhookUrl,
    long ExpiresAt);

public sealed record GitHubAppInstallationResponse(
    long InstallationId,
    string AccountLogin,
    string AccountType,
    string RepositorySelection,
    string? HtmlUrl,
    long? SuspendedAt,
    long SyncedAt);

public sealed record GitHubAppConnectionResponse(
    string Id,
    long GitHubAppId,
    string Name,
    string Slug,
    string OwnerLogin,
    string OwnerType,
    string HtmlUrl,
    string InstallUrl,
    string WebhookUrl,
    string PublicBaseUrl,
    GitHubAppInstallationResponse[] Installations,
    int LinkedApplicationCount,
    long CreatedAt,
    long UpdatedAt);

public sealed record GitHubRepositoryResponse(
    long Id,
    long InstallationId,
    string Name,
    string FullName,
    bool Private,
    string HtmlUrl,
    string CloneUrl,
    string DefaultBranch,
    bool Archived,
    bool Disabled);

public sealed record GitHubBranchResponse(
    string Name,
    string CommitSha,
    bool Protected);

public sealed record GitHubDockerfileResponse(
    string Path,
    string SuggestedBuildContext);

public sealed record GitHubDockerfileListResponse(
    GitHubDockerfileResponse[] Dockerfiles,
    bool Truncated);

public sealed record GitHubWebhookDeliveryResponse(
    string Id,
    string DeliveryId,
    string EventName,
    long? RepositoryId,
    string? RepositoryFullName,
    string? Ref,
    string? BranchName,
    string? CommitSha,
    string? Pusher,
    string Outcome,
    string? Detail,
    string[] TriggeredBuildIds,
    long ReceivedAt);

public sealed record GitHubWebhookReceiveResponse(
    string DeliveryId,
    string EventName,
    string Outcome,
    string? Detail,
    string[] TriggeredBuildIds);
