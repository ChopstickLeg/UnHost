using System.Text.RegularExpressions;

namespace Unhost.Git;

public readonly record struct NormalizedGitRepository(
    string Url,
    string Origin,
    bool IsLoopbackHttp);

public static partial class GitBuildValidation
{
    public const string DefaultGitRef = "main";
    public const string DefaultDockerfilePath = "Dockerfile";
    public const string DefaultBuildContext = ".";

    public static NormalizedGitRepository ValidateRepositoryUrl(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            throw new GitOperationException(400, "Enter an HTTPS Git repository URL.");

        var trimmed = input.Trim();
        if (trimmed.Length > 1024)
            throw new GitOperationException(400, "Git repository URL cannot exceed 1024 characters.");

        if (trimmed.Any(char.IsControl) || trimmed.Any(char.IsWhiteSpace))
            throw new GitOperationException(400, "Git repository URL cannot contain whitespace or control characters.");

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            throw new GitOperationException(400, "Enter a valid HTTPS Git repository URL, such as https://github.com/org/repo.git.");

        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new GitOperationException(400, "Do not include credentials in the repository URL. Use the Git username and access token fields instead.");

        var isHttps = uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isLoopbackHttp = uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            IsLoopbackUri(uri);

        if (!isHttps && !isLoopbackHttp)
            throw new GitOperationException(400, "Only HTTPS Git repository URLs are supported (HTTP is only allowed for localhost).");

        if (string.IsNullOrEmpty(uri.Host) || uri.Port <= 0)
            throw new GitOperationException(400, "Enter a valid HTTPS Git repository URL with a host.");

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new GitOperationException(400, "Git repository URL cannot include a query string or fragment.");

        var path = uri.AbsolutePath;
        if (string.IsNullOrEmpty(path) || path == "/")
            throw new GitOperationException(400, "Git repository URL must include a repository path.");

        var schemeEnd = trimmed.IndexOf("://", StringComparison.Ordinal);
        var pathStart = schemeEnd >= 0 ? trimmed.IndexOf('/', schemeEnd + 3) : -1;
        var rawPath = pathStart >= 0 ? trimmed[pathStart..] : string.Empty;
        if (rawPath.Contains('\\', StringComparison.Ordinal) ||
            rawPath.Split('/').Any(segment => segment is "." or ".."))
            throw new GitOperationException(400, "Git repository URL contains an invalid path segment.");

        var host = uri.Host.ToLowerInvariant();
        if (uri.HostNameType == UriHostNameType.IPv6 && !host.StartsWith('['))
            host = $"[{host}]";

        var scheme = isLoopbackHttp ? "http" : "https";
        var authority = uri.IsDefaultPort ? host : $"{host}:{uri.Port}";
        var origin = $"{scheme}://{authority}";
        var normalizedPath = path.Length > 1 ? path.TrimEnd('/') : path;
        return new NormalizedGitRepository($"{origin}{normalizedPath}", origin, isLoopbackHttp);
    }

    public static string ExtractOriginOrFallback(string repositoryUrl)
    {
        if (Uri.TryCreate(repositoryUrl, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
        {
            var host = uri.Host.ToLowerInvariant();
            if (uri.HostNameType == UriHostNameType.IPv6 && !host.StartsWith('['))
                host = $"[{host}]";
            var scheme = uri.Scheme.ToLowerInvariant();
            var authority = uri.IsDefaultPort ? host : $"{host}:{uri.Port}";
            return $"{scheme}://{authority}";
        }

        return repositoryUrl;
    }

    public static string ValidateGitRef(string? input, bool allowDefault = false)
    {
        var trimmed = input?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            if (allowDefault)
                return DefaultGitRef;
            throw new GitOperationException(400, "Enter a Git branch, tag, or commit revision.");
        }

        if (trimmed.Length > 255)
            throw new GitOperationException(400, "Git revision cannot exceed 255 characters.");

        if (trimmed.StartsWith('-') || trimmed.StartsWith('/') || trimmed.EndsWith('/') || trimmed.EndsWith('.'))
            throw new GitOperationException(400, "Git revision contains invalid leading or trailing characters.");

        if (trimmed.Any(char.IsControl) || trimmed.Any(char.IsWhiteSpace))
            throw new GitOperationException(400, "Git revision cannot contain whitespace or control characters.");

        if (trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains("//", StringComparison.Ordinal) ||
            trimmed.Contains("@{", StringComparison.Ordinal) ||
            trimmed.EndsWith(".lock", StringComparison.Ordinal) ||
            trimmed.IndexOfAny(['~', '^', ':', '?', '*', '[', '\\']) >= 0)
        {
            throw new GitOperationException(400, "Git revision contains unsupported characters.");
        }

        return trimmed;
    }

    public static bool LooksLikeCommitSha(string gitRef) => HexCommitShaPattern().IsMatch(gitRef);

    public static bool IsFullCommitSha(string value) => FullCommitShaPattern().IsMatch(value);

    public static string ValidateBuildContext(string? input)
    {
        var trimmed = input?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed == ".")
            return DefaultBuildContext;

        return NormalizeRelativeRepoPath(trimmed, "Build context", allowDot: true);
    }

    public static string ValidateDockerfilePath(string? input)
    {
        var trimmed = input?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return DefaultDockerfilePath;

        return NormalizeRelativeRepoPath(trimmed, "Dockerfile path", allowDot: false);
    }

    private static string NormalizeRelativeRepoPath(string input, string fieldName, bool allowDot)
    {
        if (input.Length > 255)
            throw new GitOperationException(400, $"{fieldName} cannot exceed 255 characters.");

        if (input.Any(char.IsControl) || input.Contains('\0'))
            throw new GitOperationException(400, $"{fieldName} contains invalid control characters.");

        if (input.Contains('\\', StringComparison.Ordinal))
            throw new GitOperationException(400, $"{fieldName} must use forward slashes (/).");

        if (input.StartsWith('/') || (input.Length >= 2 && char.IsAsciiLetter(input[0]) && input[1] == ':'))
            throw new GitOperationException(400, $"{fieldName} must be a relative path inside the repository.");

        var rawSegments = input.Split('/');
        var cleaned = new List<string>(rawSegments.Length);
        foreach (var segment in rawSegments)
        {
            if (segment.Length == 0 || segment == ".")
                continue;
            if (segment == "..")
                throw new GitOperationException(400, $"{fieldName} cannot traverse parent directories ('..').");
            cleaned.Add(segment);
        }

        if (cleaned.Count == 0)
        {
            if (allowDot)
                return DefaultBuildContext;
            throw new GitOperationException(400, $"Enter a valid relative {fieldName.ToLowerInvariant()}, such as Dockerfile.");
        }

        return string.Join('/', cleaned);
    }

    public static string ValidateTargetRepository(string? input)
    {
        var trimmed = input?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 255)
            throw new GitOperationException(400, "Enter a target image repository, such as ghcr.io/org/my-app.");

        if (trimmed.Contains('@', StringComparison.Ordinal))
            throw new GitOperationException(400, "Enter the target repository without a tag or digest (for example, ghcr.io/org/my-app). UnHost tags each build automatically and deploys by digest.");

        // Check for an explicit tag after the last slash (distinguishing registry:port/repo from repo:tag).
        var lastSlash = trimmed.LastIndexOf('/');
        var lastColon = trimmed.LastIndexOf(':');
        if (lastColon > lastSlash)
            throw new GitOperationException(400, "Enter the target repository without a tag or digest (for example, ghcr.io/org/my-app). UnHost tags each build automatically and deploys by digest.");

        if (!TargetRepositoryPattern().IsMatch(trimmed))
            throw new GitOperationException(400, "Enter a valid lowercase target image repository, such as ghcr.io/org/my-app or localhost:5000/my-app.");

        return trimmed;
    }

    public static (string? Username, string? Token) ValidateGitCredentials(string? username, string? token)
    {
        var trimmedUser = string.IsNullOrWhiteSpace(username) ? null : username.Trim();
        var hasToken = !string.IsNullOrEmpty(token);

        if (!hasToken && trimmedUser is null)
            return (null, null);

        if (hasToken && trimmedUser is null)
            throw new GitOperationException(400, "Enter a Git username alongside the access token (for example, x-access-token or your Git username).");

        if (trimmedUser is not null)
        {
            if (trimmedUser.Length > 255 || trimmedUser.Contains(':', StringComparison.Ordinal) || trimmedUser.Any(char.IsControl))
                throw new GitOperationException(400, "Git username cannot exceed 255 characters or contain colons or control characters.");
        }

        if (hasToken)
        {
            if (token!.Length > 4096 || token.Any(c => c is '\r' or '\n' or '\0'))
                throw new GitOperationException(400, "Git access token cannot exceed 4096 characters or contain line breaks.");
        }

        return (trimmedUser, token);
    }

    private static bool IsLoopbackUri(Uri uri) =>
        uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\A[0-9a-fA-F]{7,40}\z", RegexOptions.CultureInvariant)]
    private static partial Regex HexCommitShaPattern();

    [GeneratedRegex(@"\A[0-9a-f]{40}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FullCommitShaPattern();

    [GeneratedRegex(@"\A(?:(?:[A-Za-z0-9][A-Za-z0-9.-]*|\[[0-9A-Fa-f:]+\])(?::[0-9]+)?/)?[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*(?:/[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*)*\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex TargetRepositoryPattern();
}
