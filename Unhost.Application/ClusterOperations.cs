using System.Net;
using System.Text.Json;
using Unhost.Application.Models.DTO.Request;
using Unhost.Application.Models.DTO.Response;
using Unhost.Caddy;
using Unhost.Docker;
using Unhost.Docker.Models;
using static Unhost.Docker.SwarmIngress;

namespace Unhost.Application;

public sealed class ClusterOperations(DockerService docker, CaddyService caddy, ILocalSwarmStore store,
    SwarmInitialization initialization)
{
    private readonly SwarmIngress ingress = new(docker, CaddyService.AdminDirectory, CaddyService.AdminSocket, caddy.GetConfigAsync);

    public async Task<LocalClusterResponse> Cluster(CancellationToken cancellation)
    {
        DockerInfoResponse? info;
        using (var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
        {
            probeTimeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                info = await docker.GetInfoAsync(probeTimeout.Token);
            }
            catch (NotSupportedException)
            {
                return new LocalClusterResponse("incompatible", null, null, false, []);
            }
            catch (Exception error) when (IsDockerFailure(error, cancellation))
            {
                info = null;
            }
        }
        var state = EngineState(info);
        if (state != "manager")
        {
            return new LocalClusterResponse(state, info?.ServerVersion, null, false, []);
        }

        var swarm = await docker.GetSwarmAsync(cancellation);
        var imported = await store.ContainsAsync(swarm.Id, cancellation);
        var nodes = await docker.ListNodesAsync(cancellation);
        bool? ingressReady = null;
        string? ingressError = null;
        if (imported)
            (ingressReady, ingressError) = await ingress.CheckIngressStatusAsync(swarm.Id, cancellation);

        return new LocalClusterResponse(state, info!.ServerVersion, swarm.Id, imported,
            nodes.Select(node => new ClusterNodeResponse(
                node.Id, string.IsNullOrWhiteSpace(node.Description?.Hostname) ? node.Id : node.Description.Hostname,
                node.Spec.Role, node.Status.State, node.Spec.Availability))
                .OrderBy(node => node.Hostname, StringComparer.OrdinalIgnoreCase)
                .ThenBy(node => node.Id, StringComparer.Ordinal)
                .ToArray(),
            ingressReady, ingressError);
    }

    public async Task Init(InitializeLocalSwarmRequest request, CancellationToken cancellation)
    {
        var address = request.AdvertiseAddress?.Trim();
        if (string.IsNullOrEmpty(address) || address.Length > 255 || address.Any(char.IsWhiteSpace))
        {
            throw new ApplicationProblem(400, "Enter the host IP address or network interface other nodes can reach.");
        }

        await initialization.Gate.WaitAsync(cancellation);
        try
        {
            var info = await docker.GetInfoAsync(cancellation);
            var state = EngineState(info);
            if (state == "standalone")
            {
                try
                {
                    await docker.InitializeSwarmAsync(new DockerSwarmInitRequest(address), cancellation);
                }
                catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.BadRequest
                    or HttpStatusCode.InternalServerError or HttpStatusCode.ServiceUnavailable)
                {
                    // Docker may already have applied initialization when the request failed.
                    var currentState = EngineState(await docker.GetInfoAsync(cancellation));
                    if (currentState == "standalone")
                    {
                        if (error.StatusCode == HttpStatusCode.ServiceUnavailable)
                        {
                            throw;
                        }

                        throw new ApplicationProblem(422, "Docker could not initialize Swarm. Verify the advertised address and try again.");
                    }

                    if (currentState != "manager")
                    {
                        throw ManagerRequired();
                    }
                }

                info = await docker.GetInfoAsync(cancellation);
            }
            if (EngineState(info) != "manager")
            {
                throw ManagerRequired();
            }

            await Register(info.Swarm?.NodeId, cancellation);
        }
        finally
        {
            initialization.Gate.Release();
        }
    }

    public async Task Import(CancellationToken cancellation)
    {
        await initialization.Gate.WaitAsync(cancellation);
        try
        {
            var info = await docker.GetInfoAsync(cancellation);
            if (EngineState(info) != "manager")
                throw ManagerRequired();

            await Register(info.Swarm?.NodeId, cancellation);
        }
        finally
        {
            initialization.Gate.Release();
        }
    }

    private async Task Register(string? nodeId, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
            throw new JsonException("Docker returned no Swarm node ID for ingress placement.");

        var nodes = await docker.ListNodesAsync(cancellation);
        var manager = nodes.FirstOrDefault(node => node.Id == nodeId)
            ?? throw new JsonException("Docker did not return the connected Swarm manager node.");
        if (!string.Equals(manager.Spec.Availability, "active", StringComparison.OrdinalIgnoreCase))
            throw new ApplicationProblem(409,
                $"The connected Swarm manager node is '{manager.Spec.Availability}'. Set node availability to active before setting up UnHost ingress.");
        if (!string.Equals(manager.Status.State, "ready", StringComparison.OrdinalIgnoreCase))
            throw new ApplicationProblem(409,
                $"The connected Swarm manager node is '{manager.Status.State}'. Wait until the node is ready before setting up UnHost ingress.");

        var swarm = await docker.GetSwarmAsync(cancellation);
        var alreadyLocal = await store.ContainsAsync(swarm.Id, cancellation, isRemote: false);
        if (!alreadyLocal && !await store.RegisterAsync(swarm.Id, cancellation))
            throw new ApplicationProblem(409, $"Swarm '{swarm.Id}' is already managed by a remote agent.");

        try
        {
            await ingress.SetupCaddy(swarm.Id, nodeId, cancellation);
        }
        catch
        {
            if (!alreadyLocal)
            {
                try { await store.RemoveUnreferencedLocalAsync(swarm.Id, CancellationToken.None); }
                catch { /* Best-effort cleanup of unreferenced local reservation. */ }
            }
            throw;
        }
    }

    public async Task<ClusterJoinCommandsResponse> JoinCommands(CancellationToken cancellation)
    {
        var info = await docker.GetInfoAsync(cancellation);
        if (EngineState(info) != "manager")
        {
            throw ManagerRequired();
        }

        var swarm = await docker.GetSwarmAsync(cancellation);
        if (!await store.ContainsAsync(swarm.Id, cancellation))
        {
            throw new ApplicationProblem(409, "Import this Swarm before requesting join commands.");
        }

        var nodes = await docker.ListNodesAsync(cancellation);
        var address = nodes.FirstOrDefault(node => node.Id == info.Swarm?.NodeId)?.ManagerStatus?.Addr;
        if (address is null || !IPEndPoint.TryParse(address, out var endpoint) || endpoint.Port == 0 ||
            swarm.JoinTokens is not { } tokens || !ValidToken(tokens.Worker) || !ValidToken(tokens.Manager))
        {
            throw new ApplicationProblem(503, "Docker did not report an advertised manager address and both join tokens.");
        }

        var target = endpoint.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? $"'{endpoint}'"
            : endpoint.ToString();
        return new ClusterJoinCommandsResponse(
            $"docker swarm join --token {tokens.Worker} {target}",
            $"docker swarm join --token {tokens.Manager} {target}");
    }

    private static ApplicationProblem ManagerRequired() =>
        new(409, "Connect UnHost to a Swarm manager to perform this action.");
}

public sealed class SwarmInitialization : IDisposable
{
    public SemaphoreSlim Gate { get; } = new(1, 1);

    public void Dispose() => Gate.Dispose();
}
