using Unhost.API.Agents;
using Unhost.Application;

namespace Unhost.API.Endpoints;

internal sealed class SwarmApplicationReconciler(
    IServiceScopeFactory scopes,
    AgentSessionRegistry sessions,
    ILogger<SwarmApplicationReconciler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<SwarmApplications>().ReconcileAsync(logger, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                logger.LogDebug(error, "Local Swarm application reconciliation could not run");
            }

            await ReconcileRemoteSessionsAsync(stoppingToken);
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task ReconcileRemoteSessionsAsync(CancellationToken stoppingToken)
    {
        foreach (var session in sessions.ListConnected())
        {
            if (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var appStore = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
                if (!await appStore.HasPendingAsync(stoppingToken))
                {
                    return;
                }

                var enrollmentStore = scope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
                var swarmStore = scope.ServiceProvider.GetRequiredService<ILocalSwarmStore>();
                var gate = scope.ServiceProvider.GetRequiredService<ApplicationMutationGate>();
                var registries = scope.ServiceProvider.GetRequiredService<RegistryCredentials>();
                var deploymentStore = scope.ServiceProvider.GetRequiredService<IApplicationDeploymentStore>();
                var deploymentOptions = scope.ServiceProvider.GetRequiredService<DeploymentTrackingOptions>();
                var volumeStore = scope.ServiceProvider.GetRequiredService<ISwarmVolumeStore>();

                var info = await session.Docker.GetInfoAsync(stoppingToken);
                if (info.Swarm is not { LocalNodeState: "active", ControlAvailable: true })
                {
                    continue;
                }

                var swarm = await session.Docker.GetSwarmAsync(stoppingToken);
                if (!await enrollmentStore.OwnsSwarmAsync(session.ClusterId, swarm.Id, stoppingToken))
                {
                    continue;
                }

                var apps = new SwarmApplications(
                    session.Docker, swarmStore, appStore, gate, session.Caddy,
                    isRemote: true, registries: registries,
                    deploymentStore: deploymentStore, clusterId: session.ClusterId,
                    deploymentOptions: deploymentOptions, volumeStore: volumeStore);
                await apps.ReconcileAsync(logger, stoppingToken, expectedSwarmId: swarm.Id);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                logger.LogDebug(error, "Remote Swarm application reconciliation could not run for cluster {ClusterId}", session.ClusterId);
            }
        }
    }
}
