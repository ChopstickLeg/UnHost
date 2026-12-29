using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Google.Protobuf;
using Unhost.Agent.V1;
using Unhost.Caddy;
using Unhost.Docker;
using Unhost.Docker.Models;

namespace Unhost.Agent;

public sealed class AgentCommandHandler(
    DockerService docker,
    CaddyService caddy,
    string caddyAdminDirectory = CaddyService.AdminDirectory,
    string caddyAdminSocket = CaddyService.AdminSocket)
{
    public const int MaxProxyResponseBytes = 15 * 1024 * 1024;

    private static readonly string[] AllowedDockerPrefixes =
    [
        "/version",
        "/info",
        "/swarm",
        "/nodes",
        "/services",
        "/secrets",
        "/tasks",
        "/networks",
        "/volumes",
        "/distribution"
    ];

    private static readonly string[] AllowedCaddyPrefixes =
    [
        "/config",
        "/id"
    ];

    private readonly SwarmIngress _ingress = new(docker, caddyAdminDirectory, caddyAdminSocket, caddy.GetConfigAsync);
    private readonly SemaphoreSlim _initGate = new(1, 1);

    internal DockerService Docker => docker;

    public async Task<AgentMessage> HandleAsync(ControlMessage command, CancellationToken ct)
    {
        try
        {
            return command.PayloadCase switch
            {
                ControlMessage.PayloadOneofCase.HttpProxy =>
                    await HandleHttpProxyAsync(command.RequestId, command.HttpProxy, ct),
                ControlMessage.PayloadOneofCase.Ping => new AgentMessage
                {
                    RequestId = command.RequestId,
                    Pong = new PongResponse { UnixTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }
                },
                ControlMessage.PayloadOneofCase.GetClusterStatus =>
                    await HandleGetClusterStatusAsync(command.RequestId, command.GetClusterStatus, ct),
                ControlMessage.PayloadOneofCase.InitSwarm =>
                    await HandleInitSwarmAsync(command.RequestId, command.InitSwarm, ct),
                ControlMessage.PayloadOneofCase.SetupIngress =>
                    await HandleSetupIngressAsync(command.RequestId, command.SetupIngress, ct),
                ControlMessage.PayloadOneofCase.GetJoinCommands =>
                    await HandleGetJoinCommandsAsync(command.RequestId, command.GetJoinCommands, ct),
                ControlMessage.PayloadOneofCase.ProbeIngressRoute =>
                    await HandleProbeIngressRouteAsync(command.RequestId, command.ProbeIngressRoute, ct),
                _ => Error(command.RequestId, "unimplemented", $"Unsupported command payload '{command.PayloadCase}'.", 501)
            };
        }
        catch (DockerOperationException ex)
        {
            return Error(command.RequestId, "docker_operation", ex.Message, ex.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            var status = ex.StatusCode is { } code ? (int)code : 502;
            return Error(command.RequestId, "upstream_http", ex.Message, status);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Error(command.RequestId, "timeout", "The upstream Docker or Caddy request timed out.", 504);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Error(command.RequestId, "internal", ex.Message, 500);
        }
    }

    private async Task<AgentMessage> HandleGetClusterStatusAsync(
        string requestId,
        GetClusterStatusRequest request,
        CancellationToken ct)
    {
        DockerInfoResponse? info;
        using (var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            probeTimeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                info = await docker.GetInfoAsync(probeTimeout.Token);
            }
            catch (NotSupportedException)
            {
                return new AgentMessage
                {
                    RequestId = requestId,
                    ClusterStatus = new GetClusterStatusResponse { State = "incompatible" }
                };
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                info = null;
            }
        }

        var state = SwarmIngress.EngineState(info);
        var response = new GetClusterStatusResponse
        {
            State = state,
            ServerVersion = info?.ServerVersion ?? string.Empty
        };

        if (state != "manager")
        {
            return new AgentMessage { RequestId = requestId, ClusterStatus = response };
        }

        var swarm = await docker.GetSwarmAsync(ct);
        response.SwarmId = swarm.Id;

        var nodes = await docker.ListNodesAsync(ct);
        foreach (var node in nodes
            .OrderBy(n => string.IsNullOrWhiteSpace(n.Description?.Hostname) ? n.Id : n.Description.Hostname, StringComparer.OrdinalIgnoreCase)
            .ThenBy(n => n.Id, StringComparer.Ordinal))
        {
            response.Nodes.Add(new ClusterNodeInfo
            {
                Id = node.Id,
                Hostname = string.IsNullOrWhiteSpace(node.Description?.Hostname) ? node.Id : node.Description.Hostname,
                Role = node.Spec.Role,
                State = node.Status.State,
                Availability = node.Spec.Availability
            });
        }

        if (request.CheckIngress)
        {
            var (ready, ingressError) = await _ingress.CheckIngressStatusAsync(swarm.Id, ct);
            response.HasIngressStatus = true;
            response.IngressReady = ready;
            response.IngressError = ingressError ?? string.Empty;
        }

        return new AgentMessage { RequestId = requestId, ClusterStatus = response };
    }

    private async Task<AgentMessage> HandleInitSwarmAsync(
        string requestId,
        InitSwarmRequest request,
        CancellationToken ct)
    {
        var address = request.AdvertiseAddress?.Trim();
        if (string.IsNullOrEmpty(address) || address.Length > 255 || address.Any(char.IsWhiteSpace))
        {
            return Error(requestId, "invalid_argument", "Enter the host IP address or network interface other nodes can reach.", 400);
        }

        await _initGate.WaitAsync(ct);
        try
        {
            var info = await docker.GetInfoAsync(ct);
            var state = SwarmIngress.EngineState(info);
            if (state == "standalone")
            {
                try
                {
                    await docker.InitializeSwarmAsync(new DockerSwarmInitRequest(address), ct);
                }
                catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.BadRequest
                    or HttpStatusCode.InternalServerError or HttpStatusCode.ServiceUnavailable)
                {
                    var currentState = SwarmIngress.EngineState(await docker.GetInfoAsync(ct));
                    if (currentState == "standalone")
                    {
                        if (error.StatusCode == HttpStatusCode.ServiceUnavailable) throw;
                        return Error(requestId, "init_failed", "Docker could not initialize Swarm. Verify the advertised address and try again.", 422);
                    }

                    if (currentState != "manager")
                    {
                        return Error(requestId, "non_manager", "Connect to a Swarm manager node to manage this cluster.", 409);
                    }
                }

                info = await docker.GetInfoAsync(ct);
            }

            if (SwarmIngress.EngineState(info) != "manager" || string.IsNullOrWhiteSpace(info.Swarm?.NodeId))
            {
                return Error(requestId, "non_manager", "Connect to a Swarm manager node to manage this cluster.", 409);
            }

            var managerError = await VerifyManagerSchedulableAsync(info.Swarm.NodeId, ct);
            if (managerError is not null)
            {
                return Error(requestId, "manager_unavailable", managerError, 409);
            }

            var swarm = await docker.GetSwarmAsync(ct);
            await _ingress.SetupCaddy(swarm.Id, info.Swarm.NodeId, ct);
            var (ready, ingressError) = await _ingress.CheckIngressStatusAsync(swarm.Id, ct);

            return new AgentMessage
            {
                RequestId = requestId,
                InitSwarm = new InitSwarmResponse
                {
                    SwarmId = swarm.Id,
                    IngressReady = ready,
                    IngressError = ingressError ?? string.Empty
                }
            };
        }
        finally
        {
            _initGate.Release();
        }
    }

    private async Task<AgentMessage> HandleSetupIngressAsync(
        string requestId,
        SetupIngressRequest request,
        CancellationToken ct)
    {
        await _initGate.WaitAsync(ct);
        try
        {
            var info = await docker.GetInfoAsync(ct);
            if (SwarmIngress.EngineState(info) != "manager" || string.IsNullOrWhiteSpace(info.Swarm?.NodeId))
            {
                return Error(requestId, "non_manager", "Connect to a Swarm manager node to set up ingress.", 409);
            }

            var swarm = await docker.GetSwarmAsync(ct);
            if (!string.IsNullOrWhiteSpace(request.SwarmId) && request.SwarmId != swarm.Id)
            {
                return Error(requestId, "swarm_mismatch", "The connected Swarm ID does not match the requested cluster.", 409);
            }

            var managerError = await VerifyManagerSchedulableAsync(info.Swarm.NodeId, ct);
            if (managerError is not null)
            {
                return Error(requestId, "manager_unavailable", managerError, 409);
            }

            await _ingress.SetupCaddy(swarm.Id, info.Swarm.NodeId, ct);
            var (ready, ingressError) = await _ingress.CheckIngressStatusAsync(swarm.Id, ct);

            return new AgentMessage
            {
                RequestId = requestId,
                SetupIngress = new SetupIngressResponse
                {
                    SwarmId = swarm.Id,
                    Ready = ready,
                    Error = ingressError ?? string.Empty
                }
            };
        }
        finally
        {
            _initGate.Release();
        }
    }

    private async Task<string?> VerifyManagerSchedulableAsync(string nodeId, CancellationToken ct)
    {
        var nodes = await docker.ListNodesAsync(ct);
        var manager = nodes.FirstOrDefault(n => n.Id == nodeId);
        if (manager is null)
        {
            return "Docker did not report the connected Swarm manager node.";
        }

        if (!string.Equals(manager.Status.State, "ready", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(manager.Spec.Availability, "active", StringComparison.OrdinalIgnoreCase))
        {
            return $"Swarm manager '{manager.Description?.Hostname ?? nodeId}' must be ready and active to host UnHost ingress.";
        }

        return null;
    }

    private async Task<AgentMessage> HandleGetJoinCommandsAsync(string requestId, GetJoinCommandsRequest request, CancellationToken ct)
    {
        var info = await docker.GetInfoAsync(ct);
        if (SwarmIngress.EngineState(info) != "manager")
        {
            return Error(requestId, "non_manager", "Connect to a Swarm manager node to inspect join tokens.", 409);
        }

        var swarm = await docker.GetSwarmAsync(ct);
        if (!string.IsNullOrWhiteSpace(request.SwarmId) && !string.Equals(swarm.Id, request.SwarmId, StringComparison.Ordinal))
        {
            return Error(requestId, "swarm_mismatch", "The connected Swarm ID does not match the requested cluster.", 409);
        }
        var nodes = await docker.ListNodesAsync(ct);
        var managerAddr = nodes.FirstOrDefault(n => n.Id == info.Swarm?.NodeId)?.ManagerStatus?.Addr
            ?? nodes.FirstOrDefault(n => !string.IsNullOrWhiteSpace(n.ManagerStatus?.Addr))?.ManagerStatus?.Addr;

        if (string.IsNullOrWhiteSpace(managerAddr) ||
            !IPEndPoint.TryParse(managerAddr, out var endpoint) ||
            !SwarmIngress.ValidToken(swarm.JoinTokens?.Manager) ||
            !SwarmIngress.ValidToken(swarm.JoinTokens?.Worker))
        {
            return Error(requestId, "unavailable", "Docker did not return valid Swarm join tokens or a manager address.", 502);
        }

        return new AgentMessage
        {
            RequestId = requestId,
            JoinCommands = new GetJoinCommandsResponse
            {
                AdvertiseAddress = endpoint.ToString(),
                ManagerToken = swarm.JoinTokens!.Manager!,
                WorkerToken = swarm.JoinTokens.Worker!
            }
        };
    }

    private async Task<AgentMessage> HandleProbeIngressRouteAsync(
        string requestId,
        ProbeIngressRouteRequest request,
        CancellationToken ct)
    {
        var hostname = ManagedRoute.NormalizeHostname(request.Hostname);
        if (hostname is null)
        {
            return Error(requestId, "invalid_argument", "Provide a valid DNS hostname to probe.", 400);
        }

        var (addresses, dnsError) = await IngressDiagnostics.LookupAsync(hostname, ct);
        var response = new ProbeIngressRouteResponse
        {
            DnsError = dnsError ?? string.Empty
        };
        response.DnsAddresses.AddRange(addresses);

        var info = await docker.GetInfoAsync(ct);
        var managerAddress = (await docker.ListNodesAsync(ct))
            .FirstOrDefault(node => node.Id == info.Swarm?.NodeId)?.ManagerStatus?.Addr;
        if (managerAddress is null || !IPEndPoint.TryParse(managerAddress, out var manager))
        {
            response.PortError = "Docker did not report an ingress manager address.";
            return new AgentMessage { RequestId = requestId, ProbeIngressRoute = response };
        }

        var probe = await IngressDiagnostics.ProbeAsync(hostname, manager.Address, ct);
        var issuanceError = probe.HttpStatus is null
            ? await FindIssuanceErrorAsync(request.SwarmId, hostname, ct)
            : null;

        response.PortError = probe.PortError ?? string.Empty;
        response.CertificateError = issuanceError ?? probe.CertificateError ?? string.Empty;
        response.HttpStatus = probe.HttpStatus ?? 0;

        return new AgentMessage { RequestId = requestId, ProbeIngressRoute = response };
    }

    private async Task<string?> FindIssuanceErrorAsync(string swarmId, string hostname, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var ingress = await docker.InspectServiceAsync(SwarmIngress.IngressName, timeout.Token);
            if (ingress.Spec.Labels?.GetValueOrDefault(SwarmIngress.IngressOwnership) != swarmId)
            {
                return null;
            }

            using var logs = await docker.OpenServiceLogsAsync(ingress.Id, 50, timeout.Token, follow: false);
            if (!logs.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await logs.Content.ReadAsStreamAsync(timeout.Token);
            var multiplexed = !string.Equals(
                logs.Content.Headers.ContentType?.MediaType,
                "application/vnd.docker.raw-stream",
                StringComparison.OrdinalIgnoreCase);
            var builder = new StringBuilder();
            await foreach (var entry in DockerLogReader.ReadAsync(stream, multiplexed, timeout.Token))
            {
                if (builder.Length + entry.Text.Length > 128 * 1024)
                {
                    return null;
                }
                builder.Append(entry.Text);
            }

            return IngressDiagnostics.FindIssuanceError(builder.ToString(), hostname);
        }
        catch
        {
            return null;
        }
    }

    private async Task<AgentMessage> HandleHttpProxyAsync(
        string requestId,
        HttpProxyRequest request,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Method) || string.IsNullOrWhiteSpace(request.PathAndQuery))
        {
            return Error(requestId, "invalid_argument", "HTTP proxy request requires method and path.", 400);
        }

        var path = request.PathAndQuery;
        if (!IsSafeProxyPath(request.Target, path))
        {
            return Error(requestId, "forbidden_path", $"Proxy path '{path}' is not permitted for target '{request.Target}'.", 400);
        }

        using var message = new HttpRequestMessage(new HttpMethod(request.Method), path);

        if (request.Body.Length > 0 || !string.IsNullOrWhiteSpace(request.ContentType))
        {
            message.Content = new ByteArrayContent(request.Body.ToByteArray());
            if (!string.IsNullOrWhiteSpace(request.ContentType) &&
                MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType))
            {
                message.Content.Headers.ContentType = mediaType;
            }
        }

        foreach (var header in request.Headers)
        {
            if (!message.Headers.TryAddWithoutValidation(header.Key, header.Value))
            {
                message.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        var useExtendedTimeout = request.Target == "docker" &&
            (path.Contains("/distribution/", StringComparison.OrdinalIgnoreCase) ||
             path.Contains("/services/create", StringComparison.OrdinalIgnoreCase) ||
             path.Contains("/update", StringComparison.OrdinalIgnoreCase));
        using var proxyTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        proxyTimeout.CancelAfter(useExtendedTimeout ? TimeSpan.FromSeconds(60) : TimeSpan.FromSeconds(15));

        using var response = request.Target switch
        {
            "docker" => await docker.SendRawAsync(message, proxyTimeout.Token),
            "caddy" => await caddy.SendRawAsync(message, proxyTimeout.Token),
            _ => throw new ArgumentException($"Unsupported HTTP proxy target '{request.Target}'.")
        };

        var (body, exceeded) = await ReadBoundedBytesAsync(response.Content, MaxProxyResponseBytes, proxyTimeout.Token);
        if (exceeded)
        {
            return Error(requestId, "payload_too_large", $"Proxied {request.Target} response exceeded the {MaxProxyResponseBytes / (1024 * 1024)} MiB limit.", 413);
        }

        var proxied = new HttpProxyResponse
        {
            StatusCode = (int)response.StatusCode,
            Body = UnsafeByteOperations.UnsafeWrap(body),
            ContentType = response.Content.Headers.ContentType?.ToString() ?? string.Empty
        };

        foreach (var header in response.Headers)
        {
            proxied.Headers[header.Key] = string.Join(", ", header.Value);
        }

        foreach (var header in response.Content.Headers)
        {
            if (!header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) &&
                !header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                proxied.Headers[header.Key] = string.Join(", ", header.Value);
            }
        }

        return new AgentMessage { RequestId = requestId, HttpProxy = proxied };
    }

    private static bool IsSafeProxyPath(string target, string path)
    {
        if (string.IsNullOrWhiteSpace(path) ||
            !path.StartsWith('/') ||
            path.StartsWith("//", StringComparison.Ordinal) ||
            path.Contains("..", StringComparison.Ordinal) ||
            path.Contains("%2e", StringComparison.OrdinalIgnoreCase) ||
            path.IndexOfAny(['\\', '\r', '\n', '#']) >= 0)
        {
            return false;
        }

        var queryIndex = path.IndexOf('?');
        var routePath = queryIndex >= 0 ? path[..queryIndex] : path;

        if (target == "docker" && routePath.StartsWith("/v1.", StringComparison.Ordinal))
        {
            var nextSlash = routePath.IndexOf('/', 4);
            if (nextSlash <= 4)
            {
                return false;
            }

            for (var i = 4; i < nextSlash; i++)
            {
                if (!char.IsAsciiDigit(routePath[i]))
                {
                    return false;
                }
            }

            routePath = routePath[nextSlash..];
        }

        var prefixes = target switch
        {
            "docker" => AllowedDockerPrefixes,
            "caddy" => AllowedCaddyPrefixes,
            _ => null
        };

        return prefixes is not null &&
            prefixes.Any(prefix =>
                routePath.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                (routePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                 routePath.Length > prefix.Length &&
                 routePath[prefix.Length] == '/'));
    }

    private static async Task<(ReadOnlyMemory<byte> Bytes, bool Exceeded)> ReadBoundedBytesAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken ct)
    {
        if (content.Headers.ContentLength is { } contentLength && contentLength > maxBytes)
        {
            return (ReadOnlyMemory<byte>.Empty, true);
        }

        await using var stream = await content.ReadAsStreamAsync(ct);
        var initialCapacity = content.Headers.ContentLength is > 0 and <= 256 * 1024
            ? (int)content.Headers.ContentLength.Value
            : 4096;
        using var memory = new MemoryStream(initialCapacity);
        var buffer = new byte[8192];
        var total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0)
            {
                return memory.TryGetBuffer(out var segment)
                    ? (segment.AsMemory(), false)
                    : (memory.ToArray(), false);
            }

            total += read;
            if (total > maxBytes)
            {
                return (ReadOnlyMemory<byte>.Empty, true);
            }

            memory.Write(buffer, 0, read);
        }
    }

    private static AgentMessage Error(string requestId, string code, string message, int statusCode) =>
        new()
        {
            RequestId = requestId,
            Error = new ErrorResponse
            {
                Code = code,
                Message = message,
                StatusCode = statusCode
            }
        };
}
