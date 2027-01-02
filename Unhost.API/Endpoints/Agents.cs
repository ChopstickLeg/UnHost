using Unhost.Agent.V1;
using Unhost.API.Agents;
using Unhost.Application;
using Unhost.Application.Models.DTO.Request;
using Unhost.Application.Models.DTO.Response;

namespace Unhost.API.Endpoints;

internal static partial class Agents
{
    public static RouteGroupBuilder MapAgentEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/agents").RequireAuthorization()
            .AddEndpointFilter(async (context, next) =>
            {
                try
                {
                    return await next(context);
                }
                catch (ApplicationProblem error)
                {
                    return TypedResults.Problem(detail: error.Message, statusCode: error.StatusCode);
                }
            });

        group.MapPost("/tokens", CreateToken);
        group.MapGet("/", ListAgents);
        group.MapGet("/pki", GetAgentPkiStatus);
        group.MapPost("/pki/server-certificate/renew", RenewServerCertificate);
        group.MapPost("/pki/ca/stage", StageNextCa);
        group.MapPost("/pki/ca/promote", PromoteNextCa);
        group.MapPost("/pki/ca/retire", RetirePreviousCa);
        group.MapPost("/{clusterId}/ping", PingAgent);
        group.MapPost("/{clusterId}/revoke", RevokeAgent);
        group.MapDelete("/{clusterId}", DeleteRevokedAgent);
        group.MapGet("/{clusterId}/cluster", GetRemoteCluster);
        group.MapPost("/{clusterId}/swarm/init", InitRemoteSwarm);
        group.MapPost("/{clusterId}/ingress/setup", SetupRemoteIngress);
        group.MapGet("/{clusterId}/swarm/join-commands", GetRemoteJoinCommands);
        MapApplications(group.MapGroup("/{clusterId}"));

        return group;
    }

    private static async Task<IResult> CreateToken(
        CreateAgentTokenRequest? request,
        HttpContext httpContext,
        AgentOperations operations,
        CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(await operations.CreateTokenAsync(request, cancellationToken));
    }

    private static async Task<IResult> GetAgentPkiStatus(
        HttpContext httpContext,
        AgentOperations operations,
        CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(await operations.GetPkiStatusAsync(cancellationToken));
    }

    private static async Task<IResult> RenewServerCertificate(
        HttpContext httpContext,
        AgentOperations operations,
        CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(await operations.RenewServerCertificateAsync(cancellationToken));
    }

    private static async Task<IResult> StageNextCa(
        HttpContext httpContext,
        AgentOperations operations,
        CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(await operations.StageNextCaAsync(cancellationToken));
    }

    private static async Task<IResult> PromoteNextCa(
        RotateAgentCaActionRequest? request,
        HttpContext httpContext,
        AgentOperations operations,
        CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(await operations.PromoteNextCaAsync(request?.Force == true, cancellationToken));
    }

    private static async Task<IResult> RetirePreviousCa(
        RotateAgentCaActionRequest? request,
        HttpContext httpContext,
        AgentOperations operations,
        CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(await operations.RetirePreviousCaAsync(request?.Force == true, cancellationToken));
    }

    private static async Task<IResult> ListAgents(
        AgentOperations operations,
        CancellationToken cancellationToken) =>
        TypedResults.Ok(await operations.ListAgentsAsync(cancellationToken));

    private static async Task<IResult> PingAgent(
        string clusterId,
        AgentOperations operations,
        CancellationToken cancellationToken) =>
        TypedResults.Ok(await operations.PingAgentAsync(clusterId, cancellationToken));

    private static async Task<IResult> RevokeAgent(
        string clusterId,
        AgentOperations operations,
        CancellationToken cancellationToken) =>
        await operations.RevokeAgentAsync(clusterId, cancellationToken)
            ? TypedResults.NoContent()
            : TypedResults.NotFound();

    private static async Task<IResult> DeleteRevokedAgent(
        string clusterId,
        AgentOperations operations,
        CancellationToken cancellationToken) =>
        await operations.DeleteRevokedAgentAsync(clusterId, cancellationToken)
            ? TypedResults.NoContent()
            : TypedResults.NotFound();

    private static async Task<IResult> GetRemoteCluster(
        string clusterId,
        AgentOperations operations,
        CancellationToken cancellationToken) =>
        TypedResults.Ok(await operations.GetRemoteClusterAsync(clusterId, cancellationToken));

    private static async Task<IResult> InitRemoteSwarm(
        string clusterId,
        InitializeLocalSwarmRequest request,
        AgentOperations operations,
        CancellationToken cancellationToken) =>
        TypedResults.Ok(await operations.InitRemoteSwarmAsync(clusterId, request, cancellationToken));

    private static async Task<IResult> SetupRemoteIngress(
        string clusterId,
        string? swarmId,
        AgentOperations operations,
        CancellationToken cancellationToken) =>
        TypedResults.Ok(await operations.SetupRemoteIngressAsync(clusterId, swarmId, cancellationToken));

    private static async Task<IResult> GetRemoteJoinCommands(
        string clusterId,
        string? swarmId,
        HttpContext httpContext,
        AgentOperations operations,
        CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(await operations.GetRemoteJoinCommandsAsync(clusterId, swarmId, cancellationToken));
    }

    private static async Task<(AgentMessage? Reply, IResult? Error)> DispatchAsync(
        AgentSession session,
        ControlMessage command,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        try
        {
            var reply = await session.SendCommandAsync(command, timeout, cancellationToken);
            if (reply.PayloadCase == AgentMessage.PayloadOneofCase.Error)
            {
                var status = reply.Error.StatusCode is >= 400 and <= 599
                    ? reply.Error.StatusCode
                    : StatusCodes.Status502BadGateway;
                return (null, TypedResults.Problem(
                    title: "Remote agent command failed",
                    detail: reply.Error.Message,
                    statusCode: status));
            }

            return (reply, null);
        }
        catch (TimeoutException ex)
        {
            return (null, TypedResults.Problem(
                title: "Remote agent request timed out",
                detail: ex.Message,
                statusCode: StatusCodes.Status504GatewayTimeout));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return (null, TypedResults.Problem(
                title: "Remote agent disconnected",
                detail: ex.Message,
                statusCode: StatusCodes.Status503ServiceUnavailable));
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, TypedResults.Problem(
                title: "Remote agent request timed out",
                detail: ex.Message,
                statusCode: StatusCodes.Status504GatewayTimeout));
        }
    }

    private static IResult UnexpectedPayload(AgentMessage reply) =>
        TypedResults.Problem(
            title: "Agent returned an unexpected response",
            detail: $"Unexpected payload '{reply.PayloadCase}'.",
            statusCode: StatusCodes.Status502BadGateway);
}

public sealed record CreateAgentTokenRequest(string? Label, string? ControlPlaneUrl = null);

public sealed record AgentJoinTokenResponse(
    string Token,
    string ClusterId,
    DateTimeOffset ExpiresAt,
    string CaFingerprintSha256,
    string CaCertificateBase64,
    int InternalRegistryLocalPort = 5050);

public sealed record AgentSummaryResponse(
    string ClusterId,
    string? SwarmId,
    string? Label,
    bool Connected,
    bool Revoked,
    string Hostname,
    string AgentVersion,
    DateTimeOffset? ConnectedAt,
    DateTimeOffset? LastSeenAt);

public sealed record AgentPingResponse(
    string ClusterId,
    long RoundTripMs,
    long AgentUnixTimeMs);

public sealed record RemoteSwarmSetupResponse(
    string SwarmId,
    bool IngressReady,
    string? IngressError);

public sealed record RotateAgentCaActionRequest(bool Force = false);

public sealed record AgentPkiAgentConvergenceResponse(
    string ClusterId,
    string? Label,
    string Hostname,
    bool Connected,
    bool SupportsTrustBundleSync,
    bool HasStagedCa,
    bool UsingActiveCa,
    DateTimeOffset CertificateExpiresAt);

public sealed record AgentPkiStatusResponse(
    string RotationPhase,
    string ActiveCaFingerprintSha256,
    DateTimeOffset ActiveCaExpiresAt,
    string? NextCaFingerprintSha256,
    DateTimeOffset? NextCaExpiresAt,
    string? PreviousCaFingerprintSha256,
    DateTimeOffset? PreviousCaExpiresAt,
    string ServerCertificateSerial,
    DateTimeOffset ServerCertificateExpiresAt,
    string[] ServerCertificateSans,
    bool ReadyToPromote,
    bool ReadyToRetire,
    AgentPkiAgentConvergenceResponse[] Agents);
