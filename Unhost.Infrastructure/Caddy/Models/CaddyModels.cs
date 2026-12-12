using System.Text.Json.Serialization;

namespace Unhost.Infrastructure.Caddy.Models;

public sealed record CaddyConfig(CaddyApps Apps);

public sealed record CaddyApps(CaddyHttpApp Http);

public sealed record CaddyHttpApp(Dictionary<string, CaddyHttpServer> Servers);

public sealed record CaddyHttpServer(string[] Listen, CaddyRoute[] Routes);

public sealed record CaddyRoute(
    [property: JsonPropertyName("@id")] string Id,
    CaddyHostMatcher[] Match,
    CaddyHandler[] Handle);

public sealed record CaddyHostMatcher(string[] Host);

public sealed record CaddyHandler(
    string Handler,
    CaddyUpstream[]? Upstreams = null,
    [property: JsonPropertyName("@id")] string? Id = null)
{
    public static CaddyHandler ReverseProxy(CaddyUpstream[] upstreams, string? id = null) =>
        new("reverse_proxy", upstreams, id);
}

public sealed record CaddyUpstream(string Dial);

internal sealed record CaddyErrorResponse(string? Error);
