using System.Text.Json.Serialization;

namespace Unhost.Docker.Models;

public sealed record DockerContainerCreateRequest(
    string Image,
    string[]? Env = null,
    Dictionary<string, string>? Labels = null,
    Dictionary<string, DockerEmptyObject>? ExposedPorts = null,
    DockerContainerHostConfig? HostConfig = null);

public sealed record DockerContainerHostConfig(
    DockerMount[]? Mounts = null,
    Dictionary<string, DockerPortBinding[]>? PortBindings = null,
    DockerContainerRestartPolicy? RestartPolicy = null);

public sealed record DockerPortBinding(
    string? HostIp,
    string HostPort);

public sealed record DockerContainerRestartPolicy(
    string Name,
    int? MaximumRetryCount = null);

public sealed record DockerContainerCreateResponse(
    string Id,
    string[]? Warnings = null);

public sealed record DockerContainerInspectResponse(
    string Id,
    string? Name,
    DockerContainerState? State,
    DockerContainerConfig? Config,
    DockerContainerHostConfig? HostConfig,
    DockerContainerNetworkSettings? NetworkSettings);

public sealed record DockerContainerState(
    string? Status,
    bool Running,
    string? Error,
    int ExitCode);

public sealed record DockerContainerConfig(
    string? Image,
    string[]? Env,
    Dictionary<string, string>? Labels);

public sealed record DockerContainerNetworkSettings(
    Dictionary<string, DockerContainerNetworkEndpoint>? Networks);

public sealed record DockerContainerNetworkEndpoint(
    [property: JsonPropertyName("NetworkID")] string? NetworkId,
    [property: JsonPropertyName("IPAddress")] string? IpAddress,
    string[]? Aliases);

public sealed record DockerNetworkConnectRequest(
    string Container,
    DockerEndpointSettings? EndpointConfig = null);

public sealed record DockerEndpointSettings(
    string[]? Aliases = null);

public sealed record DockerNetworkDisconnectRequest(
    string Container,
    bool Force = false);

public sealed record DockerExecCreateRequest(
    bool AttachStdout,
    bool AttachStderr,
    string[] Cmd,
    bool Tty = false);

public sealed record DockerExecCreateResponse(string Id);

public sealed record DockerExecStartRequest(
    bool Detach = false,
    bool Tty = false);

public sealed record DockerExecInspectResponse(
    [property: JsonPropertyName("ID")] string Id,
    bool Running,
    int ExitCode);

public sealed record DockerEmptyObject;
