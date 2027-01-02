namespace Unhost.Application.Models.DTO.Request;

public sealed record CreateGitApplicationRequest(
    string? Name,
    string? Kind,
    ulong? Replicas,
    string? RepositoryUrl,
    string? GitRef,
    string? DockerfilePath,
    string? BuildContext,
    string? TargetRepository,
    string? RegistryCredentialId = null,
    string? GitUsername = null,
    string? GitToken = null,
    EnvironmentVariableInput[]? EnvironmentVariables = null,
    InitialSecretInput[]? Secrets = null,
    string? StorageNodeId = null,
    VolumeMountInput[]? Volumes = null,
    string? GitHubAppId = null,
    long? GitHubInstallationId = null,
    long? GitHubRepositoryId = null,
    string? GitHubRepositoryFullName = null,
    bool AutoDeployEnabled = false,
    string? AutoDeployBranch = null)
{
    public override string ToString() => nameof(CreateGitApplicationRequest);
}

public sealed record UpsertApplicationGitSourceRequest(
    string? RepositoryUrl,
    string? DefaultRef,
    string? DockerfilePath,
    string? BuildContext,
    string? TargetRepository,
    string? RegistryCredentialId = null,
    string? GitUsername = null,
    string? GitToken = null,
    bool ClearGitCredentials = false,
    string? GitHubAppId = null,
    long? GitHubInstallationId = null,
    long? GitHubRepositoryId = null,
    string? GitHubRepositoryFullName = null,
    bool AutoDeployEnabled = false,
    string? AutoDeployBranch = null)
{
    public override string ToString() => nameof(UpsertApplicationGitSourceRequest);
}

public sealed record TriggerGitBuildRequest(string? GitRef = null);
