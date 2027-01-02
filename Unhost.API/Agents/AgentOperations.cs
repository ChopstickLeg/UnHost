using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Unhost.Agent.V1;
using Unhost.API.Endpoints;
using Unhost.Application;
using Unhost.Application.Models.DTO.Request;
using Unhost.Application.Models.DTO.Response;
using Unhost.Docker;

namespace Unhost.API.Agents;

public sealed class AgentOperations(
    IAgentEnrollmentStore enrollmentStore,
    AgentSessionRegistry sessions,
    AgentCertificateAuthority ca,
    AgentPkiCoordinator pkiCoordinator,
    DockerService localDocker,
    IInternalRegistryStore? internalRegistryStore = null,
    InternalRegistryOptions? internalRegistryOptions = null)
{
    public async Task<AgentJoinTokenResponse> CreateTokenAsync(
        CreateAgentTokenRequest? request,
        CancellationToken cancellationToken)
    {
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
                throw new ApplicationProblem(
                    StatusCodes.Status400BadRequest,
                    "Enter an absolute HTTPS origin (host or IP and port) without credentials, path, query, or fragment.");
            }
        }

        var issued = await enrollmentStore.CreateTokenAsync(request?.Label, cancellationToken: cancellationToken);
        var (caFingerprintSha256, caRawData) = ca.ExportActiveCaMaterial();
        var internalRegistryPort = (await (internalRegistryStore?.FindAsync(cancellationToken) ?? Task.FromResult<Unhost.Application.Models.Database.InternalRegistryConfig?>(null)))?.LocalPort
            ?? internalRegistryOptions?.DefaultLocalPort
            ?? Unhost.Registry.InternalRegistryNaming.DefaultLocalPort;
        return new AgentJoinTokenResponse(
            issued.Token,
            issued.ClusterId,
            issued.ExpiresAt,
            caFingerprintSha256,
            Convert.ToBase64String(caRawData),
            internalRegistryPort);
    }

    public async Task<AgentSummaryResponse[]> ListAgentsAsync(CancellationToken cancellationToken)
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

        return results.ToArray();
    }

    public async Task<AgentPkiStatusResponse> GetPkiStatusAsync(CancellationToken cancellationToken) =>
        MapPkiStatus(await pkiCoordinator.GetOverviewAsync(cancellationToken));

    public async Task<AgentPkiStatusResponse> RenewServerCertificateAsync(CancellationToken cancellationToken) =>
        MapPkiStatus(await pkiCoordinator.RenewServerCertificateAsync(force: true, cancellationToken));

    public async Task<AgentPkiStatusResponse> StageNextCaAsync(CancellationToken cancellationToken)
    {
        try
        {
            return MapPkiStatus(await pkiCoordinator.StageNextCaAsync(cancellationToken));
        }
        catch (InvalidOperationException ex)
        {
            throw new ApplicationProblem(StatusCodes.Status409Conflict, ex.Message);
        }
    }

    public async Task<AgentPkiStatusResponse> PromoteNextCaAsync(bool force, CancellationToken cancellationToken)
    {
        try
        {
            return MapPkiStatus(await pkiCoordinator.PromoteNextCaAsync(force, cancellationToken));
        }
        catch (InvalidOperationException ex)
        {
            throw new ApplicationProblem(StatusCodes.Status409Conflict, ex.Message);
        }
    }

    public async Task<AgentPkiStatusResponse> RetirePreviousCaAsync(bool force, CancellationToken cancellationToken)
    {
        try
        {
            return MapPkiStatus(await pkiCoordinator.RetirePreviousCaAsync(force, cancellationToken));
        }
        catch (InvalidOperationException ex)
        {
            throw new ApplicationProblem(StatusCodes.Status409Conflict, ex.Message);
        }
    }

    public async Task<AgentPingResponse> PingAgentAsync(string clusterId, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var reply = await DispatchAsync(
            clusterId,
            new ControlMessage { Ping = new PingRequest { UnixTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } },
            TimeSpan.FromSeconds(10),
            cancellationToken);
        sw.Stop();

        if (reply.PayloadCase != AgentMessage.PayloadOneofCase.Pong)
            throw UnexpectedPayload(reply);

        return new AgentPingResponse(clusterId, sw.ElapsedMilliseconds, reply.Pong.UnixTimeMs);
    }

    public async Task<bool> RevokeAgentAsync(string clusterId, CancellationToken cancellationToken)
    {
        var clusterLock = sessions.GetClusterLock(clusterId);
        await clusterLock.WaitAsync(cancellationToken);
        try
        {
            var revoked = await enrollmentStore.RevokeClusterAsync(clusterId, cancellationToken);
            sessions.Disconnect(clusterId, "Cluster revoked.");
            return revoked;
        }
        finally
        {
            clusterLock.Release();
        }
    }

    public Task<bool> DeleteRevokedAgentAsync(string clusterId, CancellationToken cancellationToken) =>
        enrollmentStore.DeleteRevokedAsync(clusterId, cancellationToken);

    public async Task<LocalClusterResponse> GetRemoteClusterAsync(
        string clusterId,
        CancellationToken cancellationToken,
        bool allowOwnershipClaim = true)
    {
        var reply = await DispatchAsync(
            clusterId,
            new ControlMessage { GetClusterStatus = new GetClusterStatusRequest { CheckIngress = true } },
            TimeSpan.FromSeconds(15),
            cancellationToken);

        if (reply.PayloadCase != AgentMessage.PayloadOneofCase.ClusterStatus)
            throw UnexpectedPayload(reply);

        var status = reply.ClusterStatus;
        var imported = false;
        if (!string.IsNullOrWhiteSpace(status.SwarmId))
        {
            if (allowOwnershipClaim)
            {
                imported = await TryClaimRemoteSwarmAsync(clusterId, status.SwarmId, cancellationToken);
                if (!imported)
                {
                    throw new ApplicationProblem(
                        StatusCodes.Status409Conflict,
                        $"Swarm '{status.SwarmId}' is already managed by another cluster.");
                }
            }
            else
            {
                imported = await enrollmentStore.OwnsSwarmAsync(clusterId, status.SwarmId, cancellationToken);
            }
        }

        var nodes = status.Nodes
            .Select(n => new ClusterNodeResponse(n.Id, n.Hostname, n.Role, n.State, n.Availability))
            .ToArray();

        return new LocalClusterResponse(
            status.State,
            string.IsNullOrWhiteSpace(status.ServerVersion) ? null : status.ServerVersion,
            string.IsNullOrWhiteSpace(status.SwarmId) ? null : status.SwarmId,
            Imported: imported,
            nodes,
            status.HasIngressStatus ? status.IngressReady : null,
            string.IsNullOrWhiteSpace(status.IngressError) ? null : status.IngressError);
    }

    public async Task<RemoteSwarmSetupResponse> InitRemoteSwarmAsync(
        string clusterId,
        InitializeLocalSwarmRequest request,
        CancellationToken cancellationToken)
    {
        var statusReply = await DispatchAsync(
            clusterId,
            new ControlMessage { GetClusterStatus = new GetClusterStatusRequest { CheckIngress = false } },
            TimeSpan.FromSeconds(15),
            cancellationToken);

        if (statusReply.PayloadCase != AgentMessage.PayloadOneofCase.ClusterStatus)
            throw UnexpectedPayload(statusReply);

        var preflight = statusReply.ClusterStatus;
        if (preflight.State == "manager")
        {
            if (string.IsNullOrWhiteSpace(preflight.SwarmId) ||
                !await TryClaimRemoteSwarmAsync(clusterId, preflight.SwarmId, cancellationToken))
            {
                throw new ApplicationProblem(
                    StatusCodes.Status409Conflict,
                    $"Swarm '{preflight.SwarmId}' is already managed by another cluster.");
            }
        }
        else if (preflight.State != "standalone")
        {
            var statusCode = preflight.State is "unavailable" or "disconnected"
                ? StatusCodes.Status503ServiceUnavailable
                : StatusCodes.Status409Conflict;
            throw new ApplicationProblem(
                statusCode,
                $"Remote Docker Engine reported state '{preflight.State}'. Verify Docker is reachable and ready before initializing Swarm.");
        }

        var reply = await DispatchAsync(
            clusterId,
            new ControlMessage { InitSwarm = new InitSwarmRequest { AdvertiseAddress = request.AdvertiseAddress ?? string.Empty } },
            TimeSpan.FromSeconds(60),
            cancellationToken);

        if (reply.PayloadCase != AgentMessage.PayloadOneofCase.InitSwarm)
            throw UnexpectedPayload(reply);

        if (!string.IsNullOrWhiteSpace(reply.InitSwarm.SwarmId) &&
            !await TryClaimRemoteSwarmAsync(clusterId, reply.InitSwarm.SwarmId, cancellationToken))
        {
            throw new ApplicationProblem(
                StatusCodes.Status409Conflict,
                $"Swarm '{reply.InitSwarm.SwarmId}' is already managed by another cluster.");
        }

        return new RemoteSwarmSetupResponse(
            reply.InitSwarm.SwarmId,
            reply.InitSwarm.IngressReady,
            string.IsNullOrWhiteSpace(reply.InitSwarm.IngressError) ? null : reply.InitSwarm.IngressError);
    }

    public async Task<RemoteSwarmSetupResponse> SetupRemoteIngressAsync(
        string clusterId,
        string? swarmId,
        CancellationToken cancellationToken)
    {
        var statusReply = await DispatchAsync(
            clusterId,
            new ControlMessage { GetClusterStatus = new GetClusterStatusRequest { CheckIngress = false } },
            TimeSpan.FromSeconds(15),
            cancellationToken);

        if (statusReply.PayloadCase != AgentMessage.PayloadOneofCase.ClusterStatus)
            throw UnexpectedPayload(statusReply);

        var liveSwarmId = statusReply.ClusterStatus.SwarmId;
        if (string.IsNullOrWhiteSpace(liveSwarmId))
            throw new ApplicationProblem(StatusCodes.Status409Conflict, "Connect to a Swarm manager node to set up ingress.");

        if (!string.IsNullOrWhiteSpace(swarmId) && !string.Equals(swarmId, liveSwarmId, StringComparison.Ordinal))
            throw new ApplicationProblem(StatusCodes.Status409Conflict, "The connected Swarm ID does not match the requested cluster.");

        if (!await TryClaimRemoteSwarmAsync(clusterId, liveSwarmId, cancellationToken))
        {
            throw new ApplicationProblem(
                StatusCodes.Status409Conflict,
                $"Swarm '{liveSwarmId}' is already managed by another cluster.");
        }

        var reply = await DispatchAsync(
            clusterId,
            new ControlMessage { SetupIngress = new SetupIngressRequest { SwarmId = liveSwarmId } },
            TimeSpan.FromSeconds(60),
            cancellationToken);

        if (reply.PayloadCase != AgentMessage.PayloadOneofCase.SetupIngress)
            throw UnexpectedPayload(reply);

        return new RemoteSwarmSetupResponse(
            reply.SetupIngress.SwarmId,
            reply.SetupIngress.Ready,
            string.IsNullOrWhiteSpace(reply.SetupIngress.Error) ? null : reply.SetupIngress.Error);
    }

    public async Task<ClusterJoinCommandsResponse> GetRemoteJoinCommandsAsync(
        string clusterId,
        string? swarmId,
        CancellationToken cancellationToken)
    {
        if (!sessions.TryGet(clusterId, out var session) || session is null)
            throw new ApplicationProblem(StatusCodes.Status503ServiceUnavailable, $"No active agent session was found for cluster '{clusterId}'.");

        var statusReply = await DispatchAsync(
            session,
            new ControlMessage { GetClusterStatus = new GetClusterStatusRequest { CheckIngress = false } },
            TimeSpan.FromSeconds(15),
            cancellationToken);

        if (statusReply.PayloadCase != AgentMessage.PayloadOneofCase.ClusterStatus)
            throw UnexpectedPayload(statusReply);

        var liveSwarmId = statusReply.ClusterStatus.SwarmId;
        if (string.IsNullOrWhiteSpace(liveSwarmId))
            throw new ApplicationProblem(StatusCodes.Status409Conflict, "Connect to a Swarm manager node to inspect join tokens.");

        if (!string.IsNullOrWhiteSpace(swarmId) && !string.Equals(swarmId, liveSwarmId, StringComparison.Ordinal))
            throw new ApplicationProblem(StatusCodes.Status409Conflict, "The connected Swarm ID does not match the requested cluster.");

        if (!await enrollmentStore.OwnsSwarmAsync(clusterId, liveSwarmId, cancellationToken))
            throw new ApplicationProblem(StatusCodes.Status409Conflict, "Import this Swarm before requesting join commands.");

        var reply = await DispatchAsync(
            session,
            new ControlMessage { GetJoinCommands = new GetJoinCommandsRequest { SwarmId = liveSwarmId } },
            TimeSpan.FromSeconds(15),
            cancellationToken);

        if (reply.PayloadCase != AgentMessage.PayloadOneofCase.JoinCommands)
            throw UnexpectedPayload(reply);

        var join = reply.JoinCommands;
        if (!SwarmIngress.ValidToken(join.WorkerToken) ||
            !SwarmIngress.ValidToken(join.ManagerToken) ||
            !IPEndPoint.TryParse(join.AdvertiseAddress, out var endpoint) ||
            endpoint.Port == 0)
        {
            throw new ApplicationProblem(
                StatusCodes.Status502BadGateway,
                "The remote agent returned invalid Swarm join tokens or manager address.");
        }

        var formattedAddress = endpoint.AddressFamily == AddressFamily.InterNetworkV6
            ? $"'{endpoint}'"
            : endpoint.ToString();

        return new ClusterJoinCommandsResponse(
            $"docker swarm join --token {join.WorkerToken} {formattedAddress}",
            $"docker swarm join --token {join.ManagerToken} {formattedAddress}");
    }

    public static async Task<IngressProbeResult> ProbeRemoteIngressAsync(
        AgentSession session,
        string swarmId,
        string hostname,
        CancellationToken cancellationToken)
    {
        var reply = await session.SendCommandAsync(
            new ControlMessage
            {
                ProbeIngressRoute = new ProbeIngressRouteRequest
                {
                    SwarmId = swarmId,
                    Hostname = hostname
                }
            },
            TimeSpan.FromSeconds(15),
            cancellationToken);

        if (reply.PayloadCase == AgentMessage.PayloadOneofCase.Error)
        {
            var status = reply.Error.StatusCode is >= 400 and <= 599 ? reply.Error.StatusCode : 502;
            throw new ApplicationProblem(status, reply.Error.Message);
        }

        if (reply.PayloadCase != AgentMessage.PayloadOneofCase.ProbeIngressRoute)
        {
            throw new ApplicationProblem(502, $"Agent returned unexpected ingress probe payload '{reply.PayloadCase}'.");
        }

        var probe = reply.ProbeIngressRoute;
        return new IngressProbeResult(
            probe.DnsAddresses.ToArray(),
            string.IsNullOrWhiteSpace(probe.DnsError) ? null : probe.DnsError,
            string.IsNullOrWhiteSpace(probe.PortError) ? null : probe.PortError,
            string.IsNullOrWhiteSpace(probe.CertificateError) ? null : probe.CertificateError,
            probe.HttpStatus > 0 ? probe.HttpStatus : null);
    }

    private Task<AgentMessage> DispatchAsync(
        string clusterId,
        ControlMessage command,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (!sessions.TryGet(clusterId, out var session) || session is null)
            throw new ApplicationProblem(StatusCodes.Status503ServiceUnavailable, $"No active agent session was found for cluster '{clusterId}'.");

        return DispatchAsync(session, command, timeout, cancellationToken);
    }

    private static async Task<AgentMessage> DispatchAsync(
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
                throw new ApplicationProblem(status, reply.Error.Message);
            }

            return reply;
        }
        catch (TimeoutException ex)
        {
            throw new ApplicationProblem(StatusCodes.Status504GatewayTimeout, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            throw new ApplicationProblem(StatusCodes.Status503ServiceUnavailable, ex.Message);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ApplicationProblem(StatusCodes.Status504GatewayTimeout, ex.Message);
        }
    }

    private enum LocalSwarmProbeResult
    {
        ConfirmedAbsent,
        ConfirmedLocalManager,
        Indeterminate
    }

    private async Task<bool> TryClaimRemoteSwarmAsync(
        string clusterId,
        string swarmId,
        CancellationToken cancellationToken)
    {
        if (await enrollmentStore.ClaimSwarmAsync(clusterId, swarmId, cancellationToken))
            return true;

        var probe = await ProbeLocalEngineForSwarmAsync(swarmId, cancellationToken);
        if (probe != LocalSwarmProbeResult.ConfirmedAbsent)
            return false;

        return await enrollmentStore.ClaimSwarmAsync(clusterId, swarmId, cancellationToken, allowLocalHandover: true);
    }

    private async Task<LocalSwarmProbeResult> ProbeLocalEngineForSwarmAsync(
        string swarmId,
        CancellationToken cancellationToken)
    {
        if (localDocker.SocketPath is { } socketPath && !Path.Exists(socketPath))
            return LocalSwarmProbeResult.ConfirmedAbsent;

        using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probeTimeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var info = await localDocker.GetInfoAsync(probeTimeout.Token);
            var state = info.Swarm?.LocalNodeState;
            if (string.Equals(state, "inactive", StringComparison.OrdinalIgnoreCase))
                return LocalSwarmProbeResult.ConfirmedAbsent;

            if (string.Equals(state, "active", StringComparison.OrdinalIgnoreCase))
            {
                if (info.Swarm?.ControlAvailable != true)
                    return LocalSwarmProbeResult.ConfirmedAbsent;

                var localSwarm = await localDocker.GetSwarmAsync(probeTimeout.Token);
                if (string.IsNullOrWhiteSpace(localSwarm.Id))
                    return LocalSwarmProbeResult.Indeterminate;

                return string.Equals(localSwarm.Id, swarmId, StringComparison.Ordinal)
                    ? LocalSwarmProbeResult.ConfirmedLocalManager
                    : LocalSwarmProbeResult.ConfirmedAbsent;
            }

            return LocalSwarmProbeResult.Indeterminate;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return LocalSwarmProbeResult.Indeterminate;
        }
    }

    private static ApplicationProblem UnexpectedPayload(AgentMessage reply) =>
        new(StatusCodes.Status502BadGateway, $"Unexpected payload '{reply.PayloadCase}'.");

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
}
