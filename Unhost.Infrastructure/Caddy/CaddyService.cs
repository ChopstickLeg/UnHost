using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Unhost.Infrastructure.Caddy.Models;

namespace Unhost.Infrastructure.Caddy;

public sealed class CaddyService : IDisposable
{
    public const string IngressServer = "unhost";
    public const string AdminDirectory = "/run/unhost-caddy";
    public const string AdminSocket = AdminDirectory + "/admin.sock";
    private const string ConfigPath = "/config/";
    private static readonly CaddyJsonContext Json = CaddyJsonContext.Default;
    private readonly HttpClient _http;

    public CaddyService(string adminAddress = "http://127.0.0.1:2019")
        : this(new Uri(adminAddress, UriKind.Absolute), new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false
        })
    {
    }

    public CaddyService(Uri adminAddress, HttpMessageHandler handler)
    {
        _http = new HttpClient(handler)
        {
            BaseAddress = adminAddress,
            Timeout = TimeSpan.FromSeconds(10)
        };
    }

    public static CaddyService ConnectToSocket(string path)
    {
        var endpoint = new UnixDomainSocketEndPoint(path);
        return new(new Uri("http://localhost"), new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectCallback = async (_, cancellation) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(endpoint, cancellation);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        });
    }

    public async Task<JsonElement> GetConfigAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _http.GetAsync(ConfigPath, cancellationToken);
        return await ReadAsync(response, Json.JsonElement, cancellationToken);
    }

    public async Task<CaddyRoute> GetRouteAsync(string id, CancellationToken cancellationToken = default)
    {
        using var response = await _http.GetAsync(IdPath(id), cancellationToken);
        return await ReadAsync(response, Json.CaddyRoute, cancellationToken);
    }

    public Task AddRouteAsync(string server, CaddyRoute route, CancellationToken cancellationToken = default) =>
        WriteRouteAsync(server, route, upsert: false, allowExisting: false, cancellationToken);

    public Task UpsertRouteAsync(string server, CaddyRoute route, CancellationToken cancellationToken = default, bool allowExisting = true) =>
        WriteRouteAsync(server, route, upsert: true, allowExisting, cancellationToken);

    public async Task CheckRouteConflictAsync(string server, CaddyRoute route, CancellationToken cancellationToken = default, bool allowExisting = true)
    {
        using var response = await _http.GetAsync(ConfigPath, cancellationToken);
        var config = await ReadAsync(response, Json.JsonElement, cancellationToken);
        var currentServer = FindServer(config, server);
        if (currentServer.ValueKind != JsonValueKind.Object)
            throw new HttpRequestException($"Caddy HTTP server '{server}' was not found.", null, HttpStatusCode.NotFound);

        ValidatePersistenceEnabled(config);
        ValidateRouteAutoHttps(server, currentServer, route);
        if (RouteConflicts(config, server, route, allowExisting))
            throw new HttpRequestException("The hostname or route ID is already in use by another Caddy route.",
                null, HttpStatusCode.Conflict);
    }

    public Task UpdateRouteAsync(CaddyRoute route, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Patch, IdPath(route.Id), JsonContent.Create(route, Json.CaddyRoute), cancellationToken);

    // Address the reverse_proxy handler's @id so Caddy only replaces its upstream list.
    public Task SwapUpstreamsAsync(string handlerId, CaddyUpstream[] upstreams, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Patch, $"{IdPath(handlerId)}/upstreams",
            JsonContent.Create(upstreams, Json.CaddyUpstreamArray), cancellationToken);

    public Task DeleteRouteAsync(string id, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Delete, IdPath(id), null, cancellationToken);

    public async Task DeleteIngressRouteIfPresentAsync(string id, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var response = await _http.GetAsync(ConfigPath, cancellationToken);
            var config = await ReadAsync(response, Json.JsonElement, cancellationToken);
            ValidatePersistenceEnabled(config);
            var routes = GetProperty(FindServer(config, IngressServer), "routes");
            var existing = ArrayItems(routes).FirstOrDefault(route => GetProperty(route, "@id").ToString() == id);
            if (existing.ValueKind != JsonValueKind.Object)
                return;
            if (!IsManagedRouteShape(existing, id))
                throw new HttpRequestException($"Existing Caddy route '{id}' is not managed by UnHost.", null, HttpStatusCode.Conflict);

            try
            {
                await SendAsync(HttpMethod.Delete, IdPath(id), null, cancellationToken, RequireETag(response));
                return;
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound ||
                error.StatusCode == HttpStatusCode.PreconditionFailed && attempt < 3)
            {
                if (error.StatusCode == HttpStatusCode.NotFound)
                    return;
            }
        }
    }

    public async Task EnsureServerAsync(string server, string[] listen, CancellationToken cancellationToken = default)
    {
        var serverPath = ServerPath(server);
        var serverConfig = new CaddyHttpServer(listen, []);
        for (var attempt = 1; ; attempt++)
        {
            using var response = await _http.GetAsync(ConfigPath, cancellationToken);
            var config = await ReadAsync(response, Json.JsonElement, cancellationToken);
            var existingServer = FindServer(config, server);
            if (existingServer.ValueKind == JsonValueKind.Object)
            {
                ValidatePersistenceEnabled(config);
                ValidateCompatibleServer(server, existingServer, listen);
                return;
            }
            ValidatePersistenceEnabled(config);

            var (method, path, content) = BuildEnsureServerRequest(config, server, serverPath, serverConfig);
            try
            {
                // Host matchers trigger Caddy's automatic HTTPS, including certificate issuance.
                await SendAsync(method, path, content, cancellationToken, RequireETag(response));
                return;
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.PreconditionFailed && attempt < 3)
            {
                // Re-read the config if another writer changed it.
            }
        }
    }

    public void Dispose() => _http.Dispose();

    private async Task WriteRouteAsync(string server, CaddyRoute route, bool upsert, bool allowExisting, CancellationToken cancellationToken)
    {
        var idPath = IdPath(route.Id);
        var routesPath = $"{ServerPath(server)}/routes";

        for (var attempt = 1; ; attempt++)
        {
            using var response = await _http.GetAsync(ConfigPath, cancellationToken);
            var config = await ReadAsync(response, Json.JsonElement, cancellationToken);
            var currentServer = FindServer(config, server);
            if (currentServer.ValueKind != JsonValueKind.Object)
                throw new HttpRequestException($"Caddy HTTP server '{server}' was not found.", null, HttpStatusCode.NotFound);

            var routes = GetProperty(currentServer, "routes");
            var hasRoutes = routes.ValueKind == JsonValueKind.Array;
            if (upsert)
            {
                ValidatePersistenceEnabled(config);
                ValidateRouteAutoHttps(server, currentServer, route);
                if (RouteConflicts(config, server, route, allowExisting))
                    throw new HttpRequestException("The hostname or route ID is already in use by another Caddy route.",
                        null, HttpStatusCode.Conflict);
            }

            var exists = upsert && hasRoutes && routes.EnumerateArray().Any(candidate =>
                GetProperty(candidate, "@id") is { ValueKind: JsonValueKind.String } id && id.GetString() == route.Id);

            var etag = RequireETag(response);
            try
            {
                if (exists)
                {
                    await SendAsync(HttpMethod.Patch, idPath, JsonContent.Create(route, Json.CaddyRoute), cancellationToken, etag);
                }
                else if (hasRoutes)
                {
                    await SendAsync(HttpMethod.Post, routesPath, JsonContent.Create(route, Json.CaddyRoute), cancellationToken, etag);
                }
                else
                {
                    await SendAsync(HttpMethod.Post, routesPath, JsonContent.Create(new[] { route }, Json.CaddyRouteArray),
                        cancellationToken, etag);
                }

                return;
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.PreconditionFailed && attempt < 3)
            {
                // Choose the mutation again using the current configuration.
            }
        }
    }

    private static (HttpMethod Method, string Path, HttpContent Content) BuildEnsureServerRequest(
        JsonElement config, string server, string serverPath, CaddyHttpServer serverConfig)
    {
        if (config.ValueKind != JsonValueKind.Object)
        {
            var root = new CaddyConfig(new CaddyApps(new CaddyHttpApp(new Dictionary<string, CaddyHttpServer> { [server] = serverConfig })));
            return (HttpMethod.Post, ConfigPath, JsonContent.Create(root, Json.CaddyConfig));
        }

        var apps = GetProperty(config, "apps");
        if (apps.ValueKind != JsonValueKind.Object)
        {
            var payload = new CaddyApps(new CaddyHttpApp(new Dictionary<string, CaddyHttpServer> { [server] = serverConfig }));
            return (HttpMethod.Put, "/config/apps", JsonContent.Create(payload, Json.CaddyApps));
        }

        var http = GetProperty(apps, "http");
        if (http.ValueKind != JsonValueKind.Object)
        {
            var payload = new CaddyHttpApp(new Dictionary<string, CaddyHttpServer> { [server] = serverConfig });
            return (HttpMethod.Put, "/config/apps/http", JsonContent.Create(payload, Json.CaddyHttpApp));
        }

        var servers = GetProperty(http, "servers");
        if (servers.ValueKind != JsonValueKind.Object)
        {
            var payload = new Dictionary<string, CaddyHttpServer> { [server] = serverConfig };
            return (HttpMethod.Put, "/config/apps/http/servers", JsonContent.Create(payload, Json.DictionaryStringCaddyHttpServer));
        }

        return (HttpMethod.Put, serverPath, JsonContent.Create(serverConfig, Json.CaddyHttpServer));
    }

    private static JsonElement FindServer(JsonElement config, string server) =>
        GetProperty(GetProperty(GetProperty(GetProperty(config, "apps"), "http"), "servers"), server);

    private static void ValidatePersistenceEnabled(JsonElement config)
    {
        var persist = GetProperty(GetProperty(GetProperty(config, "admin"), "config"), "persist");
        if (persist.ValueKind == JsonValueKind.False)
            throw new HttpRequestException(
                "Caddy configuration persistence (admin.config.persist) is disabled.",
                null, HttpStatusCode.Conflict);
    }

    private static void ValidateCompatibleServer(string serverName, JsonElement server, string[] requiredListen)
    {
        var listeners = ArrayItems(GetProperty(server, "listen"))
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!)
            .ToHashSet(StringComparer.Ordinal);
        var missing = requiredListen.Where(addr => !listeners.Contains(addr)).ToArray();
        if (missing.Length > 0)
            throw new HttpRequestException(
                $"Existing Caddy server '{serverName}' does not listen on required address(es): {string.Join(", ", missing)}.",
                null, HttpStatusCode.Conflict);

        var autoHttps = GetProperty(server, "automatic_https");
        if (autoHttps.ValueKind == JsonValueKind.Object &&
            ((GetProperty(autoHttps, "disable") is { ValueKind: JsonValueKind.True }) ||
             (GetProperty(autoHttps, "disable_certificates") is { ValueKind: JsonValueKind.True })))
        {
            throw new HttpRequestException(
                $"Existing Caddy server '{serverName}' has automatic HTTPS disabled.",
                null, HttpStatusCode.Conflict);
        }
    }

    private static void ValidateRouteAutoHttps(string serverName, JsonElement server, CaddyRoute route)
    {
        var autoHttps = GetProperty(server, "automatic_https");
        if (autoHttps.ValueKind != JsonValueKind.Object)
            return;

        if (GetProperty(autoHttps, "disable") is { ValueKind: JsonValueKind.True } ||
            GetProperty(autoHttps, "disable_certificates") is { ValueKind: JsonValueKind.True })
        {
            throw new HttpRequestException(
                $"Existing Caddy server '{serverName}' has automatic HTTPS disabled.",
                null, HttpStatusCode.Conflict);
        }

        var candidateHosts = route.Match.SelectMany(match => match.Host).ToArray();
        var skipped = ArrayItems(GetProperty(autoHttps, "skip"))
            .Concat(ArrayItems(GetProperty(autoHttps, "skip_certificates")))
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!);
        if (skipped.Any(pattern => candidateHosts.Any(host => HostMatches(pattern, host))))
        {
            throw new HttpRequestException(
                $"Existing Caddy server '{serverName}' excludes this hostname from automatic HTTPS.",
                null, HttpStatusCode.Conflict);
        }
    }

    private static bool RouteConflicts(JsonElement config, string targetServer, CaddyRoute candidate, bool allowExisting)
    {
        var servers = GetProperty(GetProperty(GetProperty(config, "apps"), "http"), "servers");
        if (servers.ValueKind != JsonValueKind.Object)
            return false;

        foreach (var server in servers.EnumerateObject())
        {
            var isTarget = server.Name == targetServer;
            if (RoutesConflict(GetProperty(server.Value, "routes"), isTarget, candidate, checkCatchAll: isTarget, allowExisting))
                return true;
        }

        return false;
    }

    private static bool RoutesConflict(
        JsonElement routesElement, bool isTargetServer, CaddyRoute candidate, bool checkCatchAll, bool allowExisting)
    {
        var candidateHosts = candidate.Match.SelectMany(match => match.Host).ToArray();
        foreach (var route in ArrayItems(routesElement))
        {
            var routeId = GetProperty(route, "@id").ToString();
            if (routeId == candidate.Id)
            {
                if (!isTargetServer || !allowExisting || !IsManagedRouteShape(route, candidate.Id))
                    return true;
                // Existing managed route will be patched in place; routes after it cannot shadow it.
                checkCatchAll = false;
                continue;
            }

            var matchers = ArrayItems(GetProperty(route, "match")).ToArray();
            if (checkCatchAll && (matchers.Length == 0 || matchers.Any(matcher => !ArrayItems(GetProperty(matcher, "host")).Any())))
                return true;

            if (matchers.Any(matcher =>
                ArrayItems(GetProperty(matcher, "host")).Any(host =>
                    candidateHosts.Any(name => HostMatches(host.ToString(), name)))))
                return true;

            foreach (var handler in ArrayItems(GetProperty(route, "handle")))
            {
                if (GetProperty(handler, "handler").ToString() == "subroute" &&
                    RoutesConflict(GetProperty(handler, "routes"), isTargetServer, candidate, checkCatchAll: false, allowExisting))
                    return true;
            }
        }

        return false;
    }

    private static bool IsManagedRouteShape(JsonElement route, string routeId)
    {
        if (route.ValueKind != JsonValueKind.Object)
            return false;

        // Reject any extra top-level route properties (e.g. terminal, group) that UnHost does not manage.
        var routeProps = route.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        if (routeProps.Count != 3 || !routeProps.Contains("@id") || !routeProps.Contains("match") || !routeProps.Contains("handle"))
            return false;

        var matchers = ArrayItems(GetProperty(route, "match")).ToArray();
        if (matchers.Length != 1 || matchers[0].ValueKind != JsonValueKind.Object ||
            matchers[0].EnumerateObject().Count() != 1)
            return false;

        var hosts = ArrayItems(GetProperty(matchers[0], "host")).ToArray();
        if (hosts.Length != 1 || hosts[0].ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(hosts[0].GetString()))
            return false;

        var handlers = ArrayItems(GetProperty(route, "handle")).ToArray();
        if (handlers.Length != 1 || handlers[0].ValueKind != JsonValueKind.Object ||
            GetProperty(handlers[0], "handler").ToString() != "reverse_proxy")
            return false;

        // Reject any extra reverse_proxy options (e.g. headers, transport, health_checks).
        foreach (var prop in handlers[0].EnumerateObject())
        {
            if (prop.Name is not ("handler" or "upstreams" or "@id"))
                return false;
        }

        var upstreams = ArrayItems(GetProperty(handlers[0], "upstreams")).ToArray();
        if (upstreams.Length != 1 || upstreams[0].ValueKind != JsonValueKind.Object ||
            upstreams[0].EnumerateObject().Count() != 1)
            return false;

        var dial = GetProperty(upstreams[0], "dial");
        if (dial.ValueKind != JsonValueKind.String)
            return false;
        var dialText = dial.GetString();
        if (string.IsNullOrWhiteSpace(dialText))
            return false;

        var colon = dialText.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(dialText.AsSpan(colon + 1), System.Globalization.CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535)
            return false;

        return !routeId.StartsWith("unhost-route-", StringComparison.Ordinal) ||
            dialText.AsSpan(0, colon).Equals(routeId, StringComparison.Ordinal);
    }

    private static IEnumerable<JsonElement> ArrayItems(JsonElement element) =>
        element.ValueKind == JsonValueKind.Array ? element.EnumerateArray() : [];

    private static bool HostMatches(string pattern, string hostname)
    {
        var labels = hostname.Split('.');
        var patternLabels = pattern.Split('.');
        return labels.Length == patternLabels.Length && patternLabels.Zip(labels).All(pair =>
            pair.First == "*" || pair.First.Equals(pair.Second, StringComparison.OrdinalIgnoreCase));
    }

    private static JsonElement GetProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var property)
            ? property
            : default;

    private static string RequireETag(HttpResponseMessage response) =>
        response.Headers.TryGetValues("ETag", out var values) && values.SingleOrDefault() is { } etag
            ? etag
            : throw new HttpRequestException("Caddy returned a config response without an ETag.");

    private static string ServerPath(string server) => $"/config/apps/http/servers/{PathSegment(server)}";

    private static string IdPath(string id) => $"/id/{PathSegment(id)}";

    private static string PathSegment(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value is "." or ".." || value.Contains('/') || value.Contains('\\'))
            throw new ArgumentException("Expected a single Caddy path segment.", nameof(value));

        return Uri.EscapeDataString(value);
    }

    private async Task SendAsync(
        HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken, string? etag = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (etag is not null)
            request.Headers.TryAddWithoutValidation("If-Match", etag);

        using var response = await _http.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    private static async Task<T> ReadAsync<T>(
        HttpResponseMessage response, JsonTypeInfo<T> type, CancellationToken cancellationToken)
    {
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync(type, cancellationToken)
            ?? throw new JsonException("Caddy returned a null response.");
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
            return;

        string? message = null;
        try
        {
            if (response.Content.Headers.ContentType?.MediaType == "application/json")
                message = (await response.Content.ReadFromJsonAsync(Json.CaddyErrorResponse, cancellationToken))?.Error;
        }
        catch (JsonException)
        {
            // Preserve the HTTP status when Caddy returns a malformed error.
        }

        throw new HttpRequestException(message ?? $"Caddy returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
    }
}
