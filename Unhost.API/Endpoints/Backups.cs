using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Unhost.Application;
using Unhost.Application.Models.DTO.Request;
using Unhost.Database;
using Unhost.S3;

namespace Unhost.API.Endpoints;

public static class Backups
{
    public static void MapBackupEndpoints(this RouteGroupBuilder group)
    {
        var backups = group.MapGroup("/backups")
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
                catch (S3OperationException error)
                {
                    return Results.Problem(error.Message, statusCode: error.StatusCode);
                }
            });

        var authenticated = backups.MapGroup("").RequireAuthorization();
        authenticated.MapPost("/s3/test", TestConnection);
        authenticated.MapGet("/locations", ListLocations);
        authenticated.MapPost("/locations", CreateLocation);
        authenticated.MapPut("/locations/{id}", UpdateLocation);
        authenticated.MapPost("/locations/{id}/test", TestSavedLocation);
        authenticated.MapDelete("/locations/{id}", RemoveLocation);
        authenticated.MapGet("/locations/{id}/snapshots", ListLocationSnapshots);
        authenticated.MapPost("/locations/{id}/export", ExportBackup);
        authenticated.MapPost("/locations/{id}/restore", RestoreFromLocation);

        // First-run replacement-host restore endpoints: guarded by setupComplete == false + BootstrapSecret.
        backups.MapPost("/restore/snapshots", ListRestoreSnapshots);
        backups.MapPost("/restore", RestoreFromS3);
    }

    private static async Task<IResult> TestConnection(
        [FromBody] TestS3ConnectionRequest request,
        [FromServices] BackupLocations backups,
        CancellationToken cancellation) =>
        TypedResults.Ok(await backups.TestConnectionAsync(request, cancellation));

    private static async Task<IResult> ListLocations(
        [FromServices] BackupLocations backups,
        CancellationToken cancellation) =>
        TypedResults.Ok(await backups.ListAsync(cancellation));

    private static async Task<IResult> CreateLocation(
        [FromBody] CreateBackupLocationRequest request,
        [FromServices] BackupLocations backups,
        CancellationToken cancellation)
    {
        var created = await backups.CreateAsync(request, cancellation);
        return TypedResults.Created($"/api/backups/locations/{Uri.EscapeDataString(created.Id)}", created);
    }

    private static async Task<IResult> UpdateLocation(
        string id,
        [FromBody] UpdateBackupLocationRequest request,
        [FromServices] BackupLocations backups,
        CancellationToken cancellation) =>
        TypedResults.Ok(await backups.UpdateAsync(id, request, cancellation));

    private static async Task<IResult> TestSavedLocation(
        string id,
        [FromQuery] string? prefix,
        [FromServices] BackupLocations backups,
        CancellationToken cancellation) =>
        TypedResults.Ok(await backups.TestSavedAsync(id, cancellation, prefixOverride: prefix));

    private static async Task<IResult> RemoveLocation(
        string id,
        [FromServices] BackupLocations backups,
        CancellationToken cancellation)
    {
        await backups.RemoveAsync(id, cancellation);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> ListLocationSnapshots(
        string id,
        [FromServices] BackupLocations backups,
        CancellationToken cancellation) =>
        TypedResults.Ok(await backups.ListSnapshotsAsync(id, cancellation));

    private static async Task<IResult> ExportBackup(
        string id,
        [FromBody] ExportBackupRequest request,
        [FromServices] BackupLocations backups,
        CancellationToken cancellation) =>
        TypedResults.Ok(await backups.ExportAsync(id, request, cancellation));

    private static async Task<IResult> RestoreFromLocation(
        string id,
        [FromBody] RestoreFromLocationRequest request,
        [FromServices] BackupLocations backups,
        CancellationToken cancellation)
    {
        var response = await backups.RestoreFromSavedAsync(id, request, cancellation);
        return TypedResults.Accepted((string?)null, response);
    }

    private static async Task<IResult> ListRestoreSnapshots(
        [FromBody] ListRestoreSnapshotsRequest request,
        [FromServices] EfOperatorStore operatorStore,
        [FromServices] IConfiguration configuration,
        [FromServices] BackupLocations backups,
        CancellationToken cancellation)
    {
        if (!await IsValidBootstrapRestoreRequestAsync(request.BootstrapSecret, operatorStore, configuration, cancellation))
        {
            return TypedResults.Forbid();
        }

        return TypedResults.Ok(await backups.ListSnapshotsForRestoreAsync(request, cancellation));
    }

    private static async Task<IResult> RestoreFromS3(
        [FromBody] RestoreFromS3Request request,
        [FromServices] EfOperatorStore operatorStore,
        [FromServices] IConfiguration configuration,
        [FromServices] BackupLocations backups,
        CancellationToken cancellation)
    {
        if (!await IsValidBootstrapRestoreRequestAsync(request.BootstrapSecret, operatorStore, configuration, cancellation))
        {
            return TypedResults.Forbid();
        }

        var response = await backups.RestoreFromS3Async(
            request,
            cancellation,
            preCommitCheck: async ct => !await operatorStore.Any(ct));
        return TypedResults.Accepted((string?)null, response);
    }

    private static async Task<bool> IsValidBootstrapRestoreRequestAsync(
        string? suppliedSecret,
        EfOperatorStore operatorStore,
        IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        // Only allow bootstrap-authenticated restore on an uninitialized installation.
        if (await operatorStore.Any(cancellationToken))
            return false;

        var secretPath = configuration["UnHost:BootstrapSecretFile"];
        if (string.IsNullOrEmpty(secretPath) || string.IsNullOrEmpty(suppliedSecret) || !File.Exists(secretPath))
            return false;

        var expectedSecret = (await File.ReadAllTextAsync(secretPath, cancellationToken)).TrimEnd('\r', '\n');
        if (expectedSecret.Length == 0)
            return false;

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expectedSecret),
            Encoding.UTF8.GetBytes(suppliedSecret));
    }
}
