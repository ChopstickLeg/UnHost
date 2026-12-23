namespace Unhost.Application.Models.DTO.Response;

public sealed record LocalClusterResponse(
    string State, string? EngineVersion, string? SwarmId, bool Imported, ClusterNodeResponse[] Nodes,
    bool? IngressReady = null, string? IngressError = null);

public sealed record ClusterNodeResponse(string Id, string Hostname, string Role, string Readiness, string Availability);

public sealed record CreateServiceResponse(string Id, string[]? Warnings);

public sealed record UpdateServiceResponse(string[]? Warnings);

public sealed record ServiceListItemResponse(
    string Id, string Name, string? Image, ulong? Version = null,
    string? Digest = null, ulong? DesiredReplicas = null, ulong? RunningReplicas = null,
    string? RolloutStatus = null, string? RolloutMessage = null, ServiceTaskError[]? TaskErrors = null,
    bool Managed = false, string? Kind = null, string? RegistryCredentialId = null);

public sealed record ServiceTaskError(string TaskId, string? State, string? Message, string? Error);

public sealed record ClusterJoinCommandsResponse(string Worker, string Manager)
{
    public override string ToString() => nameof(ClusterJoinCommandsResponse);
}
