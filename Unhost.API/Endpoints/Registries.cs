using Microsoft.AspNetCore.Mvc;
using Unhost.Application;
using Unhost.Application.Models.DTO.Request;
using Unhost.Registry;

namespace Unhost.API.Endpoints;

public static class Registries
{
    public static void MapRegistryEndpoints(this RouteGroupBuilder group)
    {
        var registries = group.MapGroup("/registries").RequireAuthorization()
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
                catch (RegistryOperationException error)
                {
                    return Results.Problem(error.Message, statusCode: error.StatusCode);
                }
            });

        registries.MapGet("", List);
        registries.MapPost("", Create);
        registries.MapPut("/{id}", Update);
        registries.MapPost("/{id}/validate", Validate);
        registries.MapDelete("/{id}", Remove);
    }

    private static async Task<IResult> List(
        [FromServices] RegistryCredentials credentials,
        CancellationToken cancellation) =>
        TypedResults.Ok(await credentials.ListAsync(cancellation));

    private static async Task<IResult> Create(
        [FromBody] CreateRegistryCredentialRequest request,
        [FromServices] RegistryCredentials credentials,
        CancellationToken cancellation)
    {
        var created = await credentials.CreateAsync(request, cancellation);
        return TypedResults.Created($"/api/registries/{Uri.EscapeDataString(created.Id)}", created);
    }

    private static async Task<IResult> Update(
        string id,
        [FromBody] UpdateRegistryCredentialRequest request,
        [FromServices] RegistryCredentials credentials,
        CancellationToken cancellation) =>
        TypedResults.Ok(await credentials.UpdateAsync(id, request, cancellation));

    private static async Task<IResult> Validate(
        string id,
        [FromServices] RegistryCredentials credentials,
        CancellationToken cancellation) =>
        TypedResults.Ok(await credentials.ValidateAsync(id, cancellation));

    private static async Task<IResult> Remove(
        string id,
        [FromServices] RegistryCredentials credentials,
        CancellationToken cancellation)
    {
        await credentials.RemoveAsync(id, cancellation);
        return TypedResults.NoContent();
    }
}
