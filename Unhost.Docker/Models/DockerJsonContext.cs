using System.Text.Json.Serialization;

namespace Unhost.Docker.Models;

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DockerVersionResponse))]
[JsonSerializable(typeof(DockerInfoResponse))]
[JsonSerializable(typeof(DockerSwarmInitRequest))]
[JsonSerializable(typeof(DockerSwarmResponse))]
[JsonSerializable(typeof(DockerNodeResponse[]))]
[JsonSerializable(typeof(DockerDistributionInspectResponse))]
[JsonSerializable(typeof(DockerServiceSpec))]
[JsonSerializable(typeof(DockerServiceCreateResponse))]
[JsonSerializable(typeof(DockerServiceUpdateResponse))]
[JsonSerializable(typeof(Dictionary<string, string[]>))]
[JsonSerializable(typeof(DockerServiceListItem[]))]
[JsonSerializable(typeof(DockerSwarmTask[]))]
[JsonSerializable(typeof(DockerErrorResponse))]
[JsonSerializable(typeof(DockerServiceListItem))]
[JsonSerializable(typeof(DockerNetwork))]
[JsonSerializable(typeof(DockerNetworkCreateRequest))]
[JsonSerializable(typeof(DockerNetworkCreateResponse))]
[JsonSerializable(typeof(DockerVolume))]
[JsonSerializable(typeof(DockerVolumeCreateRequest))]
[JsonSerializable(typeof(DockerRegistryAuthConfig))]
[JsonSerializable(typeof(Dictionary<string, DockerRegistryAuthConfig>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(DockerStreamMessage))]
[JsonSerializable(typeof(DockerSecret))]
[JsonSerializable(typeof(DockerSecret[]))]
[JsonSerializable(typeof(DockerSecretCreateRequest))]
[JsonSerializable(typeof(DockerSecretCreateResponse))]
[JsonSerializable(typeof(string))]
internal sealed partial class DockerJsonContext : JsonSerializerContext;

internal sealed record DockerNetwork(string Id, string Name, string Driver, string Scope, Dictionary<string, string>? Labels);
internal sealed record DockerNetworkCreateRequest(string Name, string Driver, string Scope, Dictionary<string, string> Labels);
internal sealed record DockerNetworkCreateResponse(string Id);
internal sealed record DockerVolume(string Name, string? Driver, Dictionary<string, string>? Labels);
internal sealed record DockerVolumeCreateRequest(string Name, Dictionary<string, string> Labels);
