using System.Net;
using System.Text.Json;
using Unhost.Docker.Models;

namespace Unhost.Docker;

public sealed class SwarmIngress(DockerService docker, string adminDirectory, string adminSocket,
    Func<CancellationToken, Task> probeAdmin)
{
    public const string IngressName = "unhost-caddy";
    public const string IngressOwnership = "unhost.ingress.swarm";
    private const string IngressImage = "caddy:2-alpine";
    private readonly string IngressAdminEnvironment = "CADDY_ADMIN=unix/" + adminSocket + "|0666";
    private static readonly string[] IngressRequiredArgs = ["caddy", "run", "--resume"];

    private sealed record IngressTarget(
        string SwarmId,
        string? NodeId,
        string NetworkId,
        string DataVolume,
        string ConfigVolume,
        DockerMount DataMount,
        DockerMount ConfigMount,
        DockerMount AdminMount,
        DockerEndpointPortConfig[] RequiredPorts);

    private IngressTarget CreateIngressTarget(string swarmId, string? nodeId, string networkId)
    {
        var dataVolume = $"unhost-caddy-data-{swarmId}";
        var configVolume = $"unhost-caddy-config-{swarmId}";
        return new(
            swarmId,
            nodeId,
            networkId,
            dataVolume,
            configVolume,
            new DockerMount { Type = "volume", Source = dataVolume, Target = "/data" },
            new DockerMount { Type = "volume", Source = configVolume, Target = "/config" },
            new DockerMount { Type = "volume", Source = "unhost-caddy-admin", Target = adminDirectory },
            [
                new() { Protocol = "tcp", PublishedPort = 80, TargetPort = 80, PublishMode = "host" },
                new() { Protocol = "tcp", PublishedPort = 443, TargetPort = 443, PublishMode = "host" },
                new() { Protocol = "udp", PublishedPort = 443, TargetPort = 443, PublishMode = "host" }
            ]);
    }

    public async Task SetupCaddy(string swarmId, string nodeId,
        CancellationToken cancellation)
    {
        DockerServiceListItem? existing = null;
        try
        {
            existing = await docker.InspectServiceAsync(IngressName, cancellation);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            // First registration of this Swarm.
        }

        if (existing is not null && existing.Spec.Labels?.GetValueOrDefault(IngressOwnership) != swarmId)
            throw new DockerOperationException(409, $"A service named '{IngressName}' already exists. Resolve the name conflict before setting up UnHost ingress.");

        var preflightTarget = CreateIngressTarget(swarmId, nodeId, "");
        if (existing is not null)
        {
            var preflightTask = existing.Spec.TaskTemplate;
            var preflightContainer = preflightTask?.ContainerSpec;
            if (preflightTask is null || preflightContainer is null || existing.Version is null)
                throw new JsonException("Docker returned an incomplete ingress service.");

            if (HasDockerSocketMount(preflightContainer.Mounts))
                throw new DockerOperationException(409, "The existing Caddy ingress service mounts the Docker socket. Remove the Docker socket mount before setting up UnHost ingress.");

            var existingNodeId = ExtractPinnedNodeId(preflightTask.Placement?.Constraints);
            if (existingNodeId is not null && existingNodeId != nodeId)
                throw new DockerOperationException(409,
                    $"UnHost ingress is pinned to Swarm manager '{existingNodeId}'. Run this action from that manager, or back up and migrate the '{preflightTarget.DataVolume}' and '{preflightTarget.ConfigVolume}' volumes before moving ingress.");

            _ = MergeIngressPorts(existing.Spec.EndpointSpec?.Ports, preflightTarget.RequiredPorts);
        }

        // Complete all read-only conflict checks before mutating Docker networks, volumes, or services.
        foreach (var other in await docker.ListServicesAsync(cancellation))
        {
            if (other.Spec.Name == IngressName)
                continue;
            foreach (var port in other.Spec.EndpointSpec?.Ports ?? [])
            {
                if (!preflightTarget.RequiredPorts.Any(req =>
                    string.Equals(port.Protocol ?? "tcp", req.Protocol, StringComparison.OrdinalIgnoreCase) &&
                    port.PublishedPort == req.PublishedPort))
                    continue;

                if (string.Equals(port.PublishMode, "host", StringComparison.OrdinalIgnoreCase))
                {
                    var otherTasks = await docker.ListTasksAsync(other.Id, cancellation);
                    var onManager = otherTasks.Any(task =>
                        task.ServiceId == other.Id && task.NodeId == nodeId &&
                        (task.DesiredState == "running" || task.Status?.State == "running"));
                    if (!onManager)
                        continue;
                }

                throw new DockerOperationException(409,
                    $"Swarm service '{other.Spec.Name}' already publishes port {port.PublishedPort}/{port.Protocol ?? "tcp"}. Free ports 80/tcp, 443/tcp, and 443/udp before setting up UnHost ingress.");
            }
        }

        _ = await docker.FindIngressNetworkAsync(swarmId, cancellation);
        await docker.CheckIngressVolumeAsync(preflightTarget.DataVolume, swarmId, cancellation);
        await docker.CheckIngressVolumeAsync(preflightTarget.ConfigVolume, swarmId, cancellation);
        await docker.CheckAdminVolumeAsync(preflightTarget.AdminMount.Source!, cancellation);

        var network = await docker.EnsureIngressNetworkAsync(swarmId, cancellation);
        var target = CreateIngressTarget(swarmId, nodeId, network);
        await docker.EnsureIngressVolumeAsync(target.DataVolume, swarmId, cancellation);
        await docker.EnsureIngressVolumeAsync(target.ConfigVolume, swarmId, cancellation);
        await docker.EnsureAdminVolumeAsync(target.AdminMount.Source!, cancellation);

        string serviceId;
        var updated = false;
        if (existing is not null)
        {
            var task = existing.Spec.TaskTemplate;
            var container = task?.ContainerSpec;
            if (task is null || container is null || existing.Version is null)
                throw new JsonException("Docker returned an incomplete ingress service.");

            var existingNodeId = ExtractPinnedNodeId(task.Placement?.Constraints);
            if (existingNodeId is not null && existingNodeId != nodeId)
                throw new DockerOperationException(409,
                    $"UnHost ingress is pinned to Swarm manager '{existingNodeId}'. Run this action from that manager, or back up and migrate the '{target.DataVolume}' and '{target.ConfigVolume}' volumes before moving ingress.");

            var networks = task.Networks ?? existing.Spec.Networks ?? [];
            var mounts = container.Mounts ?? [];
            var mergedPorts = MergeIngressPorts(existing.Spec.EndpointSpec?.Ports, target.RequiredPorts);
            var updateState = existing.UpdateStatus?.State;
            var needsForceRecovery = updateState is "paused" or "rollback_paused" ||
                updateState?.StartsWith("rollback", StringComparison.Ordinal) == true;
            if (!IsIngressSpecComplete(existing.Spec, target, out _) || needsForceRecovery)
            {
                var managedTargets = new HashSet<string>(StringComparer.Ordinal) { "/data", "/config", adminDirectory };
                var existingConstraints = task.Placement?.Constraints ?? [];
                var mergedConstraints = existingConstraints.Contains($"node.id=={nodeId}", StringComparer.Ordinal)
                    ? existingConstraints
                    : [.. existingConstraints, $"node.id=={nodeId}"];
                await docker.UpdateServiceAsync(existing.Id, existing.Version.Index, existing.Spec with
                {
                    Mode = new() { Replicated = new() { Replicas = 1 } },
                    UpdateConfig = (existing.Spec.UpdateConfig ?? new()) with { Order = "stop-first" },
                    Networks = null,
                    TaskTemplate = task with
                    {
                        ForceUpdate = needsForceRecovery ? (task.ForceUpdate ?? 0) + 1 : task.ForceUpdate,
                        Placement = (task.Placement ?? new()) with { Constraints = mergedConstraints },
                        Networks = networks.Any(item => item.Target == network) ? networks : [.. networks, new() { Target = network }],
                        ContainerSpec = container with
                        {
                            Image = IngressImage,
                            Args = IngressRequiredArgs,
                            Env = [.. (container.Env ?? []).Where(value => !value.StartsWith("CADDY_ADMIN=", StringComparison.Ordinal)), IngressAdminEnvironment],
                            Mounts = [.. mounts.Where(mount => mount.Target is null || !managedTargets.Contains(mount.Target)), target.DataMount, target.ConfigMount, target.AdminMount]
                        }
                    },
                    EndpointSpec = (existing.Spec.EndpointSpec ?? new()) with
                    {
                        Ports = mergedPorts
                    }
                }, registryAuthFrom: "spec", cancellationToken: cancellation);
                updated = true;
            }

            serviceId = existing.Id;
        }
        else
        {
            var created = await docker.CreateServiceAsync(new DockerServiceSpec
            {
                Name = IngressName,
                Labels = new() { [IngressOwnership] = swarmId },
                Mode = new() { Replicated = new() { Replicas = 1 } },
                UpdateConfig = new() { Order = "stop-first" },
                TaskTemplate = new()
                {
                    Placement = new() { Constraints = [$"node.id=={nodeId}"] },
                    Networks = [new() { Target = network }],
                    ContainerSpec = new()
                    {
                        Image = IngressImage,
                        Args = IngressRequiredArgs,
                        Env = [IngressAdminEnvironment],
                        Mounts = [target.DataMount, target.ConfigMount, target.AdminMount]
                    }
                },
                EndpointSpec = new()
                {
                    Ports = target.RequiredPorts
                }
            }, cancellation);
            serviceId = created.Id;
        }

        await WaitForIngressReadyAsync(serviceId, updated, cancellation);
    }

    private async Task WaitForIngressReadyAsync(
        string serviceId, bool afterUpdate, CancellationToken cancellation)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
        string? lastError = null;
        while (true)
        {
            var service = await docker.InspectServiceAsync(IngressName, cancellation);
            var updateState = service.UpdateStatus?.State;
            if (updateState is "paused" || updateState?.StartsWith("rollback", StringComparison.Ordinal) == true)
            {
                throw new DockerOperationException(409,
                    $"Caddy ingress update failed ({updateState}): {service.UpdateStatus?.Message ?? "Check the unhost-caddy service logs."}");
            }

            var tasks = CurrentIngressTasks(service, await docker.ListTasksAsync(serviceId, cancellation), afterUpdate);
            var updating = updateState == "updating";
            var hasRunning = !updating && tasks.Any(task => task.Status?.State == "running");
            if (!hasRunning && tasks.FirstOrDefault() is { Status.State: "rejected" or "failed" } failed)
            {
                var reason = !string.IsNullOrWhiteSpace(failed.Status.Err)
                    ? failed.Status.Err
                    : failed.Status.Message ?? failed.Status.State;
                throw new DockerOperationException(409, $"Caddy ingress could not start: {reason}");
            }

            if (hasRunning)
            {
                using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                probeTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    await probeAdmin(probeTimeout.Token);
                    return;
                }
                catch (Exception error) when (!cancellation.IsCancellationRequested &&
                    error is HttpRequestException or IOException or JsonException or OperationCanceledException)
                {
                    lastError = "Caddy is running, but its admin socket is not reachable from UnHost. Verify the unhost-caddy-admin volume mount.";
                }
            }
            else if (updating)
            {
                lastError = "Caddy ingress update is still in progress.";
            }
            else if (tasks.FirstOrDefault(task => !string.IsNullOrWhiteSpace(task.Status?.Err)) is { Status.Err: { } taskErr })
            {
                lastError = $"Caddy ingress is not ready: {taskErr}";
            }
            else if (tasks.FirstOrDefault()?.Status is { } status)
            {
                lastError = !string.IsNullOrWhiteSpace(status.Message)
                    ? $"Caddy ingress is not ready: {status.Message}"
                    : $"Caddy ingress is not ready ({status.State ?? "starting"}).";
            }

            if (DateTimeOffset.UtcNow >= deadline)
                throw new DockerOperationException(503, lastError ?? "Caddy ingress did not become ready in time. Check the unhost-caddy service logs.");

            await Task.Delay(200, cancellation);
        }
    }

    private static DockerSwarmTask[] CurrentIngressTasks(
        DockerServiceListItem service, DockerSwarmTask[] allTasks, bool filterByUpdateStart)
    {
        var startedAt = filterByUpdateStart || service.UpdateStatus?.State is "updating" or "completed"
            ? service.UpdateStatus?.StartedAt
            : null;
        return allTasks
            .Where(task => task.ServiceId == service.Id)
            .Where(task => startedAt is null || task.CreatedAt is null || task.CreatedAt >= startedAt)
            .OrderByDescending(task => task.CreatedAt ?? task.UpdatedAt)
            .ToArray();
    }

    public async Task<(bool Ready, string? Error)> CheckIngressStatusAsync(
        string swarmId, CancellationToken cancellation)
    {
        using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        probeTimeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            DockerServiceListItem service;
            try
            {
                service = await docker.InspectServiceAsync(IngressName, probeTimeout.Token);
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
            {
                return (false, "Caddy ingress service is not provisioned yet.");
            }

            if (service.Spec.Labels?.GetValueOrDefault(IngressOwnership) != swarmId)
                return (false, $"A service named '{IngressName}' is not owned by this Swarm.");

            var network = await docker.FindIngressNetworkAsync(swarmId, probeTimeout.Token);
            if (network is null)
                return (false, "The UnHost ingress network is missing.");

            var pinnedNodeId = ExtractPinnedNodeId(service.Spec.TaskTemplate?.Placement?.Constraints);
            var target = CreateIngressTarget(swarmId, pinnedNodeId, network);
            if (!IsIngressSpecComplete(service.Spec, target, out var missingReason))
                return (false, missingReason);

            var updateState = service.UpdateStatus?.State;
            if (updateState == "updating")
                return (false, "Caddy ingress update is in progress.");
            if (updateState is "paused" || updateState?.StartsWith("rollback", StringComparison.Ordinal) == true)
                return (false, $"Caddy ingress update failed ({updateState}): {service.UpdateStatus?.Message ?? "Repair ingress."}");

            var tasks = CurrentIngressTasks(service, await docker.ListTasksAsync(service.Id, probeTimeout.Token), filterByUpdateStart: false);
            if (!tasks.Any(task => task.Status?.State == "running"))
            {
                var latest = tasks.FirstOrDefault()?.Status;
                var detail = !string.IsNullOrWhiteSpace(latest?.Err) ? latest.Err : latest?.Message;
                return (false, string.IsNullOrWhiteSpace(detail)
                    ? "Caddy ingress service is not running."
                    : $"Caddy ingress is not running: {detail}");
            }

            await probeAdmin(probeTimeout.Token);
            return (true, null);
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested &&
            error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            return (false, "Caddy admin socket is not reachable from UnHost.");
        }
    }

    private static string? ExtractPinnedNodeId(string[]? constraints)
    {
        const string prefix = "node.id==";
        if (constraints is null) return null;
        foreach (var constraint in constraints)
        {
            var trimmed = constraint.Replace(" ", "", StringComparison.Ordinal);
            if (trimmed.StartsWith(prefix, StringComparison.Ordinal) && trimmed.Length > prefix.Length)
                return trimmed[prefix.Length..];
        }
        return null;
    }

    private static DockerEndpointPortConfig[] MergeIngressPorts(
        DockerEndpointPortConfig[]? existing, DockerEndpointPortConfig[] required)
    {
        var merged = new List<DockerEndpointPortConfig>();
        foreach (var port in existing ?? [])
        {
            var match = required.FirstOrDefault(req =>
                string.Equals(port.Protocol ?? "tcp", req.Protocol, StringComparison.OrdinalIgnoreCase) &&
                port.PublishedPort == req.PublishedPort);
            if (match is not null)
            {
                if (port.TargetPort != match.TargetPort)
                    throw new DockerOperationException(409,
                        $"Ingress port {match.PublishedPort}/{match.Protocol} is mapped to target port {port.TargetPort} instead of {match.TargetPort}. Resolve the port conflict before setting up ingress.");
                continue;
            }
            merged.Add(port);
        }
        merged.AddRange(required);
        return merged.ToArray();
    }

    private bool IsIngressSpecComplete(DockerServiceSpec spec, IngressTarget target, out string? missingReason)
    {
        var task = spec.TaskTemplate;
        var container = task?.ContainerSpec;
        if (task is null || container is null)
        {
            missingReason = "Caddy ingress service specification is incomplete.";
            return false;
        }

        if (spec.Mode?.Replicated?.Replicas != 1 || spec.UpdateConfig?.Order != "stop-first")
        {
            missingReason = "Caddy ingress service replication or update policy needs repair.";
            return false;
        }

        if (target.NodeId is null || task.Placement?.Constraints is not { Length: > 0 } constraints ||
            !constraints.Contains($"node.id=={target.NodeId}", StringComparer.Ordinal))
        {
            missingReason = "Caddy ingress manager placement constraint needs repair.";
            return false;
        }

        var networks = task.Networks ?? spec.Networks ?? [];
        if (!networks.Any(item => item.Target == target.NetworkId))
        {
            missingReason = "Caddy ingress service is not attached to the UnHost ingress network.";
            return false;
        }

        if (container.Image != IngressImage || container.Args is null || !container.Args.SequenceEqual(IngressRequiredArgs) ||
            container.Env?.Contains(IngressAdminEnvironment) != true)
        {
            missingReason = "Caddy ingress container configuration needs repair.";
            return false;
        }

        var mounts = container.Mounts ?? [];
        if (HasDockerSocketMount(mounts))
        {
            missingReason = "Caddy ingress must not mount the Docker socket.";
            return false;
        }
        if (!mounts.Contains(target.DataMount) || !mounts.Contains(target.ConfigMount) || !mounts.Contains(target.AdminMount))
        {
            missingReason = "Caddy ingress persistent or admin volume mounts are missing.";
            return false;
        }

        var ports = spec.EndpointSpec?.Ports ?? [];
        if (!target.RequiredPorts.All(required => ports.Any(port =>
            string.Equals(port.Protocol ?? "tcp", required.Protocol, StringComparison.OrdinalIgnoreCase) &&
            port.PublishedPort == required.PublishedPort &&
            port.TargetPort == required.TargetPort &&
            string.Equals(port.PublishMode, required.PublishMode, StringComparison.OrdinalIgnoreCase))))
        {
            missingReason = "Caddy ingress is missing required host-published ports (80/tcp, 443/tcp, 443/udp).";
            return false;
        }

        missingReason = null;
        return true;
    }

    private static bool HasDockerSocketMount(DockerMount[]? mounts) =>
        mounts is not null && mounts.Any(mount =>
            (mount.Source?.Contains("docker.sock", StringComparison.OrdinalIgnoreCase) == true) ||
            (mount.Target?.Contains("docker.sock", StringComparison.OrdinalIgnoreCase) == true));


    public static bool ValidToken(string? token) =>
        token is not null && token.StartsWith("SWMTKN-", StringComparison.Ordinal) &&
        token.All(character => char.IsAsciiLetterOrDigit(character) || character == '-');

    public static string EngineState(DockerInfoResponse? info) => info?.Swarm switch
    {
        { LocalNodeState: "inactive" } => "standalone",
        { LocalNodeState: "active", ControlAvailable: true } => "manager",
        { LocalNodeState: "active", ControlAvailable: false } => "worker",
        _ => info is null ? "disconnected" : "unavailable"
    };

    public static bool IsDockerFailure(Exception error, CancellationToken cancellation) =>
        error is HttpRequestException or JsonException or NotSupportedException ||
        error is OperationCanceledException && !cancellation.IsCancellationRequested;
}
