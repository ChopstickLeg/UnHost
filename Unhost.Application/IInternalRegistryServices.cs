using Unhost.Application.Models.Database;
using Unhost.Application.Models.DTO.Response;
using Unhost.Docker;

namespace Unhost.Application;

public interface IInternalRegistrySecretProtector
{
    string Protect(string plaintext);
    string Unprotect(string ciphertext);
}

public sealed record InternalRegistryBuildDigestRecord(
    string SwarmId,
    string ApplicationName,
    string TargetRepository,
    string ImageDigest,
    long CreatedAt);

public sealed record InternalRegistryDeploymentDigestRecord(
    string SwarmId,
    string ApplicationName,
    string Image,
    string Status,
    long ConfigVersion,
    long CreatedAt);

public sealed record LiveClusterImageScanResult(
    string[] Images,
    string[] UnreachableClusters);

public sealed record InternalRegistryCredentialRefreshResult(
    bool AllClustersRefreshed,
    string[] UnrefreshedClusters);

public interface IInternalRegistryStore
{
    Task<InternalRegistryConfig?> FindAsync(CancellationToken cancellationToken);
    Task<InternalRegistryConfig?> ReloadAsync(InternalRegistryConfig? tracked, CancellationToken cancellationToken);
    void Add(InternalRegistryConfig config);
    Task SaveAsync(CancellationToken cancellationToken);
    Task<string[]> ListAllTrackedApplicationSpecsAsync(CancellationToken cancellationToken);
    Task<InternalRegistryDeploymentDigestRecord[]> ListAllDeploymentImagesAsync(CancellationToken cancellationToken);
    Task<InternalRegistryBuildDigestRecord[]> ListAllPushedBuildDigestsAsync(CancellationToken cancellationToken);
}

public interface IInternalRegistryProvisioner
{
    Task<InternalRegistryContainerStatus> EnsureProvisionedAsync(
        InternalRegistryContainerSpec spec, CancellationToken cancellationToken);

    Task<InternalRegistryContainerStatus> GetStatusAsync(
        int configuredLocalPort, bool includeDiskUsage, CancellationToken cancellationToken);

    Task<InternalRegistryGarbageCollectResult> RunGarbageCollectAsync(CancellationToken cancellationToken);

    Task StopIfProvisionedAsync(CancellationToken cancellationToken);
}

public interface IInternalRegistryAgentAccessProvider
{
    Task<InternalRegistryAgentAccessResponse[]> ListAgentAccessAsync(
        int localPort, string? publicHostname, CancellationToken cancellationToken);

    Task<LiveClusterImageScanResult> ListLiveClusterServiceImagesAsync(CancellationToken cancellationToken);

    Task<InternalRegistryCredentialRefreshResult> RefreshInternalRegistryAuthAcrossClustersAsync(
        int localPort, string? publicHostname, string encodedAuthHeader, CancellationToken cancellationToken);
}
