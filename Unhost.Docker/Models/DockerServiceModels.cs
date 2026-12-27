using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Unhost.Docker.Models;

public sealed record DockerServiceListItem(
    [property: JsonPropertyName("ID")] string Id,
    DockerServiceSpec Spec,
    DockerServiceVersion? Version, DockerServiceStatus? ServiceStatus, DockerUpdateStatus? UpdateStatus,
    DockerServiceSpec? PreviousSpec = null,
    DockerJobStatus? JobStatus = null);

public sealed record DockerJobStatus(DockerServiceVersion? JobIteration, DateTimeOffset? LastExecution = null);

public sealed record DockerServiceInspection(DockerServiceListItem Service, JsonObject RawSpec);

public sealed record DockerServiceVersion(ulong Index);

public sealed record DockerServiceCreateResponse(
    [property: JsonPropertyName("ID")] string Id,
    string[]? Warnings);

public sealed record DockerServiceUpdateResponse(string[]? Warnings);

public sealed record DockerServiceStatus(ulong RunningTasks, ulong DesiredTasks, ulong? CompletedTasks = null);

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
    [property: JsonPropertyName("NodeID")] string? NodeId = null,
    DockerServiceVersion? JobIteration = null);

public sealed record DockerTaskStatus(string? State, string? Message, string? Err, DateTimeOffset? Timestamp = null);

public sealed record DockerErrorResponse([property: JsonPropertyName("message")] string? Message);
