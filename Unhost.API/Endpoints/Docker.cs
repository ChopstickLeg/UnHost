using System.Net;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Unhost.Application.Models.Docker;
using Unhost.Application.Models.DTO.Request;
using Unhost.Application.Models.DTO.Response;
using Unhost.Infrastructure.Caddy;
using Unhost.Infrastructure.Database;
using Unhost.Infrastructure.Docker;
using Unhost.Infrastructure.Docker.Models;

namespace Unhost.API.Endpoints;

public static class Docker
{
    public static void MapDockerEndpoints(this RouteGroupBuilder group)
    {
        var docker = group.MapGroup("/docker").RequireAuthorization()
            .AddEndpointFilter(async (context, next) =>
            {
                try
                {
                    return await next(context);
                }
                catch (ApplicationProblem error)
                {
                    return Results.Problem(error.Message, statusCode: error.StatusCode);
                }
                catch (HttpRequestException error) when (error.StatusCode is { } status &&
                    ((int)status is >= 400 and < 500 or 501))
                {
                    var code = status == HttpStatusCode.Unauthorized ? StatusCodes.Status422UnprocessableEntity : (int)status;
                    return Results.Problem(error.Message, statusCode: code);
                }
                catch (Exception error) when (IsDockerFailure(error, context.HttpContext.RequestAborted))
                {
                    return Results.Problem("Check the Docker connection and Swarm manager health, then refresh.",
                        statusCode: StatusCodes.Status503ServiceUnavailable, title: "Docker is unavailable");
                }
            });
        docker.MapGet("/cluster", Cluster);
        docker.MapPost("/init", Init);
        docker.MapPost("/import", Import);
        docker.MapGet("/join-commands", JoinCommands);
        var applications = docker.MapGroup("").AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var manager = http.RequestServices.GetRequiredService<SwarmApplications>();
            http.Items[typeof(SwarmApplications)] = await manager.CheckClusterAsync(
                http.Request.Query["swarmId"], http.RequestAborted);
            return await next(context);
        });
        applications.MapGet("/services", GetServices);
        applications.MapGet("/service/{id}", InspectService);
        applications.MapGet("/service/{id}/logs", FollowServiceLogs);
        applications.MapPost("/service", CreateService);
        applications.MapPost("/service/{id}/update", ModifyService);
        applications.MapPost("/service/{id}/scale", ScaleService);
        applications.MapPost("/service/{id}/restart", RestartService);
        applications.MapDelete("/service/{id}", RemoveService);
    }

    private static async Task<IResult> Cluster(
        [FromServices] DockerService docker, [FromServices] CaddyService caddy,
        [FromServices] LocalSwarmStore store, CancellationToken cancellation)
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
                return TypedResults.Ok(new LocalClusterResponse("incompatible", null, null, false, []));
            }
            catch (Exception error) when (IsDockerFailure(error, cancellation))
            {
                info = null;
            }
        }
        var state = EngineState(info);
        if (state != "manager")
        {
            return TypedResults.Ok(new LocalClusterResponse(state, info?.ServerVersion, null, false, []));
        }

        var swarm = await docker.GetSwarmAsync(cancellation);
        var imported = await store.ContainsAsync(swarm.Id, cancellation);
        var nodes = await docker.ListNodesAsync(cancellation);
        bool? ingressReady = null;
        string? ingressError = null;
        if (imported)
            (ingressReady, ingressError) = await CheckIngressStatusAsync(docker, caddy, swarm.Id, cancellation);

        return TypedResults.Ok(new LocalClusterResponse(state, info!.ServerVersion, swarm.Id, imported,
            nodes.Select(node => new ClusterNodeResponse(
                node.Id, string.IsNullOrWhiteSpace(node.Description?.Hostname) ? node.Id : node.Description.Hostname,
                node.Spec.Role, node.Status.State, node.Spec.Availability))
                .OrderBy(node => node.Hostname, StringComparer.OrdinalIgnoreCase)
                .ThenBy(node => node.Id, StringComparer.Ordinal)
                .ToArray(),
            ingressReady, ingressError));
    }

    private static async Task<IResult> Init([FromBody] InitializeLocalSwarmRequest request,
        [FromServices] DockerService docker, [FromServices] CaddyService caddy, [FromServices] LocalSwarmStore store,
        [FromServices] SwarmInitialization initialization, CancellationToken cancellation)
    {
        var address = request.AdvertiseAddress?.Trim();
        if (string.IsNullOrEmpty(address) || address.Length > 255 || address.Any(char.IsWhiteSpace))
        {
            return Results.Problem("Enter the host IP address or network interface other nodes can reach.", statusCode: 400);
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

                        return Results.Problem("Docker could not initialize Swarm. Verify the advertised address and try again.",
                            statusCode: 422);
                    }

                    if (currentState != "manager")
                    {
                        return ManagerRequired();
                    }
                }

                info = await docker.GetInfoAsync(cancellation);
            }
            if (EngineState(info) != "manager")
            {
                return ManagerRequired();
            }

            return await Register(docker, caddy, store, info.Swarm?.NodeId, cancellation);
        }
        finally
        {
            initialization.Gate.Release();
        }
    }

    private static async Task<IResult> Import(
        [FromServices] DockerService docker, [FromServices] CaddyService caddy, [FromServices] LocalSwarmStore store,
        [FromServices] SwarmInitialization initialization, CancellationToken cancellation)
    {
        await initialization.Gate.WaitAsync(cancellation);
        try
        {
            var info = await docker.GetInfoAsync(cancellation);
            return EngineState(info) == "manager"
                ? await Register(docker, caddy, store, info.Swarm?.NodeId, cancellation)
                : ManagerRequired();
        }
        finally
        {
            initialization.Gate.Release();
        }
    }

    private static async Task<IResult> Register(DockerService docker, CaddyService caddy, LocalSwarmStore store,
        string? nodeId, CancellationToken cancellation)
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
        await SetupCaddy(docker, caddy, swarm.Id, nodeId, cancellation);
        await store.RegisterAsync(swarm.Id, cancellation);
        return TypedResults.NoContent();
    }

    internal const string IngressName = "unhost-caddy";
    internal const string IngressOwnership = "unhost.ingress.swarm";
    private const string IngressImage = "caddy:2-alpine";
    private const string IngressAdminEnvironment = "CADDY_ADMIN=unix/" + CaddyService.AdminSocket + "|0666";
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

    private static IngressTarget CreateIngressTarget(string swarmId, string? nodeId, string networkId)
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
            new DockerMount { Type = "volume", Source = "unhost-caddy-admin", Target = CaddyService.AdminDirectory },
            [
                new() { Protocol = "tcp", PublishedPort = 80, TargetPort = 80, PublishMode = "host" },
                new() { Protocol = "tcp", PublishedPort = 443, TargetPort = 443, PublishMode = "host" },
                new() { Protocol = "udp", PublishedPort = 443, TargetPort = 443, PublishMode = "host" }
            ]);
    }

    private static async Task SetupCaddy(DockerService docker, CaddyService caddy, string swarmId, string nodeId,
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
            throw new ApplicationProblem(409, $"A service named '{IngressName}' already exists. Resolve the name conflict before setting up UnHost ingress.");

        var preflightTarget = CreateIngressTarget(swarmId, nodeId, "");
        if (existing is not null)
        {
            var preflightTask = existing.Spec.TaskTemplate;
            var preflightContainer = preflightTask?.ContainerSpec;
            if (preflightTask is null || preflightContainer is null || existing.Version is null)
                throw new JsonException("Docker returned an incomplete ingress service.");

            if (HasDockerSocketMount(preflightContainer.Mounts))
                throw new ApplicationProblem(409, "The existing Caddy ingress service mounts the Docker socket. Remove the Docker socket mount before setting up UnHost ingress.");

            var existingNodeId = ExtractPinnedNodeId(preflightTask.Placement?.Constraints);
            if (existingNodeId is not null && existingNodeId != nodeId)
                throw new ApplicationProblem(409,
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

                throw new ApplicationProblem(409,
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
                throw new ApplicationProblem(409,
                    $"UnHost ingress is pinned to Swarm manager '{existingNodeId}'. Run this action from that manager, or back up and migrate the '{target.DataVolume}' and '{target.ConfigVolume}' volumes before moving ingress.");

            var networks = task.Networks ?? existing.Spec.Networks ?? [];
            var mounts = container.Mounts ?? [];
            var mergedPorts = MergeIngressPorts(existing.Spec.EndpointSpec?.Ports, target.RequiredPorts);
            var updateState = existing.UpdateStatus?.State;
            var needsForceRecovery = updateState is "paused" or "rollback_paused" ||
                updateState?.StartsWith("rollback", StringComparison.Ordinal) == true;
            if (!IsIngressSpecComplete(existing.Spec, target, out _) || needsForceRecovery)
            {
                var managedTargets = new HashSet<string>(StringComparer.Ordinal) { "/data", "/config", CaddyService.AdminDirectory };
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

        await WaitForIngressReadyAsync(docker, caddy, serviceId, updated, cancellation);
    }

    private static async Task WaitForIngressReadyAsync(
        DockerService docker, CaddyService caddy, string serviceId, bool afterUpdate, CancellationToken cancellation)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
        string? lastError = null;
        while (true)
        {
            var service = await docker.InspectServiceAsync(IngressName, cancellation);
            var updateState = service.UpdateStatus?.State;
            if (updateState is "paused" || updateState?.StartsWith("rollback", StringComparison.Ordinal) == true)
            {
                throw new ApplicationProblem(409,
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
                throw new ApplicationProblem(409, $"Caddy ingress could not start: {reason}");
            }

            if (hasRunning)
            {
                using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                probeTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    await caddy.GetConfigAsync(probeTimeout.Token);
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
                throw new ApplicationProblem(503, lastError ?? "Caddy ingress did not become ready in time. Check the unhost-caddy service logs.");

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

    private static async Task<(bool Ready, string? Error)> CheckIngressStatusAsync(
        DockerService docker, CaddyService caddy, string swarmId, CancellationToken cancellation)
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

            await caddy.GetConfigAsync(probeTimeout.Token);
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
                    throw new ApplicationProblem(409,
                        $"Ingress port {match.PublishedPort}/{match.Protocol} is mapped to target port {port.TargetPort} instead of {match.TargetPort}. Resolve the port conflict before setting up ingress.");
                continue;
            }
            merged.Add(port);
        }
        merged.AddRange(required);
        return merged.ToArray();
    }

    private static bool IsIngressSpecComplete(DockerServiceSpec spec, IngressTarget target, out string? missingReason)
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


    private static async Task<IResult> JoinCommands(HttpContext context,
        [FromServices] DockerService docker, [FromServices] LocalSwarmStore store, CancellationToken cancellation)
    {
        context.Response.Headers.CacheControl = "no-store";
        var info = await docker.GetInfoAsync(cancellation);
        if (EngineState(info) != "manager")
        {
            return ManagerRequired();
        }

        var swarm = await docker.GetSwarmAsync(cancellation);
        if (!await store.ContainsAsync(swarm.Id, cancellation))
        {
            return Results.Problem("Import this Swarm before requesting join commands.", statusCode: 409);
        }

        var nodes = await docker.ListNodesAsync(cancellation);
        var address = nodes.FirstOrDefault(node => node.Id == info.Swarm?.NodeId)?.ManagerStatus?.Addr;
        if (address is null || !IPEndPoint.TryParse(address, out var endpoint) || endpoint.Port == 0 ||
            swarm.JoinTokens is not { } tokens || !ValidToken(tokens.Worker) || !ValidToken(tokens.Manager))
        {
            return Results.Problem("Docker did not report an advertised manager address and both join tokens.",
                statusCode: 503);
        }

        var target = endpoint.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? $"'{endpoint}'"
            : endpoint.ToString();
        return TypedResults.Ok(new ClusterJoinCommandsResponse(
            $"docker swarm join --token {tokens.Worker} {target}",
            $"docker swarm join --token {tokens.Manager} {target}"));
    }

    private static string SelectedSwarm(HttpContext context) => (string)context.Items[typeof(SwarmApplications)]!;

    private static async Task<IResult> CreateService([FromBody] CreateServiceRequest request,
        [FromHeader(Name = "X-Registry-Auth")] string? registryAuth, [FromServices] SwarmApplications applications,
        HttpContext context, CancellationToken cancellation) =>
        TypedResults.Ok(await applications.CreateAsync(SelectedSwarm(context), request, registryAuth, cancellation));

    private static async Task<IResult> GetServices([FromServices] SwarmApplications applications,
        HttpContext context, CancellationToken cancellation) =>
        TypedResults.Ok(await applications.ListAsync(SelectedSwarm(context), cancellation));

    private static async Task<IResult> InspectService(string id,
        [FromServices] SwarmApplications applications, HttpContext context, CancellationToken cancellation) =>
        TypedResults.Ok(await applications.InspectAsync(SelectedSwarm(context), id, cancellation));

    private static async Task<IResult> FollowServiceLogs(string id, [FromQuery] int? tail,
        [FromServices] ServiceLogStreams streams, [FromServices] DockerService docker,
        HttpContext context, CancellationToken cancellation)
    {
        var backlog = tail ?? 100;
        if (backlog is < 0 or > ServiceLogStreams.MaximumTail)
        {
            return Results.Problem($"Tail must be between 0 and {ServiceLogStreams.MaximumTail}.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        var service = await docker.InspectServiceAsync(id, cancellation);
        var subscription = await streams.SubscribeAsync(SelectedSwarm(context), service.Id, backlog, cancellation);
        context.Response.RegisterForDispose(subscription);
        return TypedResults.ServerSentEvents(ReadLogEvents(subscription, cancellation));
    }

    private static async IAsyncEnumerable<SseItem<DockerLogEntry?>> ReadLogEvents(
        ServiceLogStreams.Subscription subscription, [EnumeratorCancellation] CancellationToken cancellation)
    {
        yield return new(null, "ready");
        await foreach (var entry in subscription.Reader.ReadAllAsync(cancellation))
        {
            yield return new(entry, entry.Stream == "error" ? "error" : "log");
        }
    }

    private static async Task<IResult> ModifyService(string id, [FromQuery] ulong version,
        [FromQuery] string? registryAuthFrom, [FromQuery] string? rollback,
        [FromHeader(Name = "X-Registry-Auth")] string? registryAuth, [FromBody] DockerServiceSpec spec,
        [FromServices] SwarmApplications applications, HttpContext context, CancellationToken cancellation) =>
        TypedResults.Ok(await applications.UpdateAsync(SelectedSwarm(context), id, version, spec, registryAuthFrom,
            rollback, registryAuth, cancellation));

    private static async Task<IResult> ScaleService(string id, [FromBody] ScaleApplicationRequest request,
        [FromServices] SwarmApplications applications, HttpContext context, CancellationToken cancellation)
    {
        if (request.Replicas is null)
            return Results.Problem("Provide the desired number of replicas.", statusCode: 400);

        await applications.ChangeAsync(SelectedSwarm(context), id, request.Replicas, null, cancellation);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> RestartService(string id, [FromHeader(Name = "Idempotency-Key")] string? key,
        [FromServices] SwarmApplications applications, HttpContext context, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 128)
            return Results.Problem("Provide an Idempotency-Key header of up to 128 characters. Reuse the key when retrying this restart.", statusCode: 400);

        await applications.ChangeAsync(SelectedSwarm(context), id, null, key, cancellation);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> RemoveService(string id, [FromServices] SwarmApplications applications,
        HttpContext context, CancellationToken cancellation)
    {
        await applications.RemoveAsync(SelectedSwarm(context), id, cancellation);
        return TypedResults.NoContent();
    }

    private static bool ValidToken(string? token) =>
        token is not null && token.StartsWith("SWMTKN-", StringComparison.Ordinal) &&
        token.All(character => char.IsAsciiLetterOrDigit(character) || character == '-');

    private static IResult ManagerRequired() =>
        TypedResults.Problem("Connect UnHost to a Swarm manager to perform this action.", statusCode: 409);

    private static string EngineState(DockerInfoResponse? info) => info?.Swarm switch
    {
        { LocalNodeState: "inactive" } => "standalone",
        { LocalNodeState: "active", ControlAvailable: true } => "manager",
        { LocalNodeState: "active", ControlAvailable: false } => "worker",
        _ => info is null ? "disconnected" : "unavailable"
    };

    private static bool IsDockerFailure(Exception error, CancellationToken cancellation) =>
        error is HttpRequestException or JsonException or NotSupportedException ||
        error is OperationCanceledException && !cancellation.IsCancellationRequested;
}

internal sealed class SwarmInitialization : IDisposable
{
    public SemaphoreSlim Gate { get; } = new(1, 1);

    public void Dispose() => Gate.Dispose();
}

[JsonSerializable(typeof(InitializeLocalSwarmRequest))]
[JsonSerializable(typeof(LocalClusterResponse))]
[JsonSerializable(typeof(ClusterJoinCommandsResponse))]
[JsonSerializable(typeof(ProblemDetails))]
[JsonSerializable(typeof(HttpValidationProblemDetails))]
[JsonSerializable(typeof(CreateServiceRequest))]
[JsonSerializable(typeof(CreateServiceResponse))]
[JsonSerializable(typeof(DockerServiceSpec))]
[JsonSerializable(typeof(UpdateServiceResponse))]
[JsonSerializable(typeof(ServiceListItemResponse[]))]
[JsonSerializable(typeof(ScaleApplicationRequest))]
[JsonSerializable(typeof(ServiceListItemResponse))]
[JsonSerializable(typeof(DockerLogEntry))]
[JsonSerializable(typeof(AddRouteRequest))]
[JsonSerializable(typeof(IngressStatusResponse))]
internal partial class AppJsonSerializerContext;
