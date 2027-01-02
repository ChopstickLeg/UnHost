using System.Text.Json;
using System.Text.RegularExpressions;
using Unhost.GitHub.Models;

namespace Unhost.GitHub;

public static partial class GitHubValidation
{
    public const int MaxAppNameLength = 34;

    public static string ValidateAppName(string? input)
    {
        var trimmed = input?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new GitHubOperationException(400, "Enter a name for the GitHub App.");

        if (trimmed.Length > MaxAppNameLength)
            throw new GitHubOperationException(400, $"GitHub App name cannot exceed {MaxAppNameLength} characters.");

        if (!AppNamePattern().IsMatch(trimmed))
            throw new GitHubOperationException(400, "GitHub App name may only contain letters, digits, spaces, hyphens, and underscores.");

        return trimmed;
    }

    public static string? ValidateOrganization(string? input)
    {
        var trimmed = input?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;

        if (trimmed.Length > 39 || !OrganizationPattern().IsMatch(trimmed))
            throw new GitHubOperationException(400, "Enter a valid GitHub organization slug (letters, digits, and single hyphens).");

        return trimmed;
    }

    public static string ValidatePublicBaseUrl(string? input)
    {
        var trimmed = input?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new GitHubOperationException(400, "Enter the public URL where GitHub can reach this UnHost instance.");

        if (trimmed.Length > 512 || trimmed.Any(char.IsControl) || trimmed.Any(char.IsWhiteSpace))
            throw new GitHubOperationException(400, "Public URL cannot contain whitespace, control characters, or exceed 512 characters.");

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            throw new GitHubOperationException(400, "Enter a valid public URL, such as https://unhost.example.com.");

        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new GitHubOperationException(400, "Public URL cannot include credentials, query strings, or fragments.");

        var isHttps = uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isLoopbackHttp = uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));

        if (!isHttps && !isLoopbackHttp)
            throw new GitHubOperationException(400, "Public URL must use HTTPS (HTTP is only allowed for localhost).");

        if (string.IsNullOrEmpty(uri.Host) || uri.Port <= 0)
            throw new GitHubOperationException(400, "Enter a valid public URL with a host.");

        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.Length > 0 && path != "/")
            throw new GitHubOperationException(400, "Enter the root public URL of UnHost without a subpath.");

        var scheme = isLoopbackHttp ? "http" : "https";
        var host = uri.Host.ToLowerInvariant();
        if (uri.HostNameType == UriHostNameType.IPv6 && !host.StartsWith('['))
            host = $"[{host}]";
        var authority = uri.IsDefaultPort ? host : $"{host}:{uri.Port}";
        return $"{scheme}://{authority}";
    }

    public static (string Owner, string Repo) ParseRepositoryFullName(string? fullName)
    {
        var trimmed = fullName?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new GitHubOperationException(400, "Enter a GitHub repository full name (owner/repo).");

        var parts = trimmed.Split('/');
        if (parts.Length != 2 ||
            !RepoSegmentPattern().IsMatch(parts[0]) ||
            !RepoSegmentPattern().IsMatch(parts[1]) ||
            parts[0] is "." or ".." ||
            parts[1] is "." or "..")
        {
            throw new GitHubOperationException(400, "Repository full name must be in the format 'owner/repo'.");
        }

        return (parts[0], parts[1]);
    }

    public static bool IsDockerfilePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return false;

        var normalized = relativePath.Trim();
        if (normalized.Length > 512 || normalized.StartsWith('/') || normalized.Contains('\\') || normalized.Any(char.IsControl))
            return false;

        var segments = normalized.Split('/');
        foreach (var segment in segments)
        {
            if (string.IsNullOrWhiteSpace(segment) || segment is "." or "..")
                return false;
        }

        var fileName = segments[^1];
        return string.Equals(fileName, "Dockerfile", StringComparison.OrdinalIgnoreCase) ||
               fileName.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".Dockerfile", StringComparison.OrdinalIgnoreCase);
    }

    public static string GetSuggestedBuildContext(string dockerfilePath)
    {
        var lastSlash = dockerfilePath.LastIndexOf('/');
        return lastSlash <= 0 ? "." : dockerfilePath[..lastSlash];
    }

    public static GitHubAppManifest BuildAppManifest(string appName, string publicBaseUrl, string webhookRouteId)
    {
        var normalizedBase = ValidatePublicBaseUrl(publicBaseUrl);
        var encodedRouteId = Uri.EscapeDataString(webhookRouteId);

        return new GitHubAppManifest(
            Name: appName,
            Url: normalizedBase,
            HookAttributes: new GitHubAppManifestHookAttributes(
                Url: $"{normalizedBase}/api/webhooks/github/{encodedRouteId}",
                Active: true),
            RedirectUrl: $"{normalizedBase}/api/github/apps/callback",
            SetupUrl: $"{normalizedBase}/api/github/apps/{encodedRouteId}/setup",
            Public: false,
            DefaultPermissions: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["contents"] = "read",
                ["metadata"] = "read"
            },
            DefaultEvents: ["push"]);
    }

    public static string SerializeManifest(GitHubAppManifest manifest) =>
        JsonSerializer.Serialize(manifest, GitHubJsonSerializerContext.Default.GitHubAppManifest);

    public static string BuildManifestSubmissionUrl(string webBaseUrl, string? organization, string state)
    {
        var root = webBaseUrl.TrimEnd('/');
        var encodedState = Uri.EscapeDataString(state);
        return string.IsNullOrWhiteSpace(organization)
            ? $"{root}/settings/apps/new?state={encodedState}"
            : $"{root}/organizations/{Uri.EscapeDataString(organization)}/settings/apps/new?state={encodedState}";
    }

    public static string BuildInstallUrl(string webBaseUrl, string slug) =>
        $"{webBaseUrl.TrimEnd('/')}/apps/{Uri.EscapeDataString(slug)}/installations/new";

    public static string BuildWebhookUrl(string publicBaseUrl, string webhookRouteId) =>
        $"{publicBaseUrl.TrimEnd('/')}/api/webhooks/github/{Uri.EscapeDataString(webhookRouteId)}";

    public static string NormalizeCloneUrl(string webBaseUrl, string owner, string repo) =>
        $"{webBaseUrl.TrimEnd('/')}/{owner}/{repo}.git";

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9 _-]{0,33}\z", RegexOptions.CultureInvariant)]
    private static partial Regex AppNamePattern();

    [GeneratedRegex(@"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?\z", RegexOptions.CultureInvariant)]
    private static partial Regex OrganizationPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9._-]{1,100}\z", RegexOptions.CultureInvariant)]
    private static partial Regex RepoSegmentPattern();
}
