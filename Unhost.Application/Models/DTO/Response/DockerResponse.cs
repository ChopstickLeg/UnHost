namespace Unhost.Application.Models.DTO.Response;

public sealed record LocalClusterResponse(
    string State, string? EngineVersion, string? SwarmId, bool Imported, ClusterNodeResponse[] Nodes,
    bool? IngressReady = null, string? IngressError = null);

public sealed record ClusterNodeResponse(string Id, string Hostname, string Role, string Readiness, string Availability);

public sealed record CreateServiceResponse(string Id, string[]? Warnings);

public sealed record UpdateServiceResponse(string[]? Warnings);

public sealed record EnvironmentVariableResponse(
    string Name,
    string Value,
    string? ActiveStatus = null,
    string[]? RunningValues = null);

public sealed record ApplicationSecretResponse(
    string Name,
    string Target,
    string MountPath,
    int Version,
    long? UpdatedAt,
    string SecretId,
    bool ActiveOnRunningTasks,
    int? ActiveVersion = null,
    bool Managed = true);

public sealed record ApplicationSecretMutationResponse(
    ApplicationSecretResponse Secret,
    string[]? Warnings);

public sealed record ApplicationSettingsResponse(
    EnvironmentVariableResponse[] EnvironmentVariables,
    ApplicationSecretResponse[] Secrets,
    EnvironmentVariableResponse[]? ActiveEnvironmentVariables,
    ApplicationSecretResponse[]? ActiveSecrets,
    bool InSync,
    int RunningTaskCount,
    bool RunningTasksConsistent,
    bool TaskSpecsComplete = true);

public sealed record ApplicationVolumeMountResponse(
    string VolumeName,
    string MountPath,
    bool ReadOnly);

public sealed record ApplicationStorageResponse(
    ApplicationVolumeMountResponse[] Volumes,
    string? StorageNodeId,
    string? StorageNodeHostname,
    string? StorageNodeStatus,
    string? StorageNodeAvailability,
    string? StorageNodeReadiness,
    string? WaitingReason,
    bool SingleWriterEnforced,
    string? UpdateOrder);

public sealed record SwarmVolumeResponse(
    string Name,
    string? StorageNodeId,
    string? StorageNodeHostname,
    string? StorageNodeStatus,
    string? AttachedApplicationName,
    string? AttachedServiceId,
    string? MountPath,
    string? LastApplicationName,
    bool ExistsOnConnectedManager,
    bool CanDeleteViaApi,
    string? DeleteHint,
    long? CreatedAt);

public sealed record ServiceListItemResponse(
    string Id, string Name, string? Image, ulong? Version = null,
    string? Digest = null, ulong? DesiredReplicas = null, ulong? RunningReplicas = null,
    string? RolloutStatus = null, string? RolloutMessage = null, ServiceTaskError[]? TaskErrors = null,
    bool Managed = false, string? Kind = null, string? RegistryCredentialId = null,
    ApplicationSettingsResponse? Settings = null,
    ApplicationGitSourceResponse? GitSource = null,
    ApplicationDeploymentResponse? LatestDeployment = null,
    ApplicationDeploymentResponse? LastWorkingDeployment = null,
    ApplicationStorageResponse? Storage = null,
    string? ServiceMode = null,
    bool CanScale = false,
    bool CanRestart = false,
    string? StackName = null,
    string? LogDriver = null,
    ulong? CompletedTasks = null,
    ServiceTaskResponse[]? Tasks = null);

public sealed record ServiceTaskError(string TaskId, string? State, string? Message, string? Error);

public sealed record ServiceTaskResponse(
    string TaskId,
    ulong? Slot,
    string? NodeId,
    string? NodeHostname,
    string? DesiredState,
    string? State,
    string? Message,
    string? Error,
    string? Image,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt);

public sealed record ClusterJoinCommandsResponse(string Worker, string Manager)
{
    public override string ToString() => nameof(ClusterJoinCommandsResponse);
}
