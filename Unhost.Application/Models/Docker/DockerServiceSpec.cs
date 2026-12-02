namespace Unhost.Application.Models.Docker;

/// <summary>Service specification shared by Docker Engine create and update requests.</summary>
public record DockerServiceSpec
{
    public string? Name { get; init; }
    public Dictionary<string, string>? Labels { get; init; }
    public DockerServiceTaskTemplate? TaskTemplate { get; init; }
    public DockerServiceMode? Mode { get; init; }
    public DockerUpdateConfig? UpdateConfig { get; init; }
    public DockerRollbackConfig? RollbackConfig { get; init; }
    public DockerNetworkAttachmentConfig[]? Networks { get; init; }
    public DockerEndpointSpec? EndpointSpec { get; init; }
}

public sealed record DockerEndpointSpec
{
    public string? Mode { get; init; }
    public DockerEndpointPortConfig[]? Ports { get; init; }
}

public sealed record DockerEndpointPortConfig
{
    public string? Name { get; init; }
    public string? Protocol { get; init; }
    public uint? TargetPort { get; init; }
    public uint? PublishedPort { get; init; }
    public string? PublishMode { get; init; }
}

public sealed record DockerRollbackConfig
{
    public ulong? Parallelism { get; init; }
    public long? Delay { get; init; }
    public string? FailureAction { get; init; }
    public long? Monitor { get; init; }
    public double? MaxFailureRatio { get; init; }
    public string? Order { get; init; }
}

public sealed record DockerUpdateConfig
{
    public ulong? Parallelism { get; init; }
    public long? Delay { get; init; }
    public string? FailureAction { get; init; }
    public long? Monitor { get; init; }
    public double? MaxFailureRatio { get; init; }
    public string? Order { get; init; }
}

public sealed record DockerServiceMode
{
    public DockerReplicatedService? Replicated { get; init; }
    public DockerGlobalService? Global { get; init; }
    public DockerReplicatedJob? ReplicatedJob { get; init; }
    public DockerGlobalJob? GlobalJob { get; init; }
}

public sealed record DockerGlobalJob;

public sealed record DockerReplicatedJob
{
    public ulong? MaxConcurrent { get; init; }
    public ulong? TotalCompletions { get; init; }
}

public sealed record DockerGlobalService;

public sealed record DockerReplicatedService
{
    public ulong? Replicas { get; init; }
}

public sealed record DockerNetworkAttachmentConfig
{
    public string? Target { get; init; }
    public string[]? Aliases { get; init; }
    public Dictionary<string, string>? DriverOpts { get; init; }
}
