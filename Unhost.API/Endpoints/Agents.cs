using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Unhost.Agent.V1;
using Unhost.API.Agents;
using Unhost.Application;
using Unhost.Application.Models.DTO.Request;
using Unhost.Application.Models.DTO.Response;
using Unhost.Docker;

namespace Unhost.API.Endpoints;

internal static partial class Agents
{
    public static RouteGroupBuilder MapAgentEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/agents").RequireAuthorization();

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
        IAgentEnrollmentStore enrollmentStore,
        AgentCertificateAuthority ca,
        CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";

        if (!string.IsNullOrWhiteSpace(request?.ControlPlaneUrl))
        {
            if (!Uri.TryCreate(request.ControlPlaneUrl.Trim(), UriKind.Absolute, out var uri) ||
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                !string.IsNullOrEmpty(uri.UserInfo) ||
                !string.IsNullOrEmpty(uri.Query) ||
                !string.IsNullOrEmpty(uri.Fragment) ||
                (uri.AbsolutePath != "/" && !string.IsNullOrEmpty(uri.AbsolutePath)) ||
                !ca.EnsureServerHostname(uri.Host))
            {
                return TypedResults.Problem(
                    title: "Invalid control plane URL",
                    detail: "Enter an absolute HTTPS origin (host or IP and port) without credentials, path, query, or fragment.",
                    statusCode: StatusCodes.Status400BadRequest);
            }
        }

        var issued = await enrollmentStore.CreateTokenAsync(request?.Label, cancellationToken: cancellationToken);
        var (caFingerprintSha256, caRawData) = ca.ExportActiveCaMaterial();
        return TypedResults.Ok(new AgentJoinTokenResponse(
            issued.Token,
            issued.ClusterId,
            issued.ExpiresAt,
            caFingerprintSha256,
            Convert.ToBase64String(caRawData)));
    }

    private static async Task<IResult> GetAgentPkiStatus(
        HttpContext httpContext,
        AgentPkiCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        var overview = await coordinator.GetOverviewAsync(cancellationToken);
        return TypedResults.Ok(MapPkiStatus(overview));
    }

    private static async Task<IResult> RenewServerCertificate(
        HttpContext httpContext,
        AgentPkiCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        var overview = await coordinator.RenewServerCertificateAsync(force: true, cancellationToken);
        return TypedResults.Ok(MapPkiStatus(overview));
    }

    private static async Task<IResult> StageNextCa(
        HttpContext httpContext,
        AgentPkiCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        try
        {
            var overview = await coordinator.StageNextCaAsync(cancellationToken);
            return TypedResults.Ok(MapPkiStatus(overview));
        }
        catch (InvalidOperationException ex)
        {
            return TypedResults.Problem(
                title: "Cannot stage next CA",
                detail: ex.Message,
                statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<IResult> PromoteNextCa(
        RotateAgentCaActionRequest? request,
        HttpContext httpContext,
        AgentPkiCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        try
        {
            var overview = await coordinator.PromoteNextCaAsync(request?.Force == true, cancellationToken);
            return TypedResults.Ok(MapPkiStatus(overview));
        }
        catch (InvalidOperationException ex)
        {
            return TypedResults.Problem(
                title: "Cannot promote staged CA",
                detail: ex.Message,
                statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<IResult> RetirePreviousCa(
        RotateAgentCaActionRequest? request,
        HttpContext httpContext,
        AgentPkiCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        try
        {
            var overview = await coordinator.RetirePreviousCaAsync(request?.Force == true, cancellationToken);
            return TypedResults.Ok(MapPkiStatus(overview));
        }
        catch (InvalidOperationException ex)
        {
            return TypedResults.Problem(
                title: "Cannot retire previous CA",
                detail: ex.Message,
                statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static AgentPkiStatusResponse MapPkiStatus(AgentPkiOverview overview) =>
        new(
            RotationPhase: overview.Snapshot.RotationPhase switch
            {
                AgentCaRotationPhase.Staged => "staged",
                AgentCaRotationPhase.Transitioning => "transitioning",
                _ => "steady"
            },
            ActiveCaFingerprintSha256: overview.Snapshot.ActiveCaFingerprintSha256,
            ActiveCaExpiresAt: overview.Snapshot.ActiveCaExpiresAt,
            NextCaFingerprintSha256: overview.Snapshot.NextCaFingerprintSha256,
            NextCaExpiresAt: overview.Snapshot.NextCaExpiresAt,
            PreviousCaFingerprintSha256: overview.Snapshot.PreviousCaFingerprintSha256,
            PreviousCaExpiresAt: overview.Snapshot.PreviousCaExpiresAt,
            ServerCertificateSerial: overview.Snapshot.ServerCertificateSerial,
            ServerCertificateExpiresAt: overview.Snapshot.ServerCertificateExpiresAt,
            ServerCertificateSans: overview.Snapshot.ServerCertificateSans.ToArray(),
            ReadyToPromote: overview.ReadyToPromote,
            ReadyToRetire: overview.ReadyToRetire,
            Agents: overview.Agents.Select(a => new AgentPkiAgentConvergenceResponse(
                ClusterId: a.ClusterId,
                Label: a.Label,
                Hostname: a.Hostname,
                Connected: a.Connected,
                SupportsTrustBundleSync: a.SupportsTrustBundleSync,
                HasStagedCa: a.HasStagedCa,
                UsingActiveCa: a.UsingActiveCa,
                CertificateExpiresAt: a.CertificateExpiresAt)).ToArray());

    private static async Task<IResult> ListAgents(
        IAgentEnrollmentStore enrollmentStore,
        AgentSessionRegistry sessions,
        CancellationToken cancellationToken)
    {
        var connected = sessions.ListConnected().ToDictionary(s => s.ClusterId, StringComparer.Ordinal);
        var enrolled = await enrollmentStore.ListEnrolledAsync(cancellationToken);
        var results = new List<AgentSummaryResponse>(Math.Max(enrolled.Count, connected.Count));
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var record in enrolled)
        {
            seen.Add(record.ClusterId);
            connected.TryGetValue(record.ClusterId, out var session);
            results.Add(new AgentSummaryResponse(
                record.ClusterId,
                SwarmId: record.SwarmId,
                Label: record.Label,
                Connected: session is not null,
                Revoked: record.RevokedAt is not null,
                Hostname: !string.IsNullOrWhiteSpace(session?.Hostname) ? session.Hostname : record.Hostname,
                AgentVersion: !string.IsNullOrWhiteSpace(session?.AgentVersion) ? session.AgentVersion : record.AgentVersion,
                ConnectedAt: session?.ConnectedAt,
                LastSeenAt: session?.LastSeenAt));
        }

        foreach (var session in connected.Values)
        {
            if (seen.Add(session.ClusterId))
            {
                results.Add(new AgentSummaryResponse(
                    session.ClusterId,
                    SwarmId: null,
                    Label: null,
                    Connected: true,
                    Revoked: false,
                    Hostname: session.Hostname,
                    AgentVersion: session.AgentVersion,
                    ConnectedAt: session.ConnectedAt,
                    LastSeenAt: session.LastSeenAt));
            }
        }

        return TypedResults.Ok(results.ToArray());
    }

    private static async Task<IResult> PingAgent(
        string clusterId,
        AgentSessionRegistry sessions,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var (reply, error) = await DispatchAsync(
            clusterId,
            sessions,
            new ControlMessage { Ping = new PingRequest { UnixTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } },
            TimeSpan.FromSeconds(10),
            cancellationToken);
        sw.Stop();

        if (error is not null)
        {
            return error;
        }

        return reply!.PayloadCase == AgentMessage.PayloadOneofCase.Pong
            ? TypedResults.Ok(new AgentPingResponse(clusterId, sw.ElapsedMilliseconds, reply.Pong.UnixTimeMs))
            : UnexpectedPayload(reply);
    }

    private static async Task<IResult> RevokeAgent(
        string clusterId,
        IAgentEnrollmentStore enrollmentStore,
        AgentSessionRegistry sessions,
        CancellationToken cancellationToken)
    {
        var clusterLock = sessions.GetClusterLock(clusterId);
        await clusterLock.WaitAsync(cancellationToken);
        try
        {
            var revoked = await enrollmentStore.RevokeClusterAsync(clusterId, cancellationToken);
            sessions.Disconnect(clusterId, "Cluster revoked.");
            return revoked ? TypedResults.NoContent() : TypedResults.NotFound();
        }
        finally
        {
            clusterLock.Release();
        }
    }

    private static async Task<IResult> DeleteRevokedAgent(
        string clusterId,
        IAgentEnrollmentStore enrollmentStore,
        CancellationToken cancellationToken)
    {
        var deleted = await enrollmentStore.DeleteRevokedAsync(clusterId, cancellationToken);
        return deleted ? TypedResults.NoContent() : TypedResults.NotFound();
    }

    private static async Task<IResult> GetRemoteCluster(
        string clusterId,
        AgentSessionRegistry sessions,
        IAgentEnrollmentStore enrollmentStore,
        DockerService localDocker,
        CancellationToken cancellationToken)
    {
        var (reply, error) = await DispatchAsync(
            clusterId,
            sessions,
            new ControlMessage { GetClusterStatus = new GetClusterStatusRequest { CheckIngress = true } },
            TimeSpan.FromSeconds(15),
            cancellationToken);

        if (error is not null)
        {
            return error;
        }

        if (reply!.PayloadCase != AgentMessage.PayloadOneofCase.ClusterStatus)
        {
            return UnexpectedPayload(reply);
        }

        var status = reply.ClusterStatus;
        var imported = false;
        if (!string.IsNullOrWhiteSpace(status.SwarmId))
        {
            imported = await TryClaimRemoteSwarmAsync(enrollmentStore, localDocker, clusterId, status.SwarmId, cancellationToken);
            if (!imported)
            {
                return TypedResults.Problem(
                    title: "Swarm ownership conflict",
                    detail: $"Swarm '{status.SwarmId}' is already managed by another cluster.",
                    statusCode: StatusCodes.Status409Conflict);
            }
        }

        var nodes = status.Nodes
            .Select(n => new ClusterNodeResponse(n.Id, n.Hostname, n.Role, n.State, n.Availability))
            .ToArray();

        return TypedResults.Ok(new LocalClusterResponse(
            status.State,
            string.IsNullOrWhiteSpace(status.ServerVersion) ? null : status.ServerVersion,
            string.IsNullOrWhiteSpace(status.SwarmId) ? null : status.SwarmId,
            Imported: imported,
            nodes,
            status.HasIngressStatus ? status.IngressReady : null,
            string.IsNullOrWhiteSpace(status.IngressError) ? null : status.IngressError));
    }

    private static async Task<IResult> InitRemoteSwarm(
        string clusterId,
        InitializeLocalSwarmRequest request,
        AgentSessionRegistry sessions,
        IAgentEnrollmentStore enrollmentStore,
        DockerService localDocker,
        CancellationToken cancellationToken)
    {
        // Pre-check whether the remote engine is already managing a Swarm owned by another cluster
        // before dispatching any Docker or Caddy mutations.
        var (statusReply, statusError) = await DispatchAsync(
            clusterId,
            sessions,
            new ControlMessage { GetClusterStatus = new GetClusterStatusRequest { CheckIngress = false } },
            TimeSpan.FromSeconds(15),
            cancellationToken);
        if (statusError is not null)
        {
            return statusError;
        }

        if (statusReply!.PayloadCase != AgentMessage.PayloadOneofCase.ClusterStatus)
        {
            return UnexpectedPayload(statusReply);
        }

        var preflight = statusReply.ClusterStatus;
        if (preflight.State == "manager")
        {
            if (string.IsNullOrWhiteSpace(preflight.SwarmId) ||
                !await TryClaimRemoteSwarmAsync(enrollmentStore, localDocker, clusterId, preflight.SwarmId, cancellationToken))
            {
                return TypedResults.Problem(
                    title: "Swarm ownership conflict",
                    detail: $"Swarm '{preflight.SwarmId}' is already managed by another cluster.",
                    statusCode: StatusCodes.Status409Conflict);
            }
        }
        else if (preflight.State != "standalone")
        {
            var statusCode = preflight.State is "unavailable" or "disconnected"
                ? StatusCodes.Status503ServiceUnavailable
                : StatusCodes.Status409Conflict;
            return TypedResults.Problem(
                title: "Swarm cannot be initialized",
                detail: $"Remote Docker Engine reported state '{preflight.State}'. Verify Docker is reachable and ready before initializing Swarm.",
                statusCode: statusCode);
        }

        var (reply, error) = await DispatchAsync(
            clusterId,
            sessions,
            new ControlMessage { InitSwarm = new InitSwarmRequest { AdvertiseAddress = request.AdvertiseAddress ?? string.Empty } },
            TimeSpan.FromSeconds(60),
            cancellationToken);

        if (error is not null)
        {
            return error;
        }

        if (reply!.PayloadCase != AgentMessage.PayloadOneofCase.InitSwarm)
        {
            return UnexpectedPayload(reply);
        }

        if (!string.IsNullOrWhiteSpace(reply.InitSwarm.SwarmId) &&
            !await TryClaimRemoteSwarmAsync(enrollmentStore, localDocker, clusterId, reply.InitSwarm.SwarmId, cancellationToken))
        {
            return TypedResults.Problem(
                title: "Swarm ownership conflict",
                detail: $"Swarm '{reply.InitSwarm.SwarmId}' is already managed by another cluster.",
                statusCode: StatusCodes.Status409Conflict);
        }

        return TypedResults.Ok(new RemoteSwarmSetupResponse(
            reply.InitSwarm.SwarmId,
            reply.InitSwarm.IngressReady,
            string.IsNullOrWhiteSpace(reply.InitSwarm.IngressError) ? null : reply.InitSwarm.IngressError));
    }

    private static async Task<IResult> SetupRemoteIngress(
        string clusterId,
        string? swarmId,
        AgentSessionRegistry sessions,
        IAgentEnrollmentStore enrollmentStore,
        DockerService localDocker,
        CancellationToken cancellationToken)
    {
        // Always verify the live Swarm ID reported by the connected agent before claiming ownership
        // or dispatching ingress mutations, so an unverified query parameter can never corrupt ownership.
        var (statusReply, statusError) = await DispatchAsync(
            clusterId,
            sessions,
            new ControlMessage { GetClusterStatus = new GetClusterStatusRequest { CheckIngress = false } },
            TimeSpan.FromSeconds(15),
            cancellationToken);
        if (statusError is not null)
        {
            return statusError;
        }

        if (statusReply!.PayloadCase != AgentMessage.PayloadOneofCase.ClusterStatus)
        {
            return UnexpectedPayload(statusReply);
        }

        var liveSwarmId = statusReply.ClusterStatus.SwarmId;
        if (string.IsNullOrWhiteSpace(liveSwarmId))
        {
            return TypedResults.Problem(
                title: "Swarm manager required",
                detail: "Connect to a Swarm manager node to set up ingress.",
                statusCode: StatusCodes.Status409Conflict);
        }

        if (!string.IsNullOrWhiteSpace(swarmId) && !string.Equals(swarmId, liveSwarmId, StringComparison.Ordinal))
        {
            return TypedResults.Problem(
                title: "Swarm mismatch",
                detail: "The connected Swarm ID does not match the requested cluster.",
                statusCode: StatusCodes.Status409Conflict);
        }

        if (!await TryClaimRemoteSwarmAsync(enrollmentStore, localDocker, clusterId, liveSwarmId, cancellationToken))
        {
            return TypedResults.Problem(
                title: "Swarm ownership conflict",
                detail: $"Swarm '{liveSwarmId}' is already managed by another cluster.",
                statusCode: StatusCodes.Status409Conflict);
        }

        var (reply, error) = await DispatchAsync(
            clusterId,
            sessions,
            new ControlMessage { SetupIngress = new SetupIngressRequest { SwarmId = liveSwarmId } },
            TimeSpan.FromSeconds(60),
            cancellationToken);

        if (error is not null)
        {
            return error;
        }

        if (reply!.PayloadCase != AgentMessage.PayloadOneofCase.SetupIngress)
        {
            return UnexpectedPayload(reply);
        }

        return TypedResults.Ok(new RemoteSwarmSetupResponse(
            reply.SetupIngress.SwarmId,
            reply.SetupIngress.Ready,
            string.IsNullOrWhiteSpace(reply.SetupIngress.Error) ? null : reply.SetupIngress.Error));
    }

    private static async Task<IResult> GetRemoteJoinCommands(
        string clusterId,
        string? swarmId,
        HttpContext httpContext,
        AgentSessionRegistry sessions,
        IAgentEnrollmentStore enrollmentStore,
        CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";

        if (!sessions.TryGet(clusterId, out var session) || session is null)
        {
            return TypedResults.Problem(
                title: "Agent not connected",
                detail: $"No active agent session was found for cluster '{clusterId}'.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var (statusReply, statusError) = await DispatchAsync(
            session,
            new ControlMessage { GetClusterStatus = new GetClusterStatusRequest { CheckIngress = false } },
            TimeSpan.FromSeconds(15),
            cancellationToken);
        if (statusError is not null)
        {
            return statusError;
        }

        if (statusReply!.PayloadCase != AgentMessage.PayloadOneofCase.ClusterStatus)
        {
            return UnexpectedPayload(statusReply);
        }

        var liveSwarmId = statusReply.ClusterStatus.SwarmId;
        if (string.IsNullOrWhiteSpace(liveSwarmId))
        {
            return TypedResults.Problem(
                title: "Swarm manager required",
                detail: "Connect to a Swarm manager node to inspect join tokens.",
                statusCode: StatusCodes.Status409Conflict);
        }

        if (!string.IsNullOrWhiteSpace(swarmId) && !string.Equals(swarmId, liveSwarmId, StringComparison.Ordinal))
        {
            return TypedResults.Problem(
                title: "Swarm mismatch",
                detail: "The connected Swarm ID does not match the requested cluster.",
                statusCode: StatusCodes.Status409Conflict);
        }

        if (!await enrollmentStore.OwnsSwarmAsync(clusterId, liveSwarmId, cancellationToken))
        {
            return TypedResults.Problem(
                title: "Swarm not owned",
                detail: "Import this Swarm before requesting join commands.",
                statusCode: StatusCodes.Status409Conflict);
        }

        var (reply, error) = await DispatchAsync(
            session,
            new ControlMessage { GetJoinCommands = new GetJoinCommandsRequest { SwarmId = liveSwarmId } },
            TimeSpan.FromSeconds(15),
            cancellationToken);

        if (error is not null)
        {
            return error;
        }

        if (reply!.PayloadCase != AgentMessage.PayloadOneofCase.JoinCommands)
        {
            return UnexpectedPayload(reply);
        }

        var join = reply.JoinCommands;
        if (!SwarmIngress.ValidToken(join.WorkerToken) ||
            !SwarmIngress.ValidToken(join.ManagerToken) ||
            !IPEndPoint.TryParse(join.AdvertiseAddress, out var endpoint) ||
            endpoint.Port == 0)
        {
            return TypedResults.Problem(
                title: "Invalid Swarm join details",
                detail: "The remote agent returned invalid Swarm join tokens or manager address.",
                statusCode: StatusCodes.Status502BadGateway);
        }

        // Format and quote commands centrally on the control plane; never trust shell strings from an agent.
        var formattedAddress = endpoint.AddressFamily == AddressFamily.InterNetworkV6
            ? $"'{endpoint}'"
            : endpoint.ToString();

        return TypedResults.Ok(new ClusterJoinCommandsResponse(
            $"docker swarm join --token {join.WorkerToken} {formattedAddress}",
            $"docker swarm join --token {join.ManagerToken} {formattedAddress}"));
    }

    private static Task<(AgentMessage? Reply, IResult? Error)> DispatchAsync(
        string clusterId,
        AgentSessionRegistry sessions,
        ControlMessage command,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (!sessions.TryGet(clusterId, out var session) || session is null)
        {
            return Task.FromResult<(AgentMessage?, IResult?)>((null, TypedResults.Problem(
                title: "Agent not connected",
                detail: $"No active agent session was found for cluster '{clusterId}'.",
                statusCode: StatusCodes.Status503ServiceUnavailable)));
        }

        return DispatchAsync(session, command, timeout, cancellationToken);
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

    private enum LocalSwarmProbeResult
    {
        ConfirmedAbsent,
        ConfirmedLocalManager,
        Indeterminate
    }

    private static async Task<bool> TryClaimRemoteSwarmAsync(
        IAgentEnrollmentStore enrollmentStore,
        DockerService localDocker,
        string clusterId,
        string swarmId,
        CancellationToken cancellationToken)
    {
        if (await enrollmentStore.ClaimSwarmAsync(clusterId, swarmId, cancellationToken))
        {
            return true;
        }

        // Replacement-host failover (Topology B): only allow a remote agent to take over a formerly
        // local Swarm when we can definitively confirm the current host's local Docker Engine does
        // NOT manage that Swarm. Fail closed on transient timeouts or probe errors.
        var probe = await ProbeLocalEngineForSwarmAsync(localDocker, swarmId, cancellationToken);
        if (probe != LocalSwarmProbeResult.ConfirmedAbsent)
        {
            return false;
        }

        return await enrollmentStore.ClaimSwarmAsync(clusterId, swarmId, cancellationToken, allowLocalHandover: true);
    }

    private static async Task<LocalSwarmProbeResult> ProbeLocalEngineForSwarmAsync(
        DockerService localDocker,
        string swarmId,
        CancellationToken cancellationToken)
    {
        // A dedicated control plane without a mounted local Docker socket definitely does not manage a local Swarm.
        if (localDocker.SocketPath is { } socketPath && !Path.Exists(socketPath))
        {
            return LocalSwarmProbeResult.ConfirmedAbsent;
        }

        using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probeTimeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var info = await localDocker.GetInfoAsync(probeTimeout.Token);
            var state = info.Swarm?.LocalNodeState;
            if (string.Equals(state, "inactive", StringComparison.OrdinalIgnoreCase))
            {
                return LocalSwarmProbeResult.ConfirmedAbsent;
            }

            if (string.Equals(state, "active", StringComparison.OrdinalIgnoreCase))
            {
                if (info.Swarm?.ControlAvailable != true)
                {
                    return LocalSwarmProbeResult.ConfirmedAbsent;
                }

                var localSwarm = await localDocker.GetSwarmAsync(probeTimeout.Token);
                if (string.IsNullOrWhiteSpace(localSwarm.Id))
                {
                    return LocalSwarmProbeResult.Indeterminate;
                }

                return string.Equals(localSwarm.Id, swarmId, StringComparison.Ordinal)
                    ? LocalSwarmProbeResult.ConfirmedLocalManager
                    : LocalSwarmProbeResult.ConfirmedAbsent;
            }

            // Unknown, missing, pending, locked, or error Swarm states are indeterminate; fail closed.
            return LocalSwarmProbeResult.Indeterminate;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Transient timeout, daemon restart, or I/O failure: fail closed rather than risking split ownership.
            return LocalSwarmProbeResult.Indeterminate;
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
    string CaCertificateBase64);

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
