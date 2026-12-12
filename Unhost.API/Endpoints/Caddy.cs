using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Unhost.Application.Models.DTO.Request;
using Unhost.Infrastructure.Caddy;
using Unhost.Infrastructure.Caddy.Models;
using Unhost.Infrastructure.Docker;

namespace Unhost.API.Endpoints;

public static class Caddy
{
    public static void MapCaddyEndpoints(this RouteGroupBuilder group)
    {
        var routes = group.MapGroup("/caddy").RequireAuthorization()
            .AddEndpointFilter(async (context, next) =>
            {
                try
                {
                    return await next(context);
                }
                catch (ApplicationProblem error)
                {
                    return Results.Problem(error.Message, statusCode: error.StatusCode);
                }
                catch (HttpRequestException error)
                {
                    var status = error.StatusCode switch
                    {
                        HttpStatusCode.NotFound => 404,
                        HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed => 409,
                        _ => 502
                    };
                    return Results.Problem(error.Message, statusCode: status);
                }
                catch (JsonException)
                {
                    return Results.Problem("Docker or Caddy returned invalid ingress information.", statusCode: 502);
                }
                catch (OperationCanceledException) when (!context.HttpContext.RequestAborted.IsCancellationRequested)
                {
                    return Results.Problem("The ingress request timed out.", statusCode: 504);
                }
            });

        routes.MapPost("", SetConfigForService);
        routes.MapGet("/{name}", GetStatus);
        routes.MapDelete("/{name}", RemoveRoute);
    }

    internal static string RouteId(string serviceId) => $"unhost-route-{serviceId}";

    private static async Task<IResult> SetConfigForService([FromBody] AddRouteRequest request,
        string? swarmId, SwarmApplications applications, ApplicationMutationGate gate,
        CaddyService caddy, DockerService docker, CancellationToken cancellation)
    {
        var hostname = NormalizeHostname(request.Hostname);
        if (string.IsNullOrWhiteSpace(request.Name) || hostname is null || request.Port is < 1 or > 65535)
            return Results.Problem("Enter an application name, a DNS hostname, and an internal port from 1 to 65535.", statusCode: 400);

        await gate.Semaphore.WaitAsync(cancellation);
        try
        {
            var swarm = await applications.CheckClusterAsync(swarmId, cancellation);
            var service = await applications.GetIngressApplicationAsync(swarm, request.Name, cancellation, request.ServiceId);
            var network = await docker.FindIngressNetworkAsync(swarm, cancellation)
                ?? throw new ApplicationProblem(409, "Register this Swarm again to set up the ingress network.");
            var id = RouteId(service.Id);
            var upstream = FormattableString.Invariant($"{id}:{request.Port}");
            var route = new CaddyRoute(id, [new([hostname])], [CaddyHandler.ReverseProxy([new(upstream)])]);
            var alreadyPublished = await applications.IsRoutePublishedAsync(swarm, service.Spec.Name!, cancellation);
            await caddy.EnsureServerAsync(CaddyService.IngressServer, [":443"], cancellation);
            await caddy.CheckRouteConflictAsync(CaddyService.IngressServer, route, cancellation, allowExisting: alreadyPublished);

            var preExistingNetwork = SwarmApplications.HasNetworkAttachment(service, network);
            var wasPublished = await applications.MarkRoutePublishedAsync(
                swarm, service.Spec.Name!, attachmentOwned: !preExistingNetwork, cancellation);
            SwarmApplications.IngressAttachmentRollback rollback = default;
            var caddyWriteAttempted = false;
            try
            {
                rollback = await applications.AttachIngressAsync(service, network, cancellation);
                caddyWriteAttempted = true;
                await caddy.UpsertRouteAsync(CaddyService.IngressServer, route, cancellation, allowExisting: alreadyPublished);
            }
            catch (Exception error)
            {
                var definitelyNotCommitted = !caddyWriteAttempted ||
                    (error is HttpRequestException { StatusCode: { } status } && (int)status is >= 400 and < 500);
                if (!definitelyNotCommitted)
                {
                    using var verifyTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    try
                    {
                        _ = await caddy.GetRouteAsync(id, verifyTimeout.Token);
                    }
                    catch (HttpRequestException verifyError) when (verifyError.StatusCode == HttpStatusCode.NotFound)
                    {
                        definitelyNotCommitted = true;
                    }
                    catch
                    {
                        // Ambiguous outcome: keep the attachment and persisted marker rather than orphaning or breaking an active route.
                    }
                }

                if (definitelyNotCommitted)
                {
                    if (!wasPublished)
                    {
                        try { await applications.ClearRoutePublishedAsync(swarm, service.Spec.Name!, CancellationToken.None); }
                        catch { /* Best-effort cleanup. */ }
                    }
                    if (rollback.Changed)
                    {
                        try { await applications.RemoveIngressAliasAsync(service.Id, network, rollback.CreatedNewAttachment, CancellationToken.None); }
                        catch { /* Best-effort rollback of newly added ingress attachment. */ }
                    }
                }
                throw;
            }
            return TypedResults.NoContent();
        }
        finally
        {
            gate.Semaphore.Release();
        }
    }

    private static async Task<IResult> GetStatus(string name, string? swarmId, SwarmApplications applications,
        CaddyService caddy, DockerService docker, CancellationToken cancellation)
    {
        var swarm = await applications.CheckClusterAsync(swarmId, cancellation);
        var service = await applications.GetIngressApplicationAsync(swarm, name, cancellation);
        if (!await applications.IsRoutePublishedAsync(swarm, service.Spec.Name!, cancellation))
            return TypedResults.Ok(new IngressStatusResponse(false, null, null, [], null, null, null, null));

        CaddyRoute route;
        try
        {
            route = await caddy.GetRouteAsync(RouteId(service.Id), cancellation);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            return TypedResults.Ok(new IngressStatusResponse(false, null, null, [], null, null, null, null));
        }

        var hostname = NormalizeHostname(route.Match?.FirstOrDefault()?.Host?.FirstOrDefault());
        var upstream = route.Handle?.FirstOrDefault()?.Upstreams?.FirstOrDefault()?.Dial;
        if (hostname is null || upstream is null ||
            !int.TryParse(upstream.AsSpan(upstream.LastIndexOf(':') + 1), CultureInfo.InvariantCulture, out var port))
            throw new JsonException("Caddy returned an invalid managed route.");
        using var dnsTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        dnsTimeout.CancelAfter(TimeSpan.FromSeconds(3));
        string[] addresses = [];
        string? dnsError = null;
        try
        {
            addresses = (await Dns.GetHostAddressesAsync(hostname + ".", dnsTimeout.Token))
                .Select(address => address.ToString()).ToArray();
            if (addresses.Length == 0)
                dnsError = "The hostname has no A or AAAA records.";
        }
        catch (SocketException error)
        {
            dnsError = error.Message;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            dnsError = "The DNS lookup timed out.";
        }

        var nodeId = (await docker.GetInfoAsync(cancellation)).Swarm?.NodeId;
        var managerAddress = (await docker.ListNodesAsync(cancellation))
            .FirstOrDefault(node => node.Id == nodeId)?.ManagerStatus?.Addr;
        if (managerAddress is null || !IPEndPoint.TryParse(managerAddress, out var manager))
            return TypedResults.Ok(new IngressStatusResponse(true, hostname, port, addresses, dnsError,
                "Docker did not report an ingress manager address.", null, null));

        var probe = await ProbeAsync(hostname, manager.Address, cancellation);
        var issuanceError = probe.HttpStatus is null ? await FindIssuanceErrorAsync(docker, swarm, hostname, cancellation) : null;
        return TypedResults.Ok(new IngressStatusResponse(true, hostname, port, addresses, dnsError,
            probe.PortError, issuanceError ?? probe.CertificateError, probe.HttpStatus));
    }

    private static async Task<string?> FindIssuanceErrorAsync(DockerService docker, string swarm, string hostname,
        CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var service = await docker.InspectServiceAsync(Docker.IngressName, timeout.Token);
            if (service.Spec.Labels?.GetValueOrDefault(Docker.IngressOwnership) != swarm)
                return null;

            using var response = await docker.OpenServiceLogsAsync(service.Id, 50, timeout.Token, follow: false);
            if (!response.IsSuccessStatusCode)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var logs = new StringBuilder();
            await foreach (var entry in DockerLogReader.ReadAsync(stream, service.Spec.TaskTemplate?.ContainerSpec?.TTY != true, timeout.Token))
            {
                if (logs.Length + entry.Text.Length > 128 * 1024)
                    return null;
                logs.Append(entry.Text);
            }

            foreach (var line in logs.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Reverse())
            {
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var entry = document.RootElement;
                    if (entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("identifier", out var identifier) &&
                        identifier.ToString().Equals(hostname, StringComparison.OrdinalIgnoreCase) &&
                        entry.TryGetProperty("logger", out var logger) && logger.ToString() == "tls.obtain")
                    {
                        if (entry.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                            return error.GetString();
                        if (entry.TryGetProperty("msg", out var msg) && msg.ValueKind == JsonValueKind.String &&
                            msg.GetString()!.Contains("obtained successfully", StringComparison.OrdinalIgnoreCase))
                            return null;
                    }
                }
                catch (JsonException)
                {
                    // A Docker log entry can contain non-JSON startup output.
                }
            }
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested &&
            error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            // Some Docker logging drivers do not support reading service logs.
        }

        return null;
    }

    private static async Task<(string? PortError, string? CertificateError, int? HttpStatus)> ProbeAsync(
        string hostname, IPAddress manager, CancellationToken cancellation)
    {
        using var client = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectCallback = async (_, token) =>
            {
                // Use the connected Swarm's address. DNS records are diagnostic only.
                var socket = new Socket(manager.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(manager, 443, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        }) { Timeout = TimeSpan.FromSeconds(5) };

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, new UriBuilder(Uri.UriSchemeHttps, hostname).Uri);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
            var portError = response.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
                ? "Ingress returned an upstream error. Check the application's internal port and running tasks."
                : null;
            return (portError, null, (int)response.StatusCode);
        }
        catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            return (null, error.InnerException?.Message ?? error.Message, null);
        }
        catch (HttpRequestException error)
        {
            return ($"HTTPS probe failed on port 443: {error.Message}", null, null);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return ("The HTTPS probe on port 443 timed out.", null, null);
        }
    }

    private static async Task<IResult> RemoveRoute(string name, string? swarmId, string? serviceId,
        SwarmApplications applications, ApplicationMutationGate gate, CaddyService caddy, DockerService docker,
        CancellationToken cancellation)
    {
        await gate.Semaphore.WaitAsync(cancellation);
        try
        {
            var swarm = await applications.CheckClusterAsync(swarmId, cancellation);
            var resolvedServiceId = await applications.GetIngressRouteServiceIdAsync(swarm, name, cancellation, serviceId);
            if (!await applications.IsRoutePublishedAsync(swarm, name, cancellation))
                return TypedResults.NoContent();

            await caddy.DeleteIngressRouteIfPresentAsync(RouteId(resolvedServiceId), cancellation);
            var removeEmptyAttachment = await applications.IsIngressAttachmentOwnedAsync(swarm, name, cancellation);
            var network = await docker.FindIngressNetworkAsync(swarm, cancellation);
            await applications.RemoveIngressAliasAsync(resolvedServiceId, network, removeEmptyAttachment, cancellation);
            await applications.ClearRoutePublishedAsync(swarm, name, cancellation);
            return TypedResults.NoContent();
        }
        finally
        {
            gate.Semaphore.Release();
        }
    }

    private static string? NormalizeHostname(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        try
        {
            var hostname = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(raw.Trim().TrimEnd('.')).ToLowerInvariant();
            return hostname.Contains('.') && Uri.CheckHostName(hostname) == UriHostNameType.Dns ? hostname : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}

internal sealed record IngressStatusResponse(bool Configured, string? Hostname, int? Port, string[] DnsAddresses,
    string? DnsError, string? PortError, string? CertificateError, int? HttpStatus);
