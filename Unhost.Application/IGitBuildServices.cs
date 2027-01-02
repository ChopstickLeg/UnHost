using Unhost.Application.Models.Database;
using Unhost.Application.Models.DTO.Response;

namespace Unhost.Application;

public interface IGitSecretProtector
{
    string Protect(string plaintext, string swarmId, string applicationName, string repositoryOrigin);
    string Unprotect(string ciphertext, string swarmId, string applicationName, string repositoryOrigin);
}

public interface IGitBuildStore
{
    Task<ApplicationGitSource?> FindSourceAsync(string swarmId, string applicationName, CancellationToken cancellationToken);
    Task<ApplicationGitSource?> FindSourceReadOnlyAsync(string swarmId, string applicationName, CancellationToken cancellationToken) =>
        FindSourceAsync(swarmId, applicationName, cancellationToken);
    Task<ApplicationGitSource?> ReloadSourceAsync(ApplicationGitSource source, CancellationToken cancellationToken);
    Task<ApplicationGitSource[]> ListSourcesAsync(string swarmId, CancellationToken cancellationToken);
    void AddSource(ApplicationGitSource source);
    void RemoveSource(ApplicationGitSource source);

    Task<GitBuild?> FindBuildAsync(string buildId, CancellationToken cancellationToken);
    Task<GitBuild?> FindBuildInSwarmAsync(string swarmId, string buildId, CancellationToken cancellationToken);
    Task<GitBuild[]> ListBuildsAsync(string swarmId, string applicationName, int limit, CancellationToken cancellationToken);
    void AddBuild(GitBuild build);
    Task<GitBuild[]> MarkInterruptedBuildsFailedAsync(long finishedAt, CancellationToken cancellationToken);
    Task SaveAsync(CancellationToken cancellationToken);
}

public interface IImageBuilder
{
    bool IsConfigured { get; }
    string Mode { get; }
    Task<BuilderStatusResponse> GetStatusAsync(CancellationToken cancellationToken);
    Task BuildImageAsync(
        Stream tarContext,
        string dockerfilePath,
        string imageTag,
        Dictionary<string, string>? labels,
        string? registryConfigHeader,
        Func<string, Task> onLogLine,
        CancellationToken cancellationToken);
    Task<string> PushImageAsync(
        string repository,
        string tag,
        string? registryAuthHeader,
        Func<string, Task> onLogLine,
        CancellationToken cancellationToken);
    Task RemoveImageTagAsync(string imageTag, CancellationToken cancellationToken = default);
}
