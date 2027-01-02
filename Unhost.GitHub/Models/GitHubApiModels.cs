using System.Text.Json.Serialization;

namespace Unhost.GitHub.Models;

public sealed record GitHubAppInfo(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("slug")] string Slug,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("html_url")] string HtmlUrl,
    [property: JsonPropertyName("owner")] GitHubAccount? Owner);

public sealed record GitHubInstallation(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("account")] GitHubAccount? Account,
    [property: JsonPropertyName("app_id")] long AppId,
    [property: JsonPropertyName("target_type")] string? TargetType = null,
    [property: JsonPropertyName("repository_selection")] string? RepositorySelection = null,
    [property: JsonPropertyName("html_url")] string? HtmlUrl = null,
    [property: JsonPropertyName("suspended_at")] DateTimeOffset? SuspendedAt = null);

public sealed record GitHubCreateInstallationTokenRequest(
    [property: JsonPropertyName("repository_ids")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    long[]? RepositoryIds = null,
    [property: JsonPropertyName("permissions")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Dictionary<string, string>? Permissions = null);

public sealed record GitHubInstallationAccessTokenResponse(
    [property: JsonPropertyName("token")] string Token,
    [property: JsonPropertyName("expires_at")] DateTimeOffset ExpiresAt,
    [property: JsonPropertyName("repository_selection")] string? RepositorySelection = null)
{
    public override string ToString() => $"GitHubInstallationAccessTokenResponse(ExpiresAt={ExpiresAt:O})";
}

public sealed record GitHubInstallationRepositoriesResponse(
    [property: JsonPropertyName("total_count")] int TotalCount,
    [property: JsonPropertyName("repositories")] GitHubRepository[] Repositories);

public sealed record GitHubRepository(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("full_name")] string FullName,
    [property: JsonPropertyName("private")] bool Private,
    [property: JsonPropertyName("html_url")] string HtmlUrl,
    [property: JsonPropertyName("clone_url")] string CloneUrl,
    [property: JsonPropertyName("default_branch")] string DefaultBranch,
    [property: JsonPropertyName("archived")] bool Archived = false,
    [property: JsonPropertyName("disabled")] bool Disabled = false,
    [property: JsonPropertyName("owner")] GitHubAccount? Owner = null);

public sealed record GitHubBranchCommit(
    [property: JsonPropertyName("sha")] string Sha,
    [property: JsonPropertyName("url")] string? Url = null);

public sealed record GitHubBranch(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("commit")] GitHubBranchCommit Commit,
    [property: JsonPropertyName("protected")] bool Protected = false);

public sealed record GitHubTreeEntry(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("sha")] string? Sha = null);

public sealed record GitHubGitTreeResponse(
    [property: JsonPropertyName("sha")] string? Sha,
    [property: JsonPropertyName("tree")] GitHubTreeEntry[] Tree,
    [property: JsonPropertyName("truncated")] bool Truncated = false);

public sealed record GitHubDockerfileLocation(
    string Path,
    string SuggestedBuildContext);

public sealed record GitHubDockerfileDiscoveryResult(
    GitHubDockerfileLocation[] Dockerfiles,
    bool Truncated);

public sealed record GitHubErrorResponse(
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("documentation_url")] string? DocumentationUrl = null);
