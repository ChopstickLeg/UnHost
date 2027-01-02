using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Unhost.GitHub.Models;

namespace Unhost.GitHub;

public sealed class GitHubClient : IGitHubClient
{
    private const int PageSize = 100;
    private const int MaxPages = 10;

    private readonly HttpClient _http;
    private readonly string _apiBaseUrl;

    public string WebBaseUrl { get; }

    public GitHubClient(HttpClient httpClient, GitHubClientOptions? options = null)
    {
        _http = httpClient;
        var effective = options ?? new GitHubClientOptions();
        _apiBaseUrl = effective.ApiBaseUrl.TrimEnd('/');
        WebBaseUrl = effective.WebBaseUrl.TrimEnd('/');
    }

    public async Task<GitHubAppManifestConversionResponse> ConvertAppManifestAsync(
        string code,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(code))
            throw new GitHubOperationException(400, "GitHub manifest callback code is missing.");

        var url = $"{_apiBaseUrl}/app-manifests/{Uri.EscapeDataString(code.Trim())}/conversions";
        using var request = CreateRequest(HttpMethod.Post, url, bearerToken: null);
        return await SendJsonAsync(
            request,
            GitHubJsonSerializerContext.Default.GitHubAppManifestConversionResponse,
            "converting GitHub App manifest",
            cancellationToken);
    }

    public async Task<GitHubAppInfo> GetAppAsync(
        long appId,
        string privateKeyPem,
        CancellationToken cancellationToken)
    {
        var jwt = GitHubAppJwtGenerator.CreateJwt(appId, privateKeyPem);
        var url = $"{_apiBaseUrl}/app";
        using var request = CreateRequest(HttpMethod.Get, url, jwt);
        return await SendJsonAsync(
            request,
            GitHubJsonSerializerContext.Default.GitHubAppInfo,
            "inspecting GitHub App",
            cancellationToken);
    }

    public async Task<GitHubInstallation[]> ListAppInstallationsAsync(
        long appId,
        string privateKeyPem,
        CancellationToken cancellationToken)
    {
        var jwt = GitHubAppJwtGenerator.CreateJwt(appId, privateKeyPem);
        var results = new List<GitHubInstallation>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var url = $"{_apiBaseUrl}/app/installations?per_page={PageSize}&page={page}";
            using var request = CreateRequest(HttpMethod.Get, url, jwt);
            var batch = await SendJsonAsync(
                request,
                GitHubJsonSerializerContext.Default.GitHubInstallationArray,
                "listing GitHub App installations",
                cancellationToken);

            results.AddRange(batch);
            if (batch.Length < PageSize)
                break;
        }

        return results.ToArray();
    }

    public async Task<GitHubInstallationAccessTokenResponse> CreateInstallationAccessTokenAsync(
        long appId,
        string privateKeyPem,
        long installationId,
        long[]? repositoryIds,
        CancellationToken cancellationToken)
    {
        if (installationId <= 0)
            throw new GitHubOperationException(400, "GitHub installation ID must be positive.");

        var jwt = GitHubAppJwtGenerator.CreateJwt(appId, privateKeyPem);
        var url = $"{_apiBaseUrl}/app/installations/{installationId}/access_tokens";
        using var request = CreateRequest(HttpMethod.Post, url, jwt);

        var body = repositoryIds is { Length: > 0 }
            ? new GitHubCreateInstallationTokenRequest(
                RepositoryIds: repositoryIds,
                Permissions: new Dictionary<string, string>(StringComparer.Ordinal) { ["contents"] = "read" })
            : new GitHubCreateInstallationTokenRequest();

        var json = JsonSerializer.Serialize(body, GitHubJsonSerializerContext.Default.GitHubCreateInstallationTokenRequest);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        return await SendJsonAsync(
            request,
            GitHubJsonSerializerContext.Default.GitHubInstallationAccessTokenResponse,
            "creating GitHub installation access token",
            cancellationToken);
    }

    public async Task<GitHubRepository[]> ListInstallationRepositoriesAsync(
        string installationToken,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(installationToken))
            throw new GitHubOperationException(422, "GitHub installation access token is missing.");

        var results = new List<GitHubRepository>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var url = $"{_apiBaseUrl}/installation/repositories?per_page={PageSize}&page={page}";
            using var request = CreateRequest(HttpMethod.Get, url, installationToken);
            var batch = await SendJsonAsync(
                request,
                GitHubJsonSerializerContext.Default.GitHubInstallationRepositoriesResponse,
                "listing GitHub repositories",
                cancellationToken);

            results.AddRange(batch.Repositories);
            if (batch.Repositories.Length < PageSize || results.Count >= batch.TotalCount)
                break;
        }

        return results.ToArray();
    }

    public async Task<GitHubBranch[]> ListRepositoryBranchesAsync(
        string installationToken,
        string owner,
        string repo,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(installationToken))
            throw new GitHubOperationException(422, "GitHub installation access token is missing.");

        var results = new List<GitHubBranch>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var url = $"{_apiBaseUrl}/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/branches?per_page={PageSize}&page={page}";
            using var request = CreateRequest(HttpMethod.Get, url, installationToken);
            var batch = await SendJsonAsync(
                request,
                GitHubJsonSerializerContext.Default.GitHubBranchArray,
                "listing GitHub repository branches",
                cancellationToken);

            results.AddRange(batch);
            if (batch.Length < PageSize)
                break;
        }

        return results.ToArray();
    }

    public async Task<GitHubDockerfileDiscoveryResult> ListRepositoryDockerfilesAsync(
        string installationToken,
        string owner,
        string repo,
        string gitRef,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(installationToken))
            throw new GitHubOperationException(422, "GitHub installation access token is missing.");

        var normalizedRef = gitRef?.Trim();
        if (string.IsNullOrEmpty(normalizedRef) || normalizedRef.Length > 256 || normalizedRef.Any(char.IsControl) || normalizedRef.Any(char.IsWhiteSpace))
            throw new GitHubOperationException(400, "Enter a valid Git branch, tag, or commit ref.");

        var refSegments = normalizedRef.Split('/');
        if (refSegments.Any(s => string.IsNullOrEmpty(s) || s is "." or ".."))
            throw new GitHubOperationException(400, "Enter a valid Git branch, tag, or commit ref.");

        var encodedRef = string.Join('/', refSegments.Select(Uri.EscapeDataString));
        var url = $"{_apiBaseUrl}/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/git/trees/{encodedRef}?recursive=1";
        using var request = CreateRequest(HttpMethod.Get, url, installationToken);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (TaskCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new GitHubOperationException(504, "Timed out while listing GitHub repository Dockerfiles.", error);
        }
        catch (HttpRequestException error)
        {
            throw new GitHubOperationException(502, "Could not reach GitHub while listing GitHub repository Dockerfiles.", error);
        }

        using (response)
        {
            // GitHub returns 409 Conflict ("Git Repository is empty.") for empty repositories.
            if (response.StatusCode == HttpStatusCode.Conflict)
                return new GitHubDockerfileDiscoveryResult([], false);

            if (!response.IsSuccessStatusCode)
            {
                var detail = await TryReadErrorMessageAsync(response, cancellationToken);
                var status = MapStatusCode(response.StatusCode);
                var message = string.IsNullOrWhiteSpace(detail)
                    ? $"GitHub returned {(int)response.StatusCode} while listing GitHub repository Dockerfiles."
                    : $"GitHub rejected request while listing GitHub repository Dockerfiles: {detail}";
                throw new GitHubOperationException(status, message);
            }

            const int maxTreeResponseBytes = 8 * 1024 * 1024;
            const int maxDiscoveredDockerfiles = 100;
            if (response.Content.Headers.ContentLength is > maxTreeResponseBytes)
                throw new GitHubOperationException(502, "GitHub repository tree response exceeded the 8 MiB limit.");

            GitHubGitTreeResponse? parsed;
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var buffer = new MemoryStream();
                var chunk = new byte[16 * 1024];
                var totalRead = 0;
                while (true)
                {
                    var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken);
                    if (read == 0)
                        break;
                    totalRead += read;
                    if (totalRead > maxTreeResponseBytes)
                        throw new GitHubOperationException(502, "GitHub repository tree response exceeded the 8 MiB limit.");
                    buffer.Write(chunk, 0, read);
                }
                buffer.Position = 0;
                parsed = await JsonSerializer.DeserializeAsync(
                    buffer,
                    GitHubJsonSerializerContext.Default.GitHubGitTreeResponse,
                    cancellationToken);
            }
            catch (JsonException error)
            {
                throw new GitHubOperationException(502, "GitHub returned invalid JSON while listing GitHub repository Dockerfiles.", error);
            }

            if (parsed is null || parsed.Tree is null)
                return new GitHubDockerfileDiscoveryResult([], false);

            var candidates = parsed.Tree
                .Where(entry =>
                    string.Equals(entry.Type, "blob", StringComparison.OrdinalIgnoreCase) &&
                    GitHubValidation.IsDockerfilePath(entry.Path))
                .Select(entry => entry.Path.Trim())
                .Distinct(StringComparer.Ordinal)
                .OrderBy(path => string.Equals(path, "Dockerfile", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(path => path.Count(c => c == '/'))
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                .Take(maxDiscoveredDockerfiles + 1)
                .ToArray();

            var truncated = parsed.Truncated || candidates.Length > maxDiscoveredDockerfiles;
            var discovered = candidates
                .Take(maxDiscoveredDockerfiles)
                .Select(path => new GitHubDockerfileLocation(path, GitHubValidation.GetSuggestedBuildContext(path)))
                .ToArray();

            return new GitHubDockerfileDiscoveryResult(discovered, truncated);
        }
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string? bearerToken)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Accept.ParseAdd(GitHubConstants.AcceptHeader);
        request.Headers.UserAgent.ParseAdd(GitHubConstants.UserAgent);
        request.Headers.Add("X-GitHub-Api-Version", GitHubConstants.ApiVersion);
        if (!string.IsNullOrEmpty(bearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }
        return request;
    }

    private async Task<T> SendJsonAsync<T>(
        HttpRequestMessage request,
        JsonTypeInfo<T> typeInfo,
        string actionDescription,
        CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (TaskCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new GitHubOperationException(504, $"Timed out while {actionDescription}.", error);
        }
        catch (HttpRequestException error)
        {
            throw new GitHubOperationException(502, $"Could not reach GitHub while {actionDescription}.", error);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var detail = await TryReadErrorMessageAsync(response, cancellationToken);
                var status = MapStatusCode(response.StatusCode);
                var message = string.IsNullOrWhiteSpace(detail)
                    ? $"GitHub returned {(int)response.StatusCode} while {actionDescription}."
                    : $"GitHub rejected request while {actionDescription}: {detail}";
                throw new GitHubOperationException(status, message);
            }

            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                var parsed = await JsonSerializer.DeserializeAsync(stream, typeInfo, cancellationToken);
                return parsed ?? throw new GitHubOperationException(502, $"GitHub returned an empty response while {actionDescription}.");
            }
            catch (JsonException error)
            {
                throw new GitHubOperationException(502, $"GitHub returned invalid JSON while {actionDescription}.", error);
            }
        }
    }

    private static async Task<string?> TryReadErrorMessageAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(text))
                return null;
            var parsed = JsonSerializer.Deserialize(text, GitHubJsonSerializerContext.Default.GitHubErrorResponse);
            var message = parsed?.Message?.Trim();
            if (!string.IsNullOrWhiteSpace(message))
                return message.Length <= 240 ? message : message[..240];
        }
        catch
        {
            // Ignore malformed error bodies.
        }
        return null;
    }

    private static int MapStatusCode(HttpStatusCode code) => code switch
    {
        HttpStatusCode.BadRequest => 400,
        HttpStatusCode.Unauthorized => 422,
        HttpStatusCode.Forbidden => 422,
        HttpStatusCode.NotFound => 404,
        HttpStatusCode.UnprocessableEntity => 422,
        HttpStatusCode.TooManyRequests => 429,
        HttpStatusCode.GatewayTimeout or HttpStatusCode.RequestTimeout => 504,
        _ => 502
    };
}
