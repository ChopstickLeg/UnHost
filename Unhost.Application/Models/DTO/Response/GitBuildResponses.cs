namespace Unhost.Application.Models.DTO.Response;

public sealed record BuilderStatusResponse(
    bool Configured,
    bool Reachable,
    string Mode,
    string? EngineVersion = null,
    string? Error = null);

public sealed record ApplicationGitSourceResponse(
    string RepositoryUrl,
    string DefaultRef,
    string DockerfilePath,
    string BuildContext,
    string TargetRepository,
    string? RegistryCredentialId,
    bool HasGitCredentials,
    string? GitUsername,
    long CreatedAt,
    long UpdatedAt,
    string? GitHubAppId = null,
    long? GitHubInstallationId = null,
    long? GitHubRepositoryId = null,
    string? GitHubRepositoryFullName = null,
    bool AutoDeployEnabled = false,
    string? AutoDeployBranch = null);

public sealed record GitBuildSummaryResponse(
    string Id,
    string SwarmId,
    string ApplicationName,
    string RepositoryUrl,
    string RequestedRef,
    string? ResolvedCommit,
    string DockerfilePath,
    string BuildContext,
    string TargetRepository,
    string? RegistryCredentialId,
    string? RegistryCredentialName,
    string Status,
    string CurrentStage,
    string? FailedStage,
    string? ImageDigest,
    string? ImageReference,
    string? ServiceId,
    string? ErrorMessage,
    long CreatedAt,
    long? StartedAt,
    long? FinishedAt,
    string Trigger = "git_deploy",
    string? WebhookDeliveryId = null,
    string? TriggerSummary = null);

public sealed record GitBuildResponse(
    string Id,
    string SwarmId,
    string ApplicationName,
    string RepositoryUrl,
    string RequestedRef,
    string? ResolvedCommit,
    string DockerfilePath,
    string BuildContext,
    string TargetRepository,
    string? RegistryCredentialId,
    string? RegistryCredentialName,
    string Status,
    string CurrentStage,
    string? FailedStage,
    string? ImageDigest,
    string? ImageReference,
    string? ServiceId,
    string? ErrorMessage,
    string Logs,
    bool LogTruncated,
    long CreatedAt,
    long? StartedAt,
    long? FinishedAt,
    string Trigger = "git_deploy",
    string? WebhookDeliveryId = null,
    string? TriggerSummary = null);

public sealed record GitBuildLogEvent(string Stage, string Text);

public sealed record GitBuildStageEvent(
    string Status,
    string CurrentStage,
    string? ResolvedCommit,
    string? ImageDigest,
    string? ImageReference,
    string? ServiceId,
    string? FailedStage,
    string? ErrorMessage,
    long? StartedAt,
    long? FinishedAt);
