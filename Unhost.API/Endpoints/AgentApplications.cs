using System.Net;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Unhost.Agent.V1;
using Unhost.API.Agents;
using Unhost.Application;
using Unhost.Application.Models.DTO.Request;
using Unhost.Caddy;
using Unhost.Docker;
using Unhost.Git;
using DeployRequest = Unhost.Application.Models.DTO.Request.CreateServiceRequest;

namespace Unhost.API.Endpoints;

internal static partial class Agents
{
    public sealed record Target(
        string ClusterId,
        string SwarmId,
        [property: FromServices] AgentSessionRegistry Sessions,
        [property: FromServices] IAgentEnrollmentStore EnrollmentStore,
        [property: FromServices] ILocalSwarmStore SwarmStore,
        [property: FromServices] ISwarmApplicationStore ApplicationStore,
        [property: FromServices] ApplicationMutationGate Gate,
        [property: FromServices] RegistryCredentials Registries,
        [property: FromServices] IGitBuildStore GitBuildStore,
        [property: FromServices] GitBuildCoordinator GitBuildCoordinator,
        [property: FromServices] GitBuilds GitBuilds,
        [property: FromServices] IApplicationDeploymentStore DeploymentStore,
        [property: FromServices] DeploymentTrackingOptions DeploymentOptions,
        [property: FromServices] ISwarmVolumeStore VolumeStore,
        [property: FromServices] ILogger<SwarmApplications> Logger,
        CancellationToken Cancellation);

    private static void MapApplications(RouteGroupBuilder group)
    {
        group.MapGet("/docker/services", ([AsParameters] Target target) =>
            RunApps(target, async (apps, swarm, ct) =>
            {
                // Recover interrupted deployments and removals when the workspace is refreshed.
                await apps.ReconcileAsync(target.Logger, ct, expectedSwarmId: swarm);
                return TypedResults.Ok(await apps.ListAsync(swarm, ct));
            }, isReadOnly: true));

        group.MapGet("/docker/service/{id}", ([AsParameters] Target target, string id, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return RunApps(target, async (apps, swarm, ct) =>
                TypedResults.Ok(await apps.InspectAsync(swarm, id, ct)), isReadOnly: true);
        });

        group.MapPost("/docker/service", ([AsParameters] Target target, DeployRequest request,
            [FromHeader(Name = "X-Registry-Auth")] string? auth, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return RunApps(target, async (apps, swarm, ct) =>
                TypedResults.Ok(await apps.CreateAsync(swarm, request, auth, ct)));
        });

        group.MapPost("/docker/service/{id}/update", ([AsParameters] Target target, string id,
            [FromQuery] ulong version, [FromQuery] string? registryAuthFrom, [FromQuery] string? rollback,
            [FromQuery] string? registryCredentialId,
            [FromHeader(Name = "X-Registry-Auth")] string? auth, [FromBody] Unhost.Docker.Models.DockerServiceSpec spec) =>
            RunApps(target, async (apps, swarm, ct) =>
                TypedResults.Ok(await apps.UpdateAsync(swarm, id, version, spec, registryAuthFrom, rollback, auth, ct, registryCredentialId))));

        group.MapPut("/docker/service/{id}/env", ([AsParameters] Target target, string id,
            [FromQuery] ulong version, [FromBody] UpdateEnvironmentRequest request, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return RunApps(target, async (apps, swarm, ct) =>
                TypedResults.Ok(await apps.UpdateEnvironmentAsync(swarm, id, version, request, ct)));
        });

        group.MapPut("/docker/service/{id}/volumes", ([AsParameters] Target target, string id,
            [FromQuery] ulong version, [FromBody] UpdateApplicationVolumesRequest request, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return RunApps(target, async (apps, swarm, ct) =>
                TypedResults.Ok(await apps.UpdateVolumesAsync(swarm, id, version, request, ct)));
        });

        group.MapGet("/docker/volumes", ([AsParameters] Target target, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return RunApps(target, async (apps, swarm, ct) =>
                TypedResults.Ok(await apps.ListVolumesAsync(swarm, ct)));
        });

        group.MapPost("/docker/volumes", ([AsParameters] Target target, [FromBody] CreateSwarmVolumeRequest request,
            HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return RunApps(target, async (apps, swarm, ct) =>
            {
                var created = await apps.CreateVolumeAsync(swarm, request, ct);
                return TypedResults.Created(
                    $"/api/agents/{Uri.EscapeDataString(target.ClusterId)}/docker/volumes?swarmId={Uri.EscapeDataString(swarm)}",
                    created);
            });
        });

        group.MapDelete("/docker/volumes/{name}", ([AsParameters] Target target, string name,
            [FromQuery] bool? forgetOnly) =>
            RunApps(target, async (apps, swarm, ct) =>
            {
                await apps.RemoveVolumeAsync(swarm, name, forgetOnly == true, ct);
                return TypedResults.NoContent();
            }));

        group.MapPost("/docker/service/{id}/secrets", ([AsParameters] Target target, string id,
            [FromQuery] ulong version, [FromBody] CreateApplicationSecretRequest request, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return RunApps(target, async (apps, swarm, ct) =>
            {
                var created = await apps.CreateSecretAsync(swarm, id, version, request, ct);
                return TypedResults.Created($"/api/agents/{Uri.EscapeDataString(target.ClusterId)}/docker/service/{Uri.EscapeDataString(id)}?swarmId={Uri.EscapeDataString(swarm)}", created);
            });
        });

        group.MapPost("/docker/service/{id}/secrets/{secretName}/rotate", ([AsParameters] Target target, string id,
            string secretName, [FromQuery] ulong version, [FromBody] RotateApplicationSecretRequest request, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return RunApps(target, async (apps, swarm, ct) =>
                TypedResults.Ok(await apps.RotateSecretAsync(swarm, id, secretName, version, request, ct)));
        });

        group.MapDelete("/docker/service/{id}/secrets/{secretName}", ([AsParameters] Target target, string id,
            string secretName, [FromQuery] ulong version, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return RunApps(target, async (apps, swarm, ct) =>
                TypedResults.Ok(await apps.RemoveSecretAsync(swarm, id, secretName, version, ct)));
        });

        group.MapPost("/docker/service/{id}/scale", ([AsParameters] Target target, string id,
            [FromQuery] ulong? version, ScaleApplicationRequest request) =>
        {
            if (request.Replicas is not { } replicas)
                return Task.FromResult<IResult>(Results.Problem("Provide the desired number of replicas.", statusCode: 400));
            if (version is { } queryVersion && request.Version is { } bodyVersion && queryVersion != bodyVersion)
                return Task.FromResult<IResult>(Results.Problem("Query version does not match request body version.", statusCode: 400));
            return RunApps(target, async (apps, swarm, ct) =>
            {
                await apps.ChangeAsync(swarm, id, replicas, null, ct, version ?? request.Version);
                return TypedResults.NoContent();
            });
        });

        group.MapPost("/docker/service/{id}/restart", ([AsParameters] Target target, string id,
            [FromQuery] ulong? version, [FromHeader(Name = "Idempotency-Key")] string? key) =>
        {
            if (string.IsNullOrWhiteSpace(key) || key.Length > 128)
                return Task.FromResult<IResult>(Results.Problem("Provide an Idempotency-Key of up to 128 characters.", statusCode: 400));
            return RunApps(target, async (apps, swarm, ct) =>
            {
                await apps.ChangeAsync(swarm, id, null, key, ct, version);
                return TypedResults.NoContent();
            });
        });

        group.MapDelete("/docker/service/{id}", ([AsParameters] Target target, string id) =>
            RunApps(target, async (apps, swarm, ct) =>
            {
                await apps.RemoveAsync(swarm, id, ct);
                return TypedResults.NoContent();
            }));

        group.MapGet("/docker/service/{id}/deployments", ([AsParameters] Target target, string id, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return RunApps(target, async (apps, swarm, ct) =>
                TypedResults.Ok(await apps.ListDeploymentsAsync(swarm, id, ct)));
        });

        group.MapGet("/docker/service/{id}/deployments/{deploymentId}", ([AsParameters] Target target, string id, string deploymentId, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return RunApps(target, async (apps, swarm, ct) =>
                TypedResults.Ok(await apps.GetDeploymentAsync(swarm, id, deploymentId, ct)));
        });

        group.MapPost("/docker/service/{id}/deployments/{deploymentId}/redeploy", (
            [AsParameters] Target target, string id, string deploymentId, [FromQuery] ulong version,
            [FromBody] RedeployDeploymentRequest? request,
            HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return RunApps(target, async (apps, swarm, ct) =>
                TypedResults.Ok(await apps.RedeployDeploymentAsync(swarm, id, deploymentId, version, request, ct)));
        });

        group.MapGet("/docker/service/{id}/logs", Logs);

        group.MapPost("/docker/git-builds/deploy", ([AsParameters] Target target,
            [FromBody] CreateGitApplicationRequest request, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return RunApps(target, async (apps, swarm, ct) =>
            {
                var created = await target.GitBuilds.StartNewApplicationBuildAsync(apps, swarm, target.ClusterId, request, ct);
                return TypedResults.Accepted(
                    $"/api/agents/{Uri.EscapeDataString(target.ClusterId)}/docker/git-builds/{Uri.EscapeDataString(created.Id)}?swarmId={Uri.EscapeDataString(swarm)}",
                    created);
            });
        });

        group.MapGet("/docker/git-builds/{buildId}", ([AsParameters] Target target, string buildId, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return RunRemoteBuildCoordinatorAsync(target, async ct =>
                TypedResults.Ok(await target.GitBuilds.GetBuildAsync(target.SwarmId, buildId, ct)));
        });

        group.MapGet("/docker/git-builds/{buildId}/stream", ([AsParameters] Target target, string buildId, HttpContext context) =>
            RunRemoteBuildCoordinatorAsync(target, ct =>
                GitBuildEndpoints.StreamBuildAsync(target.SwarmId, buildId, target.GitBuilds, target.GitBuildCoordinator, context, ct)));

        group.MapPost("/docker/git-builds/{buildId}/cancel", ([AsParameters] Target target, string buildId, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return RunRemoteBuildCoordinatorAsync(target, async ct =>
                TypedResults.Ok(await target.GitBuilds.CancelBuildAsync(target.SwarmId, buildId, ct)));
        });

        group.MapGet("/docker/service/{id}/git-source", ([AsParameters] Target target, string id, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return RunApps(target, async (apps, swarm, ct) =>
            {
                var source = await target.GitBuilds.GetGitSourceAsync(apps, swarm, id, ct);
                return source is null
                    ? Results.Problem("No Git source is configured for this application.", statusCode: StatusCodes.Status404NotFound)
                    : TypedResults.Ok(source);
            });
        });

        group.MapPut("/docker/service/{id}/git-source", ([AsParameters] Target target, string id,
            [FromBody] UpsertApplicationGitSourceRequest request, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return RunApps(target, async (apps, swarm, ct) =>
                TypedResults.Ok(await target.GitBuilds.UpsertGitSourceAsync(apps, swarm, id, request, ct)));
        });

        group.MapDelete("/docker/service/{id}/git-source", ([AsParameters] Target target, string id, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return RunApps(target, async (apps, swarm, ct) =>
            {
                await target.GitBuilds.RemoveGitSourceAsync(apps, swarm, id, ct);
                return TypedResults.NoContent();
            });
        });

        group.MapGet("/docker/service/{id}/builds", ([AsParameters] Target target, string id, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return RunApps(target, async (apps, swarm, ct) =>
                TypedResults.Ok(await target.GitBuilds.ListBuildsAsync(apps, swarm, id, ct)));
        });

        group.MapPost("/docker/service/{id}/builds", ([AsParameters] Target target, string id,
            [FromBody] TriggerGitBuildRequest? request, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return RunApps(target, async (apps, swarm, ct) =>
            {
                var created = await target.GitBuilds.StartExistingApplicationBuildAsync(apps, swarm, target.ClusterId, id, request, ct);
                return TypedResults.Accepted(
                    $"/api/agents/{Uri.EscapeDataString(target.ClusterId)}/docker/git-builds/{Uri.EscapeDataString(created.Id)}?swarmId={Uri.EscapeDataString(swarm)}",
                    created);
            });
        });

        group.MapPost("/caddy", ([AsParameters] Target target, AddRouteRequest request) =>
            RunRoutes(target, async (routes, swarm, ct) =>
            {
                await routes.SetConfigForService(request, swarm, ct);
                return TypedResults.NoContent();
            }));

        group.MapGet("/caddy/{name}", ([AsParameters] Target target, string name) =>
            RunRoutes(target, async (routes, swarm, ct) =>
                TypedResults.Ok(await routes.GetStatus(name, swarm, ct))));

        group.MapDelete("/caddy/{name}", ([AsParameters] Target target, string name, string? serviceId) =>
            RunRoutes(target, async (routes, swarm, ct) =>
            {
                await routes.RemoveRoute(name, swarm, string.IsNullOrEmpty(serviceId) ? null : serviceId, ct);
                return TypedResults.NoContent();
            }));
    }

    private static Task<IResult> RunApps(
        Target target,
        Func<SwarmApplications, string, CancellationToken, Task<IResult>> action,
        bool isReadOnly = false) =>
        RunOnRemoteCluster(target, isCaddy: false, isReadOnly, (apps, _, swarm, ct) => action(apps, swarm, ct));

    private static Task<IResult> RunRoutes(
        Target target,
        Func<IngressRoutes, string, CancellationToken, Task<IResult>> action) =>
        RunOnRemoteCluster(target, isCaddy: true, isReadOnly: false, (_, routes, swarm, ct) => action(routes, swarm, ct));

    private static async Task<IResult> RunRemoteBuildCoordinatorAsync(
        Target target,
        Func<CancellationToken, Task<IResult>> action)
    {
        if (!await target.EnrollmentStore.OwnsSwarmAsync(target.ClusterId, target.SwarmId, target.Cancellation))
            return Results.Problem($"Swarm '{target.SwarmId}' is not owned by this cluster.", statusCode: 409);

        try
        {
            return await action(target.Cancellation);
        }
        catch (ApplicationProblem problem)
        {
            return Results.Problem(problem.Message, statusCode: problem.StatusCode);
        }
        catch (GitOperationException error)
        {
            return Results.Problem(error.Message, statusCode: error.StatusCode);
        }
    }

    private static async Task<IResult> RunOnRemoteCluster(
        Target target,
        bool isCaddy,
        bool isReadOnly,
        Func<SwarmApplications, IngressRoutes, string, CancellationToken, Task<IResult>> action)
    {
        if (!target.Sessions.TryGet(target.ClusterId, out var session) || session is null)
            return Results.Problem("The remote agent is offline.", statusCode: 503);

        var docker = session.Docker;
        var caddy = session.Caddy;

        try
        {
            // Verify live Swarm manager status and identity on the connected remote manager once
            // before claiming ownership, so an unverified query parameter can never mutate RemoteAgents or LocalSwarms.
            Unhost.Docker.Models.DockerSwarmResponse liveSwarm;
            try
            {
                liveSwarm = isReadOnly
                    ? await docker.GetSwarmCoalescedAsync(target.Cancellation)
                    : await docker.GetSwarmAsync(target.Cancellation);
            }
            catch (HttpRequestException error) when (DockerService.IsNotActiveSwarmManagerError(error))
            {
                docker.ReadCache.ClearAll();
                return Results.Problem("The agent is no longer managing the selected swarm.", statusCode: 409);
            }

            if (!string.Equals(liveSwarm.Id, target.SwarmId, StringComparison.Ordinal))
            {
                docker.ReadCache.ClearAll();
                return Results.Problem("The agent is no longer managing the selected swarm.", statusCode: 409);
            }

            if (!await target.EnrollmentStore.ClaimSwarmAsync(target.ClusterId, target.SwarmId, target.Cancellation))
            {
                return Results.Problem($"Swarm '{target.SwarmId}' is owned by a different cluster.", statusCode: 409);
            }

            var apps = new SwarmApplications(
                docker, target.SwarmStore, target.ApplicationStore, target.Gate, caddy,
                isRemote: true, registries: target.Registries,
                gitBuildStore: target.GitBuildStore,
                hasActiveGitBuild: target.GitBuildCoordinator.HasActiveBuild,
                deploymentStore: target.DeploymentStore,
                clusterId: target.ClusterId,
                deploymentOptions: target.DeploymentOptions,
                volumeStore: target.VolumeStore);

            var routes = new IngressRoutes(
                apps,
                target.Gate,
                caddy,
                docker,
                remoteProbe: (swarm, hostname, ct) => ProbeRemoteIngressAsync(session, swarm, hostname, ct));

            return await action(apps, routes, target.SwarmId, target.Cancellation);
        }
        catch (ApplicationProblem problem)
        {
            return Results.Problem(problem.Message, statusCode: problem.StatusCode);
        }
        catch (DockerOperationException operation)
        {
            return Results.Problem(operation.Message, statusCode: operation.StatusCode);
        }
        catch (GitOperationException operation)
        {
            return Results.Problem(operation.Message, statusCode: operation.StatusCode);
        }
        catch (HttpRequestException error)
        {
            var status = isCaddy
                ? error.StatusCode switch
                {
                    HttpStatusCode.NotFound => 404,
                    HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed => 409,
                    HttpStatusCode.RequestEntityTooLarge => 413,
                    HttpStatusCode.GatewayTimeout => 504,
                    _ => 502
                }
                : error.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => 422,
                    HttpStatusCode.GatewayTimeout => 504,
                    { } code when (int)code is >= 400 and < 500 or 501 => (int)code,
                    _ => 502
                };
            return Results.Problem(error.Message, statusCode: status);
        }
        catch (TimeoutException error)
        {
            return Results.Problem(error.Message, statusCode: 504);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            return Results.Problem(error.Message, statusCode: 503);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or OperationCanceledException &&
            !target.Cancellation.IsCancellationRequested)
        {
            var status = error is OperationCanceledException ? 504 : 502;
            return Results.Problem(error.Message, statusCode: status);
        }
    }

    private static async Task<IngressProbeResult> ProbeRemoteIngressAsync(
        AgentSession session,
        string swarmId,
        string hostname,
        CancellationToken cancellationToken)
    {
        var reply = await session.SendCommandAsync(
            new ControlMessage
            {
                ProbeIngressRoute = new ProbeIngressRouteRequest
                {
                    SwarmId = swarmId,
                    Hostname = hostname
                }
            },
            TimeSpan.FromSeconds(15),
            cancellationToken);

        if (reply.PayloadCase == AgentMessage.PayloadOneofCase.Error)
        {
            var status = reply.Error.StatusCode is >= 400 and <= 599 ? reply.Error.StatusCode : 502;
            throw new ApplicationProblem(status, reply.Error.Message);
        }

        if (reply.PayloadCase != AgentMessage.PayloadOneofCase.ProbeIngressRoute)
        {
            throw new ApplicationProblem(502, $"Agent returned unexpected ingress probe payload '{reply.PayloadCase}'.");
        }

        var probe = reply.ProbeIngressRoute;
        return new IngressProbeResult(
            probe.DnsAddresses.ToArray(),
            string.IsNullOrWhiteSpace(probe.DnsError) ? null : probe.DnsError,
            string.IsNullOrWhiteSpace(probe.PortError) ? null : probe.PortError,
            string.IsNullOrWhiteSpace(probe.CertificateError) ? null : probe.CertificateError,
            probe.HttpStatus > 0 ? probe.HttpStatus : null);
    }

    private static async Task<IResult> Logs([AsParameters] Target target, string id, int? tail, HttpContext context)
    {
        var count = tail ?? 100;
        if (count is < 0 or > ServiceLogStreams.MaximumTail)
            return Results.Problem($"Tail must be between 0 and {ServiceLogStreams.MaximumTail}.", statusCode: 400);
        if (!target.Sessions.TryGet(target.ClusterId, out var session) || session is null)
            return Results.Problem("The remote agent is offline.", statusCode: 503);
        if (!await target.EnrollmentStore.OwnsSwarmAsync(target.ClusterId, target.SwarmId, target.Cancellation))
            return Results.Problem($"Swarm '{target.SwarmId}' is not owned by this cluster.", statusCode: 409);

        var subscription = session.SubscribeLogs();
        context.Response.RegisterForDisposeAsync(subscription);
        var command = new ControlMessage
        {
            RequestId = subscription.Id,
            FollowLogs = new FollowLogsRequest { SwarmId = target.SwarmId, ServiceId = id, Tail = count }
        };
        var (reply, error) = await DispatchAsync(session, command, TimeSpan.FromSeconds(30), target.Cancellation);
        if (error is not null || reply?.Empty is null)
        {
            await subscription.DisposeAsync();
            return error ?? UnexpectedPayload(reply!);
        }
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.ServerSentEvents(LogEvents(subscription, target.Cancellation));
    }

    private static async IAsyncEnumerable<SseItem<DockerLogEntry?>> LogEvents(
        AgentSession.LogSubscription subscription, [EnumeratorCancellation] CancellationToken cancellation)
    {
        await using var lifetime = subscription;
        yield return new(null, "ready");
        await foreach (var entry in subscription.Reader.ReadAllAsync(cancellation))
            yield return new(entry, entry.Stream == "error" ? "error" : "log");
        if (subscription.Failure is { } reason)
            yield return new(new DockerLogEntry("error", reason), "error");
    }
}
