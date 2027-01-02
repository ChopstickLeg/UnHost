using System.Text;
using System.Text.RegularExpressions;

namespace Unhost.Registry;

public static partial class InternalRegistryNaming
{
    public const string ManagedNamespacePrefix = "unhost/";
    public const int DefaultLocalPort = 5050;
    public const string DefaultUsername = "unhost";

    public static string NormalizeSwarmSegment(string swarmId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(swarmId);
        var sb = new StringBuilder(swarmId.Length);
        foreach (var ch in swarmId.Trim())
        {
            if (char.IsAsciiLetterOrDigit(ch))
                sb.Append(char.ToLowerInvariant(ch));
            else if (ch is '-' or '_' or '.')
                sb.Append('-');
        }

        var cleaned = sb.ToString().Trim('-', '.', '_');
        if (string.IsNullOrEmpty(cleaned))
            cleaned = "cluster";

        return cleaned.Length > 32 ? cleaned[..32].TrimEnd('-') : cleaned;
    }

    public static string BuildRepositoryPath(string swarmId, string applicationName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationName);
        var swarmSegment = NormalizeSwarmSegment(swarmId);
        var appSegment = applicationName.Trim().ToLowerInvariant();
        return $"{ManagedNamespacePrefix}{swarmSegment}/{appSegment}";
    }

    public static string BuildFullRepository(string registryHost, string swarmId, string applicationName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registryHost);
        var host = RegistryAddress.CanonicalHost(registryHost);
        return $"{host}/{BuildRepositoryPath(swarmId, applicationName)}";
    }

    public static string FormatLoopbackHost(int localPort) => $"127.0.0.1:{localPort}";

    public static string ResolveEffectiveHost(int localPort, string? publicHostname) =>
        !string.IsNullOrWhiteSpace(publicHostname)
            ? RegistryAddress.CanonicalHost(publicHostname)
            : FormatLoopbackHost(localPort);

    public static bool MatchesInternalRegistry(string? imageOrRepo, int localPort, string? publicHostname)
    {
        if (string.IsNullOrWhiteSpace(imageOrRepo))
            return false;

        var imageHost = RegistryAddress.ImageRegistryHost(imageOrRepo);
        if (string.Equals(imageHost, $"127.0.0.1:{localPort}", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(imageHost, $"localhost:{localPort}", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(publicHostname))
        {
            var canonicalPublic = RegistryAddress.CanonicalHost(publicHostname);
            if (string.Equals(imageHost, canonicalPublic, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public static bool TryExtractRepositoryAndDigest(
        string? imageReference,
        int localPort,
        string? publicHostname,
        out string repositoryPath,
        out string digest)
    {
        repositoryPath = string.Empty;
        digest = string.Empty;

        if (string.IsNullOrWhiteSpace(imageReference) ||
            !MatchesInternalRegistry(imageReference, localPort, publicHostname))
        {
            return false;
        }

        var trimmed = imageReference.Trim();
        var atIndex = trimmed.IndexOf('@');
        if (atIndex <= 0)
            return false;

        var candidateDigest = trimmed[(atIndex + 1)..].ToLowerInvariant();
        if (!Sha256DigestPattern().IsMatch(candidateDigest))
            return false;

        var withoutDigest = trimmed[..atIndex];
        var firstSlash = withoutDigest.IndexOf('/');
        if (firstSlash <= 0 || firstSlash >= withoutDigest.Length - 1)
            return false;

        var repoPart = withoutDigest[(firstSlash + 1)..];
        var tagColon = repoPart.LastIndexOf(':');
        if (tagColon >= 0)
            repoPart = repoPart[..tagColon];

        if (string.IsNullOrWhiteSpace(repoPart))
            return false;

        repositoryPath = repoPart.ToLowerInvariant();
        digest = candidateDigest;
        return true;
    }

    public static bool TryExtractManagedRepositoryPath(string? targetRepository, out string repositoryPath)
    {
        repositoryPath = string.Empty;
        if (string.IsNullOrWhiteSpace(targetRepository))
            return false;

        var trimmed = targetRepository.Trim();
        var atIndex = trimmed.IndexOf('@');
        if (atIndex >= 0)
            trimmed = trimmed[..atIndex];

        var firstSlash = trimmed.IndexOf('/');
        if (firstSlash <= 0 || firstSlash >= trimmed.Length - 1)
            return false;

        var repoPart = trimmed[(firstSlash + 1)..].ToLowerInvariant();
        var colon = repoPart.LastIndexOf(':');
        if (colon >= 0)
            repoPart = repoPart[..colon];

        if (!repoPart.StartsWith(ManagedNamespacePrefix, StringComparison.Ordinal))
            return false;

        repositoryPath = repoPart;
        return true;
    }

    [GeneratedRegex(@"\Asha256:[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256DigestPattern();
}
