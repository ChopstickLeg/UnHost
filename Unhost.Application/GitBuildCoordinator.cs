using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Unhost.Application.Models.Database;
using Unhost.Application.Models.DTO.Request;
using Unhost.Application.Models.DTO.Response;
using Unhost.Docker;
using Unhost.Docker.Models;
using Unhost.Git;
using Unhost.GitHub;
using Unhost.Registry;

namespace Unhost.Application;

public interface ISwarmApplicationsResolver
{
    Task<SwarmApplications> ResolveAsync(
        IServiceProvider scopedServices,
        string? clusterId,
        string swarmId,
        CancellationToken cancellationToken);
}

public enum CancelBuildResult
{
    NotActive,
    Canceled,
    AlreadyDeploying
}

public enum WebhookSlotResult
{
    ReservedNow,
    QueuedLatest,
    Superseded,
    Busy
}

public sealed record QueuedWebhookPush(
    string SwarmId,
    string ApplicationName,
    string? ClusterId,
    string CommitSha,
    string BranchName,
    string DeliveryId,
    string TriggerSummary,
    string GitHubAppId,
    long GitHubInstallationId,
    long GitHubRepositoryId,
    string ServiceId,
    long Sequence);

[JsonSerializable(typeof(QueuedWebhookPush))]
internal partial class QueuedWebhookPushJsonContext : JsonSerializerContext;

public sealed record GitBuildTimeoutOptions(
    TimeSpan? CloneTimeout = null,
    TimeSpan? BuildTimeout = null,
    TimeSpan? PushTimeout = null,
    TimeSpan? DeployTimeout = null)
{
    public TimeSpan EffectiveCloneTimeout => CloneTimeout ?? TimeSpan.FromMinutes(5);
    public TimeSpan EffectiveBuildTimeout => BuildTimeout ?? TimeSpan.FromMinutes(30);
    public TimeSpan EffectivePushTimeout => PushTimeout ?? TimeSpan.FromMinutes(15);
    public TimeSpan EffectiveDeployTimeout => DeployTimeout ?? TimeSpan.FromMinutes(3);
}

public sealed class GitBuildExecutionPlan
{
    public required string BuildId { get; init; }
    public required string SwarmId { get; init; }
    public required string ApplicationName { get; init; }
    public string? ClusterId { get; init; }
    public required bool IsNewApplication { get; init; }
    public string? ExistingServiceId { get; init; }
    public string? NewApplicationKind { get; init; }
    public ulong? NewApplicationReplicas { get; init; }
    public EnvironmentVariableInput[]? InitialEnvironmentVariables { get; init; }
    public InitialSecretInput[]? InitialSecrets { get; set; }
    public string? InitialStorageNodeId { get; init; }
    public VolumeMountInput[]? InitialVolumes { get; init; }
    public required NormalizedGitRepository Repository { get; init; }
    public required string GitRef { get; init; }
    public string? DisplayGitRef { get; init; }
    public required string DockerfilePath { get; init; }
    public required string BuildContext { get; init; }
    public required string TargetRepository { get; init; }
    public bool UseInternalRegistry { get; init; }
    public string? GitUsername { get; init; }
    public string? GitToken { get; set; }
    public string? GitHubAppId { get; init; }
    public long? GitHubInstallationId { get; init; }
    public long? GitHubRepositoryId { get; init; }
    public string? GitHubRepositoryFullName { get; init; }
    public bool AutoDeployEnabled { get; init; }
    public string? AutoDeployBranch { get; init; }
    public string Trigger { get; init; } = "git_deploy";
    public string? WebhookDeliveryId { get; init; }
    public string? TriggerSummary { get; init; }
    public RegistryCredentials.ResolvedBuildRegistryAuth RegistryAuth { get; set; }

    public override string ToString() => nameof(GitBuildExecutionPlan);
}

public sealed record GitBuildStreamEvent(
    string EventType,
    GitBuildLogEvent? Log = null,
    GitBuildStageEvent? Stage = null,
    GitBuildResponse? FinalBuild = null);

public sealed class GitBuildCoordinator : IDisposable
{
    public const int MaxPersistedLogBytes = 512 * 1024;
    public const int MaxSubscriberLogQueue = 256;
    private const int MaxUnpersistedTerminalSnapshots = 32;
    private static readonly TimeSpan LogFlushInterval = TimeSpan.FromMilliseconds(1500);
    private static readonly int[] TerminalPersistRetryDelaysMs = [100, 250, 500, 1000, 2000];

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IGitRepositoryCloner _cloner;
    private readonly IImageBuilder _builder;
    private readonly ISwarmApplicationsResolver _swarmResolver;
    private readonly ILogger<GitBuildCoordinator> _logger;
    private readonly GitBuildTimeoutOptions _timeouts;
    private readonly string _workspaceRoot;

    private readonly ConcurrentDictionary<string, ActiveBuildRun> _activeById = new(StringComparer.Ordinal);
    private readonly Lock _slotLock = new();
    private readonly Dictionary<(string SwarmId, string ApplicationName), string> _activeByApp = new();
    private readonly Dictionary<string, string> _activeGitHubAppByBuild = new(StringComparer.Ordinal);
    private readonly Dictionary<(string SwarmId, string ApplicationName), QueuedWebhookPush> _pendingWebhookPushes = new();
    private readonly Dictionary<(string SwarmId, string ApplicationName), long> _highestAcceptedWebhookSequence = new();
    private readonly SemaphoreSlim _pendingWebhookPersistGate = new(1, 1);
    private long _webhookSequence = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000L;
    private readonly Lock _terminalFallbackLock = new();
    private readonly Dictionary<string, GitBuildResponse> _unpersistedTerminals = new(StringComparer.Ordinal);
    private readonly Queue<string> _unpersistedTerminalOrder = new();
    private readonly CancellationTokenSource _shutdownCts = new();

    public GitBuildCoordinator(
        IServiceScopeFactory scopeFactory,
        IGitRepositoryCloner cloner,
        IImageBuilder builder,
        ISwarmApplicationsResolver swarmResolver,
        ILogger<GitBuildCoordinator> logger,
        GitBuildTimeoutOptions? timeouts = null,
        string? workspaceRoot = null)
    {
        _scopeFactory = scopeFactory;
        _cloner = cloner;
        _builder = builder;
        _swarmResolver = swarmResolver;
        _logger = logger;
        _timeouts = timeouts ?? new GitBuildTimeoutOptions();
        _workspaceRoot = workspaceRoot ?? Path.Combine(Path.GetTempPath(), "unhost-git-builds");
    }

    public long NextWebhookSequence() => Interlocked.Increment(ref _webhookSequence);

    public bool HasActiveBuild(string swarmId, string applicationName)
    {
        lock (_slotLock)
            return _activeByApp.ContainsKey((swarmId, applicationName));
    }

    public bool HasActiveBuildsForGitHubApp(string appConnectionId)
    {
        if (string.IsNullOrWhiteSpace(appConnectionId))
            return false;

        lock (_slotLock)
        {
            foreach (var activeAppId in _activeGitHubAppByBuild.Values)
            {
                if (string.Equals(activeAppId, appConnectionId, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
    }

    public string? GetActiveBuildId(string swarmId, string applicationName)
    {
        lock (_slotLock)
            return _activeByApp.TryGetValue((swarmId, applicationName), out var buildId) ? buildId : null;
    }

    public bool TryReserveApplicationSlot(
        string swarmId,
        string applicationName,
        string buildId,
        string? gitHubAppId = null)
    {
        lock (_slotLock)
        {
            if (!_activeByApp.TryAdd((swarmId, applicationName), buildId))
                return false;
            if (!string.IsNullOrWhiteSpace(gitHubAppId))
                _activeGitHubAppByBuild[buildId] = gitHubAppId;
            return true;
        }
    }

    public bool TryReserveIfIdle(
        string swarmId,
        string applicationName,
        string buildId,
        string? gitHubAppId = null)
    {
        lock (_slotLock)
        {
            var key = (swarmId, applicationName);
            if (_activeByApp.ContainsKey(key))
                return false;

            _activeByApp[key] = buildId;
            if (!string.IsNullOrWhiteSpace(gitHubAppId))
                _activeGitHubAppByBuild[buildId] = gitHubAppId;
            return true;
        }
    }

    public WebhookSlotResult PublishCommittedWebhookPush(
        string swarmId,
        string applicationName,
        string buildId,
        QueuedWebhookPush queuedPush)
    {
        lock (_slotLock)
        {
            var key = (swarmId, applicationName);
            if (_highestAcceptedWebhookSequence.TryGetValue(key, out var highWater) &&
                queuedPush.Sequence < highWater)
            {
                return WebhookSlotResult.Superseded;
            }

            _highestAcceptedWebhookSequence[key] = queuedPush.Sequence;

            if (!_activeByApp.ContainsKey(key))
            {
                _activeByApp[key] = buildId;
                if (!string.IsNullOrWhiteSpace(queuedPush.GitHubAppId))
                    _activeGitHubAppByBuild[buildId] = queuedPush.GitHubAppId;
                return WebhookSlotResult.ReservedNow;
            }

            if (!_pendingWebhookPushes.TryGetValue(key, out var existing) || queuedPush.Sequence >= existing.Sequence)
            {
                _pendingWebhookPushes[key] = queuedPush;
            }
            return WebhookSlotResult.QueuedLatest;
        }
    }

    public void RecordAcceptedWebhookSequence(string swarmId, string applicationName, long sequence)
    {
        lock (_slotLock)
        {
            var key = (swarmId, applicationName);
            if (!_highestAcceptedWebhookSequence.TryGetValue(key, out var current) || sequence > current)
                _highestAcceptedWebhookSequence[key] = sequence;
        }
    }

    public void ClearPendingWebhookPush(string swarmId, string applicationName)
    {
        lock (_slotLock)
            _pendingWebhookPushes.Remove((swarmId, applicationName));
    }

    public bool IsPendingWebhookPushCurrent(string swarmId, string applicationName, long sequence)
    {
        lock (_slotLock)
        {
            return _pendingWebhookPushes.TryGetValue((swarmId, applicationName), out var current) &&
                current.Sequence == sequence;
        }
    }

    public SemaphoreSlim PendingWebhookPersistGate => _pendingWebhookPersistGate;

    public void ReleaseApplicationSlot(string swarmId, string applicationName, string buildId)
    {
        lock (_slotLock)
        {
            var key = (swarmId, applicationName);
            if (_activeByApp.TryGetValue(key, out var existing) && string.Equals(existing, buildId, StringComparison.Ordinal))
                _activeByApp.Remove(key);
            _activeGitHubAppByBuild.Remove(buildId);
        }
    }

    public void ReleaseApplicationSlotOrTransferNext(string swarmId, string applicationName, string buildId)
    {
        var nextQueued = ReleaseApplicationSlotAndTransferNext(swarmId, applicationName, buildId);
        if (nextQueued is { } handoff)
        {
            _ = Task.Run(() => DispatchQueuedWebhookPushAsync(handoff.Push, handoff.ReservedBuildId), CancellationToken.None);
        }
    }

    private (QueuedWebhookPush Push, string ReservedBuildId)? ReleaseApplicationSlotAndTransferNext(
        string swarmId,
        string applicationName,
        string buildId)
    {
        lock (_slotLock)
        {
            var key = (swarmId, applicationName);
            if (_activeByApp.TryGetValue(key, out var existing) && string.Equals(existing, buildId, StringComparison.Ordinal))
                _activeByApp.Remove(key);
            _activeGitHubAppByBuild.Remove(buildId);

            if (!_shutdownCts.IsCancellationRequested &&
                !_activeByApp.ContainsKey(key) &&
                _pendingWebhookPushes.Remove(key, out var next))
            {
                // Atomically transfer slot ownership to the pending push before releasing _slotLock
                // so a concurrent newer push queues behind this reserved handoff instead of racing ahead.
                var nextBuildId = Guid.NewGuid().ToString("N");
                _activeByApp[key] = nextBuildId;
                if (!string.IsNullOrWhiteSpace(next.GitHubAppId))
                    _activeGitHubAppByBuild[nextBuildId] = next.GitHubAppId;
                return (next, nextBuildId);
            }

            return null;
        }
    }

    public static string SerializeQueuedPush(QueuedWebhookPush push) =>
        JsonSerializer.Serialize(push, QueuedWebhookPushJsonContext.Default.QueuedWebhookPush);

    public static QueuedWebhookPush? DeserializeQueuedPush(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize(json, QueuedWebhookPushJsonContext.Default.QueuedWebhookPush);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task RecoverInterruptedBuildsAsync(CancellationToken cancellationToken)
    {
        var resumedPushes = new List<(QueuedWebhookPush Push, string ReservedBuildId)>();
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IGitBuildStore>();
            var finishedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var recovered = await store.MarkInterruptedBuildsFailedAsync(finishedAt, cancellationToken);
            if (recovered.Length > 0)
            {
                _logger.LogInformation("Marked {Count} interrupted Git build(s) as failed on startup.", recovered.Length);
                foreach (var build in recovered)
                {
                    if (string.Equals(build.Trigger, "github_push", StringComparison.Ordinal))
                    {
                        await RecordPreDeployWebhookFailureAsync(
                            build.SwarmId,
                            build.ApplicationName,
                            build.ClusterId,
                            build.Id,
                            build.ResolvedCommit ?? (GitBuildValidation.IsFullCommitSha(build.RequestedRef) ? build.RequestedRef : null),
                            build.DisplayGitRef ?? build.RequestedRef,
                            build.TriggerSummary,
                            build.FailedStage ?? build.CurrentStage,
                            build.ErrorMessage ?? "The build was interrupted when UnHost restarted.",
                            build.StartedAt ?? build.CreatedAt,
                            finishedAt);
                    }
                }
            }

            var gitHubStore = scope.ServiceProvider.GetService<IGitHubStore>();
            if (gitHubStore is not null)
            {
                var interruptedDeliveries = await gitHubStore.MarkStaleProcessingDeliveriesInterruptedAsync(
                    long.MaxValue, cancellationToken);
                if (interruptedDeliveries > 0)
                {
                    _logger.LogInformation("Marked {Count} interrupted GitHub webhook delivery record(s) retryable on startup.",
                        interruptedDeliveries);
                }

                var webhookSources = await gitHubStore.ListSourcesWithWebhookStateAsync(cancellationToken);
                foreach (var source in webhookSources)
                {
                    if (source.LastAcceptedWebhookSequence is { } watermark)
                    {
                        RecordAcceptedWebhookSequence(source.SwarmId, source.ApplicationName, watermark);
                    }

                    var queued = DeserializeQueuedPush(source.PendingWebhookPushJson);
                    if (queued is null)
                        continue;

                    var reservedBuildId = Guid.NewGuid().ToString("N");
                    if (TryReserveApplicationSlot(source.SwarmId, source.ApplicationName, reservedBuildId, queued.GitHubAppId))
                    {
                        resumedPushes.Add((queued, reservedBuildId));
                    }
                }
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _logger.LogWarning(error, "Could not reconcile interrupted Git builds on startup.");
        }

        TryDeleteDirectorySafely(_workspaceRoot);

        foreach (var (push, reservedBuildId) in resumedPushes)
        {
            _ = Task.Run(() => DispatchQueuedWebhookPushAsync(push, reservedBuildId), CancellationToken.None);
        }
    }

    public void StartBuild(GitBuild initialRecord, GitBuildExecutionPlan plan)
    {
        var run = new ActiveBuildRun(initialRecord, _shutdownCts.Token);
        _activeById[plan.BuildId] = run;
        _ = Task.Run(() => ExecuteBuildAsync(run, plan), CancellationToken.None);
    }

    public CancelBuildResult TryCancelBuild(string swarmId, string buildId)
    {
        if (!_activeById.TryGetValue(buildId, out var run) ||
            !string.Equals(run.SwarmId, swarmId, StringComparison.Ordinal))
        {
            return CancelBuildResult.NotActive;
        }

        return run.TryRequestCancel();
    }

    public bool TrySubscribe(string swarmId, string buildId, out GitBuildSubscription? subscription)
    {
        subscription = null;
        if (!_activeById.TryGetValue(buildId, out var run) ||
            !string.Equals(run.SwarmId, swarmId, StringComparison.Ordinal))
        {
            return false;
        }

        subscription = run.Subscribe();
        return true;
    }

    public GitBuildResponse? TryGetActiveSnapshot(string swarmId, string buildId)
    {
        if (_activeById.TryGetValue(buildId, out var run) &&
            string.Equals(run.SwarmId, swarmId, StringComparison.Ordinal))
        {
            return run.Snapshot();
        }

        lock (_terminalFallbackLock)
        {
            if (_unpersistedTerminals.TryGetValue(buildId, out var fallback) &&
                string.Equals(fallback.SwarmId, swarmId, StringComparison.Ordinal))
            {
                return fallback;
            }
        }

        return null;
    }

    private async Task ExecuteBuildAsync(ActiveBuildRun run, GitBuildExecutionPlan plan)
    {
        var redactor = new SecretRedactor();
        redactor.AddBasicCredentials(plan.GitUsername, plan.GitToken);
        redactor.AddBasicCredentials(plan.RegistryAuth.Username, plan.RegistryAuth.Secret);
        redactor.AddEncodedHeader(plan.RegistryAuth.PushAuthHeader);
        redactor.AddEncodedHeader(plan.RegistryAuth.BuildRegistryConfigHeader);
        if (plan.InitialSecrets is not null)
        {
            foreach (var secret in plan.InitialSecrets)
                redactor.AddSecret(secret.Value);
        }

        var workspaceDir = Path.Combine(_workspaceRoot, plan.BuildId);
        var repoDir = Path.Combine(workspaceDir, "repo");
        var tarPath = Path.Combine(workspaceDir, "context.tar");
        var currentStage = "clone";
        string? ephemeralBuildTag = null;
        string? resolvedCommitForFailure = null;
        string? mintedCloneToken = null;
        var lastFlush = DateTimeOffset.UtcNow;

        async Task AppendRedactedLogAsync(string stage, string line)
        {
            var sanitized = redactor.Redact(line);
            run.AppendLog(stage, sanitized);
            var now = DateTimeOffset.UtcNow;
            if (now - lastFlush >= LogFlushInterval)
            {
                lastFlush = now;
                await PersistSnapshotBestEffortAsync(run);
            }
        }

        try
        {
            Directory.CreateDirectory(workspaceDir);

            // Stage 1: Clone
            currentStage = "clone";
            run.TransitionStage("running", "clone", startedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (!string.IsNullOrWhiteSpace(plan.TriggerSummary))
                await AppendRedactedLogAsync("clone", $"Trigger: {plan.TriggerSummary}");
            await PersistSnapshotBestEffortAsync(run);

            var cloneUsername = plan.GitUsername;
            var cloneToken = plan.GitToken;
            if (!string.IsNullOrWhiteSpace(plan.GitHubAppId) && plan.GitHubInstallationId is { } installationId)
            {
                using var tokenScope = _scopeFactory.CreateScope();
                var gitHubApps = tokenScope.ServiceProvider.GetService<GitHubApps>()
                    ?? throw new ApplicationProblem(503, "GitHub App integration is not enabled.");
                mintedCloneToken = await gitHubApps.MintInstallationCloneTokenAsync(
                    plan.GitHubAppId, installationId, plan.GitHubRepositoryId, run.Token);
                cloneUsername = GitHubConstants.InstallationGitUsername;
                cloneToken = mintedCloneToken;
                redactor.AddBasicCredentials(cloneUsername, cloneToken);
            }

            string resolvedCommit;
            using (var cloneCts = CancellationTokenSource.CreateLinkedTokenSource(run.Token))
            {
                cloneCts.CancelAfter(_timeouts.EffectiveCloneTimeout);
                var cloneRequest = new GitCloneRequest(
                    plan.Repository.Url,
                    plan.Repository.Origin,
                    plan.Repository.IsLoopbackHttp,
                    plan.GitRef,
                    repoDir,
                    cloneUsername,
                    cloneToken);
                resolvedCommit = await _cloner.CloneAndResolveCommitAsync(
                    cloneRequest,
                    line => AppendRedactedLogAsync("clone", line),
                    cloneCts.Token);
            }

            resolvedCommitForFailure = resolvedCommit;
            run.SetResolvedCommit(resolvedCommit);
            await PersistSnapshotBestEffortAsync(run);

            // Stage 2: Build
            currentStage = "build";
            var shortCommit = resolvedCommit[..Math.Min(12, resolvedCommit.Length)];
            var tagSuffix = $"unhost-{shortCommit}-{plan.BuildId[..8]}";
            ephemeralBuildTag = $"{plan.TargetRepository}:{tagSuffix}";

            run.TransitionStage("running", "build");
            await AppendRedactedLogAsync("build", $"Preparing build context '{plan.BuildContext}' with Dockerfile '{plan.DockerfilePath}'...");
            await PersistSnapshotBestEffortAsync(run);

            var isInternalPush = plan.UseInternalRegistry || plan.RegistryAuth.IsManagedInternalRegistry;
            IDisposable? internalPushLease = null;
            IDisposable? inFlightDigestLease = null;
            string pushedDigest;
            string pinnedImage;
            string deployedServiceId;
            try
            {
                var buildRegistryConfigHeader = plan.RegistryAuth.BuildRegistryConfigHeader;
                var pushAuthHeader = plan.RegistryAuth.PushAuthHeader;
                InternalRegistryCoordinator? internalCoordinator = null;

                using (var buildCts = CancellationTokenSource.CreateLinkedTokenSource(run.Token))
                {
                    buildCts.CancelAfter(_timeouts.EffectiveBuildTimeout);
                    await BuildContextArchiver.CreateTarArchiveAsync(
                        repoDir,
                        plan.BuildContext,
                        plan.DockerfilePath,
                        tarPath,
                        buildCts.Token);

                    if (isInternalPush)
                    {
                        using var registryScope = _scopeFactory.CreateScope();
                        var internalRegistry = registryScope.ServiceProvider.GetService<InternalRegistryService>();
                        internalCoordinator = registryScope.ServiceProvider.GetService<InternalRegistryCoordinator>();

                        // Acquire push lease BEFORE BuildImageAsync so credential rotation or GC cannot
                        // invalidate internal base-image pulls during build, push, or deployment submission.
                        if (internalCoordinator is not null)
                        {
                            internalPushLease = await internalCoordinator.AcquirePushLeaseAsync(buildCts.Token);
                        }

                        if (internalRegistry is not null)
                        {
                            await AppendRedactedLogAsync("build", "Ensuring UnHost internal container registry is running...");
                            var ready = await internalRegistry.EnsureReadyAsync(buildCts.Token);
                            redactor.AddBasicCredentials(ready.Username, ready.Password);

                            if (!InternalRegistryNaming.MatchesInternalRegistry(
                                plan.TargetRepository, ready.LocalPort, ready.PublicHostname))
                            {
                                throw new ApplicationProblem(
                                    409,
                                    $"The UnHost internal container registry endpoint changed to '{ready.EffectiveHost}' while this build was running. Retry the build to push to the current endpoint.");
                            }

                            // Refresh BOTH build-stage (base image pull) and push-stage auth headers under
                            // the lease so a rotation while queued or cloning never breaks either stage.
                            var imageHost = RegistryAddress.ImageRegistryHost(plan.TargetRepository);
                            var dockerServer = RegistryAddress.ToDockerServerAddress(imageHost);
                            var refreshedConfig = new DockerRegistryAuthConfig(
                                ready.Username,
                                ready.Password,
                                dockerServer);
                            var refreshedPushHeader = refreshedConfig.EncodeHeader();
                            var refreshedBuildConfigHeader = DockerRegistryAuthConfig.EncodeRegistryConfigHeader(
                                new Dictionary<string, DockerRegistryAuthConfig>(StringComparer.Ordinal)
                                {
                                    [dockerServer] = refreshedConfig
                                });
                            redactor.AddEncodedHeader(refreshedPushHeader);
                            redactor.AddEncodedHeader(refreshedBuildConfigHeader);
                            pushAuthHeader = refreshedPushHeader;
                            buildRegistryConfigHeader = refreshedBuildConfigHeader;
                        }
                    }

                    await AppendRedactedLogAsync("build", $"Building image {ephemeralBuildTag} on configured builder ({_builder.Mode})...");
                    var labels = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["unhost.build.id"] = plan.BuildId,
                        ["unhost.git.commit"] = resolvedCommit,
                        ["unhost.application"] = plan.ApplicationName
                    };

                    await using var tarStream = new FileStream(
                        tarPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 64 * 1024, useAsync: true);
                    await _builder.BuildImageAsync(
                        tarStream,
                        plan.DockerfilePath,
                        ephemeralBuildTag,
                        labels,
                        buildRegistryConfigHeader,
                        line => AppendRedactedLogAsync("build", line),
                        buildCts.Token);
                }

                // Stage 3: Push
                currentStage = "push";
                run.TransitionStage("running", "push");

                using (var pushCts = CancellationTokenSource.CreateLinkedTokenSource(run.Token))
                {
                    pushCts.CancelAfter(_timeouts.EffectivePushTimeout);

                    await AppendRedactedLogAsync("push", $"Pushing {ephemeralBuildTag} to registry...");
                    await PersistSnapshotBestEffortAsync(run);

                    pushedDigest = await _builder.PushImageAsync(
                        plan.TargetRepository,
                        tagSuffix,
                        pushAuthHeader,
                        line => AppendRedactedLogAsync("push", line),
                        pushCts.Token);

                    pinnedImage = $"{plan.TargetRepository}@{pushedDigest}";
                    run.SetImageArtifact(pushedDigest, pinnedImage);
                    await AppendRedactedLogAsync("push", $"Pushed image digest {pinnedImage}.");

                    // Register the pushed digest in-memory and durably persist it while holding the
                    // internal push lease through deployment submission so neither GC nor endpoint
                    // changes can race between push and Swarm service deployment.
                    if (internalCoordinator is not null &&
                        InternalRegistryNaming.TryExtractManagedRepositoryPath(plan.TargetRepository, out var managedRepo))
                    {
                        inFlightDigestLease = internalCoordinator.RegisterInFlightDigest(managedRepo, pushedDigest);
                    }

                    if (!await TryPersistSnapshotWithRetryAsync(run))
                    {
                        throw new ApplicationProblem(
                            503,
                            "The pushed image digest could not be durably recorded in the database. Retry the build once storage is healthy.");
                    }
                }

                // Best-effort removal of ephemeral build tag on builder so Swarm nodes rely only on the registry.
                await _builder.RemoveImageTagAsync(ephemeralBuildTag, CancellationToken.None);
                ephemeralBuildTag = null;

                // Deployment commitment boundary: once we cross into Swarm deployment, user cancellation is rejected
                // so a build can never report "canceled" while Swarm deploys the service or skips Git source persistence.
                if (!run.TryEnterDeployCommitment())
                {
                    throw new OperationCanceledException();
                }

                // Stage 4: Deploy through existing image workflow
                currentStage = "deploy";
                run.TransitionStage("running", "deploy");
                await AppendRedactedLogAsync("deploy", $"Deploying {pinnedImage} to Swarm '{plan.SwarmId}'...");
                await PersistSnapshotBestEffortAsync(run);

                using (var deployCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token))
                {
                    deployCts.CancelAfter(_timeouts.EffectiveDeployTimeout);
                    deployedServiceId = await DeployPinnedImageAsync(plan, pinnedImage, resolvedCommit, deployCts.Token);
                }
            }
            finally
            {
                inFlightDigestLease?.Dispose();
                internalPushLease?.Dispose();
            }

            await AppendRedactedLogAsync("deploy", $"Deployment submitted for service '{deployedServiceId}'.");
            run.SetSuccess(deployedServiceId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            await PersistTerminalSnapshotWithRetryAsync(run);
        }
        catch (OperationCanceledException) when (run.WasCancelRequested || _shutdownCts.IsCancellationRequested)
        {
            var finishedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var reason = _shutdownCts.IsCancellationRequested
                ? "The build was interrupted because UnHost is shutting down."
                : $"Build was canceled during the {currentStage} stage.";
            await AppendRedactedLogAsync(currentStage, reason);
            run.SetCanceled(currentStage, reason, finishedAt);
            await PersistTerminalSnapshotWithRetryAsync(run);
            if (string.Equals(plan.Trigger, "github_push", StringComparison.Ordinal) && !plan.IsNewApplication)
            {
                await RecordPreDeployWebhookFailureAsync(
                    plan.SwarmId, plan.ApplicationName, plan.ClusterId, plan.BuildId,
                    resolvedCommitForFailure ?? (GitBuildValidation.IsFullCommitSha(plan.GitRef) ? plan.GitRef : null),
                    plan.DisplayGitRef ?? plan.GitRef, plan.TriggerSummary, currentStage, reason,
                    run.Snapshot().StartedAt, finishedAt);
            }
        }
        catch (OperationCanceledException)
        {
            var finishedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var reason = $"The {currentStage} stage timed out.";
            await AppendRedactedLogAsync(currentStage, $"ERROR: {reason}");
            run.SetFailure(currentStage, reason, finishedAt);
            await PersistTerminalSnapshotWithRetryAsync(run);
            if (string.Equals(plan.Trigger, "github_push", StringComparison.Ordinal) && !plan.IsNewApplication)
            {
                await RecordPreDeployWebhookFailureAsync(
                    plan.SwarmId, plan.ApplicationName, plan.ClusterId, plan.BuildId,
                    resolvedCommitForFailure ?? (GitBuildValidation.IsFullCommitSha(plan.GitRef) ? plan.GitRef : null),
                    plan.DisplayGitRef ?? plan.GitRef, plan.TriggerSummary, currentStage, reason,
                    run.Snapshot().StartedAt, finishedAt);
            }
        }
        catch (Exception error)
        {
            var finishedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var rawMessage = error switch
            {
                ApplicationProblem problem => problem.Message,
                DockerOperationException dockerError => dockerError.Message,
                GitOperationException gitError => gitError.Message,
                GitHubOperationException gitHubError => gitHubError.Message,
                _ => $"The {currentStage} stage failed unexpectedly."
            };
            var safeMessage = redactor.Redact(rawMessage);
            await AppendRedactedLogAsync(currentStage, $"ERROR ({currentStage}): {safeMessage}");
            _logger.LogWarning("Git build {BuildId} failed at stage {Stage}: {Message}",
                plan.BuildId, currentStage, safeMessage);
            run.SetFailure(currentStage, safeMessage, finishedAt);
            await PersistTerminalSnapshotWithRetryAsync(run);
            if (string.Equals(plan.Trigger, "github_push", StringComparison.Ordinal) && !plan.IsNewApplication)
            {
                await RecordPreDeployWebhookFailureAsync(
                    plan.SwarmId, plan.ApplicationName, plan.ClusterId, plan.BuildId,
                    resolvedCommitForFailure ?? (GitBuildValidation.IsFullCommitSha(plan.GitRef) ? plan.GitRef : null),
                    plan.DisplayGitRef ?? plan.GitRef, plan.TriggerSummary, currentStage, safeMessage,
                    run.Snapshot().StartedAt, finishedAt);
            }
        }
        finally
        {
            // Clear any in-memory secrets immediately.
            plan.GitToken = null;
            mintedCloneToken = null;
            plan.InitialSecrets = null;
            plan.RegistryAuth = default;

            if (ephemeralBuildTag is not null)
            {
                await _builder.RemoveImageTagAsync(ephemeralBuildTag, CancellationToken.None);
            }

            TryDeleteDirectorySafely(workspaceDir);

            // Release the application slot and remove from active map BEFORE broadcasting "done",
            // so a client reacting immediately to the SSE "done" event reads the persisted SQLite
            // state and can immediately start a follow-up build without racing on the slot lock.
            var nextQueued = ReleaseApplicationSlotAndTransferNext(plan.SwarmId, plan.ApplicationName, plan.BuildId);
            _activeById.TryRemove(KeyValuePair.Create(plan.BuildId, run));
            run.CompleteAndNotifyDone();
            run.Dispose();

            if (nextQueued is { } handoff)
            {
                _ = Task.Run(() => DispatchQueuedWebhookPushAsync(handoff.Push, handoff.ReservedBuildId), CancellationToken.None);
            }
        }
    }

    private async Task<string> DeployPinnedImageAsync(
        GitBuildExecutionPlan plan,
        string pinnedImage,
        string resolvedCommit,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var services = scope.ServiceProvider;
        var apps = await _swarmResolver.ResolveAsync(services, plan.ClusterId, plan.SwarmId, cancellationToken);
        var deploymentSource = new DeploymentSourceMetadata(
            Trigger: plan.Trigger,
            GitCommit: resolvedCommit,
            GitRef: plan.DisplayGitRef ?? plan.GitRef,
            GitBuildId: plan.BuildId,
            Notes: plan.TriggerSummary);

        if (plan.IsNewApplication)
        {
            var createRequest = new CreateServiceRequest
            {
                Name = plan.ApplicationName,
                Kind = plan.NewApplicationKind ?? "web",
                Image = pinnedImage,
                RegistryCredentialId = plan.RegistryAuth.CredentialId,
                Mode = new DockerServiceMode
                {
                    Replicated = new DockerReplicatedService { Replicas = plan.NewApplicationReplicas ?? 1 }
                },
                EnvironmentVariables = plan.InitialEnvironmentVariables,
                Secrets = plan.InitialSecrets,
                StorageNodeId = plan.InitialStorageNodeId,
                Volumes = plan.InitialVolumes
            };

            var created = await apps.CreateAsync(
                plan.SwarmId, createRequest, registryAuth: null, cancellationToken,
                deploymentSource: deploymentSource);

            // Persist the application's Git source now that the application exists in the cluster.
            var gitStore = services.GetRequiredService<IGitBuildStore>();
            var gitProtector = services.GetRequiredService<IGitSecretProtector>();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var encryptedGitSecret = !string.IsNullOrEmpty(plan.GitToken)
                ? gitProtector.Protect(plan.GitToken, plan.SwarmId, plan.ApplicationName, plan.Repository.Origin)
                : null;

            var persistedTargetRepo = plan.UseInternalRegistry ? string.Empty : plan.TargetRepository;
            var existingSource = await gitStore.FindSourceAsync(plan.SwarmId, plan.ApplicationName, CancellationToken.None);
            if (existingSource is null)
            {
                gitStore.AddSource(new ApplicationGitSource
                {
                    SwarmId = plan.SwarmId,
                    ApplicationName = plan.ApplicationName,
                    RepositoryUrl = plan.Repository.Url,
                    DefaultRef = plan.GitRef,
                    DockerfilePath = plan.DockerfilePath,
                    BuildContext = plan.BuildContext,
                    TargetRepository = persistedTargetRepo,
                    UseInternalRegistry = plan.UseInternalRegistry,
                    RegistryCredentialId = plan.RegistryAuth.CredentialId,
                    GitUsername = plan.GitUsername,
                    EncryptedGitSecret = encryptedGitSecret,
                    GitHubAppId = plan.GitHubAppId,
                    GitHubInstallationId = plan.GitHubInstallationId,
                    GitHubRepositoryId = plan.GitHubRepositoryId,
                    GitHubRepositoryFullName = plan.GitHubRepositoryFullName,
                    AutoDeployEnabled = plan.AutoDeployEnabled,
                    AutoDeployBranch = plan.AutoDeployBranch,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
            else
            {
                existingSource.RepositoryUrl = plan.Repository.Url;
                existingSource.DefaultRef = plan.GitRef;
                existingSource.DockerfilePath = plan.DockerfilePath;
                existingSource.BuildContext = plan.BuildContext;
                existingSource.TargetRepository = persistedTargetRepo;
                existingSource.UseInternalRegistry = plan.UseInternalRegistry;
                existingSource.RegistryCredentialId = plan.RegistryAuth.CredentialId;
                existingSource.GitUsername = plan.GitUsername;
                existingSource.EncryptedGitSecret = encryptedGitSecret;
                existingSource.GitHubAppId = plan.GitHubAppId;
                existingSource.GitHubInstallationId = plan.GitHubInstallationId;
                existingSource.GitHubRepositoryId = plan.GitHubRepositoryId;
                existingSource.GitHubRepositoryFullName = plan.GitHubRepositoryFullName;
                existingSource.AutoDeployEnabled = plan.AutoDeployEnabled;
                existingSource.AutoDeployBranch = plan.AutoDeployBranch;
                existingSource.UpdatedAt = now;
            }

            await gitStore.SaveAsync(CancellationToken.None);
            return created.Id;
        }

        // Update existing managed application through the exact image update workflow.
        var targetLookup = plan.ExistingServiceId ?? plan.ApplicationName;
        var updateSpec = new DockerServiceSpec
        {
            TaskTemplate = new DockerServiceTaskTemplate
            {
                ContainerSpec = new DockerServiceContainerSpec
                {
                    Image = pinnedImage
                }
            }
        };

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var inspected = await apps.InspectAsync(plan.SwarmId, targetLookup, cancellationToken);
            if (!inspected.Managed || inspected.Version is not { } liveVersion ||
                inspected.RolloutStatus is "pending" or "missing" or "removing")
            {
                throw new ApplicationProblem(409,
                    $"Application '{plan.ApplicationName}' is no longer running in this Swarm cluster.");
            }

            try
            {
                await apps.UpdateAsync(
                    plan.SwarmId,
                    inspected.Id,
                    liveVersion,
                    updateSpec,
                    registryAuthFrom: null,
                    rollback: null,
                    registryAuth: null,
                    cancellationToken,
                    registryCredentialId: plan.RegistryAuth.CredentialId ?? string.Empty,
                    deploymentSource: deploymentSource);
                return inspected.Id;
            }
            catch (ApplicationProblem problem) when (problem.StatusCode == 409 && attempt == 0)
            {
                // Retry once if the service version incremented concurrently (e.g., an operator scaled it mid-build).
                targetLookup = inspected.Id;
            }
        }

        throw new ApplicationProblem(409, "The application changed concurrently during deployment. Retry the build.");
    }

    private async Task DispatchQueuedWebhookPushAsync(QueuedWebhookPush queued, string reservedBuildId)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var gitBuilds = scope.ServiceProvider.GetRequiredService<GitBuilds>();
            await gitBuilds.StartQueuedWebhookPushAsync(queued, reservedBuildId, _shutdownCts.Token);
        }
        catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
        {
            ReleaseApplicationSlot(queued.SwarmId, queued.ApplicationName, reservedBuildId);
        }
        catch (Exception error)
        {
            ReleaseApplicationSlotOrTransferNext(queued.SwarmId, queued.ApplicationName, reservedBuildId);
            _logger.LogWarning(error,
                "Could not start queued GitHub push build for {SwarmId}/{App} (commit {Commit}).",
                queued.SwarmId, queued.ApplicationName, queued.CommitSha);
        }
    }

    internal async Task RecordPreDeployWebhookFailureAsync(
        string swarmId,
        string applicationName,
        string? clusterId,
        string? buildId,
        string? commitSha,
        string? branchName,
        string? triggerSummary,
        string failedStage,
        string errorMessage,
        long? startedAt,
        long finishedAt,
        bool alreadyHoldsSwarmGate = false)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var services = scope.ServiceProvider;
            var deploymentStore = services.GetService<IApplicationDeploymentStore>();
            var appStore = services.GetService<ISwarmApplicationStore>();
            var gate = services.GetService<ApplicationMutationGate>();
            if (deploymentStore is null || appStore is null || gate is null)
                return;

            var swarmGate = alreadyHoldsSwarmGate ? null : gate.ForSwarm(swarmId);
            if (swarmGate is not null)
                await swarmGate.WaitAsync(CancellationToken.None);
            try
            {
                var app = await appStore.FindAsync(swarmId, applicationName, CancellationToken.None);
                if (app is null)
                    return;

                if (!string.IsNullOrEmpty(buildId))
                {
                    var latest = await deploymentStore.FindLatestAsync(swarmId, applicationName, CancellationToken.None);
                    if (latest is not null && string.Equals(latest.GitBuildId, buildId, StringComparison.Ordinal))
                        return;
                }

                var maxVersion = await deploymentStore.MaxConfigVersionAsync(swarmId, applicationName, CancellationToken.None);
                var safeReason = string.IsNullOrWhiteSpace(errorMessage)
                    ? $"GitHub push build failed during the {failedStage} stage."
                    : $"Build failed during {failedStage}: {errorMessage}";
                if (safeReason.Length > 300)
                    safeReason = safeReason[..297] + "...";

                deploymentStore.Add(new ApplicationDeployment
                {
                    Id = Guid.NewGuid().ToString("N"),
                    SwarmId = swarmId,
                    ApplicationName = applicationName,
                    IntentId = app.IntentId,
                    ServiceId = app.ServiceId,
                    ClusterId = clusterId,
                    ConfigVersion = maxVersion + 1,
                    Trigger = "github_push",
                    Image = null,
                    ImageDigest = null,
                    GitCommit = commitSha,
                    GitRef = branchName,
                    GitBuildId = buildId,
                    RegistryCredentialId = app.RegistryCredentialId,
                    SpecSnapshotJson = "{}",
                    DesiredReplicas = 0,
                    Status = "failed",
                    FailureReason = safeReason,
                    RecoveryStatus = "none",
                    RecoveryMessage = "Build failed before modifying the running service.",
                    Notes = triggerSummary,
                    CreatedAt = startedAt ?? finishedAt,
                    FinishedAt = finishedAt
                });
                await deploymentStore.SaveAsync(CancellationToken.None);
            }
            finally
            {
                swarmGate?.Release();
            }
        }
        catch (Exception error)
        {
            _logger.LogDebug(error,
                "Could not record failed GitHub push build {BuildId} in deployment history for {SwarmId}/{App}.",
                buildId, swarmId, applicationName);
        }
    }

    private async Task<bool> TryPersistSnapshotWithRetryAsync(ActiveBuildRun run)
    {
        var snapshot = run.Snapshot();
        for (var attempt = 0; attempt <= TerminalPersistRetryDelaysMs.Length; attempt++)
        {
            if (await TryPersistSnapshotAsync(snapshot))
                return true;

            if (attempt < TerminalPersistRetryDelaysMs.Length)
            {
                try
                {
                    await Task.Delay(TerminalPersistRetryDelaysMs[attempt], CancellationToken.None);
                }
                catch { }
            }
        }
        return false;
    }

    private async Task PersistTerminalSnapshotWithRetryAsync(ActiveBuildRun run)
    {
        if (await TryPersistSnapshotWithRetryAsync(run))
            return;

        var snapshot = run.Snapshot();
        // Retain the terminal snapshot in a bounded in-memory fallback cache so reads still observe
        // the true terminal state if SQLite remains temporarily unwritable.
        _logger.LogError("Could not persist terminal state for Git build {BuildId} after retries; retaining in-memory fallback.", snapshot.Id);
        lock (_terminalFallbackLock)
        {
            if (!_unpersistedTerminals.ContainsKey(snapshot.Id))
            {
                while (_unpersistedTerminalOrder.Count >= MaxUnpersistedTerminalSnapshots)
                {
                    var evicted = _unpersistedTerminalOrder.Dequeue();
                    _unpersistedTerminals.Remove(evicted);
                }
                _unpersistedTerminalOrder.Enqueue(snapshot.Id);
            }
            _unpersistedTerminals[snapshot.Id] = snapshot;
        }
    }

    private Task PersistSnapshotBestEffortAsync(ActiveBuildRun run) =>
        TryPersistSnapshotAsync(run.Snapshot());

    private async Task<bool> TryPersistSnapshotAsync(GitBuildResponse snapshot)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IGitBuildStore>();
            var entity = await store.FindBuildAsync(snapshot.Id, CancellationToken.None);
            if (entity is null)
                return true;

            entity.Status = snapshot.Status;
            entity.CurrentStage = snapshot.CurrentStage;
            entity.FailedStage = snapshot.FailedStage;
            entity.ResolvedCommit = snapshot.ResolvedCommit;
            entity.ImageDigest = snapshot.ImageDigest;
            entity.ImageReference = snapshot.ImageReference;
            entity.ServiceId = snapshot.ServiceId;
            entity.ErrorMessage = snapshot.ErrorMessage;
            entity.LogText = snapshot.Logs;
            entity.LogTruncated = snapshot.LogTruncated;
            entity.StartedAt = snapshot.StartedAt;
            entity.FinishedAt = snapshot.FinishedAt;
            await store.SaveAsync(CancellationToken.None);
            lock (_terminalFallbackLock)
            {
                _unpersistedTerminals.Remove(snapshot.Id);
            }
            return true;
        }
        catch (Exception error)
        {
            _logger.LogDebug(error, "Build state persistence failed for build {BuildId}.", snapshot.Id);
            return false;
        }
    }

    /// <summary>
    /// Recursively deletes a workspace directory without ever following symlinks or modifying files outside it.
    /// </summary>
    public static void TryDeleteDirectorySafely(string path)
    {
        try
        {
            var root = new DirectoryInfo(path);
            if (!root.Exists)
                return;

            DeleteDirectoryRecursiveNoFollow(root);
        }
        catch
        {
            // Ignore cleanup errors on transient workspace directories.
        }
    }

    private static void DeleteDirectoryRecursiveNoFollow(DirectoryInfo dir)
    {
        if (IsReparsePointOrSymlink(dir))
        {
            dir.Delete();
            return;
        }

        foreach (var entry in dir.EnumerateFileSystemInfos())
        {
            try
            {
                if (IsReparsePointOrSymlink(entry))
                {
                    // Remove only the symlink entry itself; never traverse into or modify its target.
                    entry.Delete();
                }
                else if (entry is DirectoryInfo subDir)
                {
                    DeleteDirectoryRecursiveNoFollow(subDir);
                }
                else
                {
                    if ((entry.Attributes & FileAttributes.ReadOnly) != 0)
                        entry.Attributes &= ~FileAttributes.ReadOnly;
                    entry.Delete();
                }
            }
            catch
            {
                // Continue best-effort cleanup of remaining entries.
            }
        }

        if ((dir.Attributes & FileAttributes.ReadOnly) != 0)
            dir.Attributes &= ~FileAttributes.ReadOnly;
        dir.Delete(recursive: false);
    }

    private static bool IsReparsePointOrSymlink(FileSystemInfo entry) =>
        entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0;

    public void Dispose()
    {
        try { _shutdownCts.Cancel(); } catch { }
        _shutdownCts.Dispose();
    }

    public sealed class GitBuildSubscription : IDisposable
    {
        private readonly ActiveBuildRun _owner;
        private readonly SubscriberSink _sink;
        private int _disposed;

        public GitBuildResponse InitialSnapshot { get; }
        public ChannelReader<GitBuildStreamEvent> Reader => _sink.Reader;

        internal GitBuildSubscription(
            ActiveBuildRun owner,
            GitBuildResponse initialSnapshot,
            SubscriberSink sink)
        {
            _owner = owner;
            InitialSnapshot = initialSnapshot;
            _sink = sink;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _owner.Unsubscribe(_sink);
            }
        }
    }

    internal sealed class SubscriberSink
    {
        private readonly Lock _lock = new();
        private readonly Queue<GitBuildLogEvent> _logQueue = new();
        private readonly Channel<GitBuildStreamEvent> _output = Channel.CreateBounded<GitBuildStreamEvent>(
            new BoundedChannelOptions(4) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });

        private GitBuildStageEvent? _pendingStage;
        private GitBuildResponse? _terminalBuild;
        private bool _droppedLogs;
        private bool _dropNoticeEmitted;
        private bool _closed;
        private bool _pumpScheduled;

        public ChannelReader<GitBuildStreamEvent> Reader => _output.Reader;

        public void EnqueueLog(GitBuildLogEvent log)
        {
            lock (_lock)
            {
                if (_closed || _terminalBuild is not null)
                    return;

                if (_logQueue.Count >= MaxSubscriberLogQueue)
                {
                    _droppedLogs = true;
                }
                else
                {
                    _logQueue.Enqueue(log);
                }

                SchedulePumpLocked();
            }
        }

        public void EnqueueStage(GitBuildStageEvent stage)
        {
            lock (_lock)
            {
                if (_closed || _terminalBuild is not null)
                    return;

                _pendingStage = stage;
                SchedulePumpLocked();
            }
        }

        public void Complete(GitBuildResponse finalBuild)
        {
            lock (_lock)
            {
                if (_closed)
                    return;

                _terminalBuild = finalBuild;
                SchedulePumpLocked();
            }
        }

        public void Close()
        {
            lock (_lock)
            {
                _closed = true;
                _logQueue.Clear();
                _pendingStage = null;
            }
            _output.Writer.TryComplete();
        }

        private void SchedulePumpLocked()
        {
            if (_pumpScheduled)
                return;
            _pumpScheduled = true;
            _ = Task.Run(PumpAsync);
        }

        private async Task PumpAsync()
        {
            while (true)
            {
                GitBuildStreamEvent? next = null;
                var completeChannel = false;

                lock (_lock)
                {
                    if (_closed)
                    {
                        _pumpScheduled = false;
                        return;
                    }

                    if (_pendingStage is { } stage)
                    {
                        _pendingStage = null;
                        next = new GitBuildStreamEvent("stage", Stage: stage);
                    }
                    else if (_logQueue.Count > 0)
                    {
                        next = new GitBuildStreamEvent("log", Log: _logQueue.Dequeue());
                    }
                    else if (_droppedLogs && !_dropNoticeEmitted)
                    {
                        _dropNoticeEmitted = true;
                        next = new GitBuildStreamEvent("log", Log: new GitBuildLogEvent(
                            "system",
                            "[Live log output was throttled for a slow client; refresh the build to read persisted logs.]"));
                    }
                    else if (_terminalBuild is { } finalBuild)
                    {
                        _closed = true;
                        next = new GitBuildStreamEvent("done", FinalBuild: finalBuild);
                        completeChannel = true;
                    }
                    else
                    {
                        _pumpScheduled = false;
                        return;
                    }
                }

                try
                {
                    await _output.Writer.WriteAsync(next);
                }
                catch
                {
                    Close();
                    return;
                }

                if (completeChannel)
                {
                    _output.Writer.TryComplete();
                    return;
                }
            }
        }
    }

    internal sealed class ActiveBuildRun : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly CancellationTokenSource _cts;
        private readonly List<SubscriberSink> _subscribers = [];
        private readonly StringBuilder _logs = new();
        private int _logBytes;
        private bool _logTruncated;
        private bool _cancelRequested;
        private bool _deployCommitted;
        private bool _completed;

        private readonly string _id;
        private readonly string _swarmId;
        private readonly string _applicationName;
        private readonly string _repositoryUrl;
        private readonly string _requestedRef;
        private readonly string _dockerfilePath;
        private readonly string _buildContext;
        private readonly string _targetRepository;
        private readonly string? _registryCredentialId;
        private readonly string? _registryCredentialName;
        private readonly string _trigger;
        private readonly string? _webhookDeliveryId;
        private readonly string? _triggerSummary;
        private readonly long _createdAt;

        private string _status;
        private string _currentStage;
        private string? _resolvedCommit;
        private string? _failedStage;
        private string? _imageDigest;
        private string? _imageReference;
        private string? _serviceId;
        private string? _errorMessage;
        private long? _startedAt;
        private long? _finishedAt;

        public string BuildId => _id;
        public string SwarmId => _swarmId;
        public CancellationToken Token => _cts.Token;
        public bool WasCancelRequested => Volatile.Read(ref _cancelRequested);

        public ActiveBuildRun(GitBuild initial, CancellationToken shutdownToken)
        {
            _cts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
            _id = initial.Id;
            _swarmId = initial.SwarmId;
            _applicationName = initial.ApplicationName;
            _repositoryUrl = initial.RepositoryUrl;
            _requestedRef = initial.RequestedRef;
            _dockerfilePath = initial.DockerfilePath;
            _buildContext = initial.BuildContext;
            _targetRepository = initial.TargetRepository;
            _registryCredentialId = initial.RegistryCredentialId;
            _registryCredentialName = initial.RegistryCredentialName;
            _trigger = initial.Trigger;
            _webhookDeliveryId = initial.WebhookDeliveryId;
            _triggerSummary = initial.TriggerSummary;
            _createdAt = initial.CreatedAt;
            _status = initial.Status;
            _currentStage = initial.CurrentStage;
            _startedAt = initial.StartedAt;
        }

        public bool TryEnterDeployCommitment()
        {
            lock (_gate)
            {
                if (_cancelRequested)
                    return false;
                _deployCommitted = true;
                return true;
            }
        }

        public CancelBuildResult TryRequestCancel()
        {
            lock (_gate)
            {
                if (_completed)
                    return CancelBuildResult.NotActive;
                if (_deployCommitted)
                    return CancelBuildResult.AlreadyDeploying;
                _cancelRequested = true;
            }

            try { _cts.Cancel(); } catch { }
            return CancelBuildResult.Canceled;
        }

        public void TransitionStage(string status, string stage, long? startedAt = null)
        {
            lock (_gate)
            {
                _status = status;
                _currentStage = stage;
                if (startedAt.HasValue && !_startedAt.HasValue)
                    _startedAt = startedAt;
                var stageEvent = CreateStageEventLocked();
                foreach (var sub in _subscribers)
                    sub.EnqueueStage(stageEvent);
            }
        }

        public void SetResolvedCommit(string commit)
        {
            lock (_gate)
            {
                _resolvedCommit = commit;
                var stageEvent = CreateStageEventLocked();
                foreach (var sub in _subscribers)
                    sub.EnqueueStage(stageEvent);
            }
        }

        public void SetImageArtifact(string digest, string reference)
        {
            lock (_gate)
            {
                _imageDigest = digest;
                _imageReference = reference;
                var stageEvent = CreateStageEventLocked();
                foreach (var sub in _subscribers)
                    sub.EnqueueStage(stageEvent);
            }
        }

        public void AppendLog(string stage, string sanitizedLine)
        {
            lock (_gate)
            {
                var lineWithNewline = sanitizedLine + "\n";
                var bytes = Encoding.UTF8.GetByteCount(lineWithNewline);
                if (_logBytes + bytes <= MaxPersistedLogBytes)
                {
                    _logs.Append(lineWithNewline);
                    _logBytes += bytes;
                }
                else
                {
                    _logTruncated = true;
                }

                var logEvent = new GitBuildLogEvent(stage, sanitizedLine);
                foreach (var sub in _subscribers)
                    sub.EnqueueLog(logEvent);
            }
        }

        public void SetSuccess(string serviceId, long finishedAt)
        {
            lock (_gate)
            {
                _status = "succeeded";
                _currentStage = "completed";
                _failedStage = null;
                _errorMessage = null;
                _serviceId = serviceId;
                _finishedAt = finishedAt;
            }
        }

        public void SetFailure(string failedStage, string errorMessage, long finishedAt)
        {
            lock (_gate)
            {
                _status = "failed";
                _currentStage = failedStage;
                _failedStage = failedStage;
                _errorMessage = errorMessage;
                _finishedAt = finishedAt;
            }
        }

        public void SetCanceled(string stage, string errorMessage, long finishedAt)
        {
            lock (_gate)
            {
                _status = "canceled";
                _currentStage = stage;
                _failedStage = stage;
                _errorMessage = errorMessage;
                _finishedAt = finishedAt;
            }
        }

        public void CompleteAndNotifyDone()
        {
            lock (_gate)
            {
                if (_completed)
                    return;
                _completed = true;
                var snap = CreateSnapshotLocked();
                foreach (var sub in _subscribers)
                    sub.Complete(snap);
                _subscribers.Clear();
            }
        }

        public GitBuildResponse Snapshot()
        {
            lock (_gate)
            {
                return CreateSnapshotLocked();
            }
        }

        public GitBuildSubscription Subscribe()
        {
            var sink = new SubscriberSink();
            lock (_gate)
            {
                var snap = CreateSnapshotLocked();
                if (_completed)
                {
                    sink.Complete(snap);
                }
                else
                {
                    _subscribers.Add(sink);
                }

                return new GitBuildSubscription(this, snap, sink);
            }
        }

        public void Unsubscribe(SubscriberSink sink)
        {
            lock (_gate)
            {
                _subscribers.Remove(sink);
            }
            sink.Close();
        }

        private GitBuildStageEvent CreateStageEventLocked() => new(
            _status,
            _currentStage,
            _resolvedCommit,
            _imageDigest,
            _imageReference,
            _serviceId,
            _failedStage,
            _errorMessage,
            _startedAt,
            _finishedAt);

        private GitBuildResponse CreateSnapshotLocked() => new(
            _id,
            _swarmId,
            _applicationName,
            _repositoryUrl,
            _requestedRef,
            _resolvedCommit,
            _dockerfilePath,
            _buildContext,
            _targetRepository,
            _registryCredentialId,
            _registryCredentialName,
            _status,
            _currentStage,
            _failedStage,
            _imageDigest,
            _imageReference,
            _serviceId,
            _errorMessage,
            _logs.ToString(),
            _logTruncated,
            _createdAt,
            _startedAt,
            _finishedAt,
            _trigger,
            _webhookDeliveryId,
            _triggerSummary);

        public void Dispose() => _cts.Dispose();
    }
}
