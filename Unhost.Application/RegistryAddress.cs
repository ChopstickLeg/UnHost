namespace Unhost.Application;

public static class RegistryAddress
{
    public const string DockerHubCanonical = "docker.io";
    public const string DockerHubApiHost = "registry-1.docker.io";
    public const string DockerHubServerAddress = "https://index.docker.io/v1/";

    private static readonly HashSet<string> DockerHubAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "docker.io",
        "index.docker.io",
        "registry-1.docker.io",
        "registry.hub.docker.com"
    };

    private static readonly Dictionary<string, string[]> TrustedAuthHostsByRegistry = new(StringComparer.OrdinalIgnoreCase)
    {
        [DockerHubCanonical] = ["auth.docker.io", "index.docker.io", "registry-1.docker.io"],
        ["registry.gitlab.com"] = ["gitlab.com"],
        ["registry.digitalocean.com"] = ["api.digitalocean.com"]
    };

    public static string? NormalizeServerAddress(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return null;

        var trimmed = input.Trim();
        if (trimmed.Length > 255)
            return null;

        var explicitHttp = false;
        if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed["https://".Length..];
        }
        else if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            explicitHttp = true;
            trimmed = trimmed["http://".Length..];
        }
        else if (trimmed.Contains("://", StringComparison.Ordinal))
        {
            return null;
        }

        if (trimmed.IndexOfAny(['?', '#', '@', '\\', ' ', '\t', '\r', '\n']) >= 0)
            return null;

        trimmed = trimmed.TrimEnd('/');
        if (trimmed.EndsWith("/v2", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^3].TrimEnd('/');
        }

        if (string.IsNullOrEmpty(trimmed) || trimmed.Contains('/', StringComparison.Ordinal))
            return null;

        // Reject explicit :0 port before Uri.TryCreate parses it.
        var lastColon = trimmed.LastIndexOf(':');
        if (lastColon >= 0 && !trimmed.EndsWith(']'))
        {
            var portText = trimmed[(lastColon + 1)..];
            if (!int.TryParse(portText, out var parsedPort) || parsedPort is < 1 or > 65535)
                return null;
        }

        var scheme = explicitHttp ? "http" : "https";
        if (!Uri.TryCreate($"{scheme}://{trimmed}", UriKind.Absolute, out var uri) ||
            string.IsNullOrEmpty(uri.Host) ||
            uri.Port <= 0 ||
            uri.UserInfo.Length > 0 ||
            uri.PathAndQuery != "/")
        {
            return null;
        }

        // Plaintext HTTP is only permitted for loopback registries (local development / testing).
        if (explicitHttp && !IsLoopbackUri(uri))
            return null;

        var host = uri.Host.ToLowerInvariant();
        if (uri.HostNameType == UriHostNameType.IPv6 && !host.StartsWith('['))
            host = $"[{host}]";

        var hasExplicitPort = !uri.IsDefaultPort && uri.Port > 0;
        var authority = hasExplicitPort ? $"{host}:{uri.Port}" : host;

        if (!explicitHttp && !hasExplicitPort && DockerHubAliases.Contains(host))
            return DockerHubCanonical;

        return explicitHttp ? $"http://{authority}" : authority;
    }

    public static string CanonicalHost(string serverAddress)
    {
        var value = serverAddress.Trim();
        var explicitHttp = false;
        if (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            value = value["https://".Length..];
        }
        else if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            explicitHttp = true;
            value = value["http://".Length..];
        }

        value = value.TrimEnd('/').ToLowerInvariant();
        if (!explicitHttp && value.EndsWith(":443", StringComparison.Ordinal))
            value = value[..^4];
        else if (explicitHttp && value.EndsWith(":80", StringComparison.Ordinal))
            value = value[..^3];

        return DockerHubAliases.Contains(value) ? DockerHubCanonical : value;
    }

    public static string ImageRegistryHost(string imageReference) =>
        CanonicalHost(ImageRegistryAuthority(imageReference));

    private static string ImageRegistryAuthority(string imageReference)
    {
        var value = imageReference.Trim();
        var atIndex = value.IndexOf('@');
        if (atIndex >= 0)
            value = value[..atIndex];

        var slashIndex = value.IndexOf('/');
        if (slashIndex > 0)
        {
            var firstSegment = value[..slashIndex];
            // Matches Docker distribution/reference splitDockerDomain:
            // first component is a registry domain if it contains '.', ':', equals 'localhost',
            // or contains any uppercase character.
            if (firstSegment.Contains('.', StringComparison.Ordinal) ||
                firstSegment.Contains(':', StringComparison.Ordinal) ||
                firstSegment.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                firstSegment.Any(char.IsUpper))
            {
                return firstSegment;
            }
        }

        return DockerHubCanonical;
    }

    public static string ImageRegistryHostForScheme(string serverAddress, string imageReference)
    {
        var authority = ImageRegistryAuthority(imageReference);
        return serverAddress.TrimStart().StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            ? CanonicalHost($"http://{authority}")
            : CanonicalHost(authority);
    }

    public static bool MatchesImage(string serverAddress, string imageReference) =>
        string.Equals(CanonicalHost(serverAddress), ImageRegistryHostForScheme(serverAddress, imageReference), StringComparison.Ordinal);

    public static string ToDockerServerAddress(string serverAddress)
    {
        var host = CanonicalHost(serverAddress);
        return host == DockerHubCanonical ? DockerHubServerAddress : host;
    }

    public static bool IsLoopbackUri(Uri uri) =>
        uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);

    public static bool IsTrustedTokenRealm(string serverAddress, Uri registryEndpoint, Uri realmUri)
    {
        if (realmUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
        {
            // HTTP token endpoints are only allowed when BOTH the registry and realm are loopback HTTP
            // on the exact same host and port.
            return registryEndpoint.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
                   IsLoopbackUri(registryEndpoint) &&
                   IsLoopbackUri(realmUri) &&
                   string.Equals(registryEndpoint.Host, realmUri.Host, StringComparison.OrdinalIgnoreCase) &&
                   registryEndpoint.Port == realmUri.Port;
        }

        if (!realmUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            return false;

        var registryHost = registryEndpoint.Host.ToLowerInvariant();
        var realmHost = realmUri.Host.ToLowerInvariant();

        // Exact same host (same port or standard HTTPS port 443).
        if (string.Equals(registryHost, realmHost, StringComparison.OrdinalIgnoreCase))
            return realmUri.Port == registryEndpoint.Port || realmUri.Port == 443;

        // Require standard HTTPS port 443 for cross-host token realms.
        if (realmUri.Port != 443)
            return false;

        var canonical = CanonicalHost(serverAddress);
        if (TrustedAuthHostsByRegistry.TryGetValue(canonical, out var allowedHosts) &&
            allowedHosts.Contains(realmHost, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        // Allow only a direct single-label subdomain of the registry's own DNS host (e.g. auth.registry.example.com).
        if (registryEndpoint.HostNameType == UriHostNameType.Dns &&
            realmUri.HostNameType == UriHostNameType.Dns &&
            realmHost.EndsWith("." + registryHost, StringComparison.OrdinalIgnoreCase))
        {
            var subdomainPrefix = realmHost[..^(registryHost.Length + 1)];
            if (subdomainPrefix.Length > 0 && !subdomainPrefix.Contains('.', StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    public static Uri BuildV2Endpoint(string serverAddress)
    {
        var explicitHttp = serverAddress.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
        var host = CanonicalHost(serverAddress);
        if (host == DockerHubCanonical && !explicitHttp)
            return new Uri($"https://{DockerHubApiHost}/v2/");

        var scheme = explicitHttp ? "http" : "https";
        return new Uri($"{scheme}://{host}/v2/");
    }
}
