using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Unhost.Application;
using Unhost.Application.Models.DTO.Request;

namespace Unhost.API.Endpoints;

public static class ApiKeys
{
    public static void MapApiKeyEndpoints(this RouteGroupBuilder group)
    {
        var apiKeys = group.MapGroup("/api-keys").RequireAuthorization()
            .AddEndpointFilter(async (context, next) =>
            {
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                try
                {
                    return await next(context);
                }
                catch (ApplicationProblem error)
                {
                    return Results.Problem(error.Message, statusCode: error.StatusCode);
                }
            });

        apiKeys.MapGet("", List);
        apiKeys.MapPost("", Create);
        apiKeys.MapPost("/{id}/revoke", Revoke);
        apiKeys.MapDelete("/{id}", Delete);
    }

    private static string? GetUserId(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.NameIdentifier);

    private static async Task<IResult> List(
        HttpContext context,
        [FromServices] OperatorApiKeys apiKeys,
        CancellationToken cancellation)
    {
        var userId = GetUserId(context.User);
        if (string.IsNullOrEmpty(userId))
            return TypedResults.Unauthorized();

        return TypedResults.Ok(await apiKeys.ListAsync(userId, cancellation));
    }

    private static async Task<IResult> Create(
        [FromBody] CreateOperatorApiKeyRequest request,
        HttpContext context,
        [FromServices] OperatorApiKeys apiKeys,
        CancellationToken cancellation)
    {
        var userId = GetUserId(context.User);
        if (string.IsNullOrEmpty(userId))
            return TypedResults.Unauthorized();

        var created = await apiKeys.CreateAsync(userId, request, cancellation);
        return TypedResults.Created($"/api/api-keys/{Uri.EscapeDataString(created.Key.Id)}", created);
    }

    private static async Task<IResult> Revoke(
        string id,
        HttpContext context,
        [FromServices] OperatorApiKeys apiKeys,
        CancellationToken cancellation)
    {
        var userId = GetUserId(context.User);
        if (string.IsNullOrEmpty(userId))
            return TypedResults.Unauthorized();

        return TypedResults.Ok(await apiKeys.RevokeAsync(userId, id, cancellation));
    }

    private static async Task<IResult> Delete(
        string id,
        HttpContext context,
        [FromServices] OperatorApiKeys apiKeys,
        CancellationToken cancellation)
    {
        var userId = GetUserId(context.User);
        if (string.IsNullOrEmpty(userId))
            return TypedResults.Unauthorized();

        await apiKeys.DeleteAsync(userId, id, cancellation);
        return TypedResults.NoContent();
    }
}
