using Unhost.Docker.Models;

namespace Unhost.Application.Models.DTO.Request;

public sealed record InitializeLocalSwarmRequest(string? AdvertiseAddress);
public sealed record CreateServiceRequest : DockerServiceSpec
{
    public string? Image { get; init; }
    public string? RegistryUrl { get; init; }
    public string? Kind { get; init; }
    public string? RegistryCredentialId { get; init; }
}

public sealed record ScaleApplicationRequest(ulong? Replicas);
