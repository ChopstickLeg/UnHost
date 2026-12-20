using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Unhost.Application.Models.DTO.Request;
using Unhost.Application;

namespace Unhost.API.Endpoints;

public static class Caddy
{
    public static void MapCaddyEndpoints(this RouteGroupBuilder group)
    {
        var routes = group.MapGroup("/caddy").RequireAuthorization()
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
                catch (HttpRequestException error)
                {
                    var status = error.StatusCode switch
                    {
                        HttpStatusCode.NotFound => 404,
                        HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed => 409,
                        _ => 502
                    };
                    return Results.Problem(error.Message, statusCode: status);
                }
                catch (JsonException)
                {
                    return Results.Problem("Docker or Caddy returned invalid ingress information.", statusCode: 502);
                }
                catch (OperationCanceledException) when (!context.HttpContext.RequestAborted.IsCancellationRequested)
                {
                    return Results.Problem("The ingress request timed out.", statusCode: 504);
                }
            });

        routes.MapPost("", SetConfigForService);
        routes.MapGet("/{name}", GetStatus);
        routes.MapDelete("/{name}", RemoveRoute);
    }

    private static async Task<IResult> SetConfigForService([FromBody] AddRouteRequest request,
        string? swarmId, IngressRoutes routes, CancellationToken cancellation)
    {
        await routes.SetConfigForService(request, swarmId, cancellation);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> GetStatus(string name, string? swarmId,
        IngressRoutes routes, CancellationToken cancellation) =>
        TypedResults.Ok(await routes.GetStatus(name, swarmId, cancellation));

    private static async Task<IResult> RemoveRoute(string name, string? swarmId, string? serviceId,
        IngressRoutes routes, CancellationToken cancellation)
    {
        await routes.RemoveRoute(name, swarmId, serviceId, cancellation);
        return TypedResults.NoContent();
    }
}
