using System.Globalization;
using System.Text.Json;
using Unhost.Caddy.Models;

namespace Unhost.Caddy;

public static class ManagedRoute
{
    public static string RouteId(string serviceId) => $"unhost-route-{serviceId}";

    public static CaddyRoute Create(string serviceId, string hostname, int port)
    {
        var id = RouteId(serviceId);
        var upstream = FormattableString.Invariant($"{id}:{port}");
        return new CaddyRoute(id, [new([hostname])], [CaddyHandler.ReverseProxy([new(upstream)])]);
    }

    public static (string Hostname, int Port) Parse(CaddyRoute route)
    {
        var hostname = NormalizeHostname(route.Match?.FirstOrDefault()?.Host?.FirstOrDefault());
        var upstream = route.Handle?.FirstOrDefault()?.Upstreams?.FirstOrDefault()?.Dial;
        if (hostname is null || upstream is null || string.IsNullOrEmpty(route.Id) ||
            !TryParseDial(upstream, route.Id, out var port))
            throw new JsonException("Caddy returned an invalid managed route.");

        return (hostname, port);
    }

    internal static bool TryParseDial(string dialText, string routeId, out int port)
    {
        port = 0;
        var colon = dialText.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(dialText.AsSpan(colon + 1), CultureInfo.InvariantCulture, out port) ||
            port is < 1 or > 65535)
            return false;

        return !routeId.StartsWith("unhost-route-", StringComparison.Ordinal) ||
            dialText.AsSpan(0, colon).Equals(routeId, StringComparison.Ordinal);
    }

    public static string? NormalizeHostname(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        try
        {
            var hostname = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(raw.Trim().TrimEnd('.')).ToLowerInvariant();
            return hostname.Contains('.') && Uri.CheckHostName(hostname) == UriHostNameType.Dns ? hostname : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
