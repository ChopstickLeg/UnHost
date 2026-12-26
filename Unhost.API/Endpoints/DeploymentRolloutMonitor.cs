using Unhost.API.Agents;
using Unhost.Application;

namespace Unhost.API.Endpoints;

internal sealed class DeploymentRolloutMonitor(
    IServiceScopeFactory scopes,
    AgentSessionRegistry sessions,
    DeploymentTrackingOptions options,
    ILogger<DeploymentRolloutMonitor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.PollInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await ReconcileOnceAsync(stoppingToken);
        }
    }

    internal async Task ReconcileOnceAsync(CancellationToken stoppingToken)
    {
        string?[] activeClusters;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var deploymentStore = scope.ServiceProvider.GetRequiredService<IApplicationDeploymentStore>();
            activeClusters = await deploymentStore.ListActiveClusterIdsAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error)
        {
            logger.LogDebug("Could not check active deployments ({ErrorType})", error.GetType().Name);
            return;
        }

        if (activeClusters.Length == 0)
            return;

        var hasLocal = false;
        HashSet<string>? remoteClusterIds = null;
        foreach (var clusterId in activeClusters)
        {
            if (string.IsNullOrWhiteSpace(clusterId))
            {
                hasLocal = true;
            }
            else
            {
                remoteClusterIds ??= new HashSet<string>(StringComparer.Ordinal);
                remoteClusterIds.Add(clusterId);
            }
        }

        if (hasLocal)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<SwarmApplications>()
                    .ReconcileDeploymentsAsync(logger, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                logger.LogDebug("Local Swarm deployment monitoring tick failed ({ErrorType})", error.GetType().Name);
            }
        }

        if (remoteClusterIds is { Count: > 0 })
        {
            await ReconcileRemoteSessionsAsync(remoteClusterIds, stoppingToken);
        }
    }

    private async Task ReconcileRemoteSessionsAsync(
        HashSet<string> activeRemoteClusterIds, CancellationToken stoppingToken)
    {
        foreach (var session in sessions.ListConnected())
        {
            if (stoppingToken.IsCancellationRequested)
                return;

            if (!activeRemoteClusterIds.Contains(session.ClusterId))
                continue;

            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var deploymentStore = scope.ServiceProvider.GetRequiredService<IApplicationDeploymentStore>();
                var enrollmentStore = scope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
                var swarmStore = scope.ServiceProvider.GetRequiredService<ILocalSwarmStore>();
                var appStore = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
                var gate = scope.ServiceProvider.GetRequiredService<ApplicationMutationGate>();
                var registries = scope.ServiceProvider.GetRequiredService<RegistryCredentials>();
                var gitBuildStore = scope.ServiceProvider.GetRequiredService<IGitBuildStore>();
                var coordinator = scope.ServiceProvider.GetRequiredService<GitBuildCoordinator>();
                var volumeStore = scope.ServiceProvider.GetRequiredService<ISwarmVolumeStore>();

                var info = await session.Docker.GetInfoAsync(stoppingToken);
                if (info.Swarm is not { LocalNodeState: "active", ControlAvailable: true })
                    continue;

                var swarm = await session.Docker.GetSwarmAsync(stoppingToken);
                if (!await enrollmentStore.OwnsSwarmAsync(session.ClusterId, swarm.Id, stoppingToken))
                    continue;

                var apps = new SwarmApplications(
                    session.Docker,
                    swarmStore,
                    appStore,
                    gate,
                    session.Caddy,
                    isRemote: true,
                    registries: registries,
                    gitBuildStore: gitBuildStore,
                    hasActiveGitBuild: coordinator.HasActiveBuild,
                    deploymentStore: deploymentStore,
                    clusterId: session.ClusterId,
                    deploymentOptions: options,
                    volumeStore: volumeStore);
                await apps.ReconcileDeploymentsAsync(logger, stoppingToken, expectedSwarmId: swarm.Id);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                logger.LogDebug("Remote Swarm deployment monitoring tick failed for cluster {ClusterId} ({ErrorType})",
                    session.ClusterId, error.GetType().Name);
            }
        }
    }
}
