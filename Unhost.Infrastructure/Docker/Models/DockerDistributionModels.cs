using System.Text.Json.Serialization;

namespace Unhost.Infrastructure.Docker.Models;

public sealed record DockerDistributionInspectResponse(
    DockerImageDescriptor Descriptor,
    DockerImagePlatform[]? Platforms);

public sealed record DockerImageDescriptor(
    [property: JsonPropertyName("digest")] string Digest,
    [property: JsonPropertyName("mediaType")] string MediaType,
    [property: JsonPropertyName("size")] long Size);

public sealed record DockerImagePlatform(
    [property: JsonPropertyName("architecture")] string Architecture,
    [property: JsonPropertyName("os")] string Os,
    [property: JsonPropertyName("variant")] string? Variant,
    [property: JsonPropertyName("os.version")] string? OsVersion,
    [property: JsonPropertyName("os.features")] string[]? OsFeatures);
