using System.Text.Json.Serialization;

namespace Unhost.Docker.Models;

public sealed record DockerSecret(
    [property: JsonPropertyName("ID")] string Id,
    DockerServiceVersion? Version,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt,
    DockerSecretSpec Spec);

public sealed record DockerSecretSpec(
    string Name,
    Dictionary<string, string>? Labels = null);

public sealed record DockerSecretCreateRequest(
    string Name,
    string Data,
    Dictionary<string, string>? Labels = null)
{
    public override string ToString() => nameof(DockerSecretCreateRequest);
}

public sealed record DockerSecretCreateResponse(
    [property: JsonPropertyName("ID")] string Id);
