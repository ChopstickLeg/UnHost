using System.Text.Json;
using System.Text.Json.Serialization;

namespace Unhost.Infrastructure.Caddy.Models;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CaddyConfig))]
[JsonSerializable(typeof(CaddyApps))]
[JsonSerializable(typeof(CaddyHttpApp))]
[JsonSerializable(typeof(Dictionary<string, CaddyHttpServer>))]
[JsonSerializable(typeof(CaddyHttpServer))]
[JsonSerializable(typeof(CaddyRoute))]
[JsonSerializable(typeof(CaddyRoute[]))]
[JsonSerializable(typeof(CaddyUpstream[]))]
[JsonSerializable(typeof(CaddyErrorResponse))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class CaddyJsonContext : JsonSerializerContext;
