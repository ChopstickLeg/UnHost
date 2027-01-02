namespace Unhost.GitHub;

public static class GitHubConstants
{
    public const string DefaultApiBaseUrl = "https://api.github.com";
    public const string DefaultWebBaseUrl = "https://github.com";
    public const string ApiVersion = "2022-11-28";
    public const string AcceptHeader = "application/vnd.github+json";
    public const string UserAgent = "UnHost";
    public const string InstallationGitUsername = "x-access-token";

    public const string EventHeader = "X-GitHub-Event";
    public const string DeliveryHeader = "X-GitHub-Delivery";
    public const string Signature256Header = "X-Hub-Signature-256";

    public const string ZeroCommitSha = "0000000000000000000000000000000000000000";
}

public sealed class GitHubClientOptions
{
    public string ApiBaseUrl { get; init; } = GitHubConstants.DefaultApiBaseUrl;
    public string WebBaseUrl { get; init; } = GitHubConstants.DefaultWebBaseUrl;
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(20);
}
