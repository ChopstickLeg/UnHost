using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Unhost.Application;
using Unhost.Application.Models.DTO.Request;
using Unhost.Application.Models.DTO.Response;

namespace Unhost.API.Endpoints;

public static class GitBuildEndpoints
{
    private static readonly AppJsonSerializerContext SseJsonContext =
        new(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    public static void MapBuilderEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/builder", async (
            [FromServices] GitBuilds builds,
            HttpContext context,
            CancellationToken cancellation) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return TypedResults.Ok(await builds.GetBuilderStatusAsync(cancellation));
        }).RequireAuthorization();
    }

    internal static void MapLocalGitBuildEndpoints(RouteGroupBuilder docker, RouteGroupBuilder applications)
    {
        // Coordinator-only read/stream/cancel routes validate saved local Swarm ownership without
        // requiring a live Swarm manager connection so builds on a dedicated builder remain observable and cancelable.
        var coordinatorBuilds = docker.MapGroup("/git-builds").AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var swarmId = http.Request.Query["swarmId"].ToString();
            var swarmStore = http.RequestServices.GetRequiredService<ILocalSwarmStore>();
            if (string.IsNullOrWhiteSpace(swarmId) ||
                !await swarmStore.ContainsAsync(swarmId, http.RequestAborted, isRemote: false))
            {
                return Results.Problem("Import this Swarm before managing its applications.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            http.Items[typeof(SwarmApplications)] = swarmId;
            return await next(context);
        });

        coordinatorBuilds.MapGet("/{buildId}", async (
            string buildId,
            [FromServices] GitBuilds builds,
            HttpContext context,
            CancellationToken cancellation) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var swarmId = (string)context.Items[typeof(SwarmApplications)]!;
            return TypedResults.Ok(await builds.GetBuildAsync(swarmId, buildId, cancellation));
        });

        coordinatorBuilds.MapGet("/{buildId}/stream", async (
            string buildId,
            [FromServices] GitBuilds builds,
            [FromServices] GitBuildCoordinator coordinator,
            HttpContext context,
            CancellationToken cancellation) =>
        {
            var swarmId = (string)context.Items[typeof(SwarmApplications)]!;
            return await StreamBuildAsync(swarmId, buildId, builds, coordinator, context, cancellation);
        });

        coordinatorBuilds.MapPost("/{buildId}/cancel", async (
            string buildId,
            [FromServices] GitBuilds builds,
            HttpContext context,
            CancellationToken cancellation) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var swarmId = (string)context.Items[typeof(SwarmApplications)]!;
            return TypedResults.Ok(await builds.CancelBuildAsync(swarmId, buildId, cancellation));
        });

        applications.MapPost("/git-builds/deploy", async (
            [FromBody] CreateGitApplicationRequest request,
            [FromServices] SwarmApplications apps,
            [FromServices] GitBuilds builds,
            HttpContext context,
            CancellationToken cancellation) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var swarmId = (string)context.Items[typeof(SwarmApplications)]!;
            var created = await builds.StartNewApplicationBuildAsync(apps, swarmId, clusterId: null, request, cancellation);
            return TypedResults.Accepted($"/api/docker/git-builds/{Uri.EscapeDataString(created.Id)}?swarmId={Uri.EscapeDataString(swarmId)}", created);
        });

        applications.MapGet("/service/{id}/git-source", async (
            string id,
            [FromServices] SwarmApplications apps,
            [FromServices] GitBuilds builds,
            HttpContext context,
            CancellationToken cancellation) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var swarmId = (string)context.Items[typeof(SwarmApplications)]!;
            var source = await builds.GetGitSourceAsync(apps, swarmId, id, cancellation);
            return source is null
                ? Results.Problem("No Git source is configured for this application.", statusCode: StatusCodes.Status404NotFound)
                : TypedResults.Ok(source);
        });

        applications.MapPut("/service/{id}/git-source", async (
            string id,
            [FromBody] UpsertApplicationGitSourceRequest request,
            [FromServices] SwarmApplications apps,
            [FromServices] GitBuilds builds,
            HttpContext context,
            CancellationToken cancellation) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var swarmId = (string)context.Items[typeof(SwarmApplications)]!;
            return TypedResults.Ok(await builds.UpsertGitSourceAsync(apps, swarmId, id, request, cancellation));
        });

        applications.MapDelete("/service/{id}/git-source", async (
            string id,
            [FromServices] SwarmApplications apps,
            [FromServices] GitBuilds builds,
            HttpContext context,
            CancellationToken cancellation) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var swarmId = (string)context.Items[typeof(SwarmApplications)]!;
            await builds.RemoveGitSourceAsync(apps, swarmId, id, cancellation);
            return TypedResults.NoContent();
        });

        applications.MapGet("/service/{id}/builds", async (
            string id,
            [FromServices] SwarmApplications apps,
            [FromServices] GitBuilds builds,
            HttpContext context,
            CancellationToken cancellation) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var swarmId = (string)context.Items[typeof(SwarmApplications)]!;
            return TypedResults.Ok(await builds.ListBuildsAsync(apps, swarmId, id, cancellation));
        });

        applications.MapPost("/service/{id}/builds", async (
            string id,
            [FromBody] TriggerGitBuildRequest? request,
            [FromServices] SwarmApplications apps,
            [FromServices] GitBuilds builds,
            HttpContext context,
            CancellationToken cancellation) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var swarmId = (string)context.Items[typeof(SwarmApplications)]!;
            var created = await builds.StartExistingApplicationBuildAsync(apps, swarmId, clusterId: null, id, request, cancellation);
            return TypedResults.Accepted($"/api/docker/git-builds/{Uri.EscapeDataString(created.Id)}?swarmId={Uri.EscapeDataString(swarmId)}", created);
        });
    }

    internal static async Task<IResult> StreamBuildAsync(
        string swarmId,
        string buildId,
        GitBuilds builds,
        GitBuildCoordinator coordinator,
        HttpContext context,
        CancellationToken cancellation)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (coordinator.TrySubscribe(swarmId, buildId, out var subscription) && subscription is not null)
        {
            context.Response.RegisterForDispose(subscription);
            return TypedResults.ServerSentEvents(StreamLiveEvents(subscription, cancellation));
        }

        // Build already finished (or exists only in SQLite); stream snapshot + done immediately.
        var completed = await builds.GetBuildAsync(swarmId, buildId, cancellation);
        return TypedResults.ServerSentEvents(StreamCompletedBuild(completed));
    }

    private static async IAsyncEnumerable<SseItem<string>> StreamLiveEvents(
        GitBuildCoordinator.GitBuildSubscription subscription,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        yield return new SseItem<string>(
            JsonSerializer.Serialize(subscription.InitialSnapshot, SseJsonContext.GitBuildResponse),
            "snapshot");

        var heartbeatInterval = TimeSpan.FromSeconds(15);
        while (!cancellation.IsCancellationRequested)
        {
            using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            heartbeatCts.CancelAfter(heartbeatInterval);

            bool hasData = false;
            var timedOut = false;
            try
            {
                hasData = await subscription.Reader.WaitToReadAsync(heartbeatCts.Token);
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                timedOut = true;
            }

            if (timedOut)
            {
                // Keep SSE connections alive through reverse proxies during quiet Docker build steps.
                yield return new SseItem<string>("{}", "heartbeat");
                continue;
            }

            if (!hasData)
                yield break;

            while (subscription.Reader.TryRead(out var evt))
            {
                if (evt.EventType == "log" && evt.Log is not null)
                {
                    yield return new SseItem<string>(
                        JsonSerializer.Serialize(evt.Log, SseJsonContext.GitBuildLogEvent),
                        "log");
                }
                else if (evt.EventType == "stage" && evt.Stage is not null)
                {
                    yield return new SseItem<string>(
                        JsonSerializer.Serialize(evt.Stage, SseJsonContext.GitBuildStageEvent),
                        "stage");
                }
                else if (evt.EventType == "done" && evt.FinalBuild is not null)
                {
                    yield return new SseItem<string>(
                        JsonSerializer.Serialize(evt.FinalBuild, SseJsonContext.GitBuildResponse),
                        "done");
                    yield break;
                }
            }
        }
    }

    private static async IAsyncEnumerable<SseItem<string>> StreamCompletedBuild(GitBuildResponse build)
    {
        var json = JsonSerializer.Serialize(build, SseJsonContext.GitBuildResponse);
        yield return new SseItem<string>(json, "snapshot");
        yield return new SseItem<string>(json, "done");
        await Task.CompletedTask;
    }
}
