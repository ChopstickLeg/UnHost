using Microsoft.AspNetCore.Mvc;
using Unhost.Application;
using Unhost.Application.Models.DTO.Request;
using Unhost.Docker;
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
                catch (DockerOperationException error)
                {
                    return Results.Problem(error.Message, statusCode: error.StatusCode);
                }
            });

        registries.MapGet("", List);
        registries.MapPost("", Create);
        registries.MapGet("/internal", GetInternalStatus);
        registries.MapPut("/internal", UpdateInternalSettings);
        registries.MapPost("/internal/provision", ProvisionInternalRegistry);
        registries.MapPost("/internal/gc", RunInternalGarbageCollection);
        registries.MapPost("/internal/rotate-credentials", RotateInternalCredentials);
        registries.MapPut("/{id}", Update);
        registries.MapPost("/{id}/validate", Validate);
        registries.MapDelete("/{id}", Remove);
    }

    private static async Task<IResult> GetInternalStatus(
        [FromServices] InternalRegistryService internalRegistry,
        CancellationToken cancellation) =>
        TypedResults.Ok(await internalRegistry.GetStatusAsync(includeDiskUsage: true, cancellation));

    private static async Task<IResult> UpdateInternalSettings(
        [FromBody] UpdateInternalRegistryRequest request,
        [FromServices] InternalRegistryService internalRegistry,
        CancellationToken cancellation) =>
        TypedResults.Ok(await internalRegistry.UpdateSettingsAsync(request, cancellation));

    private static async Task<IResult> ProvisionInternalRegistry(
        [FromServices] InternalRegistryService internalRegistry,
        CancellationToken cancellation) =>
        TypedResults.Ok(await internalRegistry.ProvisionOrRepairAsync(cancellation));

    private static async Task<IResult> RunInternalGarbageCollection(
        [FromServices] InternalRegistryService internalRegistry,
        CancellationToken cancellation) =>
        TypedResults.Ok(await internalRegistry.RunGarbageCollectionAsync(isScheduled: false, cancellation));

    private static async Task<IResult> RotateInternalCredentials(
        [FromServices] InternalRegistryService internalRegistry,
        CancellationToken cancellation) =>
        TypedResults.Ok(await internalRegistry.RotateCredentialsAsync(cancellation));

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
