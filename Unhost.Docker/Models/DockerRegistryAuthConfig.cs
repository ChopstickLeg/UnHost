using System.Text.Json;
using System.Text.Json.Serialization;

namespace Unhost.Docker.Models;

public sealed record DockerRegistryAuthConfig(
    [property: JsonPropertyName("username")] string Username,
    [property: JsonPropertyName("password")] string Password,
    [property: JsonPropertyName("serveraddress")] string ServerAddress)
{
    // Base64URL-encoded "{}" with padding, matching Docker Engine's base64.URLEncoding.
    // Sending this header on service update explicitly clears previously stored Swarm pull credentials.
    public const string EmptyHeader = "e30=";

    public override string ToString() => nameof(DockerRegistryAuthConfig);

    public string EncodeHeader()
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(this, DockerJsonContext.Default.DockerRegistryAuthConfig);
        return Convert.ToBase64String(json).Replace('+', '-').Replace('/', '_');
    }

    public static string EncodeRegistryConfigHeader(Dictionary<string, DockerRegistryAuthConfig> configs)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(configs, DockerJsonContext.Default.DictionaryStringDockerRegistryAuthConfig);
        return Convert.ToBase64String(json).Replace('+', '-').Replace('/', '_');
    }
}
