using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Unhost.Application.Models.Database;
using Unhost.Application.Models.DTO.Request;
using Unhost.Application.Models.DTO.Response;
using Unhost.Caddy;
using Unhost.Caddy.Models;
using Unhost.Docker;
using Unhost.Docker.Models;
using Unhost.Registry;

namespace Unhost.Application;

public sealed record InternalRegistryOptions
{
    public int DefaultLocalPort { get; init; } = InternalRegistryNaming.DefaultLocalPort;
    public string Image { get; init; } = InternalRegistryManager.DefaultImage;
    public TimeSpan GcCheckInterval { get; init; } = TimeSpan.FromMinutes(15);
    public TimeSpan DigestGraceWindow { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan StartupProbeTimeout { get; init; } = TimeSpan.FromSeconds(15);
}

public sealed record InternalRegistryReadyTarget(
    string EffectiveHost,
    Uri InternalApiEndpoint,
    string Username,
    string Password,
    int LocalPort,
    string? PublicHostname)
{
    public override string ToString() => nameof(InternalRegistryReadyTarget);
}

/// <summary>
/// Process-wide coordinator for internal registry provisioning, push leases, exclusive
/// garbage collection / maintenance mutations, and in-flight digest protection.
/// </summary>
public sealed class InternalRegistryCoordinator : IDisposable
{
    private readonly Lock _stateLock = new();
    private int _activePushes;
    private bool _exclusiveOperationRunning;
    private TaskCompletionSource _exclusiveDone = CreateCompletedTcs();
    private readonly Dictionary<long, (string Repo, string Digest)> _inFlightDigests = new();
    private long _nextDigestTokenId;

    public SemaphoreSlim ProvisionGate { get; } = new(1, 1);

    public bool HasActivePushes
    {
        get
        {
            lock (_stateLock)
                return _activePushes > 0;
        }
    }

    public bool IsGcRunning
    {
        get
        {
            lock (_stateLock)
                return _exclusiveOperationRunning;
        }
    }

    public async Task<IDisposable> AcquirePushLeaseAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task waitTask;
            lock (_stateLock)
            {
                if (!_exclusiveOperationRunning)
                {
                    _activePushes++;
                    return new PushLease(this);
                }
                waitTask = _exclusiveDone.Task;
            }

            await waitTask.WaitAsync(cancellationToken);
        }
    }

    public bool TryAcquireGcLease(out IDisposable? lease) =>
        TryAcquireExclusiveLease(out lease);

    public bool TryAcquireMaintenanceLease(out IDisposable? lease) =>
        TryAcquireExclusiveLease(out lease);

    public IDisposable RegisterInFlightDigest(string repositoryPath, string digest)
    {
        var normalizedRepo = repositoryPath.Trim().ToLowerInvariant();
        var normalizedDigest = digest.Trim().ToLowerInvariant();
        long tokenId;
        lock (_stateLock)
        {
            tokenId = ++_nextDigestTokenId;
            _inFlightDigests[tokenId] = (normalizedRepo, normalizedDigest);
        }
        return new InFlightDigestLease(this, tokenId);
    }

    public (string Repo, string Digest)[] ListInFlightDigests()
    {
        lock (_stateLock)
            return _inFlightDigests.Values.ToArray();
    }

    private bool TryAcquireExclusiveLease(out IDisposable? lease)
    {
        lock (_stateLock)
        {
            if (_exclusiveOperationRunning || _activePushes > 0)
            {
                lease = null;
                return false;
            }

            _exclusiveOperationRunning = true;
            _exclusiveDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lease = new ExclusiveLease(this);
            return true;
        }
    }

    private void ReleasePushLease()
    {
        lock (_stateLock)
        {
            if (_activePushes > 0)
                _activePushes--;
        }
    }

    private void ReleaseExclusiveLease()
    {
        TaskCompletionSource toComplete;
        lock (_stateLock)
        {
            _exclusiveOperationRunning = false;
            toComplete = _exclusiveDone;
        }
        toComplete.TrySetResult();
    }

    private void UnregisterInFlightDigest(long tokenId)
    {
        lock (_stateLock)
            _inFlightDigests.Remove(tokenId);
    }

    private static TaskCompletionSource CreateCompletedTcs()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult();
        return tcs;
    }

    public void Dispose() => ProvisionGate.Dispose();

    private sealed class PushLease(InternalRegistryCoordinator owner) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.ReleasePushLease();
        }
    }

    private sealed class ExclusiveLease(InternalRegistryCoordinator owner) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.ReleaseExclusiveLease();
        }
    }

    private sealed class InFlightDigestLease(InternalRegistryCoordinator owner, long tokenId) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.UnregisterInFlightDigest(tokenId);
        }
    }
}

public sealed class InternalRegistryService(
    IInternalRegistryStore store,
    IInternalRegistrySecretProtector protector,
    IInternalRegistryProvisioner provisioner,
    IInternalRegistryClient registryClient,
    InternalRegistryCoordinator coordinator,
    InternalRegistryOptions options,
    ILogger<InternalRegistryService> logger,
    CaddyService? caddy = null,
    IInternalRegistryAgentAccessProvider? agentAccessProvider = null)
{
    public const string ManagedCredentialDisplayName = "UnHost Internal Registry";

    public async Task<InternalRegistryConfig> GetOrCreateConfigAsync(CancellationToken cancellationToken)
    {
        var existing = await store.FindAsync(cancellationToken);
        if (existing is not null)
            return existing;

        await coordinator.ProvisionGate.WaitAsync(cancellationToken);
        try
        {
            return await ReloadOrCreateConfigUnderGateAsync(existing, cancellationToken);
        }
        finally
        {
            coordinator.ProvisionGate.Release();
        }
    }

    private async Task<InternalRegistryConfig> ReloadOrCreateConfigUnderGateAsync(
        InternalRegistryConfig? tracked,
        CancellationToken cancellationToken)
    {
        var fresh = await store.ReloadAsync(tracked, cancellationToken);
        if (fresh is not null)
            return fresh;

        var password = GeneratePassword();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var created = new InternalRegistryConfig
        {
            Id = 1,
            Enabled = true,
            LocalPort = ValidateLocalPort(options.DefaultLocalPort),
            PublicHostname = null,
            ManageCaddyRoute = true,
            Username = InternalRegistryNaming.DefaultUsername,
            EncryptedPassword = protector.Protect(password),
            PasswordBcryptHash = BcryptHash.HashPassword(password, BcryptHash.DefaultCost),
            PreviousUsername = null,
            PreviousPasswordBcryptHash = null,
            RetentionKeepCount = 5,
            AutoGcEnabled = true,
            GcIntervalHours = 24,
            CreatedAt = now,
            UpdatedAt = now
        };
        store.Add(created);
        await store.SaveAsync(cancellationToken);
        return created;
    }

    public async Task<InternalRegistryStatusResponse> GetStatusAsync(
        bool includeDiskUsage,
        CancellationToken cancellationToken)
    {
        var config = await GetOrCreateConfigAsync(cancellationToken);
        var containerStatus = await provisioner.GetStatusAsync(config.LocalPort, includeDiskUsage, cancellationToken);

        var healthy = false;
        string? probeError = containerStatus.Error;
        int? repoCount = null;
        int? imageCount = null;

        if (config.Enabled && containerStatus.Running && containerStatus.InternalApiEndpoint is { } endpoint)
        {
            var password = UnprotectPassword(config);
            var probe = await registryClient.ProbeAsync(endpoint, config.Username, password, cancellationToken);
            healthy = probe.Reachable;
            if (!healthy)
            {
                probeError = probe.Error;
            }
            else
            {
                try
                {
                    var repos = await registryClient.ListRepositoriesAsync(endpoint, config.Username, password, cancellationToken);
                    var managedRepos = repos
                        .Where(r => r.StartsWith(InternalRegistryNaming.ManagedNamespacePrefix, StringComparison.Ordinal))
                        .ToArray();
                    repoCount = managedRepos.Length;
                    var liveManifestCount = 0;
                    foreach (var repo in managedRepos)
                    {
                        var tags = await registryClient.ListTagsAsync(endpoint, config.Username, password, repo, cancellationToken);
                        var liveDigests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var tag in tags)
                        {
                            var info = await registryClient.HeadManifestAsync(endpoint, config.Username, password, repo, tag, cancellationToken);
                            if (info is not null && !string.IsNullOrWhiteSpace(info.Digest))
                                liveDigests.Add(info.Digest);
                        }
                        liveManifestCount += liveDigests.Count;
                    }
                    imageCount = liveManifestCount;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogDebug(ex, "Could not enumerate internal registry catalog during status check.");
                }
            }
        }

        var (caddyRouteActive, caddyRouteError) = await CheckCaddyRouteStatusAsync(config, cancellationToken);
        var agents = agentAccessProvider is not null
            ? await agentAccessProvider.ListAgentAccessAsync(config.LocalPort, config.PublicHostname, cancellationToken)
            : [];

        var effectiveHost = InternalRegistryNaming.ResolveEffectiveHost(config.LocalPort, config.PublicHostname);
        var accessMode = !string.IsNullOrWhiteSpace(config.PublicHostname)
            ? "https-domain"
            : "loopback-and-agent-tunnel";

        var state = !config.Enabled
            ? "disabled"
            : containerStatus.State switch
            {
                "running" => healthy ? "running" : "unhealthy",
                var other => other
            };

        return new InternalRegistryStatusResponse(
            Enabled: config.Enabled,
            Provisioned: containerStatus.Provisioned,
            Running: containerStatus.Running,
            Healthy: healthy,
            State: state,
            Error: config.Enabled ? probeError : null,
            LocalPort: config.LocalPort,
            PublicHostname: config.PublicHostname,
            ManageCaddyRoute: config.ManageCaddyRoute,
            CaddyRouteActive: caddyRouteActive,
            CaddyRouteError: caddyRouteError,
            EffectiveHost: effectiveHost,
            AccessMode: accessMode,
            Username: config.Username,
            RetentionKeepCount: config.RetentionKeepCount,
            AutoGcEnabled: config.AutoGcEnabled,
            GcIntervalHours: config.GcIntervalHours,
            DiskUsageBytes: containerStatus.DiskUsageBytes,
            RepositoryCount: repoCount,
            ImageCount: imageCount,
            LastGcAt: config.LastGcAt,
            LastGcStatus: config.LastGcStatus,
            LastGcSummary: config.LastGcSummary,
            LastGcManifestsDeleted: config.LastGcManifestsDeleted,
            LastGcReclaimedBytes: config.LastGcReclaimedBytes,
            Agents: agents);
    }

    public async Task<InternalRegistryReadyTarget> EnsureReadyAsync(CancellationToken cancellationToken)
    {
        await coordinator.ProvisionGate.WaitAsync(cancellationToken);
        try
        {
            var config = await ReloadOrCreateConfigUnderGateAsync(null, cancellationToken);
            if (!config.Enabled)
            {
                throw new ApplicationProblem(
                    409,
                    "The UnHost internal container registry is disabled. Enable it in Registries or configure a custom target image repository.");
            }

            var password = UnprotectPassword(config);
            var manageCaddy = !string.IsNullOrWhiteSpace(config.PublicHostname) && config.ManageCaddyRoute;
            var spec = BuildContainerSpec(config, manageCaddy);

            var status = await provisioner.EnsureProvisionedAsync(spec, cancellationToken);
            if (!status.Running || status.InternalApiEndpoint is not { } endpoint)
            {
                throw new ApplicationProblem(
                    503,
                    status.Error ?? "The UnHost internal container registry container failed to start.");
            }

            if (manageCaddy)
            {
                await UpsertCaddyRouteAsync(config.PublicHostname!, cancellationToken);
            }

            await WaitForProbeReadyAsync(endpoint, config.Username, password, cancellationToken);

            var effectiveHost = InternalRegistryNaming.ResolveEffectiveHost(config.LocalPort, config.PublicHostname);
            return new InternalRegistryReadyTarget(
                EffectiveHost: effectiveHost,
                InternalApiEndpoint: endpoint,
                Username: config.Username,
                Password: password,
                LocalPort: config.LocalPort,
                PublicHostname: config.PublicHostname);
        }
        finally
        {
            coordinator.ProvisionGate.Release();
        }
    }

    public async Task<InternalRegistryStatusResponse> ProvisionOrRepairAsync(CancellationToken cancellationToken)
    {
        _ = await EnsureReadyAsync(cancellationToken);
        return await GetStatusAsync(includeDiskUsage: true, cancellationToken);
    }

    public async Task<InternalRegistryStatusResponse> UpdateSettingsAsync(
        UpdateInternalRegistryRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        int? validatedLocalPort = request.LocalPort.HasValue
            ? ValidateLocalPort(request.LocalPort.Value)
            : null;
        int? validatedRetention = request.RetentionKeepCount.HasValue
            ? ValidateRetentionKeepCount(request.RetentionKeepCount.Value)
            : null;
        int? validatedGcInterval = request.GcIntervalHours.HasValue
            ? ValidateGcIntervalHours(request.GcIntervalHours.Value)
            : null;

        bool hasHostnameOverride = request.ClearPublicHostname || request.PublicHostname is not null;
        string? normalizedHostnameOverride = null;
        if (!request.ClearPublicHostname && request.PublicHostname is not null)
        {
            var trimmed = request.PublicHostname.Trim();
            if (trimmed.Length > 0)
            {
                normalizedHostnameOverride = ManagedRoute.NormalizeHostname(trimmed)
                    ?? throw new ApplicationProblem(
                        400,
                        "Enter a valid DNS hostname for the internal registry (for example, registry.example.com) without http://, https://, port, or path.");
            }
        }

        await coordinator.ProvisionGate.WaitAsync(cancellationToken);
        try
        {
            // Explicitly detach and reload under ProvisionGate so concurrent mutations never see stale EF state.
            var config = await ReloadOrCreateConfigUnderGateAsync(null, cancellationToken);
            var prevEnabled = config.Enabled;
            var prevPort = config.LocalPort;
            var prevHostname = config.PublicHostname;
            var prevManageCaddy = config.ManageCaddyRoute;

            var nextEnabled = request.Enabled ?? prevEnabled;
            var nextLocalPort = validatedLocalPort ?? prevPort;
            var nextManageCaddy = request.ManageCaddyRoute ?? prevManageCaddy;
            var nextRetention = validatedRetention ?? config.RetentionKeepCount;
            var nextAutoGc = request.AutoGcEnabled ?? config.AutoGcEnabled;
            var nextGcInterval = validatedGcInterval ?? config.GcIntervalHours;
            var nextPublicHostname = hasHostnameOverride ? normalizedHostnameOverride : prevHostname;

            var endpointOrLifecycleChanging =
                !nextEnabled ||
                nextLocalPort != prevPort ||
                !string.Equals(nextPublicHostname, prevHostname, StringComparison.Ordinal) ||
                nextManageCaddy != prevManageCaddy;

            IDisposable? maintenanceLease = null;
            if (endpointOrLifecycleChanging)
            {
                if (!coordinator.TryAcquireMaintenanceLease(out maintenanceLease) || maintenanceLease is null)
                {
                    throw new ApplicationProblem(
                        409,
                        "Wait for active internal registry builds or garbage collection to finish before changing registry endpoints or disabling the registry.");
                }
            }

            using (maintenanceLease)
            {
                // Guard against stranding existing deployments whose Swarm specs reference an endpoint
                // that would stop listening (changing LocalPort, or removing/replacing an existing PublicHostname).
                // Note: adding PublicHostname when previously null keeps 127.0.0.1:{LocalPort} active too.
                if (nextLocalPort != prevPort)
                {
                    var referencingLoopback = await FindApplicationsReferencingHostAsync(
                        $"127.0.0.1:{prevPort}", $"localhost:{prevPort}", cancellationToken);
                    if (referencingLoopback.Length > 0)
                    {
                        throw new ApplicationProblem(
                            409,
                            $"Cannot change the internal registry local port from {prevPort} to {nextLocalPort} while application(s) ({string.Join(", ", referencingLoopback)}) still reference 127.0.0.1:{prevPort}. Rebuild or remove those applications first.");
                    }
                }

                if (!string.IsNullOrWhiteSpace(prevHostname) &&
                    !string.Equals(prevHostname, nextPublicHostname, StringComparison.OrdinalIgnoreCase))
                {
                    var referencingPublic = await FindApplicationsReferencingHostAsync(
                        RegistryAddress.CanonicalHost(prevHostname), null, cancellationToken);
                    if (referencingPublic.Length > 0)
                    {
                        throw new ApplicationProblem(
                            409,
                            $"Cannot change or clear the internal registry hostname '{prevHostname}' while application(s) ({string.Join(", ", referencingPublic)}) still reference it. Rebuild or remove those applications first.");
                    }
                }

                var currentStatus = await provisioner.GetStatusAsync(prevPort, includeDiskUsage: false, cancellationToken);
                if (nextEnabled &&
                    endpointOrLifecycleChanging &&
                    !currentStatus.Provisioned &&
                    (!string.Equals(currentStatus.State, "not_provisioned", StringComparison.Ordinal) ||
                     !string.IsNullOrWhiteSpace(currentStatus.Error)))
                {
                    throw new ApplicationProblem(
                        503,
                        currentStatus.Error ?? "Could not inspect the internal container registry status before applying endpoint changes.");
                }

                config.Enabled = nextEnabled;
                config.LocalPort = nextLocalPort;
                config.PublicHostname = nextPublicHostname;
                config.ManageCaddyRoute = nextManageCaddy;
                config.RetentionKeepCount = nextRetention;
                config.AutoGcEnabled = nextAutoGc;
                config.GcIntervalHours = nextGcInterval;
                config.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                var shouldRemoveCaddyRoute = !nextEnabled || string.IsNullOrWhiteSpace(nextPublicHostname) || !nextManageCaddy;
                var shouldConfigureCaddyRoute = nextEnabled && !string.IsNullOrWhiteSpace(nextPublicHostname) && nextManageCaddy;

                if (!nextEnabled)
                {
                    await store.SaveAsync(cancellationToken);
                    await TryDeleteCaddyRouteAsync(cancellationToken);
                    await provisioner.StopIfProvisionedAsync(cancellationToken);
                }
                else
                {
                    var needsReconcile =
                        currentStatus.Provisioned ||
                        !prevEnabled ||
                        nextLocalPort != prevPort ||
                        !string.Equals(nextPublicHostname, prevHostname, StringComparison.Ordinal) ||
                        nextManageCaddy != prevManageCaddy;

                    if (needsReconcile && (currentStatus.Provisioned || shouldConfigureCaddyRoute))
                    {
                        var password = UnprotectPassword(config);
                        var spec = BuildContainerSpec(config, shouldConfigureCaddyRoute);

                        var provisioned = await provisioner.EnsureProvisionedAsync(spec, cancellationToken);
                        if (shouldConfigureCaddyRoute)
                        {
                            await UpsertCaddyRouteAsync(nextPublicHostname!, cancellationToken);
                        }
                        else if (shouldRemoveCaddyRoute)
                        {
                            await TryDeleteCaddyRouteAsync(cancellationToken);
                        }

                        if (provisioned.Running && provisioned.InternalApiEndpoint is { } endpoint)
                        {
                            await WaitForProbeReadyAsync(endpoint, config.Username, password, cancellationToken);
                        }
                    }
                    else if (shouldRemoveCaddyRoute)
                    {
                        await TryDeleteCaddyRouteAsync(cancellationToken);
                    }

                    await store.SaveAsync(cancellationToken);
                }
            }
        }
        finally
        {
            coordinator.ProvisionGate.Release();
        }

        return await GetStatusAsync(includeDiskUsage: true, cancellationToken);
    }

    public async Task<InternalRegistryStatusResponse> RotateCredentialsAsync(CancellationToken cancellationToken)
    {
        await coordinator.ProvisionGate.WaitAsync(cancellationToken);
        try
        {
            if (!coordinator.TryAcquireMaintenanceLease(out var maintenanceLease) || maintenanceLease is null)
            {
                throw new ApplicationProblem(
                    409,
                    "Wait for active internal registry builds or garbage collection to finish before rotating credentials.");
            }

            using (maintenanceLease)
            {
                // Reload fresh config under ProvisionGate so concurrent mutations never reprovision stale state.
                var config = await ReloadOrCreateConfigUnderGateAsync(null, cancellationToken);
                var localPort = config.LocalPort;
                var publicHostname = config.PublicHostname;
                var effectiveHost = InternalRegistryNaming.ResolveEffectiveHost(localPort, publicHostname);

                // Inspect the local Docker registry container status BEFORE mutating credentials so
                // transient Docker failures never skip reprovisioning while rotating SQLite state.
                var currentStatus = await provisioner.GetStatusAsync(localPort, includeDiskUsage: false, cancellationToken);
                if (!currentStatus.Provisioned &&
                    (!string.Equals(currentStatus.State, "not_provisioned", StringComparison.Ordinal) ||
                     !string.IsNullOrWhiteSpace(currentStatus.Error)))
                {
                    throw new ApplicationProblem(
                        503,
                        currentStatus.Error ?? "Could not inspect the internal container registry status before rotating credentials.");
                }

                // If a previous rotation still has an unretired overlap credential (e.g., an agent was offline),
                // confirm all clusters have acknowledged the current credential before discarding the previous one.
                if (!string.IsNullOrWhiteSpace(config.PreviousUsername) && agentAccessProvider is not null)
                {
                    var currentPassword = UnprotectPassword(config);
                    var currentAuthHeader = new DockerRegistryAuthConfig(
                        config.Username,
                        currentPassword,
                        RegistryAddress.ToDockerServerAddress(effectiveHost)).EncodeHeader();

                    var preRefresh = await agentAccessProvider.RefreshInternalRegistryAuthAcrossClustersAsync(
                        localPort, publicHostname, currentAuthHeader, cancellationToken);
                    if (!preRefresh.AllClustersRefreshed)
                    {
                        throw new ApplicationProblem(
                            409,
                            $"Cannot rotate internal registry credentials again while cluster(s) ({string.Join(", ", preRefresh.UnrefreshedClusters)}) still require the previous overlapping credential. Reconnect those clusters and retry.");
                    }
                }

                var newUsername = GenerateRotatedUsername();
                var newPassword = GeneratePassword();
                var newHash = BcryptHash.HashPassword(newPassword, BcryptHash.DefaultCost);

                // Stage overlapping credentials: keep the previous username + bcrypt hash valid
                // alongside the new username so already-deployed Swarm services can still pull
                // seamlessly while their stored Swarm pull credentials are refreshed.
                config.PreviousUsername = config.Username;
                config.PreviousPasswordBcryptHash = config.PasswordBcryptHash;
                config.Username = newUsername;
                config.EncryptedPassword = protector.Protect(newPassword);
                config.PasswordBcryptHash = newHash;
                config.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await store.SaveAsync(cancellationToken);

                var freshAuthHeader = new DockerRegistryAuthConfig(
                    newUsername,
                    newPassword,
                    RegistryAddress.ToDockerServerAddress(effectiveHost)).EncodeHeader();

                var attachToSwarmOverlay = !string.IsNullOrWhiteSpace(config.PublicHostname) && config.ManageCaddyRoute;
                if (config.Enabled && currentStatus.Provisioned)
                {
                    var spec = BuildContainerSpec(config, attachToSwarmOverlay);
                    var status = await provisioner.EnsureProvisionedAsync(spec, cancellationToken);
                    if (status.Running && status.InternalApiEndpoint is { } endpoint)
                    {
                        await WaitForProbeReadyAsync(endpoint, config.Username, newPassword, cancellationToken);
                    }
                }

                // Refresh Swarm service pull credentials across all clusters and immediately retire the
                // previous credential in both SQLite and the running registry htpasswd once every cluster
                // acknowledges the new credentials.
                if (agentAccessProvider is not null)
                {
                    InternalRegistryCredentialRefreshResult? refresh = null;
                    try
                    {
                        refresh = await agentAccessProvider.RefreshInternalRegistryAuthAcrossClustersAsync(
                            localPort, publicHostname, freshAuthHeader, cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogWarning(ex, "Could not refresh Swarm pull credentials on all clusters after rotation; previous credential remains staged for overlap.");
                    }

                    if (refresh?.AllClustersRefreshed == true)
                    {
                        config.PreviousUsername = null;
                        config.PreviousPasswordBcryptHash = null;
                        config.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        await store.SaveAsync(cancellationToken);

                        if (config.Enabled && currentStatus.Provisioned)
                        {
                            var retiredSpec = BuildContainerSpec(config, attachToSwarmOverlay);
                            var retiredStatus = await provisioner.EnsureProvisionedAsync(retiredSpec, cancellationToken);
                            if (retiredStatus.Running && retiredStatus.InternalApiEndpoint is { } retiredEndpoint)
                            {
                                await WaitForProbeReadyAsync(retiredEndpoint, config.Username, newPassword, cancellationToken);
                            }
                        }
                    }
                    else if (refresh is not null)
                    {
                        logger.LogWarning(
                            "Internal registry credentials rotated, but cluster(s) ({Clusters}) could not be refreshed yet; previous credential remains staged until all clusters acknowledge the new credential.",
                            string.Join(", ", refresh.UnrefreshedClusters));
                    }
                }
            }
        }
        finally
        {
            coordinator.ProvisionGate.Release();
        }

        return await GetStatusAsync(includeDiskUsage: true, cancellationToken);
    }

    public async Task<string> ResolveDefaultRepositoryAsync(
        string swarmId,
        string applicationName,
        CancellationToken cancellationToken)
    {
        var config = await GetOrCreateConfigAsync(cancellationToken);
        var host = InternalRegistryNaming.ResolveEffectiveHost(config.LocalPort, config.PublicHostname);
        return InternalRegistryNaming.BuildFullRepository(host, swarmId, applicationName);
    }

    public async Task<string?> TryGetEffectiveTargetRepositoryAsync(
        string swarmId,
        string applicationName,
        CancellationToken cancellationToken)
    {
        var config = await store.FindAsync(cancellationToken);
        var port = config?.LocalPort ?? options.DefaultLocalPort;
        var host = InternalRegistryNaming.ResolveEffectiveHost(port, config?.PublicHostname);
        return InternalRegistryNaming.BuildFullRepository(host, swarmId, applicationName);
    }

    public async Task<bool> IsInternalRegistryImageAsync(string? imageOrRepo, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(imageOrRepo))
            return false;

        var config = await store.FindAsync(cancellationToken);
        if (config is null)
            return false;

        return InternalRegistryNaming.MatchesInternalRegistry(imageOrRepo, config.LocalPort, config.PublicHostname);
    }

    public async Task<RegistryCredentials.ResolvedRegistryAuth?> TryResolvePullAuthAsync(
        string? imageReference,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(imageReference))
            return null;

        var config = await store.FindAsync(cancellationToken);
        if (config is null || !InternalRegistryNaming.MatchesInternalRegistry(imageReference, config.LocalPort, config.PublicHostname))
            return null;

        var password = UnprotectPassword(config);
        var imageHost = RegistryAddress.ImageRegistryHost(imageReference);
        var authHeader = new DockerRegistryAuthConfig(
            config.Username,
            password,
            RegistryAddress.ToDockerServerAddress(imageHost)).EncodeHeader();

        return new RegistryCredentials.ResolvedRegistryAuth(
            EncodedHeader: authHeader,
            CredentialId: null,
            CredentialName: ManagedCredentialDisplayName,
            ServerAddress: imageHost,
            IsManagedInternalRegistry: true);
    }

    public async Task<RegistryCredentials.ResolvedBuildRegistryAuth?> TryResolveBuildAuthAsync(
        string targetRepository,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(targetRepository))
            return null;

        var config = await store.FindAsync(cancellationToken);
        if (config is null || !InternalRegistryNaming.MatchesInternalRegistry(targetRepository, config.LocalPort, config.PublicHostname))
            return null;

        var password = UnprotectPassword(config);
        var imageHost = RegistryAddress.ImageRegistryHost(targetRepository);
        var dockerServer = RegistryAddress.ToDockerServerAddress(imageHost);
        var authConfig = new DockerRegistryAuthConfig(config.Username, password, dockerServer);
        var pushHeader = authConfig.EncodeHeader();
        var buildConfigHeader = DockerRegistryAuthConfig.EncodeRegistryConfigHeader(
            new Dictionary<string, DockerRegistryAuthConfig>(StringComparer.Ordinal)
            {
                [dockerServer] = authConfig
            });

        return new RegistryCredentials.ResolvedBuildRegistryAuth(
            CredentialId: null,
            CredentialName: ManagedCredentialDisplayName,
            ServerAddress: imageHost,
            Username: config.Username,
            Secret: password,
            PushAuthHeader: pushHeader,
            BuildRegistryConfigHeader: buildConfigHeader,
            IsManagedInternalRegistry: true);
    }

    public async Task<HttpResponseMessage> OpenProxyReadStreamAsync(
        string method,
        string pathAndQuery,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellationToken)
    {
        var config = await store.FindAsync(cancellationToken);
        if (config is null || !config.Enabled)
        {
            throw new ApplicationProblem(503, "The UnHost internal container registry is not enabled.");
        }

        var status = await provisioner.GetStatusAsync(config.LocalPort, includeDiskUsage: false, cancellationToken);
        Uri endpoint;
        if (status.Running && status.InternalApiEndpoint is { } runningEndpoint)
        {
            endpoint = runningEndpoint;
        }
        else if (status.Provisioned)
        {
            var ready = await EnsureReadyAsync(cancellationToken);
            endpoint = ready.InternalApiEndpoint;
        }
        else
        {
            throw new ApplicationProblem(503, "The UnHost internal container registry is not provisioned yet.");
        }

        return await registryClient.SendReadOnlyProxyAsync(endpoint, method, pathAndQuery, headers, cancellationToken);
    }

    public async Task<InternalRegistryGcResponse?> RunGarbageCollectionAsync(
        bool isScheduled,
        CancellationToken cancellationToken)
    {
        var config = await GetOrCreateConfigAsync(cancellationToken);
        if (!config.Enabled)
        {
            if (isScheduled)
                return null;
            throw new ApplicationProblem(409, "The UnHost internal container registry is disabled.");
        }

        var status = await provisioner.GetStatusAsync(config.LocalPort, includeDiskUsage: false, cancellationToken);
        if (!status.Provisioned || !status.Running || status.InternalApiEndpoint is not { } endpoint)
        {
            if (isScheduled)
                return null;
            throw new ApplicationProblem(409, "The UnHost internal container registry is not running. Provision or start it before running garbage collection.");
        }

        if (!coordinator.TryAcquireGcLease(out var gcLease) || gcLease is null)
        {
            if (isScheduled)
            {
                logger.LogInformation("Skipping scheduled internal registry garbage collection because a build push or maintenance operation is running.");
                return null;
            }
            throw new ApplicationProblem(
                409,
                "Cannot run garbage collection while an internal registry build push or another maintenance operation is in progress. Retry once it finishes.");
        }

        using (gcLease)
        {
            config = await store.ReloadAsync(config, cancellationToken) ?? config;
            if (!config.Enabled)
            {
                if (isScheduled)
                    return null;
                throw new ApplicationProblem(409, "The UnHost internal container registry is disabled.");
            }

            var liveStatus = await provisioner.GetStatusAsync(config.LocalPort, includeDiskUsage: false, cancellationToken);
            if (!liveStatus.Provisioned || !liveStatus.Running || liveStatus.InternalApiEndpoint is not { } liveEndpoint)
            {
                if (isScheduled)
                    return null;
                throw new ApplicationProblem(409, "The UnHost internal container registry is not running. Provision or start it before running garbage collection.");
            }
            endpoint = liveEndpoint;

            var password = UnprotectPassword(config);
            var (protectedDigests, unreachableClusters) = await CollectProtectedDigestsAsync(config, cancellationToken);
            if (unreachableClusters.Length > 0)
            {
                var unreachableMsg =
                    $"Skipped garbage collection because connected cluster(s) ({string.Join(", ", unreachableClusters)}) could not be inspected for live service digests.";
                if (isScheduled)
                {
                    logger.LogWarning("{Message}", unreachableMsg);
                    return null;
                }
                throw new ApplicationProblem(503, unreachableMsg);
            }

            var repos = await registryClient.ListRepositoriesAsync(endpoint, config.Username, password, cancellationToken);
            var managedRepos = repos
                .Where(r => r.StartsWith(InternalRegistryNaming.ManagedNamespacePrefix, StringComparison.Ordinal))
                .ToArray();

            var deletedCount = 0;
            foreach (var repo in managedRepos)
            {
                var tags = await registryClient.ListTagsAsync(endpoint, config.Username, password, repo, cancellationToken);
                if (tags.Length == 0)
                    continue;

                var digestsInRepo = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var tag in tags)
                {
                    var info = await registryClient.HeadManifestAsync(endpoint, config.Username, password, repo, tag, cancellationToken);
                    if (info is not null && !string.IsNullOrWhiteSpace(info.Digest))
                        digestsInRepo.Add(info.Digest);
                }

                foreach (var digest in digestsInRepo)
                {
                    if (protectedDigests.Contains((repo, digest)))
                        continue;

                    if (await registryClient.DeleteManifestAsync(endpoint, config.Username, password, repo, digest, cancellationToken))
                        deletedCount++;
                }
            }

            var gcResult = await provisioner.RunGarbageCollectAsync(cancellationToken);
            var completedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            if (gcResult.ExitCode != 0)
            {
                var errorSummary = $"Garbage collection failed (exit code {gcResult.ExitCode}).";
                config.LastGcAt = completedAt;
                config.LastGcStatus = "failed";
                config.LastGcSummary = errorSummary;
                config.LastGcManifestsDeleted = deletedCount;
                config.UpdatedAt = completedAt;
                await store.SaveAsync(cancellationToken);

                logger.LogWarning("Internal registry garbage collection exited with code {ExitCode}: {Output}",
                    gcResult.ExitCode, gcResult.Output);
                throw new ApplicationProblem(502, errorSummary);
            }

            long? reclaimedBytes = gcResult.DiskUsageBytesBefore.HasValue && gcResult.DiskUsageBytesAfter.HasValue
                ? Math.Max(0, gcResult.DiskUsageBytesBefore.Value - gcResult.DiskUsageBytesAfter.Value)
                : null;

            var summary = deletedCount == 0
                ? $"Scanned {managedRepos.Length} repositories ({protectedDigests.Count} protected digests); no expired manifests to remove."
                : $"Removed {deletedCount} expired {(deletedCount == 1 ? "manifest" : "manifests")} across {managedRepos.Length} {(managedRepos.Length == 1 ? "repository" : "repositories")} (protected {protectedDigests.Count} active/rollback digests).";

            config.LastGcAt = completedAt;
            config.LastGcStatus = "succeeded";
            config.LastGcSummary = summary;
            config.LastGcManifestsDeleted = deletedCount;
            config.LastGcReclaimedBytes = reclaimedBytes;
            config.UpdatedAt = completedAt;
            await store.SaveAsync(cancellationToken);

            return new InternalRegistryGcResponse(
                Succeeded: true,
                ManifestsDeleted: deletedCount,
                ProtectedDigests: protectedDigests.Count,
                RepositoriesScanned: managedRepos.Length,
                ReclaimedBytes: reclaimedBytes,
                DiskUsageBytes: gcResult.DiskUsageBytesAfter,
                Summary: summary,
                CompletedAt: completedAt);
        }
    }

    public async Task<bool> IsScheduledGcDueAsync(CancellationToken cancellationToken)
    {
        var config = await store.FindAsync(cancellationToken);
        if (config is null || !config.Enabled || !config.AutoGcEnabled)
            return false;

        if (config.LastGcAt is null)
            return true;

        var elapsed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - config.LastGcAt.Value;
        return elapsed >= TimeSpan.FromHours(Math.Clamp(config.GcIntervalHours, 1, 168)).TotalMilliseconds;
    }

    private async Task<string[]> FindApplicationsReferencingHostAsync(
        string hostA,
        string? hostB,
        CancellationToken cancellationToken)
    {
        var affected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void CheckImage(string? image, string fallbackLabel)
        {
            if (string.IsNullOrWhiteSpace(image))
                return;
            var imageHost = RegistryAddress.ImageRegistryHost(image);
            if (string.Equals(imageHost, hostA, StringComparison.OrdinalIgnoreCase) ||
                (hostB is not null && string.Equals(imageHost, hostB, StringComparison.OrdinalIgnoreCase)))
            {
                affected.Add(fallbackLabel);
            }
        }

        var specs = await store.ListAllTrackedApplicationSpecsAsync(cancellationToken);
        foreach (var rawSpec in specs)
        {
            try
            {
                var spec = JsonSerializer.Deserialize(rawSpec, ApplicationJsonContext.Default.DockerServiceSpec);
                var appName = spec?.Name ?? "application";
                CheckImage(spec?.TaskTemplate?.ContainerSpec?.Image, appName);
            }
            catch (JsonException)
            {
                // Ignore malformed historical spec.
            }
        }

        // Also check active and immediate rollback-eligible deployment snapshots so endpoint changes
        // cannot strand rollback targets.
        var deployments = await store.ListAllDeploymentImagesAsync(cancellationToken);
        foreach (var group in deployments.GroupBy(d => (d.SwarmId, d.ApplicationName)))
        {
            foreach (var active in group.Where(d => d.Status is "pending" or "deploying" or "recovering"))
                CheckImage(active.Image, group.Key.ApplicationName);

            foreach (var dep in group
                .Where(d => string.Equals(d.Status, "succeeded", StringComparison.Ordinal))
                .OrderByDescending(d => d.ConfigVersion)
                .Take(2))
            {
                CheckImage(dep.Image, group.Key.ApplicationName);
            }
        }

        if (agentAccessProvider is not null)
        {
            LiveClusterImageScanResult liveScan;
            try
            {
                liveScan = await agentAccessProvider.ListLiveClusterServiceImagesAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new ApplicationProblem(
                    503,
                    $"Cannot safely change the internal registry endpoint because live clusters could not be inspected: {ex.Message}");
            }

            if (liveScan.UnreachableClusters.Length > 0)
            {
                throw new ApplicationProblem(
                    503,
                    $"Cannot safely change the internal registry endpoint while cluster(s) ({string.Join(", ", liveScan.UnreachableClusters)}) are offline or locked. Reconnect or unlock them first.");
            }

            foreach (var img in liveScan.Images)
                CheckImage(img, "live-service");
        }

        return affected.OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private async Task<(HashSet<(string Repo, string Digest)> Protected, string[] UnreachableClusters)> CollectProtectedDigestsAsync(
        InternalRegistryConfig config,
        CancellationToken cancellationToken)
    {
        var protectedSet = new HashSet<(string Repo, string Digest)>();
        var keepCount = Math.Max(1, config.RetentionKeepCount);
        // Always protect at least the current + immediate previous working deployment for rollback,
        // even when RetentionKeepCount is configured to 1.
        var rollbackKeepCount = Math.Max(2, keepCount);
        var graceCutoffMs = DateTimeOffset.UtcNow.Subtract(options.DigestGraceWindow).ToUnixTimeMilliseconds();

        void TryAddImageReference(string? image)
        {
            if (InternalRegistryNaming.TryExtractRepositoryAndDigest(
                image, config.LocalPort, config.PublicHostname, out var repo, out var digest))
            {
                protectedSet.Add((repo, digest));
                return;
            }

            // Also protect any managed unhost/... repository digest even if the host changed (e.g., loopback -> HTTPS domain).
            if (string.IsNullOrWhiteSpace(image))
                return;
            var atIndex = image.IndexOf('@');
            if (atIndex <= 0)
                return;
            var digestPart = image[(atIndex + 1)..].Trim().ToLowerInvariant();
            if (digestPart.StartsWith("sha256:", StringComparison.Ordinal) &&
                digestPart.Length == 71 &&
                InternalRegistryNaming.TryExtractManagedRepositoryPath(image[..atIndex], out var managedRepo))
            {
                protectedSet.Add((managedRepo, digestPart));
            }
        }

        // 0. Protect every in-flight freshly pushed digest before deployment commits.
        foreach (var (repo, digest) in coordinator.ListInFlightDigests())
            protectedSet.Add((repo, digest));

        // 1. Protect every tracked SwarmApplication's current PinnedSpec image across all clusters.
        var specs = await store.ListAllTrackedApplicationSpecsAsync(cancellationToken);
        foreach (var rawSpec in specs)
        {
            try
            {
                var spec = JsonSerializer.Deserialize(rawSpec, ApplicationJsonContext.Default.DockerServiceSpec);
                TryAddImageReference(spec?.TaskTemplate?.ContainerSpec?.Image);
            }
            catch (JsonException)
            {
                // Ignore malformed historical spec.
            }
        }

        // 2. Protect every live Swarm service Spec AND PreviousSpec image across local and connected remote clusters.
        string[] unreachableClusters = [];
        if (agentAccessProvider is not null)
        {
            var liveScan = await agentAccessProvider.ListLiveClusterServiceImagesAsync(cancellationToken);
            unreachableClusters = liveScan.UnreachableClusters;
            foreach (var liveImage in liveScan.Images)
                TryAddImageReference(liveImage);
        }

        // 3. Protect active deployments and the latest rollbackKeepCount distinct succeeded deployment images per app.
        var deployments = await store.ListAllDeploymentImagesAsync(cancellationToken);
        foreach (var group in deployments.GroupBy(d => (d.SwarmId, d.ApplicationName)))
        {
            foreach (var active in group.Where(d => d.Status is "pending" or "deploying" or "recovering"))
                TryAddImageReference(active.Image);

            var distinctSucceededImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dep in group
                .Where(d => string.Equals(d.Status, "succeeded", StringComparison.Ordinal))
                .OrderByDescending(d => d.ConfigVersion))
            {
                TryAddImageReference(dep.Image);
                if (!string.IsNullOrWhiteSpace(dep.Image))
                    distinctSucceededImages.Add(dep.Image);
                if (distinctSucceededImages.Count >= rollbackKeepCount)
                    break;
            }
        }

        // 4. Protect the latest N pushed builds per app and any build inside the grace window.
        var builds = await store.ListAllPushedBuildDigestsAsync(cancellationToken);
        foreach (var group in builds.GroupBy(b => (b.SwarmId, b.ApplicationName)))
        {
            var ordered = group.OrderByDescending(b => b.CreatedAt).ToArray();
            for (var i = 0; i < ordered.Length; i++)
            {
                var build = ordered[i];
                if (i < keepCount || build.CreatedAt >= graceCutoffMs)
                {
                    if (InternalRegistryNaming.TryExtractManagedRepositoryPath(build.TargetRepository, out var managedRepo))
                    {
                        protectedSet.Add((managedRepo, build.ImageDigest.ToLowerInvariant()));
                    }
                }
            }
        }

        return (protectedSet, unreachableClusters);
    }

    private InternalRegistryContainerSpec BuildContainerSpec(InternalRegistryConfig config, bool attachToSwarmOverlay) =>
        new(
            LocalPort: config.LocalPort,
            Username: config.Username,
            PasswordBcryptHash: config.PasswordBcryptHash,
            Image: options.Image,
            AttachToSwarmIngressOverlay: attachToSwarmOverlay,
            PreviousUsername: config.PreviousUsername,
            PreviousPasswordBcryptHash: config.PreviousPasswordBcryptHash);

    private async Task WaitForProbeReadyAsync(
        Uri endpoint,
        string username,
        string password,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + options.StartupProbeTimeout;
        string? lastError = null;
        while (true)
        {
            var probe = await registryClient.ProbeAsync(endpoint, username, password, cancellationToken);
            if (probe.Reachable)
                return;

            lastError = probe.Error;
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new ApplicationProblem(
                    503,
                    lastError ?? "The UnHost internal container registry did not respond on /v2/ in time.");
            }

            await Task.Delay(250, cancellationToken);
        }
    }

    private async Task UpsertCaddyRouteAsync(string publicHostname, CancellationToken cancellationToken)
    {
        if (caddy is null)
            throw new ApplicationProblem(503, "Local Caddy ingress service is unavailable.");

        try
        {
            await caddy.EnsureServerAsync(CaddyService.IngressServer, [":443"], cancellationToken);
            var route = new CaddyRoute(
                InternalRegistryManager.CaddyRouteId,
                [new([publicHostname])],
                [CaddyHandler.ReverseProxy([new CaddyUpstream($"{InternalRegistryManager.RegistryAlias}:{InternalRegistryManager.RegistryContainerPort}")])]);
            await caddy.UpsertRouteAsync(CaddyService.IngressServer, route, cancellationToken, allowExisting: true);
        }
        catch (HttpRequestException ex)
        {
            var status = ex.StatusCode is { } code && (int)code is >= 400 and < 500 ? (int)code : 502;
            throw new ApplicationProblem(
                status,
                $"Could not configure Caddy HTTPS route for '{publicHostname}': {ex.Message}");
        }
    }

    private async Task TryDeleteCaddyRouteAsync(CancellationToken cancellationToken)
    {
        if (caddy is null)
            return;

        try
        {
            await caddy.DeleteIngressRouteIfPresentAsync(InternalRegistryManager.CaddyRouteId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Could not remove Caddy route for internal registry (Caddy may not be provisioned).");
        }
    }

    private async Task<(bool Active, string? Error)> CheckCaddyRouteStatusAsync(
        InternalRegistryConfig config,
        CancellationToken cancellationToken)
    {
        if (!config.Enabled || string.IsNullOrWhiteSpace(config.PublicHostname) || !config.ManageCaddyRoute)
            return (false, null);

        if (caddy is null)
            return (false, "Local Caddy ingress service is unavailable.");

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var route = await caddy.GetRouteAsync(InternalRegistryManager.CaddyRouteId, timeout.Token);
            var (hostname, port) = ManagedRoute.Parse(route);
            if (!string.Equals(hostname, config.PublicHostname, StringComparison.OrdinalIgnoreCase) ||
                port != InternalRegistryManager.RegistryContainerPort)
            {
                return (false, "Caddy route for the internal registry is out of sync. Click Provision / Repair.");
            }
            return (true, null);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return (false, "Caddy route for the internal registry is not configured yet. Click Provision / Repair.");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return (false, $"Could not verify Caddy route: {ex.Message}");
        }
    }

    private string UnprotectPassword(InternalRegistryConfig config)
    {
        try
        {
            return protector.Unprotect(config.EncryptedPassword);
        }
        catch (CryptographicException)
        {
            throw new ApplicationProblem(
                422,
                "The stored internal registry password could not be decrypted. Rotate internal registry credentials in Registries.");
        }
    }

    private static string GeneratePassword()
    {
        // 32 random bytes -> 43 base64url chars (well within bcrypt's 72-byte input limit).
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        var password = Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
        if (System.Text.Encoding.UTF8.GetByteCount(password) > 72)
            throw new InvalidOperationException("Generated internal registry password exceeded bcrypt's 72-byte limit.");
        return password;
    }

    private static string GenerateRotatedUsername()
    {
        Span<byte> bytes = stackalloc byte[4];
        RandomNumberGenerator.Fill(bytes);
        return $"{InternalRegistryNaming.DefaultUsername}-{Convert.ToHexString(bytes).ToLowerInvariant()}";
    }

    private static int ValidateLocalPort(int port) =>
        port is >= 1024 and <= 65535
            ? port
            : throw new ApplicationProblem(400, "Internal registry local port must be between 1024 and 65535.");

    private static int ValidateRetentionKeepCount(int count) =>
        count is >= 1 and <= 100
            ? count
            : throw new ApplicationProblem(400, "Retention keep count must be between 1 and 100 builds per application.");

    private static int ValidateGcIntervalHours(int hours) =>
        hours is >= 1 and <= 168
            ? hours
            : throw new ApplicationProblem(400, "Garbage collection interval must be between 1 and 168 hours.");
}
