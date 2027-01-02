using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Unhost.GitHub;

public static class GitHubAppJwtGenerator
{
    private static readonly string EncodedHeader = Base64UrlEncode(Encoding.UTF8.GetBytes("""{"alg":"RS256","typ":"JWT"}"""));

    public static string CreateJwt(long appId, string privateKeyPem, DateTimeOffset? now = null)
    {
        if (appId <= 0)
            throw new GitHubOperationException(400, "GitHub App ID must be a positive integer.");

        if (string.IsNullOrWhiteSpace(privateKeyPem))
            throw new GitHubOperationException(422, "GitHub App private key is missing.");

        var timestamp = now ?? DateTimeOffset.UtcNow;
        var payload = new GitHubJwtPayload(
            IssuedAt: timestamp.AddSeconds(-60).ToUnixTimeSeconds(),
            ExpiresAt: timestamp.AddMinutes(9).ToUnixTimeSeconds(),
            Issuer: appId.ToString(CultureInfo.InvariantCulture));

        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload, GitHubJsonSerializerContext.Default.GitHubJwtPayload);
        var signingInput = $"{EncodedHeader}.{Base64UrlEncode(payloadBytes)}";

        try
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(privateKeyPem);
            var signature = rsa.SignData(
                Encoding.ASCII.GetBytes(signingInput),
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            return $"{signingInput}.{Base64UrlEncode(signature)}";
        }
        catch (Exception error) when (error is CryptographicException or ArgumentException or FormatException)
        {
            throw new GitHubOperationException(422, "The stored GitHub App private key is invalid.", error);
        }
    }

    private static string Base64UrlEncode(byte[] data) =>
        Convert.ToBase64String(data)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
}
