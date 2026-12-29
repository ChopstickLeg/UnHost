using System.Diagnostics;
using Unhost.API.Agents;
using Unhost.Application;
using Unhost.Docker;
using Unhost.Docker.Models;

namespace Unhost.API.Endpoints;

internal sealed class SwarmApplicationReconciler(
    IServiceScopeFactory scopes,
    AgentSessionRegistry sessions,
    ApplicationMutationGate gate,
    ILogger<SwarmApplicationReconciler> logger) : BackgroundService
{
    private static readonly long FallbackSweepIntervalTicks = TimeSpan.FromSeconds(60).Ticks;
    private long _lastSweepStopwatchTicks;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        do
        {
            var now = Stopwatch.GetTimestamp();
            var fallbackDue = _lastSweepStopwatchTicks == 0 ||
                Stopwatch.GetElapsedTime(_lastSweepStopwatchTicks, now).Ticks >= FallbackSweepIntervalTicks;
            if (!gate.HasDirtyApplications && !fallbackDue)
                continue;

            var epoch = gate.CaptureApplicationsEpoch();
            _lastSweepStopwatchTicks = now;

            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var appStore = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
                if (!await appStore.HasPendingAsync(stoppingToken))
                {
                    gate.MarkApplicationsClean(epoch);
                    continue;
                }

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
                var registries = scope.ServiceProvider.GetRequiredService<RegistryCredentials>();
                var deploymentStore = scope.ServiceProvider.GetRequiredService<IApplicationDeploymentStore>();
                var deploymentOptions = scope.ServiceProvider.GetRequiredService<DeploymentTrackingOptions>();
                var volumeStore = scope.ServiceProvider.GetRequiredService<ISwarmVolumeStore>();

                DockerSwarmResponse swarm;
                try
                {
                    swarm = await session.Docker.GetSwarmAsync(stoppingToken);
                }
                catch (HttpRequestException error) when (DockerService.IsNotActiveSwarmManagerError(error))
                {
                    continue;
                }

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
