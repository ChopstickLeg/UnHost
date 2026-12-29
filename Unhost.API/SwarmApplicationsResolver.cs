using Microsoft.Extensions.DependencyInjection;
using Unhost.API.Agents;
using Unhost.Application;
using Unhost.Docker;

namespace Unhost.API;

internal sealed class SwarmApplicationsResolver(AgentSessionRegistry sessions) : ISwarmApplicationsResolver
{
    public async Task<SwarmApplications> ResolveAsync(
        IServiceProvider scopedServices,
        string? clusterId,
        string swarmId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(clusterId))
            return scopedServices.GetRequiredService<SwarmApplications>();

        if (!sessions.TryGet(clusterId, out var session) || session is null)
            throw new ApplicationProblem(503, "The remote agent is offline.");

        var docker = session.Docker;
        Unhost.Docker.Models.DockerSwarmResponse liveSwarm;
        try
        {
            liveSwarm = await docker.GetSwarmAsync(cancellationToken);
        }
        catch (HttpRequestException error) when (DockerService.IsNotActiveSwarmManagerError(error))
        {
            docker.ReadCache.ClearAll();
            throw new ApplicationProblem(409, "The agent is no longer managing the selected swarm.");
        }

        if (!string.Equals(liveSwarm.Id, swarmId, StringComparison.Ordinal))
        {
            docker.ReadCache.ClearAll();
            throw new ApplicationProblem(409, "The agent is no longer managing the selected swarm.");
        }

        var enrollmentStore = scopedServices.GetRequiredService<IAgentEnrollmentStore>();
        if (!await enrollmentStore.ClaimSwarmAsync(clusterId, swarmId, cancellationToken))
        {
            throw new ApplicationProblem(409, $"Swarm '{swarmId}' is owned by a different cluster.");
        }

        var swarmStore = scopedServices.GetRequiredService<ILocalSwarmStore>();
        var appStore = scopedServices.GetRequiredService<ISwarmApplicationStore>();
        var gate = scopedServices.GetRequiredService<ApplicationMutationGate>();
        var registries = scopedServices.GetRequiredService<RegistryCredentials>();
        var gitBuildStore = scopedServices.GetRequiredService<IGitBuildStore>();
        var coordinator = scopedServices.GetRequiredService<GitBuildCoordinator>();
        var deploymentStore = scopedServices.GetRequiredService<IApplicationDeploymentStore>();
        var deploymentOptions = scopedServices.GetRequiredService<DeploymentTrackingOptions>();
        var volumeStore = scopedServices.GetRequiredService<ISwarmVolumeStore>();

        return new SwarmApplications(
            docker,
            swarmStore,
            appStore,
            gate,
            session.Caddy,
            isRemote: true,
            registries: registries,
            gitBuildStore: gitBuildStore,
            hasActiveGitBuild: coordinator.HasActiveBuild,
            deploymentStore: deploymentStore,
            clusterId: clusterId,
            deploymentOptions: deploymentOptions,
            volumeStore: volumeStore);
    }
}
