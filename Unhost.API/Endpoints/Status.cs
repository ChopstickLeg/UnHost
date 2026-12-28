using Microsoft.AspNetCore.Mvc;
using Unhost.Application.Models.DTO.Response;
using Unhost.Database;

namespace Unhost.API.Endpoints;

public static class Status
{
    private static readonly string ProcessInstanceId = Guid.NewGuid().ToString("N");

    public static void MapStatusEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/status", GetStatus);
    }

    private static async Task<IResult> GetStatus([FromServices] EfOperatorStore efOperatorStore,
        CancellationToken cancellation)
    {
        var setupComplete = await efOperatorStore.Any(cancellation);
        return TypedResults.Ok(new StatusResponse(DateTimeOffset.UtcNow, setupComplete, ProcessInstanceId));
    }
}
