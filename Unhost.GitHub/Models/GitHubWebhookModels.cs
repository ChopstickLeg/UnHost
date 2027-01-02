using System.Text.Json.Serialization;

namespace Unhost.GitHub.Models;

public sealed record GitHubPushWebhookPayload(
    [property: JsonPropertyName("ref")] string? Ref,
    [property: JsonPropertyName("before")] string? Before,
    [property: JsonPropertyName("after")] string? After,
    [property: JsonPropertyName("created")] bool Created,
    [property: JsonPropertyName("deleted")] bool Deleted,
    [property: JsonPropertyName("forced")] bool Forced,
    [property: JsonPropertyName("head_commit")] GitHubWebhookCommit? HeadCommit,
    [property: JsonPropertyName("pusher")] GitHubWebhookPusher? Pusher,
    [property: JsonPropertyName("sender")] GitHubWebhookSender? Sender,
    [property: JsonPropertyName("repository")] GitHubWebhookRepository? Repository,
    [property: JsonPropertyName("installation")] GitHubWebhookInstallation? Installation);

public sealed record GitHubWebhookRepository(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("full_name")] string FullName,
    [property: JsonPropertyName("private")] bool Private,
    [property: JsonPropertyName("html_url")] string? HtmlUrl,
    [property: JsonPropertyName("clone_url")] string? CloneUrl,
    [property: JsonPropertyName("default_branch")] string? DefaultBranch);

public sealed record GitHubWebhookInstallation(
    [property: JsonPropertyName("id")] long Id);

public sealed record GitHubWebhookCommit(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("timestamp")] string? Timestamp,
    [property: JsonPropertyName("url")] string? Url,
    [property: JsonPropertyName("author")] GitHubWebhookCommitAuthor? Author);

public sealed record GitHubWebhookCommitAuthor(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("email")] string? Email,
    [property: JsonPropertyName("username")] string? Username);

public sealed record GitHubWebhookPusher(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("email")] string? Email);

public sealed record GitHubWebhookSender(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("login")] string Login);

public sealed record GitHubInstallationWebhookPayload(
    [property: JsonPropertyName("action")] string? Action,
    [property: JsonPropertyName("installation")] GitHubInstallation? Installation,
    [property: JsonPropertyName("sender")] GitHubWebhookSender? Sender);

public sealed record ParsedGitHubPushEvent(
    string DeliveryId,
    long RepositoryId,
    string RepositoryFullName,
    string? CloneUrl,
    string Ref,
    string? BranchName,
    string CommitSha,
    bool IsDeleted,
    string? PusherName,
    string? CommitMessage,
    long? InstallationId);
