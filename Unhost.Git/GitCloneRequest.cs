namespace Unhost.Git;

public sealed record GitCloneRequest(
    string RepositoryUrl,
    string RepositoryOrigin,
    bool IsLoopbackHttp,
    string GitRef,
    string DestinationDirectory,
    string? Username,
    string? Token)
{
    public override string ToString() => nameof(GitCloneRequest);
}

public interface IGitRepositoryCloner
{
    Task<string> CloneAndResolveCommitAsync(
        GitCloneRequest request,
        Func<string, Task> onLogLine,
        CancellationToken cancellationToken);
}
