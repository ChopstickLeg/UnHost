using System.Text.Json.Serialization;
using Unhost.Application.Models.Docker;

namespace Unhost.Infrastructure.Docker.Models;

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
[JsonSerializable(typeof(string))]
internal sealed partial class DockerJsonContext : JsonSerializerContext;
