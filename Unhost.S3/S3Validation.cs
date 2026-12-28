using System.Text.RegularExpressions;

namespace Unhost.S3;

public static partial class S3Validation
{
    public const string BackupFileExtension = ".uhbk";
    public const string ProbePrefix = ".unhost-probe-";

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9.-]{1,61})[a-z0-9]$", RegexOptions.CultureInvariant)]
    private static partial Regex BucketNameRegex();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,62}[a-z0-9]$|^[a-z0-9]$", RegexOptions.CultureInvariant)]
    private static partial Regex RegionRegex();

    public static string? NormalizeBucket(string? raw)
    {
        var trimmed = raw?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length is < 3 or > 63)
            return null;
        if (!BucketNameRegex().IsMatch(trimmed))
            return null;
        if (trimmed.Contains("..", StringComparison.Ordinal))
            return null;
        return trimmed;
    }

    public static string? NormalizeRegion(string? raw)
    {
        var trimmed = raw?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 64)
            return null;
        return RegionRegex().IsMatch(trimmed) ? trimmed : null;
    }

    public static string? NormalizeEndpointUrl(string? raw, out bool valid)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            valid = true;
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length > 512 || trimmed.Any(char.IsWhiteSpace) || trimmed.Any(char.IsControl))
        {
            valid = false;
            return null;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            valid = false;
            return null;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            valid = false;
            return null;
        }

        if (string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            (uri.AbsolutePath != "/" && !string.IsNullOrEmpty(uri.AbsolutePath)))
        {
            valid = false;
            return null;
        }

        var builder = new UriBuilder(uri)
        {
            Scheme = uri.Scheme.ToLowerInvariant(),
            Host = uri.Host.ToLowerInvariant(),
            Path = string.Empty,
            Query = string.Empty,
            Fragment = string.Empty
        };

        if (uri.IsDefaultPort)
            builder.Port = -1;

        valid = true;
        return builder.Uri.GetLeftPart(UriPartial.Authority);
    }

    public static string? NormalizePrefix(string? raw, out bool valid)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            valid = true;
            return null;
        }

        var trimmed = raw.Trim().Trim('/');
        if (string.IsNullOrEmpty(trimmed))
        {
            valid = true;
            return null;
        }

        if (trimmed.Length > 256 ||
            trimmed.Contains('\\', StringComparison.Ordinal) ||
            trimmed.Contains("//", StringComparison.Ordinal) ||
            trimmed.Any(char.IsControl))
        {
            valid = false;
            return null;
        }

        var segments = trimmed.Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                valid = false;
                return null;
            }
        }

        valid = true;
        return trimmed;
    }

    public static string? NormalizeAccessKeyId(string? raw)
    {
        var trimmed = raw?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 256 ||
            trimmed.Any(char.IsWhiteSpace) || trimmed.Any(char.IsControl))
        {
            return null;
        }

        return trimmed;
    }

    public static string? ValidateSecretAccessKey(string? raw)
    {
        if (string.IsNullOrEmpty(raw) || raw.Length > 1024 || raw.Any(char.IsControl))
            return null;
        return raw;
    }

    public static string CombineKey(string? normalizedPrefix, string fileName) =>
        string.IsNullOrEmpty(normalizedPrefix) ? fileName : $"{normalizedPrefix}/{fileName}";

    public static string? ExtractBackupFileName(string? normalizedPrefix, string objectKey)
    {
        if (string.IsNullOrWhiteSpace(objectKey))
            return null;

        var relative = objectKey;
        if (!string.IsNullOrEmpty(normalizedPrefix))
        {
            var expectedPrefix = normalizedPrefix + "/";
            if (!objectKey.StartsWith(expectedPrefix, StringComparison.Ordinal))
                return null;
            relative = objectKey[expectedPrefix.Length..];
        }

        if (string.IsNullOrEmpty(relative) ||
            relative.Contains('/', StringComparison.Ordinal) ||
            relative.Contains('\\', StringComparison.Ordinal) ||
            relative.StartsWith(ProbePrefix, StringComparison.Ordinal) ||
            !relative.EndsWith(BackupFileExtension, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return relative;
    }

    public static string? ValidateObjectKeyForPrefix(string? normalizedPrefix, string? objectKey)
    {
        var trimmed = objectKey?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 512 || trimmed.Any(char.IsControl))
            return null;

        var fileName = ExtractBackupFileName(normalizedPrefix, trimmed);
        return fileName is null ? null : trimmed;
    }
}
