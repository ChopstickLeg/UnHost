using System.Text.Json;
using Unhost.API.Agents;
using Unhost.Application;
using Unhost.Application.Models.DTO.Response;
using Unhost.Docker;
using Unhost.Registry;

namespace Unhost.API;

internal sealed class DockerInternalRegistryProvisioner(InternalRegistryManager manager)
    : IInternalRegistryProvisioner
{
    public Task<InternalRegistryContainerStatus> EnsureProvisionedAsync(
        InternalRegistryContainerSpec spec, CancellationToken cancellationToken) =>
        manager.EnsureProvisionedAsync(spec, cancellationToken);

    public Task<InternalRegistryContainerStatus> GetStatusAsync(
        int configuredLocalPort, bool includeDiskUsage, CancellationToken cancellationToken) =>
        manager.GetStatusAsync(configuredLocalPort, includeDiskUsage, cancellationToken);

    public Task<InternalRegistryGarbageCollectResult> RunGarbageCollectAsync(CancellationToken cancellationToken) =>
        manager.RunGarbageCollectAsync(cancellationToken);

    public Task StopIfProvisionedAsync(CancellationToken cancellationToken) =>
        manager.StopIfProvisionedAsync(cancellationToken);
}

internal sealed class AgentInternalRegistryAccessProvider(
    IAgentEnrollmentStore enrollmentStore,
    AgentSessionRegistry sessions,
    DockerService localDocker,
    ILocalSwarmStore localSwarmStore,
    ISwarmApplicationStore applicationStore,
    ApplicationMutationGate mutationGate) : IInternalRegistryAgentAccessProvider
{
    public async Task<InternalRegistryAgentAccessResponse[]> ListAgentAccessAsync(
        int localPort,
        string? publicHostname,
        CancellationToken cancellationToken)
    {
        var enrolled = await enrollmentStore.ListEnrolledAsync(cancellationToken);
        var connected = sessions.ListConnected().ToDictionary(s => s.ClusterId, StringComparer.Ordinal);
        var hasHttpsDomain = !string.IsNullOrWhiteSpace(publicHostname);
        var results = new List<InternalRegistryAgentAccessResponse>(enrolled.Count);

        foreach (var record in enrolled)
        {
            if (record.RevokedAt is not null)
                continue;

            connected.TryGetValue(record.ClusterId, out var session);
            var isConnected = session is not null;
            var proxyEnabled = session?.RegistryProxyEnabled == true;
            var proxyPort = proxyEnabled ? session!.RegistryProxyPort : (int?)null;

            bool accessible;
            string mode;
            string? note = null;

            if (hasHttpsDomain)
            {
                accessible = true;
                mode = "https-domain";
                if (!isConnected)
                    note = "Agent is currently offline; nodes can pull directly over HTTPS once online.";
            }
            else if (!isConnected)
            {
                accessible = false;
                mode = "offline";
                note = "Agent is currently offline.";
            }
            else if (proxyEnabled && proxyPort == localPort)
            {
                var nodeCount = await TryGetRemoteNodeCountAsync(session!, cancellationToken);
                if (nodeCount > 1)
                {
                    accessible = true;
                    mode = "manager-tunnel-only";
                    note = $"Multi-node remote Swarm ({nodeCount} nodes): loopback gRPC tunnel only serves the manager host. Configure a Public HTTPS hostname so worker nodes can pull internal registry images.";
                }
                else
                {
                    accessible = true;
                    mode = "agent-grpc-tunnel";
                }
            }
            else if (proxyEnabled && proxyPort != localPort)
            {
                accessible = false;
                mode = "port-mismatch";
                note = $"Agent registry proxy is listening on port {proxyPort}, but the internal registry local port is {localPort}. Update the agent port mapping or configure an HTTPS registry domain.";
            }
            else
            {
                accessible = false;
                mode = "tunnel-disabled";
                note = $"Agent registry tunnel is not enabled. Publish -p 127.0.0.1:{localPort}:{localPort} on the agent or configure an HTTPS registry domain.";
            }

            results.Add(new InternalRegistryAgentAccessResponse(
                ClusterId: record.ClusterId,
                Label: record.Label,
                Hostname: !string.IsNullOrWhiteSpace(session?.Hostname) ? session.Hostname : record.Hostname,
                Connected: isConnected,
                RegistryProxyEnabled: proxyEnabled,
                RegistryProxyPort: proxyPort,
                Accessible: accessible,
                AccessMode: mode,
                Note: note));
        }

        return results.ToArray();
    }

    public async Task<LiveClusterImageScanResult> ListLiveClusterServiceImagesAsync(CancellationToken cancellationToken)
    {
        var images = new List<string>();
        var unreachable = new List<string>();

        var hasLocalSwarm = await localSwarmStore.AnyLocalAsync(cancellationToken);
        if (!await TryCollectDockerImagesAsync(localDocker, expectActiveSwarm: hasLocalSwarm, images, cancellationToken))
        {
            unreachable.Add("local");
        }

        var enrolled = await enrollmentStore.ListEnrolledAsync(cancellationToken);
        var connectedByCluster = sessions.ListConnected().ToDictionary(s => s.ClusterId, StringComparer.Ordinal);
        var visitedClusters = new HashSet<string>(StringComparer.Ordinal);

        foreach (var record in enrolled)
        {
            if (record.RevokedAt is not null)
                continue;

            visitedClusters.Add(record.ClusterId);
            var displayName = !string.IsNullOrWhiteSpace(record.Hostname)
                ? record.Hostname
                : !string.IsNullOrWhiteSpace(record.Label)
                    ? record.Label
                    : record.ClusterId;

            if (!connectedByCluster.TryGetValue(record.ClusterId, out var session))
            {
                unreachable.Add(displayName);
                continue;
            }

            if (!await TryCollectDockerImagesAsync(session.Docker, expectActiveSwarm: true, images, cancellationToken))
            {
                unreachable.Add(string.IsNullOrWhiteSpace(session.Hostname) ? displayName : session.Hostname);
            }
        }

        foreach (var session in connectedByCluster.Values)
        {
            if (!visitedClusters.Add(session.ClusterId))
                continue;

            if (!await TryCollectDockerImagesAsync(session.Docker, expectActiveSwarm: true, images, cancellationToken))
            {
                unreachable.Add(string.IsNullOrWhiteSpace(session.Hostname) ? session.ClusterId : session.Hostname);
            }
        }

        return new LiveClusterImageScanResult(images.ToArray(), unreachable.ToArray());
    }

    public async Task<InternalRegistryCredentialRefreshResult> RefreshInternalRegistryAuthAcrossClustersAsync(
        int localPort,
        string? publicHostname,
        string encodedAuthHeader,
        CancellationToken cancellationToken)
    {
        var unrefreshed = new List<string>();

        var hasLocalSwarm = await localSwarmStore.AnyLocalAsync(cancellationToken);
        if (!await RefreshDockerClusterServicesAuthAsync(
            localDocker, expectActiveSwarm: hasLocalSwarm, localPort, publicHostname, encodedAuthHeader, applicationStore, mutationGate, cancellationToken))
        {
            unrefreshed.Add("local");
        }

        var enrolled = await enrollmentStore.ListEnrolledAsync(cancellationToken);
        var connectedByCluster = sessions.ListConnected().ToDictionary(s => s.ClusterId, StringComparer.Ordinal);
        var visitedClusters = new HashSet<string>(StringComparer.Ordinal);

        foreach (var record in enrolled)
        {
            if (record.RevokedAt is not null)
                continue;

            visitedClusters.Add(record.ClusterId);
            var displayName = !string.IsNullOrWhiteSpace(record.Hostname)
                ? record.Hostname
                : !string.IsNullOrWhiteSpace(record.Label)
                    ? record.Label
                    : record.ClusterId;

            if (!connectedByCluster.TryGetValue(record.ClusterId, out var session))
            {
                unrefreshed.Add(displayName);
                continue;
            }

            if (!await RefreshDockerClusterServicesAuthAsync(
                session.Docker, expectActiveSwarm: true, localPort, publicHostname, encodedAuthHeader, applicationStore, mutationGate, cancellationToken))
            {
                unrefreshed.Add(string.IsNullOrWhiteSpace(session.Hostname) ? displayName : session.Hostname);
            }
        }

        foreach (var session in connectedByCluster.Values)
        {
            if (!visitedClusters.Add(session.ClusterId))
                continue;

            if (!await RefreshDockerClusterServicesAuthAsync(
                session.Docker, expectActiveSwarm: true, localPort, publicHostname, encodedAuthHeader, applicationStore, mutationGate, cancellationToken))
            {
                unrefreshed.Add(string.IsNullOrWhiteSpace(session.Hostname) ? session.ClusterId : session.Hostname);
            }
        }

        return new InternalRegistryCredentialRefreshResult(unrefreshed.Count == 0, unrefreshed.ToArray());
    }

    private static async Task<int> TryGetRemoteNodeCountAsync(AgentSession session, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var nodes = await session.Docker.ListNodesAsync(timeout.Token);
            return nodes.Length;
        }
        catch
        {
            return 0;
        }
    }

    private static bool IsUnjoinedNonSwarmError(HttpRequestException error)
    {
        if (error.StatusCode is not (System.Net.HttpStatusCode.ServiceUnavailable or System.Net.HttpStatusCode.NotAcceptable))
            return false;

        var message = error.Message;
        // Locked/encrypted Swarm managers MUST fail closed so live rollback digests are never missed.
        if (message.Contains("needs to be unlocked", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("swarm is encrypted", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return message.Contains("not a swarm manager", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("not part of a swarm", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<bool> TryCollectDockerImagesAsync(
        DockerService docker,
        bool expectActiveSwarm,
        List<string> target,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var services = await docker.ListServicesAsync(timeout.Token);
            foreach (var svc in services)
            {
                var currentImage = svc.Spec.TaskTemplate?.ContainerSpec?.Image;
                if (!string.IsNullOrWhiteSpace(currentImage))
                    target.Add(currentImage);

                var previousImage = svc.PreviousSpec?.TaskTemplate?.ContainerSpec?.Image;
                if (!string.IsNullOrWhiteSpace(previousImage))
                    target.Add(previousImage);
            }
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex) when (!expectActiveSwarm && IsUnjoinedNonSwarmError(ex))
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> RefreshDockerClusterServicesAuthAsync(
        DockerService docker,
        bool expectActiveSwarm,
        int localPort,
        string? publicHostname,
        string encodedAuthHeader,
        ISwarmApplicationStore applicationStore,
        ApplicationMutationGate mutationGate,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var services = await docker.ListServicesAsync(timeout.Token);
            var allSucceeded = true;
            foreach (var svc in services)
            {
                if (svc.Version is null ||
                    svc.Spec.Labels?.ContainsKey("unhost.application") != true)
                {
                    continue;
                }

                var initialImage = svc.Spec.TaskTemplate?.ContainerSpec?.Image;
                if (!InternalRegistryNaming.MatchesInternalRegistry(initialImage, localPort, publicHostname))
                    continue;

                var swarmId = svc.Spec.Labels.GetValueOrDefault("unhost.swarm");
                var swarmGate = !string.IsNullOrWhiteSpace(swarmId) ? mutationGate.ForSwarm(swarmId) : null;
                var gateHeld = false;
                try
                {
                    if (swarmGate is not null)
                    {
                        await swarmGate.WaitAsync(timeout.Token);
                        gateHeld = true;
                    }

                    // Re-inspect under the per-swarm mutation gate so concurrent service updates cannot
                    // interleave with credential refresh or leave a stale preserved PreviousSpec.
                    var live = await docker.InspectIfPresentAsync(svc.Id, timeout.Token);
                    if (live?.Version is null ||
                        live.Spec.Labels?.ContainsKey("unhost.application") != true)
                    {
                        continue;
                    }

                    var liveImage = live.Spec.TaskTemplate?.ContainerSpec?.Image;
                    if (!InternalRegistryNaming.MatchesInternalRegistry(liveImage, localPort, publicHostname))
                        continue;

                    // Re-submit the unchanged Spec with the fresh X-Registry-Auth header so SwarmKit
                    // persists updated pull credentials in Raft without restarting healthy tasks.
                    await docker.UpdateServiceAsync(
                        live.Id,
                        live.Version.Index,
                        live.Spec,
                        registryAuthFrom: null,
                        rollback: null,
                        registryAuth: encodedAuthHeader,
                        cancellationToken: timeout.Token);

                    // SwarmKit unconditionally overwrites PreviousSpec with the current Spec on any
                    // non-rollback UpdateService call. Now that the update succeeded under swarmGate,
                    // durably preserve the real PreviousSpec (without clobbering an earlier preserved
                    // target across consecutive rotations) so rollback still restores the prior revision.
                    if (live.PreviousSpec is not null &&
                        !string.IsNullOrWhiteSpace(swarmId) &&
                        !string.IsNullOrWhiteSpace(live.Spec.Name))
                    {
                        var app = await applicationStore.FindAsync(swarmId, live.Spec.Name, CancellationToken.None);
                        if (app is not null)
                            app = await applicationStore.ReloadAsync(app, CancellationToken.None);
                        if (app is not null && string.IsNullOrWhiteSpace(app.PreservedPreviousSpec))
                        {
                            app.PreservedPreviousSpec = SwarmApplications.SerializeServiceSpec(live.PreviousSpec);
                            await applicationStore.SaveAsync(CancellationToken.None);
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    allSucceeded = false;
                }
                finally
                {
                    if (gateHeld)
                        swarmGate!.Release();
                }
            }
            return allSucceeded;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex) when (!expectActiveSwarm && IsUnjoinedNonSwarmError(ex))
        {
            return true;
        }
        catch
        {
            return false;
        }
    }
}

internal sealed class InternalRegistryGcHostedService(
    IServiceScopeFactory scopes,
    InternalRegistryOptions options,
    ILogger<InternalRegistryGcHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.GcCheckInterval <= TimeSpan.Zero)
            return;

        using var timer = new PeriodicTimer(options.GcCheckInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<InternalRegistryService>();
                if (!await service.IsScheduledGcDueAsync(stoppingToken))
                    continue;

                var result = await service.RunGarbageCollectionAsync(isScheduled: true, stoppingToken);
                if (result is not null)
                {
                    logger.LogInformation("Scheduled internal registry garbage collection finished: {Summary}", result.Summary);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Scheduled internal registry garbage collection failed.");
            }
        }
    }
}
