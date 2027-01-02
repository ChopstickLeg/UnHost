using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;

namespace Unhost.Registry;

public sealed record InternalRegistryProbeResult(bool Reachable, string? Error);

public sealed record InternalRegistryManifestInfo(string Digest, long ContentLength);

public interface IInternalRegistryClient
{
    Task<InternalRegistryProbeResult> ProbeAsync(
        Uri endpoint, string username, string password, CancellationToken cancellationToken);

    Task<string[]> ListRepositoriesAsync(
        Uri endpoint, string username, string password, CancellationToken cancellationToken);

    Task<string[]> ListTagsAsync(
        Uri endpoint, string username, string password, string repository, CancellationToken cancellationToken);

    Task<InternalRegistryManifestInfo?> HeadManifestAsync(
        Uri endpoint, string username, string password, string repository, string reference, CancellationToken cancellationToken);

    Task<bool> DeleteManifestAsync(
        Uri endpoint, string username, string password, string repository, string digest, CancellationToken cancellationToken);

    Task<HttpResponseMessage> SendReadOnlyProxyAsync(
        Uri endpoint,
        string method,
        string pathAndQuery,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellationToken);
}

public sealed class InternalRegistryClient : IInternalRegistryClient, IDisposable
{
    private const string ManifestAcceptHeader =
        "application/vnd.docker.distribution.manifest.v2+json, " +
        "application/vnd.docker.distribution.manifest.list.v2+json, " +
        "application/vnd.oci.image.manifest.v1+json, " +
        "application/vnd.oci.image.index.v1+json";

    private static readonly HashSet<string> AllowedProxyRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization",
        "Accept",
        "Range",
        "If-None-Match"
    };

    private readonly HttpClient _controlHttp;
    private readonly HttpClient _proxyHttp;

    public InternalRegistryClient()
        : this(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        })
    {
    }

    public InternalRegistryClient(HttpMessageHandler handler)
    {
        _controlHttp = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        _proxyHttp = new HttpClient(handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public async Task<InternalRegistryProbeResult> ProbeAsync(
        Uri endpoint, string username, string password, CancellationToken cancellationToken)
    {
        try
        {
            using var request = CreateAuthedRequest(HttpMethod.Get, new Uri(endpoint, "/v2/"), username, password);
            using var response = await _controlHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.IsSuccessStatusCode)
                return new InternalRegistryProbeResult(true, null);

            return new InternalRegistryProbeResult(
                false,
                response.StatusCode == HttpStatusCode.Unauthorized
                    ? "Internal registry rejected UnHost's credentials. Repair or rotate internal registry credentials."
                    : $"Internal registry returned HTTP {(int)response.StatusCode}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new InternalRegistryProbeResult(false, $"Internal registry is unreachable: {ex.Message}");
        }
    }

    public async Task<string[]> ListRepositoriesAsync(
        Uri endpoint, string username, string password, CancellationToken cancellationToken)
    {
        var results = new List<string>();
        var nextUri = new Uri(endpoint, "/v2/_catalog?n=100");
        var seenPages = 0;

        while (nextUri is not null && seenPages++ < 100)
        {
            using var request = CreateAuthedRequest(HttpMethod.Get, nextUri, username, password);
            using var response = await _controlHttp.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new RegistryOperationException(
                    (int)response.StatusCode,
                    $"Internal registry catalog query failed (HTTP {(int)response.StatusCode}).");
            }

            var page = await response.Content.ReadFromJsonAsync(
                InternalRegistryJsonContext.Default.CatalogResponse, cancellationToken);
            if (page?.Repositories is { Length: > 0 })
                results.AddRange(page.Repositories.Where(r => !string.IsNullOrWhiteSpace(r)));

            nextUri = TryParseNextLink(endpoint, response);
        }

        return results.Distinct(StringComparer.Ordinal).OrderBy(r => r, StringComparer.Ordinal).ToArray();
    }

    public async Task<string[]> ListTagsAsync(
        Uri endpoint, string username, string password, string repository, CancellationToken cancellationToken)
    {
        var results = new List<string>();
        var nextUri = new Uri(endpoint, $"/v2/{EscapeRepositoryPath(repository)}/tags/list?n=100");
        var seenPages = 0;

        while (nextUri is not null && seenPages++ < 100)
        {
            using var request = CreateAuthedRequest(HttpMethod.Get, nextUri, username, password);
            using var response = await _controlHttp.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return [];
            if (!response.IsSuccessStatusCode)
            {
                throw new RegistryOperationException(
                    (int)response.StatusCode,
                    $"Internal registry tag list failed for '{repository}' (HTTP {(int)response.StatusCode}).");
            }

            var page = await response.Content.ReadFromJsonAsync(
                InternalRegistryJsonContext.Default.TagListResponse, cancellationToken);
            if (page?.Tags is { Length: > 0 })
                results.AddRange(page.Tags.Where(t => !string.IsNullOrWhiteSpace(t)));

            nextUri = TryParseNextLink(endpoint, response);
        }

        return results.Distinct(StringComparer.Ordinal).ToArray();
    }

    public async Task<InternalRegistryManifestInfo?> HeadManifestAsync(
        Uri endpoint, string username, string password, string repository, string reference, CancellationToken cancellationToken)
    {
        var uri = new Uri(endpoint, $"/v2/{EscapeRepositoryPath(repository)}/manifests/{Uri.EscapeDataString(reference)}");
        using var request = CreateAuthedRequest(HttpMethod.Head, uri, username, password);
        request.Headers.TryAddWithoutValidation("Accept", ManifestAcceptHeader);

        using var response = await _controlHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (!response.IsSuccessStatusCode)
        {
            throw new RegistryOperationException(
                (int)response.StatusCode,
                $"Internal registry manifest lookup failed for '{repository}:{reference}' (HTTP {(int)response.StatusCode}).");
        }

        if (!response.Headers.TryGetValues("Docker-Content-Digest", out var digestValues))
            return null;

        var digest = digestValues.FirstOrDefault()?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(digest))
            return null;

        var length = response.Content.Headers.ContentLength ?? 0;
        return new InternalRegistryManifestInfo(digest, length);
    }

    public async Task<bool> DeleteManifestAsync(
        Uri endpoint, string username, string password, string repository, string digest, CancellationToken cancellationToken)
    {
        var uri = new Uri(endpoint, $"/v2/{EscapeRepositoryPath(repository)}/manifests/{Uri.EscapeDataString(digest)}");
        using var request = CreateAuthedRequest(HttpMethod.Delete, uri, username, password);
        using var response = await _controlHttp.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;
        if (!response.IsSuccessStatusCode)
        {
            throw new RegistryOperationException(
                (int)response.StatusCode,
                $"Internal registry manifest deletion failed for '{repository}@{digest}' (HTTP {(int)response.StatusCode}).");
        }

        return true;
    }

    public async Task<HttpResponseMessage> SendReadOnlyProxyAsync(
        Uri endpoint,
        string method,
        string pathAndQuery,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellationToken)
    {
        var httpMethod = method.ToUpperInvariant() switch
        {
            "GET" => HttpMethod.Get,
            "HEAD" => HttpMethod.Head,
            _ => throw new ArgumentException("Only GET and HEAD methods are permitted on the internal registry tunnel.", nameof(method))
        };

        if (!IsSafeV2Path(pathAndQuery))
            throw new ArgumentException("Invalid registry path.", nameof(pathAndQuery));

        var uri = new Uri(endpoint, pathAndQuery);
        using var request = new HttpRequestMessage(httpMethod, uri);
        foreach (var pair in headers)
        {
            if (AllowedProxyRequestHeaders.Contains(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
            {
                request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
            }
        }

        return await _proxyHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    public static bool IsSafeV2Path(string? pathAndQuery)
    {
        if (string.IsNullOrWhiteSpace(pathAndQuery))
            return false;
        if (!pathAndQuery.StartsWith('/') || pathAndQuery.StartsWith("//", StringComparison.Ordinal))
            return false;
        if (pathAndQuery.Contains("..", StringComparison.Ordinal) ||
            pathAndQuery.Contains("%2e", StringComparison.OrdinalIgnoreCase) ||
            pathAndQuery.Contains("%2f", StringComparison.OrdinalIgnoreCase) ||
            pathAndQuery.Contains("%5c", StringComparison.OrdinalIgnoreCase) ||
            pathAndQuery.Contains("%00", StringComparison.OrdinalIgnoreCase) ||
            pathAndQuery.IndexOfAny(['\\', '\r', '\n', '\0', '#']) >= 0 ||
            pathAndQuery.Any(char.IsControl))
        {
            return false;
        }

        if (!Uri.TryCreate(new Uri("http://registry.invalid"), pathAndQuery, out var resolved))
            return false;
        if (!string.Equals(resolved.Host, "registry.invalid", StringComparison.Ordinal))
            return false;

        var absPath = resolved.AbsolutePath;
        return absPath.Equals("/v2", StringComparison.Ordinal) ||
               absPath.StartsWith("/v2/", StringComparison.Ordinal);
    }

    private static HttpRequestMessage CreateAuthedRequest(HttpMethod method, Uri uri, string username, string password)
    {
        var request = new HttpRequestMessage(method, uri);
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", encoded);
        return request;
    }

    private static string EscapeRepositoryPath(string repository) =>
        string.Join('/', repository.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));

    private static Uri? TryParseNextLink(Uri baseUri, HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Link", out var linkValues))
            return null;

        foreach (var raw in linkValues)
        {
            var start = raw.IndexOf('<');
            var end = start >= 0 ? raw.IndexOf('>', start + 1) : -1;
            if (start < 0 || end <= start + 1)
                continue;

            var relPart = raw[(end + 1)..];
            if (!relPart.Contains("rel=\"next\"", StringComparison.OrdinalIgnoreCase) &&
                !relPart.Contains("rel=next", StringComparison.OrdinalIgnoreCase))
                continue;

            var href = raw[(start + 1)..end].Trim();
            if (Uri.TryCreate(href, UriKind.Relative, out var relative))
                return new Uri(baseUri, relative);
            if (Uri.TryCreate(href, UriKind.Absolute, out var absolute) &&
                string.Equals(absolute.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase) &&
                absolute.Port == baseUri.Port)
                return absolute;
        }

        return null;
    }

    public void Dispose()
    {
        _proxyHttp.Dispose();
        _controlHttp.Dispose();
    }
}

internal sealed record CatalogResponse(
    [property: JsonPropertyName("repositories")] string[]? Repositories);

internal sealed record TagListResponse(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("tags")] string[]? Tags);

[JsonSerializable(typeof(CatalogResponse))]
[JsonSerializable(typeof(TagListResponse))]
internal sealed partial class InternalRegistryJsonContext : JsonSerializerContext;
