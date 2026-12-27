using Unhost.Docker.Models;

namespace Unhost.Application.Models.DTO.Request;

public sealed record InitializeLocalSwarmRequest(string? AdvertiseAddress);

public sealed record EnvironmentVariableInput(string? Name, string? Value);

public sealed record InitialSecretInput(string? Name, string? Value, string? Target = null)
{
    public override string ToString() => nameof(InitialSecretInput);
}

public sealed record VolumeMountInput(string? VolumeName, string? MountPath, bool ReadOnly = false);

public sealed record CreateServiceRequest : DockerServiceSpec
{
    public string? Image { get; init; }
    public string? RegistryUrl { get; init; }
    public string? Kind { get; init; }
    public string? RegistryCredentialId { get; init; }
    public EnvironmentVariableInput[]? EnvironmentVariables { get; init; }
    public InitialSecretInput[]? Secrets { get; init; }
    public string? StorageNodeId { get; init; }
    public VolumeMountInput[]? Volumes { get; init; }

    public override string ToString() => nameof(CreateServiceRequest);
}

public sealed record ScaleApplicationRequest(ulong? Replicas, ulong? Version = null);

public sealed record UpdateEnvironmentRequest(EnvironmentVariableInput[]? Variables);

public sealed record UpdateApplicationVolumesRequest(
    string? StorageNodeId,
    VolumeMountInput[]? Volumes);

public sealed record CreateSwarmVolumeRequest(
    string? Name,
    string? StorageNodeId);

public sealed record CreateApplicationSecretRequest(string? Name, string? Value, string? Target = null)
{
    public override string ToString() => nameof(CreateApplicationSecretRequest);
}

public sealed record RotateApplicationSecretRequest(string? Value)
{
    public override string ToString() => nameof(RotateApplicationSecretRequest);
}
