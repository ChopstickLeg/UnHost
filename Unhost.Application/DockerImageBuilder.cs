using Unhost.Application.Models.DTO.Response;
using Unhost.Docker;

namespace Unhost.Application;

public sealed class DockerImageBuilder : IImageBuilder, IDisposable
{
    private readonly DockerBuilderClient? _client;

    public bool IsConfigured { get; }
    public string Mode { get; }

    public DockerImageBuilder(bool enabled, string mode, DockerBuilderEndpointOptions? endpointOptions)
    {
        IsConfigured = enabled && endpointOptions is not null;
        Mode = IsConfigured ? mode : "disabled";
        _client = IsConfigured ? new DockerBuilderClient(endpointOptions!) : null;
    }

    public DockerImageBuilder(DockerBuilderClient client, string mode = "dedicated-docker")
    {
        IsConfigured = true;
        Mode = mode;
        _client = client;
    }

    public async Task<BuilderStatusResponse> GetStatusAsync(CancellationToken cancellationToken)
    {
        if (!IsConfigured || _client is null)
        {
            return new BuilderStatusResponse(
                Configured: false,
                Reachable: false,
                Mode: "disabled",
                EngineVersion: null,
                Error: "Git image builder is disabled. Enable UnHost:Builder:Enabled or configure UnHost:Builder:DockerHost.");
        }

        try
        {
            var version = await _client.GetVersionAsync(cancellationToken);
            return new BuilderStatusResponse(
                Configured: true,
                Reachable: true,
                Mode: Mode,
                EngineVersion: version.Version,
                Error: null);
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new BuilderStatusResponse(
                Configured: true,
                Reachable: false,
                Mode: Mode,
                EngineVersion: null,
                Error: "The configured Docker builder is unreachable. Check the builder Docker connection.");
        }
    }

    public Task BuildImageAsync(
        Stream tarContext,
        string dockerfilePath,
        string imageTag,
        Dictionary<string, string>? labels,
        string? registryConfigHeader,
        Func<string, Task> onLogLine,
        CancellationToken cancellationToken)
    {
        if (!IsConfigured || _client is null)
            throw new ApplicationProblem(503, "No Docker builder is configured for Git builds.");

        return _client.BuildImageAsync(tarContext, dockerfilePath, imageTag, labels, registryConfigHeader, onLogLine, cancellationToken);
    }

    public Task<string> PushImageAsync(
        string repository,
        string tag,
        string? registryAuthHeader,
        Func<string, Task> onLogLine,
        CancellationToken cancellationToken)
    {
        if (!IsConfigured || _client is null)
            throw new ApplicationProblem(503, "No Docker builder is configured for Git builds.");

        return _client.PushImageAsync(repository, tag, registryAuthHeader, onLogLine, cancellationToken);
    }

    public Task RemoveImageTagAsync(string imageTag, CancellationToken cancellationToken = default) =>
        _client is null ? Task.CompletedTask : _client.RemoveImageTagAsync(imageTag, cancellationToken);

    public void Dispose() => _client?.Dispose();
}
