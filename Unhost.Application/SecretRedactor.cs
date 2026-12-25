using System.Text;
using System.Text.RegularExpressions;

namespace Unhost.Application;

public sealed partial class SecretRedactor
{
    private const string RedactedPlaceholder = "[REDACTED]";
    private readonly List<string> _literals = [];

    public void AddSecret(string? secret)
    {
        if (string.IsNullOrEmpty(secret))
            return;

        AddLiteral(secret);
        AddLiteral(Uri.EscapeDataString(secret));
        if (secret.Length >= 4)
        {
            AddLiteral(Convert.ToBase64String(Encoding.UTF8.GetBytes(secret)));
        }
    }

    public void AddBasicCredentials(string? username, string? secret)
    {
        if (string.IsNullOrEmpty(secret))
            return;

        AddSecret(secret);
        if (!string.IsNullOrEmpty(username))
        {
            var pair = $"{username}:{secret}";
            AddLiteral(pair);
            AddLiteral(Convert.ToBase64String(Encoding.UTF8.GetBytes(pair)));
            AddLiteral($"{Uri.EscapeDataString(username)}:{Uri.EscapeDataString(secret)}");
        }

        var colonPair = $":{secret}";
        AddLiteral(Convert.ToBase64String(Encoding.UTF8.GetBytes(colonPair)));
    }

    public void AddEncodedHeader(string? headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerValue))
            return;

        AddLiteral(headerValue.Trim());
    }

    public string Redact(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        var result = input;
        foreach (var literal in _literals)
        {
            if (result.Contains(literal, StringComparison.Ordinal))
                result = result.Replace(literal, RedactedPlaceholder, StringComparison.Ordinal);
        }

        result = AuthorizationHeaderPattern().Replace(result, $"$1 {RedactedPlaceholder}");
        result = EmbeddedUrlCredentialsPattern().Replace(result, $"$1{RedactedPlaceholder}@");
        return result;
    }

    private void AddLiteral(string value)
    {
        if (string.IsNullOrEmpty(value) || _literals.Contains(value, StringComparer.Ordinal))
            return;

        // Keep longest literals first so composite forms (e.g., user:secret) are replaced before substrings.
        var index = _literals.FindIndex(existing => existing.Length < value.Length);
        if (index < 0)
            _literals.Add(value);
        else
            _literals.Insert(index, value);
    }

    [GeneratedRegex(@"(?i)\b(Authorization\s*:\s*(?:Basic|Bearer|Token))\s+[^\s""']+", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex AuthorizationHeaderPattern();

    [GeneratedRegex(@"(?i)(https?://)([^/\s:@]+:[^/\s@]+)@", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex EmbeddedUrlCredentialsPattern();
}
