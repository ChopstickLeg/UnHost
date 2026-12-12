using System.Text.Json.Serialization;
using Unhost.Application.Models.Docker;

namespace Unhost.Infrastructure.Docker.Models;

public sealed record DockerServiceListItem(
    [property: JsonPropertyName("ID")] string Id,
    DockerServiceSpec Spec,
    DockerServiceVersion? Version, DockerServiceStatus? ServiceStatus, DockerUpdateStatus? UpdateStatus);

public sealed record DockerServiceVersion(ulong Index);

public sealed record DockerServiceCreateResponse(
    [property: JsonPropertyName("ID")] string Id,
    string[]? Warnings);

public sealed record DockerServiceUpdateResponse(string[]? Warnings);

public sealed record DockerServiceStatus(ulong RunningTasks, ulong DesiredTasks);

public sealed record DockerUpdateStatus(string? State, string? Message, DateTimeOffset? StartedAt);

public sealed record DockerSwarmTask(
    [property: JsonPropertyName("ID")] string Id,
    [property: JsonPropertyName("ServiceID")] string ServiceId,
    string? DesiredState,
    DockerTaskStatus? Status,
    ulong Slot,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt,
    DockerServiceTaskTemplate? Spec,
    [property: JsonPropertyName("NodeID")] string? NodeId = null);

public sealed record DockerTaskStatus(string? State, string? Message, string? Err);

public sealed record DockerErrorResponse([property: JsonPropertyName("message")] string? Message);
