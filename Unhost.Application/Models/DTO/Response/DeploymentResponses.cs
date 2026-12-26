namespace Unhost.Application.Models.DTO.Response;

public sealed record DeploymentSecretReferenceResponse(
    string Name,
    string Target,
    string MountPath,
    int Version,
    string SecretId);

public sealed record ApplicationDeploymentResponse(
    string Id,
    string SwarmId,
    string ApplicationName,
    string? ServiceId,
    int ConfigVersion,
    string Trigger,
    string? Image,
    string? ImageDigest,
    string? GitCommit,
    string? GitRef,
    string? GitBuildId,
    string? RegistryCredentialId,
    string? SourceDeploymentId,
    int? SourceConfigVersion,
    string Status,
    bool IsLastWorking,
    string? FailureReason,
    string RecoveryStatus,
    string? RecoveryTargetDeploymentId,
    int? RecoveryTargetConfigVersion,
    string? RecoveryMessage,
    string? Notes,
    EnvironmentVariableResponse[] EnvironmentVariables,
    DeploymentSecretReferenceResponse[] Secrets,
    ulong DesiredReplicas,
    long CreatedAt,
    long? FinishedAt,
    long? RecoveredAt);

public sealed record ApplicationDeploymentHistoryResponse(
    ApplicationDeploymentResponse? LatestDeployment,
    ApplicationDeploymentResponse? LastWorkingDeployment,
    ApplicationDeploymentResponse[] Deployments);

public sealed record RedeployDeploymentResponse(
    ApplicationDeploymentResponse Deployment,
    string[]? Warnings);
