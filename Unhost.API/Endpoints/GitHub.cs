using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Unhost.Application;
using Unhost.Application.Models.DTO.Request;
using Unhost.GitHub;

namespace Unhost.API.Endpoints;

public static class GitHubEndpoints
{
    private const int MaxWebhookBodyBytes = 2 * 1024 * 1024;

    public static void MapGitHubEndpoints(this RouteGroupBuilder group)
    {
        var github = group.MapGroup("/github").RequireAuthorization()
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
                catch (GitHubOperationException error)
                {
                    return Results.Problem(error.Message, statusCode: error.StatusCode);
                }
            });

        github.MapGet("/apps", ListApps);
        github.MapPost("/apps/manifest", CreateManifestSession);
        github.MapGet("/apps/{id}", GetApp);
        github.MapPost("/apps/{id}/sync", SyncInstallations);
        github.MapDelete("/apps/{id}", RemoveApp);
        github.MapGet("/apps/{id}/repositories", ListRepositories);
        github.MapGet("/apps/{id}/branches", ListBranches);
        github.MapGet("/apps/{id}/dockerfiles", ListDockerfiles);
        github.MapGet("/apps/{id}/deliveries", ListDeliveries);
    }

    public static void MapGitHubWebhookAndCallbackEndpoints(this WebApplication app)
    {
        // Incoming GitHub webhooks authenticate with HMAC-SHA256 (X-Hub-Signature-256),
        // not operator session cookies or browser CSRF tokens.
        app.MapPost("/api/webhooks/github/{appId}", ReceiveWebhook)
            .AllowAnonymous();

        // Cross-site top-level GET redirects from github.com carry SameSite=Lax cookies
        // and validate a one-time operator-bound state token rather than Sec-Fetch-Site.
        app.MapGet("/api/github/apps/callback", CompleteManifestCallback);
        app.MapGet("/api/github/apps/{id}/setup", CompleteInstallationSetup);
    }

    private static string? GetUserId(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.NameIdentifier);

    private static string? ResolveFallbackPublicBaseUrl(HttpContext context, IConfiguration configuration)
    {
        var configured = configuration["UnHost:PublicBaseUrl"];
        if (!string.IsNullOrWhiteSpace(configured))
            return configured;

        if (!context.Request.Host.HasValue)
            return null;

        var scheme = context.Request.Scheme;
        return $"{scheme}://{context.Request.Host.Value}";
    }

    private static async Task<IResult> ListApps(
        [FromServices] GitHubApps apps,
        CancellationToken cancellation) =>
        TypedResults.Ok(await apps.ListAsync(cancellation));

    private static async Task<IResult> GetApp(
        string id,
        [FromServices] GitHubApps apps,
        CancellationToken cancellation) =>
        TypedResults.Ok(await apps.GetAsync(id, cancellation));

    private static async Task<IResult> CreateManifestSession(
        [FromBody] CreateGitHubAppManifestRequest request,
        HttpContext context,
        [FromServices] GitHubApps apps,
        [FromServices] IConfiguration configuration,
        CancellationToken cancellation)
    {
        var userId = GetUserId(context.User);
        if (string.IsNullOrEmpty(userId))
            return TypedResults.Unauthorized();

        var fallback = ResolveFallbackPublicBaseUrl(context, configuration);
        var manifest = await apps.CreateManifestSessionAsync(userId, request, fallback, cancellation);
        return TypedResults.Ok(manifest);
    }

    private static async Task<IResult> CompleteManifestCallback(
        [FromQuery] string? code,
        [FromQuery] string? state,
        HttpContext context,
        [FromServices] GitHubApps apps,
        CancellationToken cancellation)
    {
        var userId = GetUserId(context.User);
        if (string.IsNullOrEmpty(userId))
            return TypedResults.Redirect("/login");

        try
        {
            var created = await apps.CompleteManifestCallbackAsync(userId, code, state, cancellation);
            return TypedResults.Redirect($"/github?connected={Uri.EscapeDataString(created.Id)}");
        }
        catch (ApplicationProblem error)
        {
            return TypedResults.Redirect($"/github?error={Uri.EscapeDataString(error.Message)}");
        }
        catch (GitHubOperationException error)
        {
            return TypedResults.Redirect($"/github?error={Uri.EscapeDataString(error.Message)}");
        }
    }

    private static async Task<IResult> CompleteInstallationSetup(
        string id,
        [FromQuery(Name = "installation_id")] long? installationId,
        [FromQuery(Name = "setup_action")] string? setupAction,
        HttpContext context,
        [FromServices] GitHubApps apps,
        CancellationToken cancellation)
    {
        var userId = GetUserId(context.User);
        if (string.IsNullOrEmpty(userId))
            return TypedResults.Redirect("/login");

        try
        {
            _ = await apps.SyncInstallationsAsync(id, cancellation);
            var suffix = installationId is { } instId ? $"&installationId={instId}" : string.Empty;
            return TypedResults.Redirect($"/github?installed={Uri.EscapeDataString(id)}{suffix}");
        }
        catch (ApplicationProblem error)
        {
            return TypedResults.Redirect($"/github?error={Uri.EscapeDataString(error.Message)}");
        }
        catch (GitHubOperationException error)
        {
            return TypedResults.Redirect($"/github?error={Uri.EscapeDataString(error.Message)}");
        }
    }

    private static async Task<IResult> SyncInstallations(
        string id,
        [FromServices] GitHubApps apps,
        CancellationToken cancellation) =>
        TypedResults.Ok(await apps.SyncInstallationsAsync(id, cancellation));

    private static async Task<IResult> RemoveApp(
        string id,
        [FromServices] GitHubApps apps,
        CancellationToken cancellation)
    {
        await apps.RemoveAsync(id, cancellation);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> ListRepositories(
        string id,
        [FromQuery] long? installationId,
        [FromServices] GitHubApps apps,
        CancellationToken cancellation) =>
        TypedResults.Ok(await apps.ListRepositoriesAsync(id, installationId, cancellation));

    private static async Task<IResult> ListBranches(
        string id,
        [FromQuery] long installationId,
        [FromQuery] string repository,
        [FromServices] GitHubApps apps,
        CancellationToken cancellation) =>
        TypedResults.Ok(await apps.ListBranchesAsync(id, installationId, repository, cancellation));

    private static async Task<IResult> ListDockerfiles(
        string id,
        [FromQuery] long installationId,
        [FromQuery] string repository,
        [FromQuery] string? gitRef,
        [FromServices] GitHubApps apps,
        CancellationToken cancellation) =>
        TypedResults.Ok(await apps.ListDockerfilesAsync(id, installationId, repository, gitRef, cancellation));

    private static async Task<IResult> ListDeliveries(
        string id,
        [FromQuery] int? limit,
        [FromServices] GitHubApps apps,
        CancellationToken cancellation) =>
        TypedResults.Ok(await apps.ListWebhookDeliveriesAsync(id, limit ?? 50, cancellation));

    private static async Task<IResult> ReceiveWebhook(
        string appId,
        HttpContext context,
        [FromServices] GitHubWebhookProcessor processor,
        CancellationToken cancellation)
    {
        context.Response.Headers.CacheControl = "no-store";

        if (context.Request.ContentLength is > MaxWebhookBodyBytes)
            return Results.Problem("GitHub webhook payload exceeds the 2 MiB size limit.", statusCode: StatusCodes.Status413PayloadTooLarge);

        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        var totalRead = 0;
        while (true)
        {
            var read = await context.Request.Body.ReadAsync(chunk.AsMemory(), cancellation);
            if (read == 0)
                break;

            totalRead += read;
            if (totalRead > MaxWebhookBodyBytes)
                return Results.Problem("GitHub webhook payload exceeds the 2 MiB size limit.", statusCode: StatusCodes.Status413PayloadTooLarge);

            buffer.Write(chunk, 0, read);
        }

        var eventName = context.Request.Headers[GitHubConstants.EventHeader].ToString();
        var deliveryId = context.Request.Headers[GitHubConstants.DeliveryHeader].ToString();
        var signature256 = context.Request.Headers[GitHubConstants.Signature256Header].ToString();

        try
        {
            var result = await processor.ProcessWebhookAsync(
                appId,
                eventName,
                deliveryId,
                signature256,
                buffer.ToArray(),
                cancellation);
            return TypedResults.Ok(result);
        }
        catch (ApplicationProblem error)
        {
            return Results.Problem(error.Message, statusCode: error.StatusCode);
        }
        catch (GitHubOperationException error)
        {
            return Results.Problem(error.Message, statusCode: error.StatusCode);
        }
    }
}
