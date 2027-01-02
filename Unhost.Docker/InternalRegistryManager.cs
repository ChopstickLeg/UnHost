using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Unhost.Docker.Models;

namespace Unhost.Docker;

public sealed record InternalRegistryContainerSpec(
    int LocalPort,
    string Username,
    string PasswordBcryptHash,
    string Image = InternalRegistryManager.DefaultImage,
    bool AttachToSwarmIngressOverlay = false,
    string? PreviousUsername = null,
    string? PreviousPasswordBcryptHash = null);

public sealed record InternalRegistryContainerStatus(
    bool Provisioned,
    bool Running,
    string State,
    string? ContainerId,
    string? Image,
    int? BoundLocalPort,
    Uri? InternalApiEndpoint,
    long? DiskUsageBytes,
    string? Error);

public sealed record InternalRegistryGarbageCollectResult(
    int ExitCode,
    string Output,
    long? DiskUsageBytesBefore,
    long? DiskUsageBytesAfter);

public sealed class InternalRegistryManager(
    DockerService docker,
    Uri? explicitInternalEndpoint = null,
    string? selfContainerHint = null)
{
    public const string ContainerName = "unhost-registry";
    public const string DataVolumeName = "unhost-registry-data";
    public const string BridgeNetworkName = "unhost-registry";
    public const string OverlayNetworkName = "unhost-registry-ingress";
    public const string OwnershipLabel = "unhost.registry.managed";
    public const string PortLabel = "unhost.registry.port";
    public const string AuthHashLabel = "unhost.registry.auth_hash";
    public const string DefaultImage = "registry:2";
    public const int RegistryContainerPort = 5000;
    public const string CaddyRouteId = "unhost-internal-registry";
    public const string RegistryAlias = "unhost-registry";

    private const string HtpasswdDirectory = "/etc/unhost-registry";
    private const string HtpasswdFilePath = "/etc/unhost-registry/htpasswd";

    public async Task<InternalRegistryContainerStatus> EnsureProvisionedAsync(
        InternalRegistryContainerSpec spec,
        CancellationToken cancellationToken)
    {
        var image = string.IsNullOrWhiteSpace(spec.Image) ? DefaultImage : spec.Image.Trim();
        var htpasswdBuilder = new StringBuilder();
        htpasswdBuilder.Append(spec.Username).Append(':').Append(spec.PasswordBcryptHash).Append('\n');
        if (!string.IsNullOrWhiteSpace(spec.PreviousUsername) &&
            !string.IsNullOrWhiteSpace(spec.PreviousPasswordBcryptHash) &&
            !string.Equals(spec.PreviousUsername, spec.Username, StringComparison.Ordinal))
        {
            htpasswdBuilder.Append(spec.PreviousUsername).Append(':').Append(spec.PreviousPasswordBcryptHash).Append('\n');
        }
        var htpasswdContent = htpasswdBuilder.ToString();
        var authHash = ComputeAuthHash(htpasswdContent);

        await docker.EnsureLabeledVolumeAsync(DataVolumeName, OwnershipLabel, "true", cancellationToken);
        var bridgeNetworkId = await docker.EnsureBridgeNetworkAsync(BridgeNetworkName, OwnershipLabel, "true", cancellationToken);

        var existing = await docker.InspectContainerIfPresentAsync(ContainerName, cancellationToken);
        if (existing is not null && existing.Config?.Labels?.GetValueOrDefault(OwnershipLabel) != "true")
        {
            throw new DockerOperationException(
                409,
                $"A container named '{ContainerName}' already exists and is not managed by UnHost. Remove or rename it before provisioning the internal registry.");
        }

        string containerId;
        var needsRecreate = existing is null || !MatchesDesiredSpec(existing, image, spec.LocalPort);
        var needsAuthRefresh = existing is not null &&
            !string.Equals(existing.Config?.Labels?.GetValueOrDefault(AuthHashLabel), authHash, StringComparison.Ordinal);

        if (needsRecreate || needsAuthRefresh)
        {
            if (existing is not null)
            {
                await docker.StopContainerAsync(existing.Id, timeoutSeconds: 10, cancellationToken);
                await docker.RemoveContainerAsync(existing.Id, force: true, cancellationToken);
            }

            if (!await docker.ImageExistsAsync(image, cancellationToken))
            {
                await docker.PullImageAsync(image, cancellationToken);
            }

            var createSpec = new DockerContainerCreateRequest(
                Image: image,
                Env:
                [
                    $"REGISTRY_HTTP_ADDR=0.0.0.0:{RegistryContainerPort}",
                    "REGISTRY_STORAGE_DELETE_ENABLED=true",
                    "REGISTRY_HTTP_RELATIVEURLS=true",
                    "REGISTRY_AUTH=htpasswd",
                    "REGISTRY_AUTH_HTPASSWD_REALM=UnHost Registry",
                    $"REGISTRY_AUTH_HTPASSWD_PATH={HtpasswdFilePath}"
                ],
                Labels: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [OwnershipLabel] = "true",
                    [PortLabel] = spec.LocalPort.ToString(CultureInfo.InvariantCulture),
                    [AuthHashLabel] = authHash
                },
                ExposedPorts: new Dictionary<string, DockerEmptyObject>(StringComparer.Ordinal)
                {
                    [$"{RegistryContainerPort}/tcp"] = new()
                },
                HostConfig: new DockerContainerHostConfig(
                    Mounts:
                    [
                        new DockerMount
                        {
                            Type = "volume",
                            Source = DataVolumeName,
                            Target = "/var/lib/registry"
                        }
                    ],
                    PortBindings: new Dictionary<string, DockerPortBinding[]>(StringComparer.Ordinal)
                    {
                        [$"{RegistryContainerPort}/tcp"] =
                        [
                            new DockerPortBinding("127.0.0.1", spec.LocalPort.ToString(CultureInfo.InvariantCulture))
                        ]
                    },
                    RestartPolicy: new DockerContainerRestartPolicy("unless-stopped")));

            var created = await docker.CreateContainerAsync(ContainerName, createSpec, cancellationToken);
            containerId = created.Id;

            try
            {
                await using var tar = BuildSingleFileTarArchive("unhost-registry/htpasswd", Encoding.UTF8.GetBytes(htpasswdContent));
                await docker.PutContainerArchiveAsync(containerId, "/etc", tar, cancellationToken);
                await docker.ConnectContainerToNetworkAsync(bridgeNetworkId, containerId, [RegistryAlias], cancellationToken);
                await docker.StartContainerAsync(containerId, cancellationToken);
            }
            catch
            {
                try { await docker.RemoveContainerAsync(containerId, force: true, CancellationToken.None); }
                catch { /* Best-effort cleanup of half-initialized container. */ }
                throw;
            }
        }
        else
        {
            containerId = existing!.Id;
            await docker.ConnectContainerToNetworkAsync(bridgeNetworkId, containerId, [RegistryAlias], cancellationToken);
            if (existing.State?.Running != true)
            {
                // Always reconcile htpasswd before starting an uninitialized or stopped container
                // in case an earlier creation was interrupted before archive upload completed.
                await using var tar = BuildSingleFileTarArchive("unhost-registry/htpasswd", Encoding.UTF8.GetBytes(htpasswdContent));
                await docker.PutContainerArchiveAsync(containerId, "/etc", tar, cancellationToken);
                await docker.StartContainerAsync(containerId, cancellationToken);
            }
        }

        if (spec.AttachToSwarmIngressOverlay)
        {
            await EnsureSwarmOverlayAndCaddyAttachedAsync(containerId, cancellationToken);
        }

        var inspected = await docker.InspectContainerIfPresentAsync(containerId, cancellationToken)
            ?? throw new DockerOperationException(502, "Internal registry container disappeared after provisioning.");
        var endpoint = await ResolveInternalEndpointAsync(inspected, bridgeNetworkId, spec.LocalPort, cancellationToken);

        return new InternalRegistryContainerStatus(
            Provisioned: true,
            Running: inspected.State?.Running == true,
            State: inspected.State?.Running == true ? "running" : (inspected.State?.Status ?? "stopped"),
            ContainerId: inspected.Id,
            Image: inspected.Config?.Image ?? image,
            BoundLocalPort: ExtractBoundPort(inspected) ?? spec.LocalPort,
            InternalApiEndpoint: endpoint,
            DiskUsageBytes: null,
            Error: inspected.State?.Running == true ? null : inspected.State?.Error);
    }

    public async Task EnsureSwarmOverlayAndCaddyAttachedAsync(string containerId, CancellationToken cancellationToken)
    {
        DockerSwarmResponse swarm;
        try
        {
            swarm = await docker.GetSwarmAsync(cancellationToken);
        }
        catch (HttpRequestException error) when (DockerService.IsNotActiveSwarmManagerError(error))
        {
            throw new DockerOperationException(
                409,
                "Initialize or import the local Swarm and set up Caddy ingress before configuring a Caddy-managed HTTPS hostname for the internal registry.");
        }

        var overlayId = await docker.EnsureAttachableOverlayNetworkAsync(
            OverlayNetworkName, swarm.Id, OwnershipLabel, "true", cancellationToken);
        await docker.ConnectContainerToNetworkAsync(overlayId, containerId, [RegistryAlias], cancellationToken);

        DockerServiceListItem caddyService;
        try
        {
            caddyService = await docker.InspectServiceAsync(SwarmIngress.IngressName, cancellationToken);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            throw new DockerOperationException(
                409,
                "Set up local Caddy ingress before configuring a Caddy-managed HTTPS hostname for the internal registry.");
        }

        if (caddyService.Spec.Labels?.GetValueOrDefault(SwarmIngress.IngressOwnership) != swarm.Id)
        {
            throw new DockerOperationException(
                409,
                $"Service '{SwarmIngress.IngressName}' is not managed by this Swarm.");
        }

        var task = caddyService.Spec.TaskTemplate;
        if (task is null || caddyService.Version is null)
            throw new DockerOperationException(502, "Docker returned an incomplete Caddy ingress service specification.");

        var networks = task.Networks ?? caddyService.Spec.Networks ?? [];
        if (!networks.Any(n => string.Equals(n.Target, overlayId, StringComparison.Ordinal) ||
                               string.Equals(n.Target, OverlayNetworkName, StringComparison.Ordinal)))
        {
            var updatedSpec = caddyService.Spec with
            {
                Networks = null,
                TaskTemplate = task with
                {
                    Networks = [.. networks, new DockerNetworkAttachmentConfig { Target = overlayId }]
                }
            };
            await docker.UpdateServiceAsync(
                caddyService.Id,
                caddyService.Version.Index,
                updatedSpec,
                registryAuthFrom: "spec",
                cancellationToken: cancellationToken);
        }
    }

    public async Task<InternalRegistryContainerStatus> GetStatusAsync(
        int configuredLocalPort,
        bool includeDiskUsage,
        CancellationToken cancellationToken)
    {
        DockerContainerInspectResponse? existing;
        try
        {
            existing = await docker.InspectContainerIfPresentAsync(ContainerName, cancellationToken);
        }
        catch (Exception ex) when (SwarmIngress.IsDockerFailure(ex, cancellationToken))
        {
            return new InternalRegistryContainerStatus(
                Provisioned: false,
                Running: false,
                State: "docker_unavailable",
                ContainerId: null,
                Image: null,
                BoundLocalPort: null,
                InternalApiEndpoint: explicitInternalEndpoint,
                DiskUsageBytes: null,
                Error: "Local Docker Engine is unavailable.");
        }

        if (existing is null)
        {
            return new InternalRegistryContainerStatus(
                Provisioned: false,
                Running: false,
                State: "not_provisioned",
                ContainerId: null,
                Image: null,
                BoundLocalPort: null,
                InternalApiEndpoint: explicitInternalEndpoint,
                DiskUsageBytes: null,
                Error: null);
        }

        if (existing.Config?.Labels?.GetValueOrDefault(OwnershipLabel) != "true")
        {
            return new InternalRegistryContainerStatus(
                Provisioned: false,
                Running: false,
                State: "conflict",
                ContainerId: existing.Id,
                Image: existing.Config?.Image,
                BoundLocalPort: ExtractBoundPort(existing),
                InternalApiEndpoint: null,
                DiskUsageBytes: null,
                Error: $"A container named '{ContainerName}' already exists and is not managed by UnHost.");
        }

        var running = existing.State?.Running == true;
        var boundPort = ExtractBoundPort(existing) ?? configuredLocalPort;
        Uri? endpoint = null;
        if (running)
        {
            string? bridgeNetworkId = null;
            if (existing.NetworkSettings?.Networks?.TryGetValue(BridgeNetworkName, out var net) == true)
                bridgeNetworkId = net.NetworkId;
            endpoint = await ResolveInternalEndpointAsync(existing, bridgeNetworkId, boundPort, cancellationToken);
        }

        long? diskBytes = null;
        if (running && includeDiskUsage)
        {
            diskBytes = await TryMeasureDiskUsageBytesAsync(existing.Id, cancellationToken);
        }

        return new InternalRegistryContainerStatus(
            Provisioned: true,
            Running: running,
            State: running ? "running" : (existing.State?.Status ?? "stopped"),
            ContainerId: existing.Id,
            Image: existing.Config?.Image,
            BoundLocalPort: boundPort,
            InternalApiEndpoint: endpoint,
            DiskUsageBytes: diskBytes,
            Error: running ? null : (string.IsNullOrWhiteSpace(existing.State?.Error) ? "Internal registry container is not running." : existing.State.Error));
    }

    public async Task<InternalRegistryGarbageCollectResult> RunGarbageCollectAsync(CancellationToken cancellationToken)
    {
        var existing = await docker.InspectContainerIfPresentAsync(ContainerName, cancellationToken);
        if (existing is null || existing.Config?.Labels?.GetValueOrDefault(OwnershipLabel) != "true" || existing.State?.Running != true)
        {
            throw new DockerOperationException(409, "The internal registry container is not running. Provision or start it before running garbage collection.");
        }

        var beforeBytes = await TryMeasureDiskUsageBytesAsync(existing.Id, cancellationToken);
        var (exitCode, output) = await docker.ExecContainerAsync(
            existing.Id,
            ["registry", "garbage-collect", "/etc/docker/registry/config.yml"],
            cancellationToken);
        var afterBytes = await TryMeasureDiskUsageBytesAsync(existing.Id, cancellationToken);

        return new InternalRegistryGarbageCollectResult(exitCode, output, beforeBytes, afterBytes);
    }

    public async Task StopIfProvisionedAsync(CancellationToken cancellationToken)
    {
        var existing = await docker.InspectContainerIfPresentAsync(ContainerName, cancellationToken);
        if (existing is not null &&
            existing.Config?.Labels?.GetValueOrDefault(OwnershipLabel) == "true" &&
            existing.State?.Running == true)
        {
            await docker.StopContainerAsync(existing.Id, timeoutSeconds: 10, cancellationToken);
        }
    }

    private async Task<long?> TryMeasureDiskUsageBytesAsync(string containerId, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            // BusyBox du in registry:2 supports -sk (KiB); GNU du supports -sb (bytes). Try -sb first, fall back to -sk.
            var (exitCode, output) = await docker.ExecContainerAsync(
                containerId,
                ["sh", "-c", "du -sb /var/lib/registry 2>/dev/null || du -sk /var/lib/registry"],
                timeout.Token);
            if (exitCode != 0 || string.IsNullOrWhiteSpace(output))
                return null;

            var trimmed = output.Trim();
            var tabOrSpace = trimmed.IndexOfAny(['\t', ' ']);
            var numText = tabOrSpace > 0 ? trimmed[..tabOrSpace] : trimmed;
            if (!long.TryParse(numText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
                return null;

            // Check whether -sb succeeded by testing `du -sb` explicitly only if needed; in Alpine/registry:2
            // busybox du does NOT support -b, so the fallback `du -sk` reports KiB.
            var (bytesExit, bytesOutput) = await docker.ExecContainerAsync(
                containerId,
                ["du", "-sb", "/var/lib/registry"],
                timeout.Token);
            if (bytesExit == 0 && !string.IsNullOrWhiteSpace(bytesOutput))
            {
                var first = bytesOutput.Trim().Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (long.TryParse(first, NumberStyles.Integer, CultureInfo.InvariantCulture, out var exactBytes) && exactBytes >= 0)
                    return exactBytes;
            }

            return parsed * 1024L;
        }
        catch
        {
            return null;
        }
    }

    private async Task<Uri> ResolveInternalEndpointAsync(
        DockerContainerInspectResponse container,
        string? bridgeNetworkId,
        int localPort,
        CancellationToken cancellationToken)
    {
        if (explicitInternalEndpoint is not null)
            return explicitInternalEndpoint;

        var selfContainerId = await TryAttachSelfToBridgeNetworkAsync(bridgeNetworkId, cancellationToken);
        if (selfContainerId is not null &&
            container.NetworkSettings?.Networks?.TryGetValue(BridgeNetworkName, out var endpoint) == true &&
            !string.IsNullOrWhiteSpace(endpoint.IpAddress))
        {
            return new Uri($"http://{endpoint.IpAddress}:{RegistryContainerPort}/");
        }

        return new Uri($"http://127.0.0.1:{localPort}/");
    }

    private async Task<string?> TryAttachSelfToBridgeNetworkAsync(
        string? bridgeNetworkId, CancellationToken cancellationToken)
    {
        var candidate = selfContainerHint ?? Environment.MachineName;
        if (string.IsNullOrWhiteSpace(candidate))
            return null;

        try
        {
            var self = await docker.InspectContainerIfPresentAsync(candidate, cancellationToken);
            if (self is null || string.Equals(self.Id, ContainerName, StringComparison.Ordinal))
                return null;

            var targetNetwork = string.IsNullOrWhiteSpace(bridgeNetworkId) ? BridgeNetworkName : bridgeNetworkId;
            if (self.NetworkSettings?.Networks?.ContainsKey(BridgeNetworkName) != true)
            {
                await docker.ConnectContainerToNetworkAsync(targetNetwork, self.Id, aliases: null, cancellationToken);
            }

            return self.Id;
        }
        catch
        {
            return null;
        }
    }

    private static bool MatchesDesiredSpec(
        DockerContainerInspectResponse existing,
        string desiredImage,
        int desiredPort)
    {
        if (!string.Equals(existing.Config?.Image, desiredImage, StringComparison.Ordinal))
            return false;

        var boundPort = ExtractBoundPort(existing);
        if (boundPort != desiredPort)
            return false;

        var portBindings = existing.HostConfig?.PortBindings;
        if (portBindings is null ||
            !portBindings.TryGetValue($"{RegistryContainerPort}/tcp", out var bindings) ||
            bindings is not { Length: 1 } ||
            !string.Equals(bindings[0].HostIp, "127.0.0.1", StringComparison.Ordinal))
        {
            return false;
        }

        var mounts = existing.HostConfig?.Mounts ?? [];
        if (!mounts.Any(m =>
            string.Equals(m.Type, "volume", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(m.Source, DataVolumeName, StringComparison.Ordinal) &&
            string.Equals(m.Target, "/var/lib/registry", StringComparison.Ordinal)))
        {
            return false;
        }

        var env = existing.Config?.Env ?? [];
        return env.Contains("REGISTRY_STORAGE_DELETE_ENABLED=true", StringComparer.Ordinal) &&
               env.Contains("REGISTRY_HTTP_RELATIVEURLS=true", StringComparer.Ordinal) &&
               env.Contains("REGISTRY_AUTH=htpasswd", StringComparer.Ordinal) &&
               env.Contains($"REGISTRY_AUTH_HTPASSWD_PATH={HtpasswdFilePath}", StringComparer.Ordinal);
    }

    private static int? ExtractBoundPort(DockerContainerInspectResponse container)
    {
        if (container.HostConfig?.PortBindings is { } bindings &&
            bindings.TryGetValue($"{RegistryContainerPort}/tcp", out var list) &&
            list is { Length: > 0 } &&
            int.TryParse(list[0].HostPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        if (container.Config?.Labels?.TryGetValue(PortLabel, out var labelPort) == true &&
            int.TryParse(labelPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fromLabel))
        {
            return fromLabel;
        }

        return null;
    }

    private static string ComputeAuthHash(string htpasswdContent) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(htpasswdContent))).ToLowerInvariant();

    internal static MemoryStream BuildSingleFileTarArchive(string relativePath, byte[] content)
    {
        var ms = new MemoryStream();
        var segments = relativePath.Trim('/').Split('/');

        // Emit intermediate directory entries so Docker creates /etc/unhost-registry if missing.
        var dirPath = new StringBuilder();
        for (var i = 0; i < segments.Length - 1; i++)
        {
            dirPath.Append(segments[i]).Append('/');
            WriteTarHeader(ms, dirPath.ToString(), 0, mode: 0x1ED /* 0755 octal */, typeFlag: (byte)'5');
        }

        WriteTarHeader(ms, relativePath.Trim('/'), content.Length, mode: 0x1A4 /* 0644 octal */, typeFlag: (byte)'0');
        ms.Write(content, 0, content.Length);
        var padding = (512 - (content.Length % 512)) % 512;
        if (padding > 0)
            ms.Write(new byte[padding], 0, padding);

        // Two 512-byte zero blocks terminate a POSIX ustar tar archive.
        ms.Write(new byte[1024], 0, 1024);
        ms.Position = 0;
        return ms;
    }

    private static void WriteTarHeader(Stream stream, string name, int size, int mode, byte typeFlag)
    {
        var header = new byte[512];
        WriteAscii(header, 0, 100, name);
        WriteOctal(header, 100, 8, mode);
        WriteOctal(header, 108, 8, 0); // uid
        WriteOctal(header, 116, 8, 0); // gid
        WriteOctal(header, 124, 12, size);
        WriteOctal(header, 136, 12, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        // Checksum field filled with spaces during checksum calculation.
        for (var i = 148; i < 156; i++)
            header[i] = (byte)' ';
        header[156] = typeFlag;
        WriteAscii(header, 257, 6, "ustar");
        header[262] = 0;
        header[263] = (byte)'0';
        header[264] = (byte)'0';

        var checksum = 0;
        for (var i = 0; i < 512; i++)
            checksum += header[i];

        WriteOctal(header, 148, 7, checksum);
        header[155] = (byte)' ';
        stream.Write(header, 0, 512);
    }

    private static void WriteAscii(byte[] buffer, int offset, int maxLen, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Array.Copy(bytes, 0, buffer, offset, Math.Min(bytes.Length, maxLen));
    }

    private static void WriteOctal(byte[] buffer, int offset, int fieldLen, long value)
    {
        var octal = Convert.ToString(value, 8).PadLeft(fieldLen - 1, '0');
        var bytes = Encoding.ASCII.GetBytes(octal);
        Array.Copy(bytes, 0, buffer, offset, Math.Min(bytes.Length, fieldLen - 1));
        buffer[offset + fieldLen - 1] = 0;
    }
}
