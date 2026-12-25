using System.Text.Json.Serialization;

namespace Unhost.Docker.Models;

public sealed record DockerStreamMessage(
    [property: JsonPropertyName("stream")] string? Stream,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("progress")] string? Progress,
    [property: JsonPropertyName("error")] string? Error,
    [property: JsonPropertyName("errorDetail")] DockerStreamErrorDetail? ErrorDetail,
    [property: JsonPropertyName("aux")] DockerStreamAux? Aux);

public sealed record DockerStreamErrorDetail(
    [property: JsonPropertyName("code")] int? Code,
    [property: JsonPropertyName("message")] string? Message);

public sealed record DockerStreamAux(
    [property: JsonPropertyName("ID")] string? Id,
    [property: JsonPropertyName("Tag")] string? Tag,
    [property: JsonPropertyName("Digest")] string? Digest,
    [property: JsonPropertyName("Size")] long? Size);
