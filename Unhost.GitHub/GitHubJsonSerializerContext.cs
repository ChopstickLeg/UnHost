using System.Text.Json.Serialization;
using Unhost.GitHub.Models;

namespace Unhost.GitHub;

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(GitHubAppManifest))]
[JsonSerializable(typeof(GitHubAppManifestConversionResponse))]
[JsonSerializable(typeof(GitHubAppInfo))]
[JsonSerializable(typeof(GitHubInstallation))]
[JsonSerializable(typeof(GitHubInstallation[]))]
[JsonSerializable(typeof(GitHubCreateInstallationTokenRequest))]
[JsonSerializable(typeof(GitHubInstallationAccessTokenResponse))]
[JsonSerializable(typeof(GitHubInstallationRepositoriesResponse))]
[JsonSerializable(typeof(GitHubRepository))]
[JsonSerializable(typeof(GitHubRepository[]))]
[JsonSerializable(typeof(GitHubBranch))]
[JsonSerializable(typeof(GitHubBranch[]))]
[JsonSerializable(typeof(GitHubTreeEntry))]
[JsonSerializable(typeof(GitHubTreeEntry[]))]
[JsonSerializable(typeof(GitHubGitTreeResponse))]
[JsonSerializable(typeof(GitHubErrorResponse))]
[JsonSerializable(typeof(GitHubPushWebhookPayload))]
[JsonSerializable(typeof(GitHubInstallationWebhookPayload))]
[JsonSerializable(typeof(GitHubJwtPayload))]
public partial class GitHubJsonSerializerContext : JsonSerializerContext;

public sealed record GitHubJwtPayload(
    [property: JsonPropertyName("iat")] long IssuedAt,
    [property: JsonPropertyName("exp")] long ExpiresAt,
    [property: JsonPropertyName("iss")] string Issuer);
