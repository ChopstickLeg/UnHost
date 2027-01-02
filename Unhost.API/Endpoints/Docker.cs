using Microsoft.AspNetCore.Mvc;
using System.Net;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using Unhost.Application;
using Unhost.Application.Models.DTO.Request;
using Unhost.Docker;
using Unhost.Docker.Models;
using Unhost.Git;
using Unhost.GitHub;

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
                catch (DockerOperationException error)
                {
                    return Results.Problem(error.Message, statusCode: error.StatusCode);
                }
                catch (GitOperationException error)
                {
                    return Results.Problem(error.Message, statusCode: error.StatusCode);
                }
                catch (GitHubOperationException error)
                {
                    return Results.Problem(error.Message, statusCode: error.StatusCode);
                }
                catch (HttpRequestException error) when (error.StatusCode is { } status &&
                    ((int)status is >= 400 and < 500 or 501))
                {
                    var code = status == HttpStatusCode.Unauthorized ? StatusCodes.Status422UnprocessableEntity : (int)status;
                    return Results.Problem(error.Message, statusCode: code);
                }
                catch (Exception error) when (SwarmIngress.IsDockerFailure(error, context.HttpContext.RequestAborted))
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
            var isReadOnly = HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method);
            http.Items[typeof(SwarmApplications)] = await manager.CheckClusterAsync(
                http.Request.Query["swarmId"], http.RequestAborted, coalesce: isReadOnly);
            return await next(context);
        });
        applications.MapGet("/services", GetServices);
        applications.MapGet("/service/{id}", InspectService);
        applications.MapGet("/service/{id}/logs", FollowServiceLogs);
        applications.MapPost("/service", CreateService);
        applications.MapPost("/service/{id}/update", ModifyService);
        applications.MapPut("/service/{id}/env", UpdateEnvironment);
        applications.MapPut("/service/{id}/volumes", UpdateVolumes);
        applications.MapGet("/volumes", ListVolumes);
        applications.MapPost("/volumes", CreateVolume);
        applications.MapDelete("/volumes/{name}", RemoveVolume);
        applications.MapPost("/service/{id}/secrets", CreateSecret);
        applications.MapPost("/service/{id}/secrets/{secretName}/rotate", RotateSecret);
        applications.MapDelete("/service/{id}/secrets/{secretName}", RemoveSecret);
        applications.MapPost("/service/{id}/scale", ScaleService);
        applications.MapPost("/service/{id}/restart", RestartService);
        applications.MapGet("/service/{id}/deployments", ListDeployments);
        applications.MapGet("/service/{id}/deployments/{deploymentId}", GetDeployment);
        applications.MapPost("/service/{id}/deployments/{deploymentId}/redeploy", RedeployDeployment);
        applications.MapDelete("/service/{id}", RemoveService);
        GitBuildEndpoints.MapLocalGitBuildEndpoints(docker, applications);
    }

    private static async Task<IResult> Cluster(ClusterOperations operations, CancellationToken cancellation) =>
        TypedResults.Ok(await operations.Cluster(cancellation));

    private static async Task<IResult> Init([FromBody] InitializeLocalSwarmRequest request,
        ClusterOperations operations, CancellationToken cancellation)
    {
        await operations.Init(request, cancellation);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> Import(ClusterOperations operations, CancellationToken cancellation)
    {
        await operations.Import(cancellation);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> JoinCommands(HttpContext context,
        ClusterOperations operations, CancellationToken cancellation)
    {
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(await operations.JoinCommands(cancellation));
    }

    private static string SelectedSwarm(HttpContext context) => (string)context.Items[typeof(SwarmApplications)]!;

    private static async Task<IResult> CreateService([FromBody] CreateServiceRequest request,
        [FromHeader(Name = "X-Registry-Auth")] string? registryAuth, [FromServices] SwarmApplications applications,
        HttpContext context, CancellationToken cancellation)
    {
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(await applications.CreateAsync(SelectedSwarm(context), request, registryAuth, cancellation));
    }

    private static async Task<IResult> GetServices([FromServices] SwarmApplications applications,
        HttpContext context, CancellationToken cancellation) =>
        TypedResults.Ok(await applications.ListAsync(SelectedSwarm(context), cancellation));

    private static async Task<IResult> InspectService(string id,
        [FromServices] SwarmApplications applications, HttpContext context, CancellationToken cancellation)
    {
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(await applications.InspectAsync(SelectedSwarm(context), id, cancellation));
    }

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
        [FromQuery] string? registryCredentialId,
        [FromHeader(Name = "X-Registry-Auth")] string? registryAuth, [FromBody] DockerServiceSpec spec,
        [FromServices] SwarmApplications applications, HttpContext context, CancellationToken cancellation) =>
        TypedResults.Ok(await applications.UpdateAsync(SelectedSwarm(context), id, version, spec, registryAuthFrom,
            rollback, registryAuth, cancellation, registryCredentialId));

    private static async Task<IResult> UpdateEnvironment(string id, [FromQuery] ulong version,
        [FromBody] UpdateEnvironmentRequest request, [FromServices] SwarmApplications applications,
        HttpContext context, CancellationToken cancellation)
    {
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(await applications.UpdateEnvironmentAsync(SelectedSwarm(context), id, version, request, cancellation));
    }

    private static async Task<IResult> UpdateVolumes(string id, [FromQuery] ulong version,
        [FromBody] UpdateApplicationVolumesRequest request, [FromServices] SwarmApplications applications,
        HttpContext context, CancellationToken cancellation)
    {
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(await applications.UpdateVolumesAsync(SelectedSwarm(context), id, version, request, cancellation));
    }

    private static async Task<IResult> ListVolumes([FromServices] SwarmApplications applications,
        HttpContext context, CancellationToken cancellation)
    {
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(await applications.ListVolumesAsync(SelectedSwarm(context), cancellation));
    }

    private static async Task<IResult> CreateVolume([FromBody] CreateSwarmVolumeRequest request,
        [FromServices] SwarmApplications applications, HttpContext context, CancellationToken cancellation)
    {
        context.Response.Headers.CacheControl = "no-store";
        var swarm = SelectedSwarm(context);
        var created = await applications.CreateVolumeAsync(swarm, request, cancellation);
        return TypedResults.Created($"/api/docker/volumes?swarmId={Uri.EscapeDataString(swarm)}", created);
    }

    private static async Task<IResult> RemoveVolume(string name, [FromQuery] bool? forgetOnly,
        [FromServices] SwarmApplications applications, HttpContext context, CancellationToken cancellation)
    {
        await applications.RemoveVolumeAsync(SelectedSwarm(context), name, forgetOnly == true, cancellation);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> CreateSecret(string id, [FromQuery] ulong version,
        [FromBody] CreateApplicationSecretRequest request, [FromServices] SwarmApplications applications,
        HttpContext context, CancellationToken cancellation)
    {
        context.Response.Headers.CacheControl = "no-store";
        var swarm = SelectedSwarm(context);
        var created = await applications.CreateSecretAsync(swarm, id, version, request, cancellation);
        return TypedResults.Created($"/api/docker/service/{Uri.EscapeDataString(id)}?swarmId={Uri.EscapeDataString(swarm)}", created);
    }

    private static async Task<IResult> RotateSecret(string id, string secretName, [FromQuery] ulong version,
        [FromBody] RotateApplicationSecretRequest request, [FromServices] SwarmApplications applications,
        HttpContext context, CancellationToken cancellation)
    {
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(await applications.RotateSecretAsync(SelectedSwarm(context), id, secretName, version, request, cancellation));
    }

    private static async Task<IResult> RemoveSecret(string id, string secretName, [FromQuery] ulong version,
        [FromServices] SwarmApplications applications, HttpContext context, CancellationToken cancellation)
    {
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(await applications.RemoveSecretAsync(SelectedSwarm(context), id, secretName, version, cancellation));
    }

    private static async Task<IResult> ScaleService(string id, [FromQuery] ulong? version,
        [FromBody] ScaleApplicationRequest request,
        [FromServices] SwarmApplications applications, HttpContext context, CancellationToken cancellation)
    {
        if (request.Replicas is null)
            return Results.Problem("Provide the desired number of replicas.", statusCode: 400);
        if (version is { } queryVersion && request.Version is { } bodyVersion && queryVersion != bodyVersion)
            return Results.Problem("Query version does not match request body version.", statusCode: 400);

        await applications.ChangeAsync(SelectedSwarm(context), id, request.Replicas, null, cancellation,
            version ?? request.Version);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> RestartService(string id, [FromQuery] ulong? version,
        [FromHeader(Name = "Idempotency-Key")] string? key,
        [FromServices] SwarmApplications applications, HttpContext context, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 128)
            return Results.Problem("Provide an Idempotency-Key header of up to 128 characters. Reuse the key when retrying this restart.", statusCode: 400);

        await applications.ChangeAsync(SelectedSwarm(context), id, null, key, cancellation, version);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> ListDeployments(string id,
        [FromServices] SwarmApplications applications, HttpContext context, CancellationToken cancellation)
    {
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(await applications.ListDeploymentsAsync(SelectedSwarm(context), id, cancellation));
    }

    private static async Task<IResult> GetDeployment(string id, string deploymentId,
        [FromServices] SwarmApplications applications, HttpContext context, CancellationToken cancellation)
    {
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(await applications.GetDeploymentAsync(SelectedSwarm(context), id, deploymentId, cancellation));
    }

    private static async Task<IResult> RedeployDeployment(string id, string deploymentId, [FromQuery] ulong version,
        [FromBody] RedeployDeploymentRequest? request,
        [FromServices] SwarmApplications applications, HttpContext context, CancellationToken cancellation)
    {
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(await applications.RedeployDeploymentAsync(
            SelectedSwarm(context), id, deploymentId, version, request, cancellation));
    }

    private static async Task<IResult> RemoveService(string id, [FromServices] SwarmApplications applications,
        HttpContext context, CancellationToken cancellation)
    {
        await applications.RemoveAsync(SelectedSwarm(context), id, cancellation);
        return TypedResults.NoContent();
    }
}
