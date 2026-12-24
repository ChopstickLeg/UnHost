using System.Net;
using System.Text;
using System.Text.Json;
using Unhost.Application.Models.DTO.Request;
using Unhost.Application.Models.DTO.Response;
using Unhost.Caddy;
using Unhost.Docker;
using Unhost.Caddy.Models;
using static Unhost.Caddy.ManagedRoute;
using static Unhost.Caddy.IngressDiagnostics;

namespace Unhost.Application;

public sealed record IngressProbeResult(
    string[] DnsAddresses,
    string? DnsError,
    string? PortError,
    string? CertificateError,
    int? HttpStatus);

public sealed class IngressRoutes(SwarmApplications applications, ApplicationMutationGate gate,
    CaddyService caddy, DockerService docker,
    Func<string, string, CancellationToken, Task<IngressProbeResult>>? remoteProbe = null)
{
    public async Task SetConfigForService(AddRouteRequest request, string? swarmId, CancellationToken cancellation)
    {
        var hostname = NormalizeHostname(request.Hostname);
        if (string.IsNullOrWhiteSpace(request.Name) || hostname is null || request.Port is < 1 or > 65535)
            throw new ApplicationProblem(400, "Enter an application name, a DNS hostname, and an internal port from 1 to 65535.");

        var swarm = await applications.CheckClusterAsync(swarmId, cancellation);
        var swarmGate = gate.ForSwarm(swarm);
        await swarmGate.WaitAsync(cancellation);
        try
        {
            swarm = await applications.CheckClusterAsync(swarm, cancellation);
            var service = await applications.GetIngressApplicationAsync(swarm, request.Name, cancellation, request.ServiceId);
            var network = await docker.FindIngressNetworkAsync(swarm, cancellation)
                ?? throw new ApplicationProblem(409, "Register this Swarm again to set up the ingress network.");
            var route = ManagedRoute.Create(service.Id, hostname, request.Port);
            var id = route.Id;
            var alreadyPublished = await applications.IsRoutePublishedAsync(swarm, service.Spec.Name!, cancellation);
            await caddy.EnsureServerAsync(CaddyService.IngressServer, [":443"], cancellation);
            await caddy.CheckRouteConflictAsync(CaddyService.IngressServer, route, cancellation, allowExisting: alreadyPublished);

            var preExistingNetwork = SwarmServices.HasNetworkAttachment(service, network);
            var wasPublished = await applications.MarkRoutePublishedAsync(
                swarm, service.Spec.Name!, attachmentOwned: !preExistingNetwork, cancellation);
            SwarmServices.IngressAttachmentRollback rollback = default;
            var caddyWriteAttempted = false;
            try
            {
                rollback = await applications.AttachIngressWithSecretCleanupAsync(swarm, service, network, id, cancellation);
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
                        try { await applications.RemoveIngressAliasWithSecretCleanupAsync(swarm, service.Id, network, rollback.CreatedNewAttachment, id, CancellationToken.None); }
                        catch { /* Best-effort rollback of newly added ingress attachment. */ }
                    }
                }
                throw;
            }
        }
        finally
        {
            swarmGate.Release();
        }
    }

    public async Task<IngressStatusResponse> GetStatus(string name, string? swarmId, CancellationToken cancellation)
    {
        var swarm = await applications.CheckClusterAsync(swarmId, cancellation);
        var service = await applications.GetIngressApplicationAsync(swarm, name, cancellation);
        if (!await applications.IsRoutePublishedAsync(swarm, service.Spec.Name!, cancellation))
            return new IngressStatusResponse(false, null, null, [], null, null, null, null);

        CaddyRoute route;
        try
        {
            route = await caddy.GetRouteAsync(RouteId(service.Id), cancellation);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            return new IngressStatusResponse(false, null, null, [], null, null, null, null);
        }

        var (hostname, port) = ManagedRoute.Parse(route);
        if (remoteProbe is not null)
        {
            var remoteResult = await remoteProbe(swarm, hostname, cancellation);
            return new IngressStatusResponse(true, hostname, port, remoteResult.DnsAddresses, remoteResult.DnsError,
                remoteResult.PortError, remoteResult.CertificateError, remoteResult.HttpStatus);
        }

        var (addresses, dnsError) = await LookupAsync(hostname, cancellation);

        var nodeId = (await docker.GetInfoAsync(cancellation)).Swarm?.NodeId;
        var managerAddress = (await docker.ListNodesAsync(cancellation))
            .FirstOrDefault(node => node.Id == nodeId)?.ManagerStatus?.Addr;
        if (managerAddress is null || !IPEndPoint.TryParse(managerAddress, out var manager))
            return new IngressStatusResponse(true, hostname, port, addresses, dnsError,
                "Docker did not report an ingress manager address.", null, null);

        var probe = await ProbeAsync(hostname, manager.Address, cancellation);
        var issuanceError = probe.HttpStatus is null ? await FindIssuanceErrorAsync(docker, swarm, hostname, cancellation) : null;
        return new IngressStatusResponse(true, hostname, port, addresses, dnsError,
            probe.PortError, issuanceError ?? probe.CertificateError, probe.HttpStatus);
    }

    private static async Task<string?> FindIssuanceErrorAsync(DockerService docker, string swarm, string hostname,
        CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var service = await docker.InspectServiceAsync(SwarmIngress.IngressName, timeout.Token);
            if (service.Spec.Labels?.GetValueOrDefault(SwarmIngress.IngressOwnership) != swarm)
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

            return FindIssuanceError(logs.ToString(), hostname);
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested &&
            error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            // Some Docker logging drivers do not support reading service logs.
        }

        return null;
    }

    public async Task RemoveRoute(string name, string? swarmId, string? serviceId, CancellationToken cancellation)
    {
        var swarm = await applications.CheckClusterAsync(swarmId, cancellation);
        var swarmGate = gate.ForSwarm(swarm);
        await swarmGate.WaitAsync(cancellation);
        try
        {
            swarm = await applications.CheckClusterAsync(swarm, cancellation);
            var resolvedServiceId = await applications.GetIngressRouteServiceIdAsync(swarm, name, cancellation, serviceId);
            if (!await applications.IsRoutePublishedAsync(swarm, name, cancellation))
                return;

            await caddy.DeleteIngressRouteIfPresentAsync(RouteId(resolvedServiceId), cancellation);
            var removeEmptyAttachment = await applications.IsIngressAttachmentOwnedAsync(swarm, name, cancellation);
            var network = await docker.FindIngressNetworkAsync(swarm, cancellation);
            await applications.RemoveIngressAliasWithSecretCleanupAsync(swarm, resolvedServiceId, network, removeEmptyAttachment, RouteId(resolvedServiceId), cancellation);
            await applications.ClearRoutePublishedAsync(swarm, name, cancellation);
        }
        finally
        {
            swarmGate.Release();
        }
    }
}
