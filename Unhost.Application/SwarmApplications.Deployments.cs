using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Unhost.Application.Models.Database;
using Unhost.Application.Models.DTO.Request;
using Unhost.Application.Models.DTO.Response;
using Unhost.Caddy;
using Unhost.Docker;
using Unhost.Docker.Models;
using static Unhost.Docker.SwarmServices;

namespace Unhost.Application;

public sealed partial class SwarmApplications
{
    private const int DefaultDeploymentHistoryLimit = 50;
    private const int MaxDiagnosticLength = 300;
    private const long AmbiguousDispatchGraceMs = 5000;
    private static readonly DeploymentTrackingOptions DefaultDeploymentOptions = new();
    private DeploymentTrackingOptions DeploymentOptions => deploymentOptions ?? DefaultDeploymentOptions;

    public async Task<ApplicationDeploymentHistoryResponse> ListDeploymentsAsync(
        string swarm, string id, CancellationToken cancellation)
    {
        if (deploymentStore is null)
            return new ApplicationDeploymentHistoryResponse(null, null, []);

        var (appName, intentId, liveService) = await ResolveManagedApplicationForReadAsync(swarm, id, cancellation);
        if (liveService is not null)
        {
            var application = await store.FindAsync(swarm, appName, cancellation);
            if (application is not null && IsOwned(application, liveService))
            {
                await TryPromoteReadyDeploymentOnReadAsync(swarm, application, liveService, cancellation);
            }
        }

        var deployments = await deploymentStore.ListAsync(swarm, appName, DefaultDeploymentHistoryLimit, cancellation);
        var lastWorking = await deploymentStore.FindLastWorkingAsync(swarm, appName, intentId, beforeConfigVersion: null, cancellation);
        var lastWorkingId = lastWorking?.Id;
        var responses = deployments
            .Select(d => DeploymentSnapshots.ToResponse(d, lastWorkingId))
            .ToArray();
        var latestResponse = responses.Length > 0 ? responses[0] : null;
        var lastWorkingResponse = lastWorking is not null
            ? DeploymentSnapshots.ToResponse(lastWorking, lastWorkingId)
            : null;
        return new ApplicationDeploymentHistoryResponse(latestResponse, lastWorkingResponse, responses);
    }

    public async Task<ApplicationDeploymentResponse> GetDeploymentAsync(
        string swarm, string id, string deploymentId, CancellationToken cancellation)
    {
        if (deploymentStore is null)
            throw new ApplicationProblem(404, "Deployment history is unavailable.");

        var (appName, intentId, liveService) = await ResolveManagedApplicationForReadAsync(swarm, id, cancellation);
        if (liveService is not null)
        {
            var application = await store.FindAsync(swarm, appName, cancellation);
            if (application is not null && IsOwned(application, liveService))
            {
                await TryPromoteReadyDeploymentOnReadAsync(swarm, application, liveService, cancellation);
            }
        }

        var entity = await deploymentStore.FindForApplicationAsync(swarm, appName, deploymentId, cancellation)
            ?? throw new ApplicationProblem(404, "The requested deployment was not found for this application.");
        var lastWorking = await deploymentStore.FindLastWorkingAsync(swarm, appName, intentId, beforeConfigVersion: null, cancellation);
        return DeploymentSnapshots.ToResponse(entity, lastWorking?.Id);
    }

    public async Task<RedeployDeploymentResponse> RedeployDeploymentAsync(
        string swarm,
        string id,
        string deploymentId,
        ulong version,
        RedeployDeploymentRequest? request,
        CancellationToken cancellation)
    {
        if (deploymentStore is null)
            throw new ApplicationProblem(503, "Deployment history is not enabled.");

        var swarmGate = gate.ForSwarm(swarm);
        await swarmGate.WaitAsync(cancellation);
        var credentialGateHeld = false;
        try
        {
            await CheckClusterAsync(swarm, cancellation);
            var service = await GetManagedAsync(swarm, id, cancellation);
            if (version != service.Version?.Index)
                throw new ApplicationProblem(409, "The application changed. Refresh it before redeploying a previous version.");

            var appName = service.Spec.Name!;
            var intentId = service.Spec.Labels![IntentLabel];
            var application = await store.FindAsync(swarm, appName, cancellation)
                ?? throw new ApplicationProblem(404, "The application record was not found.");

            var target = await deploymentStore.FindForApplicationAsync(swarm, appName, deploymentId, cancellation)
                ?? throw new ApplicationProblem(404, "The requested deployment was not found for this application.");

            if (!string.Equals(target.Status, "succeeded", StringComparison.Ordinal))
            {
                throw new ApplicationProblem(409,
                    $"Deployment v{target.ConfigVersion} did not succeed (status: {target.Status}). Choose a previous successful version to redeploy.");
            }

            var snapshot = DeploymentSnapshots.Deserialize(target.SpecSnapshotJson)
                ?? throw new ApplicationProblem(422, $"Deployment v{target.ConfigVersion} does not have a restorable configuration snapshot.");

            var needsSecretsLookup =
                snapshot.Secrets is { Length: > 0 } ||
                service.Spec.TaskTemplate?.ContainerSpec?.Secrets is { Length: > 0 };
            var liveSwarmSecrets = needsSecretsLookup
                ? await LoadApplicationSecretsAsync(swarm, appName, intentId, cancellation)
                : new Dictionary<string, DockerSecret>(StringComparer.Ordinal);

            var resolvedSecrets = DeploymentSnapshots.ResolveSecrets(
                snapshot.Secrets,
                service.Spec,
                liveSwarmSecrets,
                keepCurrentSecrets: request?.KeepCurrentSecrets == true);

            if (resolvedSecrets.MissingSecretError is { } missingSecretError)
                throw new ApplicationProblem(409, missingSecretError);

            var targetCredentialId = string.IsNullOrWhiteSpace(target.RegistryCredentialId)
                ? null
                : target.RegistryCredentialId.Trim();

            var needsCredentialGate =
                targetCredentialId is not null ||
                HasCredentialLabelMismatch(swarm, application, service) ||
                !string.IsNullOrWhiteSpace(application.RegistryCredentialId) ||
                !string.IsNullOrWhiteSpace(application.PreviousRegistryCredentialId) ||
                !string.IsNullOrWhiteSpace(application.PendingRegistryCredentialId) ||
                application.PendingUpdateVersion is not null;

            if (needsCredentialGate)
            {
                await gate.CredentialGate.WaitAsync(cancellation);
                credentialGateHeld = true;
            }

            if (HasCredentialLabelMismatch(swarm, application, service))
            {
                await SyncCredentialFromSpecLabelAsync(application, service, cancellation);
            }

            RegistryCredentials.ResolvedRegistryAuth resolvedAuth;
            string? headerToSend;
            string? effectiveAuthFrom;
            if (targetCredentialId is not null)
            {
                if (registries is null)
                    throw new ApplicationProblem(422, "The registry credential for that version is no longer available.");

                resolvedAuth = await registries.ResolveAuthForImageAsync(
                    targetCredentialId, null, snapshot.Image, cancellation);
                headerToSend = resolvedAuth.EncodedHeader;
                effectiveAuthFrom = null;
            }
            else
            {
                resolvedAuth = registries is not null
                    ? await registries.ResolveAuthForImageAsync(null, null, snapshot.Image, cancellation)
                    : default;
                headerToSend = !string.IsNullOrWhiteSpace(resolvedAuth.EncodedHeader)
                    ? resolvedAuth.EncodedHeader
                    : DockerRegistryAuthConfig.EmptyHeader;
                effectiveAuthFrom = null;
            }

            var restoredLabels = StampLabels(
                service.Spec.Labels,
                appName,
                service.Spec.Labels.GetValueOrDefault(KindLabel) ?? snapshot.Kind ?? "web",
                swarm,
                intentId);
            if (!string.IsNullOrWhiteSpace(resolvedAuth.CredentialId))
                restoredLabels[RegistryCredentialLabel] = resolvedAuth.CredentialId;
            else
                restoredLabels.Remove(RegistryCredentialLabel);

            var restoredSpec = DeploymentSnapshots.ApplyToLiveSpec(
                service.Spec,
                snapshot,
                resolvedSecrets.References,
                restoredLabels,
                forceUpdateIfUnchanged: true);

            // Preserve existing ingress attachment if published; mounts/volumes are already preserved by ApplyToLiveSpec.
            var ingress = IngressAttachment(service, ManagedRoute.RouteId(service.Id));
            if (ingress is not null)
                restoredSpec = AttachIngress(restoredSpec, ingress);

            restoredSpec = await docker.PinImageAsync(
                restoredSpec,
                resolvedAuth.EncodedHeader,
                cancellation,
                resolvedAuth.CredentialName,
                verifyDigest: true);

            if (DockerService.MeasureServiceSpecBytes(restoredSpec) > 15 * 1024 * 1024)
                throw new ApplicationProblem(413, "Application specification exceeds the 15 MiB limit.");

            await CheckClusterAsync(swarm, cancellation);

            await PreparePreUpdateDeploymentStateAsync(swarm, application, service, liveSwarmSecrets, cancellation);

            var previousReplicas = service.Spec.Mode?.Replicated?.Replicas ?? 1;
            var desiredReplicas = restoredSpec.Mode?.Replicated?.Replicas ?? 1;
            var willRollout = previousReplicas > 0 && desiredReplicas > 0;
            var oldCredentialId = application.RegistryCredentialId;
            var nextCredentialId = resolvedAuth.CredentialId;
            var priorPendingCredentialId = application.PendingRegistryCredentialId;
            var priorPendingVersion = application.PendingUpdateVersion;
            var priorPendingExpectsRollout = application.PendingExpectsRollout;
            var priorPendingExpiresAt = application.PendingExpiresAt;
            var prePersistedPending = false;
            if (!string.Equals(nextCredentialId, oldCredentialId, StringComparison.Ordinal))
            {
                application.PendingRegistryCredentialId = nextCredentialId;
                application.PendingUpdateVersion = checked((long)version);
                application.PendingExpectsRollout = willRollout;
                application.PendingExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeMilliseconds();
                await store.SaveAsync(cancellation);
                gate.MarkApplicationsDirty();
                prePersistedPending = true;
            }

            var hadPriorBaseline = gate.UpdateBaselines.TryGetValue((swarm, service.Id), out var priorBaseline);
            var recordedBaseline = false;
            if (willRollout && oldCredentialId is not null &&
                !string.Equals(oldCredentialId, nextCredentialId, StringComparison.Ordinal) &&
                service.UpdateStatus?.StartedAt is { } priorStartedAt)
            {
                gate.UpdateBaselines[(swarm, service.Id)] = priorStartedAt;
                recordedBaseline = true;
            }

            var hasEvictedSecrets = HasEvictedPreviousSecrets(service, restoredSpec);
            var hasIntroducedSecrets = HasIntroducedSecrets(service, restoredSpec);
            var trackSecretTransition = hasEvictedSecrets || hasIntroducedSecrets;
            var (prePersistedSecretHold, priorSecretHold) = await PrepareEvictingUpdateHoldAsync(
                application, trackSecretTransition, cancellation);

            var notes = resolvedSecrets.Notes.Length > 0 ? string.Join(" ", resolvedSecrets.Notes) : null;
            var (createdDeployment, supersededPriors) = await BeginDeploymentAttemptAsync(
                swarm: swarm,
                application: application,
                serviceId: service.Id,
                spec: restoredSpec,
                swarmSecrets: liveSwarmSecrets,
                trigger: "redeploy",
                registryCredentialId: nextCredentialId,
                previousServiceVersion: checked((long)version),
                baselineUpdateStartedAt: willRollout ? service.UpdateStatus?.StartedAt?.ToUnixTimeMilliseconds() : null,
                source: new DeploymentSourceMetadata("redeploy", target.GitCommit, target.GitRef, target.GitBuildId),
                sourceDeploymentId: target.Id,
                sourceConfigVersion: target.ConfigVersion,
                notes: notes,
                cancellation: cancellation);

            DockerServiceUpdateResponse result;
            try
            {
                result = await docker.UpdateServiceAsync(
                    service.Id, version, restoredSpec, effectiveAuthFrom,
                    rollback: null, registryAuth: headerToSend, cancellationToken: CancellationToken.None);
            }
            catch (HttpRequestException error) when (error.StatusCode is { } status && (int)status is >= 400 and < 500)
            {
                await RecordDefinitiveDispatchFailureAsync(createdDeployment, error, supersededPriors);
                if (prePersistedPending)
                {
                    application.PendingRegistryCredentialId = priorPendingCredentialId;
                    application.PendingUpdateVersion = priorPendingVersion;
                    application.PendingExpectsRollout = priorPendingExpectsRollout;
                    application.PendingExpiresAt = priorPendingExpiresAt;
                    await store.SaveAsync(CancellationToken.None);
                }

                if (prePersistedSecretHold)
                    await SetSecretHoldAsync(application, priorSecretHold, CancellationToken.None);

                if (recordedBaseline)
                {
                    if (hadPriorBaseline)
                        gate.UpdateBaselines[(swarm, service.Id)] = priorBaseline;
                    else
                        gate.UpdateBaselines.TryRemove((swarm, service.Id), out _);
                }
                throw;
            }
            catch
            {
                if (trackSecretTransition)
                    await RefreshEvictingUpdateHoldAsync(swarm, appName, application, priorSecretHold);
                throw;
            }

            if (!string.Equals(application.RegistryCredentialId, nextCredentialId, StringComparison.Ordinal) ||
                application.PendingRegistryCredentialId is not null ||
                application.PendingUpdateVersion is not null ||
                application.PendingExpectsRollout ||
                application.PendingExpiresAt is not null ||
                application.PreservedPreviousSpec is not null)
            {
                var nextPrevious = willRollout && !string.Equals(oldCredentialId, nextCredentialId, StringComparison.Ordinal)
                    ? oldCredentialId
                    : null;
                application.RegistryCredentialId = nextCredentialId;
                application.PreviousRegistryCredentialId = nextPrevious;
                application.PendingRegistryCredentialId = null;
                application.PendingUpdateVersion = null;
                application.PendingExpectsRollout = false;
                application.PendingExpiresAt = null;
                application.PreservedPreviousSpec = null;
                await store.SaveAsync(CancellationToken.None);
                if (nextPrevious is not null)
                    gate.MarkApplicationsDirty();

                if (nextPrevious is null || service.UpdateStatus?.StartedAt is null)
                    gate.UpdateBaselines.TryRemove((swarm, service.Id), out _);
            }

            if (trackSecretTransition || priorSecretHold is not null)
            {
                await ResolvePostUpdateSecretHoldAsync(
                    swarm, service, restoredSpec, service.Spec, application, priorSecretHold,
                    requireSettledRollout: hasIntroducedSecrets);
            }

            var lastWorking = await deploymentStore.FindLastWorkingAsync(swarm, appName, intentId, beforeConfigVersion: null, CancellationToken.None);
            var combinedWarnings = MergeWarnings(result.Warnings, resolvedSecrets.Notes);
            return new RedeployDeploymentResponse(
                DeploymentSnapshots.ToResponse(createdDeployment, lastWorking?.Id),
                combinedWarnings);
        }
        finally
        {
            if (credentialGateHeld)
                gate.CredentialGate.Release();
            swarmGate.Release();
        }
    }

    public async Task ReconcileDeploymentsAsync(
        ILogger logger, CancellationToken cancellation, string? expectedSwarmId = null)
    {
        if (deploymentStore is null)
            return;

        if (!await deploymentStore.HasActiveAsync(cancellation))
            return;

        DockerSwarmResponse swarm;
        try
        {
            swarm = await docker.GetSwarmAsync(cancellation);
        }
        catch (HttpRequestException error) when (DockerService.IsNotActiveSwarmManagerError(error))
        {
            return;
        }

        if (expectedSwarmId is not null && !string.Equals(swarm.Id, expectedSwarmId, StringComparison.Ordinal))
            return;

        if (!await clusters.ContainsAsync(swarm.Id, cancellation, isRemote))
            return;

        var activeForSwarm = await deploymentStore.ListActiveForSwarmAsync(swarm.Id, cancellation);
        if (activeForSwarm.Length == 0)
            return;

        var appNames = activeForSwarm
            .Select(d => d.ApplicationName)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        foreach (var appName in appNames)
        {
            cancellation.ThrowIfCancellationRequested();
            var swarmGate = gate.ForSwarm(swarm.Id);
            await swarmGate.WaitAsync(cancellation);
            try
            {
                var liveSwarm = await docker.GetSwarmAsync(cancellation);
                if (!string.Equals(liveSwarm.Id, expectedSwarmId ?? swarm.Id, StringComparison.Ordinal))
                    return;

                var activeList = await deploymentStore.ListActiveForApplicationAsync(swarm.Id, appName, cancellation);
                if (activeList.Length == 0)
                    continue;

                var now = NowMs();
                if (activeList.Length > 1)
                {
                    var newestVersion = activeList[^1].ConfigVersion;
                    for (var i = 0; i < activeList.Length - 1; i++)
                    {
                        var stale = activeList[i];
                        if (stale.Status == "deploying")
                        {
                            stale.Status = "superseded";
                            stale.Notes = AppendNote(stale.Notes, $"Superseded by deployment v{newestVersion}.");
                            stale.FinishedAt ??= now;
                        }
                        if (stale.RecoveryStatus == "recovering")
                        {
                            stale.RecoveryStatus = "superseded";
                            stale.RecoveryMessage = $"Superseded by deployment v{newestVersion}.";
                            stale.RecoveredAt ??= now;
                        }
                    }
                    await deploymentStore.SaveAsync(CancellationToken.None);
                }

                var current = activeList[^1];
                var application = await store.FindAsync(swarm.Id, appName, cancellation);
                if (application is null || application.Removing)
                {
                    MarkDeploymentAbandoned(current, "Application was removed.", now);
                    await deploymentStore.SaveAsync(CancellationToken.None);
                    continue;
                }

                if (!string.Equals(application.IntentId, current.IntentId, StringComparison.Ordinal))
                {
                    MarkDeploymentAbandoned(current, "Application was replaced.", now);
                    await deploymentStore.SaveAsync(CancellationToken.None);
                    continue;
                }

                var lookupId = application.ServiceId ?? current.ServiceId ?? appName;
                var live = await docker.InspectIfPresentAsync(lookupId, cancellation);
                if (live is null || !IsOwned(application, live))
                {
                    if (application.ServiceId is null && current.Trigger is "deploy" or "git_deploy")
                    {
                        if (now - current.CreatedAt >= (long)DeploymentOptions.RolloutTimeout.TotalMilliseconds)
                        {
                            current.Status = "failed";
                            current.FailureReason = "The Docker service did not finish creating before the rollout timeout.";
                            current.RecoveryStatus = "skipped";
                            current.RecoveryMessage = "No previous working version exists to restore.";
                            current.FinishedAt = now;
                            await deploymentStore.SaveAsync(CancellationToken.None);
                        }
                        continue;
                    }

                    MarkDeploymentAbandoned(current, "The Docker service is no longer present in this Swarm cluster.", now);
                    await deploymentStore.SaveAsync(CancellationToken.None);
                    continue;
                }

                if (current.ServiceId != live.Id)
                {
                    current.ServiceId = live.Id;
                }

                var tasks = (await docker.ListTasksAsync(live.Id, cancellation))
                    .Where(task => task.ServiceId == live.Id)
                    .ToArray();

                var snapshot = DeploymentSnapshots.Deserialize(current.SpecSnapshotJson);
                var needsSecrets =
                    snapshot?.Secrets is { Length: > 0 } ||
                    live.Spec.TaskTemplate?.ContainerSpec?.Secrets is { Length: > 0 } ||
                    tasks.Any(t => string.Equals(t.Status?.State, "running", StringComparison.Ordinal) &&
                        t.Spec?.ContainerSpec?.Secrets is { Length: > 0 });
                IReadOnlyDictionary<string, DockerSecret> swarmSecrets = needsSecrets
                    ? await LoadApplicationSecretsAsync(swarm.Id, appName, application.IntentId, cancellation)
                    : new Dictionary<string, DockerSecret>(StringComparer.Ordinal);

                if (current.Status == "deploying")
                {
                    await EvaluateDeployingAsync(swarm.Id, application, live, tasks, swarmSecrets, current, snapshot, logger, cancellation);
                }
                else if (current.Status == "failed" && current.RecoveryStatus == "recovering")
                {
                    await EvaluateRecoveringAsync(swarm.Id, application, live, tasks, swarmSecrets, current, logger, cancellation);
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error) when (error is ApplicationProblem or HttpRequestException or JsonException or TimeoutException)
            {
                logger.LogDebug("Could not evaluate active deployment for {ApplicationName}: {ErrorType}",
                    appName, error.GetType().Name);
            }
            finally
            {
                swarmGate.Release();
            }
        }
    }

    private async Task EvaluateDeployingAsync(
        string swarm,
        SwarmApplication application,
        DockerServiceListItem live,
        DockerSwarmTask[] tasks,
        IReadOnlyDictionary<string, DockerSecret> swarmSecrets,
        ApplicationDeployment deployment,
        DeploymentSpecSnapshot? snapshot,
        ILogger logger,
        CancellationToken cancellation)
    {
        var now = NowMs();
        if (snapshot is null)
        {
            deployment.Status = "failed";
            deployment.FailureReason = "Deployment configuration snapshot is unreadable.";
            deployment.RecoveryStatus = "skipped";
            deployment.FinishedAt = now;
            await deploymentStore!.SaveAsync(CancellationToken.None);
            return;
        }

        var isUpdate = deployment.PreviousServiceVersion is not null;
        if (isUpdate && live.Version?.Index is { } liveVer && liveVer <= (ulong)deployment.PreviousServiceVersion!.Value)
        {
            // Pre-persisted update has not been reflected in Docker yet (either in-flight or an ambiguous dispatch that never committed).
            var dispatchGraceMs = Math.Min(AmbiguousDispatchGraceMs, (long)DeploymentOptions.RolloutTimeout.TotalMilliseconds);
            var minWaitMs = Math.Max((long)DeploymentOptions.MinFailureAge.TotalMilliseconds, dispatchGraceMs);
            if (now - deployment.CreatedAt >= minWaitMs)
            {
                deployment.Status = "failed";
                deployment.FailureReason = "The service update did not commit to Docker Swarm.";
                deployment.RecoveryStatus = "none";
                deployment.RecoveryMessage = "The running service was not modified.";
                deployment.FinishedAt = now;

                // Resume any prior active rollout or recovery that was optimistically superseded by this
                // uncommitted replacement attempt so monitoring continues for the live rollout.
                await RestorePriorsSupersededByUncommittedAsync(swarm, application, deployment);
                await deploymentStore!.SaveAsync(CancellationToken.None);
            }
            return;
        }

        if (!DeploymentSnapshots.SpecMatchesSnapshot(live.Spec, snapshot, swarmSecrets, checkForceUpdate: isUpdate))
        {
            var updateState = live.UpdateStatus?.State;
            if (updateState is "rollback_started" or "rollback_completed" or "rollback_paused")
            {
                await HandleSwarmNativeRollbackAsync(swarm, application, live, tasks, swarmSecrets, deployment, logger, cancellation);
                return;
            }

            deployment.Status = "superseded";
            deployment.Notes = AppendNote(deployment.Notes, "Service configuration changed before rollout completed.");
            deployment.FinishedAt = now;
            await deploymentStore!.SaveAsync(CancellationToken.None);
            return;
        }

        var hasStaleUpdateBaseline = isUpdate &&
            deployment.BaselineUpdateStartedAt is { } baselineMs &&
            live.UpdateStatus is not null &&
            live.UpdateStatus.StartedAt?.ToUnixTimeMilliseconds() == baselineMs;
        var effectiveUpdateState = hasStaleUpdateBaseline ? null : live.UpdateStatus?.State;
        var allowsRollbackCompleted = string.Equals(deployment.Trigger, "rollback", StringComparison.Ordinal);
        var desiredReplicas = live.ServiceStatus?.DesiredTasks ?? live.Spec.Mode?.Replicated?.Replicas ?? snapshot.Replicas;

        // Storage-only (and mount/placement-only) updates do not change DeploymentSnapshots fields,
        // so Swarm's native rollback still matches the snapshot. Handle native rollback states directly
        // instead of waiting for rollout timeout and triggering a redundant restart.
        if (!allowsRollbackCompleted &&
            desiredReplicas > 0 &&
            effectiveUpdateState is "rollback_started" or "rollback_completed" or "rollback_paused")
        {
            await HandleSwarmNativeRollbackAsync(swarm, application, live, tasks, swarmSecrets, deployment, logger, cancellation);
            return;
        }

        var matchLiveStorage = string.Equals(deployment.Trigger, "volume_update", StringComparison.Ordinal);
        var (convergedSlots, activeSlotFailures, allRunningMatch) = EvaluateTasksForSnapshot(
            live, tasks, snapshot, swarmSecrets, deployment.CreatedAt,
            relaxedSecrets: false, checkForceUpdate: true, matchLiveStorage: matchLiveStorage);

        // Do not mark an update ready while Swarm still reports the pre-update UpdateStatus baseline.
        var canConsiderReady = !hasStaleUpdateBaseline || desiredReplicas == 0;
        var updateNotInProgress = effectiveUpdateState is not ("updating" or "paused" or "rollback_started" or "rollback_paused") &&
            (allowsRollbackCompleted || effectiveUpdateState != "rollback_completed");
        var isReady = canConsiderReady && updateNotInProgress &&
            IsReadyForSnapshot(desiredReplicas, live, convergedSlots, allRunningMatch);

        if (isReady)
        {
            deployment.Status = "succeeded";
            deployment.FinishedAt = now;
            await deploymentStore!.SaveAsync(CancellationToken.None);
            return;
        }

        // Check failure triggers (respecting MinFailureAge).
        var ageMs = now - deployment.CreatedAt;
        if (ageMs < (long)DeploymentOptions.MinFailureAge.TotalMilliseconds)
            return;

        string? failureReason = null;
        var storageWaitingReason = await GetStorageWaitingReasonAsync(swarm, live.Spec, tasks, cancellation);
        if (effectiveUpdateState is "paused" or "rollback_paused")
        {
            failureReason = storageWaitingReason ?? BuildFailureReason(live, activeSlotFailures, "Swarm paused the update due to a rollout or readiness failure.");
        }
        else if (desiredReplicas > 0 && convergedSlots < desiredReplicas && activeSlotFailures.Length >= 2)
        {
            failureReason = storageWaitingReason ?? BuildFailureReason(live, activeSlotFailures, "Replacement tasks failed readiness checks.");
        }
        else if (ageMs >= (long)DeploymentOptions.RolloutTimeout.TotalMilliseconds)
        {
            failureReason = storageWaitingReason ?? BuildTimeoutFailureReason(
                activeSlotFailures,
                $"Rollout timed out after {(int)DeploymentOptions.RolloutTimeout.TotalSeconds}s waiting for tasks to become ready.");
        }

        if (failureReason is null)
            return;

        if (storageWaitingReason is not null)
        {
            // Keep the service pinned on its storage node instead of rolling back onto an unavailable node.
            deployment.Status = "failed";
            deployment.FailureReason = storageWaitingReason;
            deployment.RecoveryStatus = "skipped";
            deployment.RecoveryMessage = "Automatic recovery was skipped because the pinned storage node is unavailable. The application remains pinned to protect its local volume data.";
            deployment.FinishedAt = now;
            await deploymentStore!.SaveAsync(CancellationToken.None);
            return;
        }

        await TriggerAutomaticRecoveryAsync(swarm, application, live, swarmSecrets, deployment, failureReason, logger, cancellation);
    }

    private async Task<string?> GetStorageWaitingReasonAsync(
        string swarm,
        DockerServiceSpec spec,
        DockerSwarmTask[] tasks,
        CancellationToken cancellation)
    {
        var hasVolumes = ApplicationVolumes.ExtractNamedVolumeMounts(spec).Length > 0;
        var pinnedNodeId = ExtractPinnedNodeId(spec.TaskTemplate?.Placement?.Constraints);
        if (!hasVolumes || string.IsNullOrWhiteSpace(pinnedNodeId))
            return null;

        var (nodes, tracked) = await LoadStorageContextIfNeededAsync(swarm, needed: true, cancellation);
        var storage = ApplicationVolumes.DescribeStorage(spec, nodes, tracked, tasks);
        // Only skip automatic recovery when the pinned storage node itself is missing/unavailable/drained/paused,
        // so spec-induced scheduling failures (e.g. excessive resource reservations on a healthy node) still recover.
        return storage?.StorageNodeStatus is "missing" or "unavailable" or "drained" or "paused"
            ? storage.WaitingReason
            : null;
    }

    private async Task HandleSwarmNativeRollbackAsync(
        string swarm,
        SwarmApplication application,
        DockerServiceListItem live,
        DockerSwarmTask[] tasks,
        IReadOnlyDictionary<string, DockerSecret> swarmSecrets,
        ApplicationDeployment deployment,
        ILogger logger,
        CancellationToken cancellation)
    {
        var now = NowMs();
        var previousWorking = await deploymentStore!.FindLastWorkingAsync(
            swarm, application.Name, application.IntentId, beforeConfigVersion: deployment.ConfigVersion, cancellation);
        var failureReason = BuildFailureReason(
            live,
            tasks.Where(t => !string.IsNullOrWhiteSpace(t.Status?.Err) || t.Status?.State is "failed" or "rejected").ToArray(),
            "Swarm update failed and triggered automatic rollback.");

        var state = live.UpdateStatus?.State;
        if (state is "rollback_completed" or "rollback_paused")
        {
            await RecordTrackedVolumesFromSpecAsync(swarm, application.Name, live.Spec, CancellationToken.None);
        }

        if (state == "rollback_completed")
        {
            if (HasCredentialLabelMismatch(swarm, application, live))
            {
                await gate.CredentialGate.WaitAsync(cancellation);
                try { await SyncCredentialFromSpecLabelAsync(application, live, cancellation); }
                finally { gate.CredentialGate.Release(); }
            }

            if (previousWorking is not null &&
                DeploymentSnapshots.Deserialize(previousWorking.SpecSnapshotJson) is { } workingSnapshot)
            {
                if (DeploymentSnapshots.SpecMatchesSnapshotRelaxedSecrets(live.Spec, workingSnapshot, swarmSecrets))
                {
                    var expectedForceUpdate = live.Spec.TaskTemplate?.ForceUpdate.GetValueOrDefault() ?? 0;
                    var (convergedSlots, _, allMatch) = EvaluateTasksForSnapshot(
                        live, tasks, workingSnapshot, swarmSecrets, deployment.CreatedAt,
                        relaxedSecrets: true, checkForceUpdate: true, expectedForceUpdate: expectedForceUpdate,
                        matchLiveStorage: string.Equals(deployment.Trigger, "volume_update", StringComparison.Ordinal));
                    var desired = live.ServiceStatus?.DesiredTasks ?? live.Spec.Mode?.Replicated?.Replicas ?? workingSnapshot.Replicas;
                    if (IsReadyForSnapshot(desired, live, convergedSlots, allMatch))
                    {
                        deployment.Status = "failed";
                        deployment.FailureReason = failureReason;
                        deployment.RecoveryStatus = "succeeded";
                        deployment.RecoveryTargetDeploymentId = previousWorking.Id;
                        deployment.RecoveryTargetConfigVersion = previousWorking.ConfigVersion;
                        deployment.RecoveryMessage = $"Swarm automatically restored previous working version v{previousWorking.ConfigVersion}.";
                        deployment.FinishedAt = now;
                        deployment.RecoveredAt = now;
                        await deploymentStore.SaveAsync(CancellationToken.None);
                        return;
                    }
                }

                // Swarm rolled back to a spec that does not match the last working version (or tasks are not ready) -> restore true last working version.
                await TriggerAutomaticRecoveryAsync(swarm, application, live, swarmSecrets, deployment, failureReason, logger, cancellation);
                return;
            }

            deployment.Status = "failed";
            deployment.FailureReason = failureReason;
            deployment.RecoveryStatus = "succeeded";
            deployment.RecoveryMessage = "Swarm automatically rolled back to its previous specification.";
            deployment.FinishedAt = now;
            deployment.RecoveredAt = now;
            await deploymentStore.SaveAsync(CancellationToken.None);
            return;
        }

        if (state == "rollback_started")
        {
            // RecoveryServiceVersion remains null so EvaluateRecoveringAsync knows Swarm is performing a native rollback
            // and can fall back to explicit UnHost recovery if Swarm pauses or restores a non-working version.
            deployment.Status = "failed";
            deployment.FailureReason = failureReason;
            deployment.RecoveryStatus = "recovering";
            deployment.RecoveryTargetDeploymentId = previousWorking?.Id;
            deployment.RecoveryTargetConfigVersion = previousWorking?.ConfigVersion;
            deployment.RecoveryServiceVersion = null;
            deployment.RecoveryMessage = previousWorking is not null
                ? $"Swarm is rolling back toward version v{previousWorking.ConfigVersion}..."
                : "Swarm is rolling back to the previous specification...";
            deployment.FinishedAt = now;
            deployment.RecoveryStartedAt = now;
            await deploymentStore.SaveAsync(CancellationToken.None);
            gate.MarkDeploymentsDirty();
            return;
        }

        // rollback_paused: Swarm's native rollback failed -> attempt explicit UnHost recovery to previous working version,
        // unless the pinned storage node itself is unavailable.
        var storageWaitingReason = await GetStorageWaitingReasonAsync(swarm, live.Spec, tasks, cancellation);
        if (storageWaitingReason is not null)
        {
            deployment.Status = "failed";
            deployment.FailureReason = storageWaitingReason;
            deployment.RecoveryStatus = "skipped";
            deployment.RecoveryMessage = "Automatic recovery was skipped because the pinned storage node is unavailable. The application remains pinned to protect its local volume data.";
            deployment.FinishedAt = now;
            await deploymentStore.SaveAsync(CancellationToken.None);
            return;
        }

        await TriggerAutomaticRecoveryAsync(swarm, application, live, swarmSecrets, deployment, failureReason, logger, cancellation);
    }

    private async Task TriggerAutomaticRecoveryAsync(
        string swarm,
        SwarmApplication application,
        DockerServiceListItem live,
        IReadOnlyDictionary<string, DockerSecret> swarmSecrets,
        ApplicationDeployment deployment,
        string failureReason,
        ILogger logger,
        CancellationToken cancellation,
        bool isRetryAfterAmbiguous = false)
    {
        var now = NowMs();
        var previousWorking = await deploymentStore!.FindLastWorkingAsync(
            swarm, application.Name, application.IntentId, beforeConfigVersion: deployment.ConfigVersion, cancellation);

        if (previousWorking is null)
        {
            deployment.Status = "failed";
            deployment.FailureReason ??= failureReason;
            deployment.FinishedAt ??= now;
            deployment.RecoveryStatus = "skipped";
            deployment.RecoveryMessage = "No previous working version exists to restore.";
            await deploymentStore.SaveAsync(CancellationToken.None);
            return;
        }

        var workingSnapshot = DeploymentSnapshots.Deserialize(previousWorking.SpecSnapshotJson);
        if (workingSnapshot is null)
        {
            deployment.Status = "failed";
            deployment.FailureReason ??= failureReason;
            deployment.FinishedAt ??= now;
            deployment.RecoveryTargetDeploymentId = previousWorking.Id;
            deployment.RecoveryTargetConfigVersion = previousWorking.ConfigVersion;
            deployment.RecoveryStatus = "failed";
            deployment.RecoveryMessage = $"Could not restore working version v{previousWorking.ConfigVersion}: configuration snapshot is unreadable.";
            deployment.RecoveredAt = now;
            await deploymentStore.SaveAsync(CancellationToken.None);
            return;
        }

        var workingNeedsSecrets = workingSnapshot.Secrets is { Length: > 0 } ||
            live.Spec.TaskTemplate?.ContainerSpec?.Secrets is { Length: > 0 };
        var effectiveSwarmSecrets = workingNeedsSecrets && swarmSecrets.Count == 0
            ? await LoadApplicationSecretsAsync(swarm, application.Name, application.IntentId, cancellation)
            : swarmSecrets;

        var resolvedSecrets = DeploymentSnapshots.ResolveSecrets(
            workingSnapshot.Secrets, live.Spec, effectiveSwarmSecrets, keepCurrentSecrets: false);
        if (resolvedSecrets.MissingSecretError is { } missingError)
        {
            deployment.Status = "failed";
            deployment.FailureReason ??= failureReason;
            deployment.FinishedAt ??= now;
            deployment.RecoveryTargetDeploymentId = previousWorking.Id;
            deployment.RecoveryTargetConfigVersion = previousWorking.ConfigVersion;
            deployment.RecoveryStatus = "failed";
            deployment.RecoveryMessage = $"Could not restore working version v{previousWorking.ConfigVersion}: {missingError}";
            deployment.RecoveredAt = now;
            await deploymentStore.SaveAsync(CancellationToken.None);
            return;
        }

        var targetCredId = string.IsNullOrWhiteSpace(previousWorking.RegistryCredentialId)
            ? null
            : previousWorking.RegistryCredentialId.Trim();

        var credentialGateHeld = false;
        try
        {
            if (targetCredId is not null ||
                HasCredentialLabelMismatch(swarm, application, live) ||
                !string.IsNullOrWhiteSpace(application.RegistryCredentialId) ||
                !string.IsNullOrWhiteSpace(application.PreviousRegistryCredentialId) ||
                !string.IsNullOrWhiteSpace(application.PendingRegistryCredentialId) ||
                application.PendingUpdateVersion is not null)
            {
                await gate.CredentialGate.WaitAsync(cancellation);
                credentialGateHeld = true;
            }

            if (HasCredentialLabelMismatch(swarm, application, live))
            {
                await SyncCredentialFromSpecLabelAsync(application, live, cancellation);
            }

            RegistryCredentials.ResolvedRegistryAuth resolvedAuth;
            string? headerToSend;
            if (targetCredId is not null)
            {
                if (registries is null)
                {
                    deployment.Status = "failed";
                    deployment.FailureReason ??= failureReason;
                    deployment.FinishedAt ??= now;
                    deployment.RecoveryTargetDeploymentId = previousWorking.Id;
                    deployment.RecoveryTargetConfigVersion = previousWorking.ConfigVersion;
                    deployment.RecoveryStatus = "failed";
                    deployment.RecoveryMessage = $"Could not restore working version v{previousWorking.ConfigVersion}: registry credentials are unavailable.";
                    deployment.RecoveredAt = now;
                    await deploymentStore.SaveAsync(CancellationToken.None);
                    return;
                }

                try
                {
                    resolvedAuth = await registries.ResolveAuthForImageAsync(
                        targetCredId, null, workingSnapshot.Image, cancellation);
                    headerToSend = resolvedAuth.EncodedHeader;
                }
                catch (ApplicationProblem authError)
                {
                    deployment.Status = "failed";
                    deployment.FailureReason ??= failureReason;
                    deployment.FinishedAt ??= now;
                    deployment.RecoveryTargetDeploymentId = previousWorking.Id;
                    deployment.RecoveryTargetConfigVersion = previousWorking.ConfigVersion;
                    deployment.RecoveryStatus = "failed";
                    deployment.RecoveryMessage = $"Could not restore working version v{previousWorking.ConfigVersion}: {SanitizeDiagnosticText(authError.Message, "Registry credential is unavailable.")}";
                    deployment.RecoveredAt = now;
                    await deploymentStore.SaveAsync(CancellationToken.None);
                    return;
                }
            }
            else
            {
                resolvedAuth = registries is not null
                    ? await registries.ResolveAuthForImageAsync(null, null, workingSnapshot.Image, cancellation)
                    : default;
                headerToSend = !string.IsNullOrWhiteSpace(resolvedAuth.EncodedHeader)
                    ? resolvedAuth.EncodedHeader
                    : DockerRegistryAuthConfig.EmptyHeader;
            }

            var restoredLabels = StampLabels(
                live.Spec.Labels,
                application.Name,
                live.Spec.Labels?.GetValueOrDefault(KindLabel) ?? workingSnapshot.Kind ?? "web",
                swarm,
                application.IntentId);
            if (!string.IsNullOrWhiteSpace(resolvedAuth.CredentialId))
                restoredLabels[RegistryCredentialLabel] = resolvedAuth.CredentialId;
            else
                restoredLabels.Remove(RegistryCredentialLabel);

            var restoredSpec = DeploymentSnapshots.ApplyToLiveSpec(
                live.Spec,
                workingSnapshot,
                resolvedSecrets.References,
                restoredLabels,
                forceUpdateIfUnchanged: true);

            var ingress = IngressAttachment(live, ManagedRoute.RouteId(live.Id));
            if (ingress is not null)
                restoredSpec = AttachIngress(restoredSpec, ingress);

            // Atomically persist failed + recovering state alongside pending credential and secret-hold state
            // in a single SaveChanges so a crash can never leave a tracked row stuck in failed/none.
            var previousReplicas = live.Spec.Mode?.Replicated?.Replicas ?? 1;
            var desiredReplicas = restoredSpec.Mode?.Replicated?.Replicas ?? 1;
            var willRollout = previousReplicas > 0 && desiredReplicas > 0;
            var oldCredentialId = application.RegistryCredentialId;
            var nextCredentialId = resolvedAuth.CredentialId;
            var priorPendingCredentialId = application.PendingRegistryCredentialId;
            var priorPendingVersion = application.PendingUpdateVersion;
            var priorPendingExpectsRollout = application.PendingExpectsRollout;
            var priorPendingExpiresAt = application.PendingExpiresAt;
            var prePersistedPending = false;
            if (!string.Equals(nextCredentialId, oldCredentialId, StringComparison.Ordinal))
            {
                application.PendingRegistryCredentialId = nextCredentialId;
                application.PendingUpdateVersion = live.Version is not null ? checked((long)live.Version.Index) : null;
                application.PendingExpectsRollout = willRollout;
                application.PendingExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeMilliseconds();
                prePersistedPending = true;
            }

            var hadPriorBaseline = gate.UpdateBaselines.TryGetValue((swarm, live.Id), out var priorBaseline);
            var recordedBaseline = false;
            if (willRollout && oldCredentialId is not null &&
                !string.Equals(oldCredentialId, nextCredentialId, StringComparison.Ordinal) &&
                live.UpdateStatus?.StartedAt is { } priorStartedAt)
            {
                gate.UpdateBaselines[(swarm, live.Id)] = priorStartedAt;
                recordedBaseline = true;
            }

            var hasEvictedSecrets = HasEvictedPreviousSecrets(live, restoredSpec);
            var hasIntroducedSecrets = HasIntroducedSecrets(live, restoredSpec);
            var trackSecretTransition = hasEvictedSecrets || hasIntroducedSecrets;
            var priorHold = application.SecretHoldExpiresAt;
            var prePersistedHold = false;
            if (trackSecretTransition)
            {
                var deadline = NextHoldDeadlineMs();
                application.SecretHoldExpiresAt = priorHold is { } existing && existing > deadline
                    ? existing
                    : deadline;
                prePersistedHold = true;
            }

            var secretNotes = resolvedSecrets.Notes.Length > 0 ? string.Join(" ", resolvedSecrets.Notes) : null;
            var baseStatusMsg = isRetryAfterAmbiguous
                ? $"Retrying restoration of previous working version v{previousWorking.ConfigVersion}..."
                : $"Restoring previous working version v{previousWorking.ConfigVersion}...";
            deployment.Status = "failed";
            deployment.FailureReason ??= failureReason;
            deployment.FinishedAt ??= now;
            deployment.RecoveryTargetDeploymentId = previousWorking.Id;
            deployment.RecoveryTargetConfigVersion = previousWorking.ConfigVersion;
            deployment.RecoveryStatus = "recovering";
            deployment.RecoveryMessage = AppendNote(baseStatusMsg, secretNotes);
            deployment.RecoveryServiceVersion = live.Version is not null ? checked((long)live.Version.Index) : null;
            deployment.RecoveryBaselineUpdateStartedAt = willRollout
                ? live.UpdateStatus?.StartedAt?.ToUnixTimeMilliseconds()
                : null;
            deployment.RecoveryStartedAt = now;
            await deploymentStore.SaveAsync(CancellationToken.None);
            gate.MarkDeploymentsDirty();
            if (prePersistedPending || prePersistedHold)
                gate.MarkApplicationsDirty();

            try
            {
                await docker.UpdateServiceAsync(
                    live.Id,
                    live.Version!.Index,
                    restoredSpec,
                    registryAuthFrom: null,
                    rollback: null,
                    registryAuth: headerToSend,
                    cancellationToken: CancellationToken.None);
            }
            catch (HttpRequestException updateError) when (updateError.StatusCode is { } status && (int)status is >= 400 and < 500)
            {
                // Definitive 4xx rejection: restore pending credential/hold state and mark recovery failed.
                if (prePersistedPending)
                {
                    application.PendingRegistryCredentialId = priorPendingCredentialId;
                    application.PendingUpdateVersion = priorPendingVersion;
                    application.PendingExpectsRollout = priorPendingExpectsRollout;
                    application.PendingExpiresAt = priorPendingExpiresAt;
                    await store.SaveAsync(CancellationToken.None);
                }

                if (prePersistedHold)
                    await SetSecretHoldAsync(application, priorHold, CancellationToken.None);

                if (recordedBaseline)
                {
                    if (hadPriorBaseline)
                        gate.UpdateBaselines[(swarm, live.Id)] = priorBaseline;
                    else
                        gate.UpdateBaselines.TryRemove((swarm, live.Id), out _);
                }

                var safeReason = SanitizeDiagnosticText(updateError.Message, $"Docker rejected recovery update (HTTP {(int)status}).");
                logger.LogWarning("Automatic recovery for {ApplicationName} to v{ConfigVersion} was rejected (HTTP {StatusCode}).",
                    application.Name, previousWorking.ConfigVersion, (int)status);
                deployment.RecoveryStatus = "failed";
                deployment.RecoveryMessage = $"Could not restore working version v{previousWorking.ConfigVersion}: {safeReason}";
                deployment.RecoveredAt = NowMs();
                await deploymentStore.SaveAsync(CancellationToken.None);
                return;
            }
            catch (Exception updateError)
            {
                // Ambiguous transport/5xx failure: Docker may still have committed the recovery update.
                // Keep RecoveryStatus = "recovering" so EvaluateRecoveringAsync reconciles against live Swarm state
                // (and retries once if the version remained unchanged).
                if (trackSecretTransition)
                    await RefreshEvictingUpdateHoldAsync(swarm, application.Name, application, priorHold);

                logger.LogWarning("Automatic recovery dispatch for {ApplicationName} to v{ConfigVersion} had an ambiguous outcome ({ErrorType}); will reconcile on next tick.",
                    application.Name, previousWorking.ConfigVersion, updateError.GetType().Name);
                return;
            }

            if (!string.Equals(application.RegistryCredentialId, nextCredentialId, StringComparison.Ordinal) ||
                application.PendingRegistryCredentialId is not null ||
                application.PendingUpdateVersion is not null ||
                application.PendingExpectsRollout ||
                application.PendingExpiresAt is not null ||
                application.PreservedPreviousSpec is not null)
            {
                var nextPrevious = willRollout && !string.Equals(oldCredentialId, nextCredentialId, StringComparison.Ordinal)
                    ? oldCredentialId
                    : null;
                application.RegistryCredentialId = nextCredentialId;
                application.PreviousRegistryCredentialId = nextPrevious;
                application.PendingRegistryCredentialId = null;
                application.PendingUpdateVersion = null;
                application.PendingExpectsRollout = false;
                application.PendingExpiresAt = null;
                application.PreservedPreviousSpec = null;
                await store.SaveAsync(CancellationToken.None);
                if (nextPrevious is not null)
                    gate.MarkApplicationsDirty();

                if (nextPrevious is null || live.UpdateStatus?.StartedAt is null)
                    gate.UpdateBaselines.TryRemove((swarm, live.Id), out _);
            }

            if (trackSecretTransition || priorHold is not null)
            {
                await ResolvePostUpdateSecretHoldAsync(
                    swarm, live, restoredSpec, live.Spec, application, priorHold,
                    requireSettledRollout: hasIntroducedSecrets);
            }

            logger.LogInformation(
                "Deployment v{FailedVersion} for {ApplicationName} failed; restoring working version v{TargetVersion}.",
                deployment.ConfigVersion, application.Name, previousWorking.ConfigVersion);
        }
        finally
        {
            if (credentialGateHeld)
                gate.CredentialGate.Release();
        }
    }

    private async Task EvaluateRecoveringAsync(
        string swarm,
        SwarmApplication application,
        DockerServiceListItem live,
        DockerSwarmTask[] tasks,
        IReadOnlyDictionary<string, DockerSecret> swarmSecrets,
        ApplicationDeployment deployment,
        ILogger logger,
        CancellationToken cancellation)
    {
        var now = NowMs();
        var recoveryStart = deployment.RecoveryStartedAt ?? deployment.FinishedAt ?? deployment.CreatedAt;
        var recoveryAgeMs = now - recoveryStart;

        // Case 1: Tracking a Swarm-initiated native rollback (RecoveryServiceVersion is null).
        if (deployment.RecoveryServiceVersion is null)
        {
            var nativeState = live.UpdateStatus?.State;
            if (nativeState == "rollback_started")
            {
                if (recoveryAgeMs >= (long)DeploymentOptions.RecoveryTimeout.TotalMilliseconds)
                {
                    // Native rollback stalled; fall back to explicit UnHost recovery to the true last working version.
                    await TriggerAutomaticRecoveryAsync(
                        swarm, application, live, swarmSecrets, deployment,
                        deployment.FailureReason ?? "Swarm native rollback timed out.",
                        logger, cancellation);
                }
                return;
            }

            if (nativeState == "rollback_completed")
            {
                await HandleSwarmNativeRollbackAsync(swarm, application, live, tasks, swarmSecrets, deployment, logger, cancellation);
                return;
            }

            // Native rollback paused or ended in a non-working state -> fall back to explicit UnHost recovery.
            await TriggerAutomaticRecoveryAsync(
                swarm, application, live, swarmSecrets, deployment,
                deployment.FailureReason ?? "Swarm native rollback did not restore the previous working version.",
                logger, cancellation);
            return;
        }

        // Case 2: Tracking an UnHost-dispatched recovery update.
        var target = deployment.RecoveryTargetDeploymentId is not null
            ? await deploymentStore!.FindForApplicationAsync(swarm, application.Name, deployment.RecoveryTargetDeploymentId, cancellation)
            : null;
        var targetSnapshot = target is not null ? DeploymentSnapshots.Deserialize(target.SpecSnapshotJson) : null;
        if (target is null || targetSnapshot is null)
        {
            deployment.RecoveryStatus = "failed";
            deployment.RecoveryMessage = "Previous working deployment snapshot is no longer available.";
            deployment.RecoveredAt = now;
            await deploymentStore!.SaveAsync(CancellationToken.None);
            return;
        }

        if (live.Version?.Index is { } liveVer && liveVer <= (ulong)deployment.RecoveryServiceVersion.Value)
        {
            var alreadyRetried = deployment.RecoveryMessage?.StartsWith("Retrying restoration", StringComparison.Ordinal) == true;
            var retryDelayMs = Math.Min(AmbiguousDispatchGraceMs, (long)DeploymentOptions.RecoveryTimeout.TotalMilliseconds);
            var minRetryWaitMs = Math.Max((long)DeploymentOptions.MinFailureAge.TotalMilliseconds, retryDelayMs);

            if (!alreadyRetried && recoveryAgeMs >= minRetryWaitMs)
            {
                // Live service version did not advance after an ambiguous dispatch or crash: safely retry once.
                await TriggerAutomaticRecoveryAsync(
                    swarm, application, live, swarmSecrets, deployment,
                    deployment.FailureReason ?? "Deployment failed.",
                    logger, cancellation, isRetryAfterAmbiguous: true);
                return;
            }

            if (recoveryAgeMs >= (long)DeploymentOptions.RecoveryTimeout.TotalMilliseconds)
            {
                deployment.RecoveryStatus = "failed";
                deployment.RecoveryMessage = $"Automatic recovery to version v{target.ConfigVersion} failed: Docker Swarm did not apply the recovery update.";
                deployment.RecoveredAt = now;
                await deploymentStore!.SaveAsync(CancellationToken.None);
            }
            return;
        }

        if (!DeploymentSnapshots.SpecMatchesSnapshotRelaxedSecrets(live.Spec, targetSnapshot, swarmSecrets))
        {
            if (live.UpdateStatus?.State is "paused" or "rollback_paused")
            {
                deployment.RecoveryStatus = "failed";
                deployment.RecoveryMessage = $"Automatic recovery to version v{target.ConfigVersion} failed: {BuildFailureReason(live, [], "Swarm paused recovery.")}";
                deployment.RecoveredAt = now;
            }
            else
            {
                deployment.RecoveryStatus = "superseded";
                deployment.RecoveryMessage = "Automatic recovery was superseded by another service update.";
                deployment.RecoveredAt = now;
            }
            await deploymentStore!.SaveAsync(CancellationToken.None);
            return;
        }

        var hasStaleRecoveryBaseline = deployment.RecoveryBaselineUpdateStartedAt is { } recBaselineMs &&
            live.UpdateStatus is not null &&
            live.UpdateStatus.StartedAt?.ToUnixTimeMilliseconds() == recBaselineMs;
        var effectiveState = hasStaleRecoveryBaseline ? null : live.UpdateStatus?.State;
        var expectedForceUpdate = live.Spec.TaskTemplate?.ForceUpdate.GetValueOrDefault() ?? 0;

        var (convergedSlots, activeSlotFailures, allRunningMatch) = EvaluateTasksForSnapshot(
            live, tasks, targetSnapshot, swarmSecrets, recoveryStart,
            relaxedSecrets: true, checkForceUpdate: true, expectedForceUpdate: expectedForceUpdate);
        var desiredReplicas = live.ServiceStatus?.DesiredTasks ?? live.Spec.Mode?.Replicated?.Replicas ?? targetSnapshot.Replicas;

        var canConsiderReady = !hasStaleRecoveryBaseline || desiredReplicas == 0;
        var updateNotInProgress = effectiveState is not ("updating" or "paused" or "rollback_started" or "rollback_paused");
        if (canConsiderReady && updateNotInProgress && IsReadyForSnapshot(desiredReplicas, live, convergedSlots, allRunningMatch))
        {
            deployment.RecoveryStatus = "succeeded";
            var existingNote = ExtractSecretNote(deployment.RecoveryMessage);
            deployment.RecoveryMessage = AppendNote($"Restored previous working version v{target.ConfigVersion}.", existingNote);
            deployment.RecoveredAt = now;
            await deploymentStore!.SaveAsync(CancellationToken.None);

            if (HasCredentialLabelMismatch(swarm, application, live))
            {
                await gate.CredentialGate.WaitAsync(cancellation);
                try { await SyncCredentialFromSpecLabelAsync(application, live, cancellation); }
                finally { gate.CredentialGate.Release(); }
            }

            await PruneUnreferencedSecretsAsync(
                swarm, application.Name, application.IntentId, live.Id, live.Spec, live.PreviousSpec,
                CancellationToken.None, requireSettledRollout: true, liveService: live);
            logger.LogInformation("Automatic recovery succeeded for {ApplicationName}: restored v{ConfigVersion}.",
                application.Name, target.ConfigVersion);
            return;
        }

        if (recoveryAgeMs < (long)DeploymentOptions.MinFailureAge.TotalMilliseconds)
            return;

        string? recoveryFailure = null;
        if (effectiveState is "paused" or "rollback_paused")
        {
            recoveryFailure = BuildFailureReason(live, activeSlotFailures, "Swarm paused the recovery rollout.");
        }
        else if (desiredReplicas > 0 && convergedSlots < desiredReplicas && activeSlotFailures.Length >= 2)
        {
            recoveryFailure = BuildFailureReason(live, activeSlotFailures, "Recovery tasks failed readiness checks.");
        }
        else if (recoveryAgeMs >= (long)DeploymentOptions.RecoveryTimeout.TotalMilliseconds)
        {
            recoveryFailure = BuildTimeoutFailureReason(
                activeSlotFailures,
                $"Recovery timed out after {(int)DeploymentOptions.RecoveryTimeout.TotalSeconds}s.");
        }

        if (recoveryFailure is null)
            return;

        deployment.RecoveryStatus = "failed";
        deployment.RecoveryMessage = $"Automatic recovery to version v{target.ConfigVersion} failed: {recoveryFailure}";
        deployment.RecoveredAt = now;
        await deploymentStore!.SaveAsync(CancellationToken.None);
        logger.LogWarning("Automatic recovery failed for {ApplicationName} restoring v{ConfigVersion}.",
            application.Name, target.ConfigVersion);
    }

    private async Task<(string AppName, string IntentId, DockerServiceListItem? LiveService)> ResolveManagedApplicationForReadAsync(
        string swarm, string id, CancellationToken cancellation)
    {
        if (await store.FindByIntentIdAsync(swarm, id, cancellation) is { } byIntent)
        {
            var liveByIntent = byIntent.ServiceId is { } sid
                ? await docker.InspectIfPresentAsync(sid, cancellation)
                : await docker.InspectByExactNameAsync(byIntent.Name, cancellation);
            return (byIntent.Name, byIntent.IntentId, liveByIntent is not null && IsOwned(byIntent, liveByIntent) ? liveByIntent : null);
        }

        if (await docker.InspectIfPresentAsync(id, cancellation) is { } live)
        {
            var application = await store.FindAsync(swarm, live.Spec.Name!, cancellation);
            if (application is null || !IsOwned(application, live))
                throw new ApplicationProblem(403, "Deployment history is only available for UnHost-managed applications.");
            return (application.Name, application.IntentId, live);
        }

        var record = await store.FindByServiceIdAsync(swarm, id, cancellation)
            ?? await store.FindAsync(swarm, id, cancellation);
        if (record is not null)
            return (record.Name, record.IntentId, null);

        throw new ApplicationProblem(404, "The application was not found in this Swarm cluster.");
    }

    private async Task<bool> TryPromoteReadyDeploymentOnReadAsync(
        string swarm,
        SwarmApplication application,
        DockerServiceListItem live,
        CancellationToken cancellation,
        DockerSwarmTask[]? preloadedTasks = null,
        IReadOnlyDictionary<string, DockerSecret>? preloadedSecrets = null,
        bool alreadyHoldsSwarmGate = false,
        bool knownActive = false)
    {
        if (deploymentStore is null)
            return false;

        // Fast-path check before acquiring swarmGate so steady-state reads have zero lock contention.
        if (!knownActive && !await deploymentStore.HasActiveForApplicationAsync(swarm, application.Name, cancellation))
            return false;

        var swarmGate = gate.ForSwarm(swarm);
        if (!alreadyHoldsSwarmGate)
            await swarmGate.WaitAsync(cancellation);
        try
        {
            var activeList = await deploymentStore.ListActiveForApplicationAsync(swarm, application.Name, cancellation);
            if (activeList.Length == 0)
                return false;

            var latest = activeList[^1];
            if (latest.Status != "deploying")
                return false;

            var snapshot = DeploymentSnapshots.Deserialize(latest.SpecSnapshotJson);
            if (snapshot is null)
                return false;

            var effectiveLive = alreadyHoldsSwarmGate
                ? live
                : await docker.InspectIfPresentAsync(live.Id, cancellation);
            if (effectiveLive is null || !IsOwned(application, effectiveLive))
                return false;

            var tasks = alreadyHoldsSwarmGate && preloadedTasks is not null
                ? preloadedTasks
                : (await docker.ListTasksAsync(effectiveLive.Id, cancellation))
                    .Where(t => t.ServiceId == effectiveLive.Id).ToArray();
            var swarmSecrets = alreadyHoldsSwarmGate ? preloadedSecrets : null;
            if (swarmSecrets is null)
            {
                var hasSecrets = snapshot.Secrets is { Length: > 0 } ||
                    effectiveLive.Spec.TaskTemplate?.ContainerSpec?.Secrets is { Length: > 0 } ||
                    tasks.Any(t => string.Equals(t.Status?.State, "running", StringComparison.Ordinal) &&
                        t.Spec?.ContainerSpec?.Secrets is { Length: > 0 });
                swarmSecrets = hasSecrets
                    ? await LoadApplicationSecretsAsync(swarm, application.Name, application.IntentId, cancellation)
                    : EmptySecretMap;
            }

            var isUpdate = latest.PreviousServiceVersion is not null;
            if (isUpdate && effectiveLive.Version?.Index is { } curVer && curVer <= (ulong)latest.PreviousServiceVersion!.Value)
                return false;

            if (!DeploymentSnapshots.SpecMatchesSnapshot(effectiveLive.Spec, snapshot, swarmSecrets, checkForceUpdate: isUpdate))
                return false;

            var hasStaleUpdateBaseline = isUpdate &&
                latest.BaselineUpdateStartedAt is { } baselineMs &&
                effectiveLive.UpdateStatus is not null &&
                effectiveLive.UpdateStatus.StartedAt?.ToUnixTimeMilliseconds() == baselineMs;
            var desiredReplicas = effectiveLive.ServiceStatus?.DesiredTasks ?? effectiveLive.Spec.Mode?.Replicated?.Replicas ?? snapshot.Replicas;
            if (hasStaleUpdateBaseline && desiredReplicas > 0)
                return false;

            var effectiveUpdateState = hasStaleUpdateBaseline ? null : effectiveLive.UpdateStatus?.State;
            var allowsRollbackCompleted = string.Equals(latest.Trigger, "rollback", StringComparison.Ordinal);
            if (effectiveUpdateState is "updating" or "paused" or "rollback_started" or "rollback_paused" ||
                (!allowsRollbackCompleted && effectiveUpdateState == "rollback_completed"))
            {
                return false;
            }

            var (convergedSlots, _, allRunningMatch) = EvaluateTasksForSnapshot(
                effectiveLive, tasks, snapshot, swarmSecrets, latest.CreatedAt,
                relaxedSecrets: false, checkForceUpdate: true,
                matchLiveStorage: string.Equals(latest.Trigger, "volume_update", StringComparison.Ordinal));
            if (!IsReadyForSnapshot(desiredReplicas, effectiveLive, convergedSlots, allRunningMatch))
                return false;

            latest.Status = "succeeded";
            latest.ServiceId ??= effectiveLive.Id;
            latest.FinishedAt = NowMs();
            await deploymentStore.SaveAsync(CancellationToken.None);
            return true;
        }
        finally
        {
            if (!alreadyHoldsSwarmGate)
                swarmGate.Release();
        }
    }

    private async Task PreparePreUpdateDeploymentStateAsync(
        string swarm,
        SwarmApplication application,
        DockerServiceListItem preUpdateService,
        IReadOnlyDictionary<string, DockerSecret>? preUpdateSecrets,
        CancellationToken cancellation)
    {
        if (deploymentStore is null)
            return;

        var maxVersion = await deploymentStore.MaxConfigVersionAsync(swarm, application.Name, cancellation);
        var tasks = (await docker.ListTasksAsync(preUpdateService.Id, cancellation))
            .Where(t => t.ServiceId == preUpdateService.Id)
            .ToArray();
        var secrets = preUpdateSecrets;
        if (secrets is null)
        {
            var hasSecrets = preUpdateService.Spec.TaskTemplate?.ContainerSpec?.Secrets is { Length: > 0 } ||
                tasks.Any(t => string.Equals(t.Status?.State, "running", StringComparison.Ordinal) &&
                    t.Spec?.ContainerSpec?.Secrets is { Length: > 0 });
            secrets = hasSecrets
                ? await LoadApplicationSecretsAsync(swarm, application.Name, application.IntentId, cancellation)
                : new Dictionary<string, DockerSecret>(StringComparer.Ordinal);
        }

        var needsLegacyBaseline = maxVersion == 0 ||
            !await deploymentStore.HasRealSnapshotAsync(swarm, application.Name, cancellation);

        if (needsLegacyBaseline)
        {
            // Seed a baseline working deployment for applications created before deployment tracking was enabled
            // (even if pre-deploy webhook build failures were previously recorded).
            var baselineSnapshot = DeploymentSnapshots.Capture(
                preUpdateService.Spec,
                secrets,
                application.RegistryCredentialId,
                preUpdateService.Spec.Labels?.GetValueOrDefault(KindLabel));
            var (convergedSlots, _, allMatch) = EvaluateTasksForSnapshot(
                preUpdateService, tasks, baselineSnapshot, secrets, sinceMs: 0,
                relaxedSecrets: false, checkForceUpdate: true);
            var desired = preUpdateService.ServiceStatus?.DesiredTasks ??
                preUpdateService.Spec.Mode?.Replicated?.Replicas ?? baselineSnapshot.Replicas;
            var updateState = preUpdateService.UpdateStatus?.State;
            var isBaselineReady = updateState is not ("updating" or "paused" or "rollback_started" or "rollback_paused") &&
                IsReadyForSnapshot(desired, preUpdateService, convergedSlots, allMatch);

            if (isBaselineReady)
            {
                var now = NowMs();
                deploymentStore.Add(new ApplicationDeployment
                {
                    Id = Guid.NewGuid().ToString("N"),
                    SwarmId = swarm,
                    ApplicationName = application.Name,
                    IntentId = application.IntentId,
                    ServiceId = preUpdateService.Id,
                    ClusterId = clusterId,
                    ConfigVersion = maxVersion + 1,
                    Trigger = "baseline",
                    Image = baselineSnapshot.Image,
                    ImageDigest = DeploymentSnapshots.ExtractDigest(baselineSnapshot.Image),
                    RegistryCredentialId = baselineSnapshot.RegistryCredentialId,
                    SpecSnapshotJson = DeploymentSnapshots.Serialize(baselineSnapshot),
                    DesiredReplicas = checked((long)baselineSnapshot.Replicas),
                    Status = "succeeded",
                    RecoveryStatus = "none",
                    CreatedAt = now,
                    FinishedAt = now
                });
                await deploymentStore.SaveAsync(cancellation);
            }
            return;
        }

        // Caller already holds gate.ForSwarm(swarm): promote any already-converged active deployment before superseding it.
        await TryPromoteReadyDeploymentOnReadAsync(
            swarm, application, preUpdateService, cancellation, tasks, secrets, alreadyHoldsSwarmGate: true);
    }

    private readonly record struct SupersededPriorAttempt(
        ApplicationDeployment Entity,
        string Status,
        string RecoveryStatus,
        string? Notes,
        string? RecoveryMessage,
        long? FinishedAt,
        long? RecoveredAt);

    private async Task<(ApplicationDeployment Attempt, List<SupersededPriorAttempt> SupersededPriors)> BeginDeploymentAttemptAsync(
        string swarm,
        SwarmApplication application,
        string? serviceId,
        DockerServiceSpec spec,
        IReadOnlyDictionary<string, DockerSecret>? swarmSecrets,
        string trigger,
        string? registryCredentialId,
        long? previousServiceVersion,
        long? baselineUpdateStartedAt,
        DeploymentSourceMetadata? source,
        string? sourceDeploymentId,
        int? sourceConfigVersion,
        string? notes,
        CancellationToken cancellation)
    {
        var now = NowMs();
        var active = await deploymentStore!.ListActiveForApplicationAsync(swarm, application.Name, cancellation);
        var maxVersion = await deploymentStore.MaxConfigVersionAsync(swarm, application.Name, cancellation);
        var nextVersion = maxVersion + 1;
        var supersededPriors = new List<SupersededPriorAttempt>(active.Length);

        foreach (var prior in active)
        {
            supersededPriors.Add(new SupersededPriorAttempt(
                prior, prior.Status, prior.RecoveryStatus, prior.Notes, prior.RecoveryMessage, prior.FinishedAt, prior.RecoveredAt));
            if (prior.Status == "deploying")
            {
                prior.Status = "superseded";
                prior.Notes = AppendNote(prior.Notes, $"Superseded by deployment v{nextVersion}.");
                prior.FinishedAt ??= now;
            }
            if (prior.RecoveryStatus == "recovering")
            {
                prior.RecoveryStatus = "superseded";
                prior.RecoveryMessage = $"Superseded by deployment v{nextVersion}.";
                prior.RecoveredAt ??= now;
            }
        }

        var snapshot = DeploymentSnapshots.Capture(
            spec,
            swarmSecrets,
            registryCredentialId,
            spec.Labels?.GetValueOrDefault(KindLabel));
        var imageDigest = DeploymentSnapshots.ExtractDigest(snapshot.Image);

        var gitCommit = source?.GitCommit;
        var gitRef = source?.GitRef;
        var gitBuildId = source?.GitBuildId;

        if (gitCommit is null && !string.IsNullOrWhiteSpace(imageDigest))
        {
            var latest = await deploymentStore.FindLatestAsync(swarm, application.Name, cancellation);
            if (latest is not null &&
                string.Equals(latest.IntentId, application.IntentId, StringComparison.Ordinal) &&
                string.Equals(latest.ImageDigest, imageDigest, StringComparison.OrdinalIgnoreCase))
            {
                gitCommit = latest.GitCommit;
                gitRef = latest.GitRef;
                gitBuildId = latest.GitBuildId;
            }
            else
            {
                var lastWorking = await deploymentStore.FindLastWorkingAsync(
                    swarm, application.Name, application.IntentId, beforeConfigVersion: null, cancellation);
                if (lastWorking is not null && string.Equals(lastWorking.ImageDigest, imageDigest, StringComparison.OrdinalIgnoreCase))
                {
                    gitCommit = lastWorking.GitCommit;
                    gitRef = lastWorking.GitRef;
                    gitBuildId = lastWorking.GitBuildId;
                }
            }
        }

        var entity = new ApplicationDeployment
        {
            Id = Guid.NewGuid().ToString("N"),
            SwarmId = swarm,
            ApplicationName = application.Name,
            IntentId = application.IntentId,
            ServiceId = serviceId ?? application.ServiceId,
            ClusterId = clusterId,
            ConfigVersion = nextVersion,
            Trigger = source?.Trigger ?? trigger,
            Image = snapshot.Image,
            ImageDigest = imageDigest,
            GitCommit = gitCommit,
            GitRef = gitRef,
            GitBuildId = gitBuildId,
            RegistryCredentialId = snapshot.RegistryCredentialId,
            SourceDeploymentId = sourceDeploymentId,
            SourceConfigVersion = sourceConfigVersion,
            SpecSnapshotJson = DeploymentSnapshots.Serialize(snapshot),
            DesiredReplicas = checked((long)snapshot.Replicas),
            PreviousServiceVersion = previousServiceVersion,
            BaselineUpdateStartedAt = baselineUpdateStartedAt,
            Status = "deploying",
            RecoveryStatus = "none",
            Notes = AppendNote(notes, source?.Notes),
            CreatedAt = now
        };

        deploymentStore.Add(entity);
        await deploymentStore.SaveAsync(cancellation);
        gate.MarkDeploymentsDirty();
        return (entity, supersededPriors);
    }

    private async Task RecordDefinitiveDispatchFailureAsync(
        ApplicationDeployment? attempt,
        Exception error,
        List<SupersededPriorAttempt>? supersededPriors = null,
        string? recoveryMessage = null)
    {
        if (deploymentStore is null || attempt is null)
            return;

        try
        {
            attempt.Status = "failed";
            attempt.FailureReason = SanitizeDiagnosticText(error.Message, "Docker rejected the service update.");
            attempt.RecoveryStatus = "none";
            attempt.RecoveryMessage = recoveryMessage ?? "Update was rejected before modifying the running service.";
            attempt.FinishedAt = NowMs();

            // Restore any prior active rollout that was optimistically superseded before dispatch,
            // since Docker rejected this replacement without modifying the live service.
            if (supersededPriors is { Count: > 0 })
            {
                foreach (var prior in supersededPriors)
                {
                    prior.Entity.Status = prior.Status;
                    prior.Entity.RecoveryStatus = prior.RecoveryStatus;
                    prior.Entity.Notes = prior.Notes;
                    prior.Entity.RecoveryMessage = prior.RecoveryMessage;
                    prior.Entity.FinishedAt = prior.FinishedAt;
                    prior.Entity.RecoveredAt = prior.RecoveredAt;
                }
            }

            await deploymentStore.SaveAsync(CancellationToken.None);
        }
        catch
        {
            // Best-effort failure persistence; do not mask the original HTTP error.
        }
    }

    private async Task RestorePriorsSupersededByUncommittedAsync(
        string swarm,
        SwarmApplication application,
        ApplicationDeployment uncommitted)
    {
        if (deploymentStore is null)
            return;

        var marker = $"Superseded by deployment v{uncommitted.ConfigVersion}.";
        var recent = await deploymentStore.ListAsync(swarm, application.Name, DefaultDeploymentHistoryLimit, CancellationToken.None);
        foreach (var candidate in recent)
        {
            if (candidate.Id == uncommitted.Id ||
                !string.Equals(candidate.IntentId, application.IntentId, StringComparison.Ordinal))
            {
                continue;
            }

            var wasSupersededDeploy = candidate.Status == "superseded" &&
                candidate.Notes is not null &&
                candidate.Notes.Contains(marker, StringComparison.Ordinal);
            var wasSupersededRecovery = candidate.RecoveryStatus == "superseded" &&
                string.Equals(candidate.RecoveryMessage, marker, StringComparison.Ordinal);
            if (!wasSupersededDeploy && !wasSupersededRecovery)
                continue;

            var tracked = await deploymentStore.FindAsync(candidate.Id, CancellationToken.None);
            if (tracked is null)
                continue;

            if (wasSupersededDeploy)
            {
                tracked.Status = "deploying";
                tracked.FinishedAt = null;
                tracked.Notes = StripNote(tracked.Notes, marker);
            }

            if (wasSupersededRecovery)
            {
                tracked.RecoveryStatus = "recovering";
                tracked.RecoveredAt = null;
                tracked.RecoveryMessage = null;
            }
        }
    }

    private async Task UpdateDeploymentSnapshotAfterNativeRollbackAsync(
        ApplicationDeployment? attempt,
        DockerServiceListItem rolledBackService,
        SwarmApplication application,
        IReadOnlyDictionary<string, DockerSecret>? swarmSecrets)
    {
        if (deploymentStore is null || attempt is null)
            return;

        var snapshot = DeploymentSnapshots.Capture(
            rolledBackService.Spec,
            swarmSecrets,
            application.RegistryCredentialId,
            rolledBackService.Spec.Labels?.GetValueOrDefault(KindLabel));
        var restoredDigest = DeploymentSnapshots.ExtractDigest(snapshot.Image);

        attempt.Image = snapshot.Image;
        attempt.ImageDigest = restoredDigest;
        attempt.RegistryCredentialId = snapshot.RegistryCredentialId;
        attempt.SpecSnapshotJson = DeploymentSnapshots.Serialize(snapshot);
        attempt.DesiredReplicas = checked((long)snapshot.Replicas);

        // Resolve or clear Git metadata against the restored image digest so history and subsequent
        // recoveries accurately reflect the rolled-back revision rather than the pre-rollback attempt.
        string? restoredGitCommit = null;
        string? restoredGitRef = null;
        string? restoredGitBuildId = null;
        if (!string.IsNullOrWhiteSpace(restoredDigest))
        {
            var priorHistory = await deploymentStore.ListAsync(
                application.SwarmId, application.Name, DefaultDeploymentHistoryLimit, CancellationToken.None);
            var match = priorHistory.FirstOrDefault(d =>
                d.Id != attempt.Id &&
                string.Equals(d.IntentId, application.IntentId, StringComparison.Ordinal) &&
                string.Equals(d.ImageDigest, restoredDigest, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(d.GitCommit));
            if (match is not null)
            {
                restoredGitCommit = match.GitCommit;
                restoredGitRef = match.GitRef;
                restoredGitBuildId = match.GitBuildId;
            }
        }

        attempt.GitCommit = restoredGitCommit;
        attempt.GitRef = restoredGitRef;
        attempt.GitBuildId = restoredGitBuildId;
        await deploymentStore.SaveAsync(CancellationToken.None);
    }

    private static (ulong ConvergedSlots, DockerSwarmTask[] ActiveSlotFailures, bool AllRunningTasksMatch) EvaluateTasksForSnapshot(
        DockerServiceListItem live,
        DockerSwarmTask[] tasks,
        DeploymentSpecSnapshot snapshot,
        IReadOnlyDictionary<string, DockerSecret> swarmSecrets,
        long sinceMs,
        bool relaxedSecrets,
        bool checkForceUpdate,
        ulong? expectedForceUpdate = null,
        bool matchLiveStorage = false)
    {
        var cutoff = sinceMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(sinceMs).AddSeconds(-5) : (DateTimeOffset?)null;
        var allRunningMatch = true;
        var sawRunningTask = false;
        var matchingTasks = new List<DockerSwarmTask>();

        foreach (var task in tasks)
        {
            var isRunning = string.Equals(task.Status?.State, "running", StringComparison.Ordinal);
            // Require verified task container specifications before counting any task as matching;
            // missing task specs must never bypass image, ForceUpdate, or runtime config verification.
            var matchesSpec = task.Spec?.ContainerSpec is not null &&
                DeploymentSnapshots.TaskTemplateMatchesSnapshot(
                    task.Spec, snapshot, swarmSecrets,
                    relaxedSecrets: relaxedSecrets,
                    checkForceUpdate: checkForceUpdate,
                    expectedForceUpdate: expectedForceUpdate) &&
                (!matchLiveStorage || ApplicationVolumes.HasSameVolumeConfiguration(task.Spec, live.Spec.TaskTemplate));

            if (isRunning)
            {
                sawRunningTask = true;
                if (!matchesSpec)
                    allRunningMatch = false;
            }

            if (matchesSpec)
                matchingTasks.Add(task);
        }

        // Evaluate convergence per slot so a transient historical failure in a slot that subsequently
        // converged to a healthy running replacement never blocks readiness or triggers spurious rollback.
        ulong convergedSlots = 0;
        var activeFailures = new List<DockerSwarmTask>();
        foreach (var slot in matchingTasks.GroupBy(task => (task.Slot, UnslottedId: task.Slot == 0 ? task.Id : null)))
        {
            var ordered = slot
                .OrderByDescending(task => task.CreatedAt ?? task.UpdatedAt)
                .ThenByDescending(task => string.Equals(task.Status?.State, "running", StringComparison.Ordinal))
                .ToArray();

            if (string.Equals(ordered[0].Status?.State, "running", StringComparison.Ordinal))
            {
                convergedSlots++;
                continue;
            }

            foreach (var candidate in ordered)
            {
                if (cutoff is { } minTime && candidate.CreatedAt is { } created && created < minTime)
                    continue;
                if (!string.IsNullOrWhiteSpace(candidate.Status?.Err) ||
                    candidate.Status?.State is "failed" or "rejected")
                {
                    activeFailures.Add(candidate);
                }
            }
        }

        return (convergedSlots, activeFailures.ToArray(), sawRunningTask && allRunningMatch);
    }

    private static bool IsReadyForSnapshot(
        ulong desiredReplicas,
        DockerServiceListItem live,
        ulong convergedSlots,
        bool allRunningTasksMatch)
    {
        if (desiredReplicas == 0)
            return true;

        if (live.ServiceStatus is { DesiredTasks: > 0 } status && status.RunningTasks < status.DesiredTasks)
            return false;

        return convergedSlots >= desiredReplicas && allRunningTasksMatch;
    }

    private static string BuildFailureReason(
        DockerServiceListItem live,
        DockerSwarmTask[] failedTasks,
        string fallback)
    {
        var latestError = failedTasks
            .OrderByDescending(t => t.UpdatedAt ?? t.CreatedAt)
            .Select(t => !string.IsNullOrWhiteSpace(t.Status?.Err)
                ? t.Status.Err
                : t.Status?.Message)
            .FirstOrDefault(msg => !string.IsNullOrWhiteSpace(msg));

        var updateMessage = live.UpdateStatus?.Message;
        string combined;
        if (!string.IsNullOrWhiteSpace(latestError) && !string.IsNullOrWhiteSpace(updateMessage) &&
            !updateMessage.Contains(latestError, StringComparison.OrdinalIgnoreCase))
        {
            combined = $"{updateMessage} ({latestError})";
        }
        else if (!string.IsNullOrWhiteSpace(latestError))
        {
            combined = latestError;
        }
        else if (!string.IsNullOrWhiteSpace(updateMessage))
        {
            combined = updateMessage;
        }
        else
        {
            return fallback;
        }

        return SanitizeDiagnosticText(combined, fallback);
    }

    private static string BuildTimeoutFailureReason(DockerSwarmTask[] failedTasks, string timeoutMessage)
    {
        var latestError = failedTasks
            .OrderByDescending(t => t.UpdatedAt ?? t.CreatedAt)
            .Select(t => !string.IsNullOrWhiteSpace(t.Status?.Err)
                ? t.Status.Err
                : t.Status?.Message)
            .FirstOrDefault(msg => !string.IsNullOrWhiteSpace(msg));
        if (string.IsNullOrWhiteSpace(latestError))
            return timeoutMessage;
        return SanitizeDiagnosticText($"{timeoutMessage} Last task error: {latestError}", timeoutMessage);
    }

    public static string SanitizeDiagnosticText(string? raw, string fallback, int maxLength = MaxDiagnosticLength)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        var text = PemPrivateKeyRegex().Replace(raw, "[REDACTED]");
        text = UrlCredentialsRegex().Replace(text, "$1[REDACTED]@");
        text = JsonSensitiveFieldRegex().Replace(text, "\"$1\":\"[REDACTED]\"");
        text = AuthorizationHeaderRegex().Replace(text, "$1: [REDACTED]");
        text = BearerTokenRegex().Replace(text, "Bearer [REDACTED]");
        text = BasicAuthRegex().Replace(text, "Basic [REDACTED]");
        text = SensitiveKeyValueRegex().Replace(text, "$1=[REDACTED]");
        text = ControlCharsRegex().Replace(text, " ").Trim();

        if (string.IsNullOrWhiteSpace(text))
            return fallback;

        if (text.Length > maxLength)
            text = text[..(maxLength - 1)].TrimEnd() + "…";

        return text;
    }

    private static void MarkDeploymentAbandoned(ApplicationDeployment deployment, string reason, long now)
    {
        if (deployment.Status == "deploying")
        {
            deployment.Status = "failed";
            deployment.FailureReason = reason;
            deployment.RecoveryStatus = "skipped";
            deployment.RecoveryMessage = reason;
            deployment.FinishedAt = now;
        }
        else if (deployment.RecoveryStatus == "recovering")
        {
            deployment.RecoveryStatus = "failed";
            deployment.RecoveryMessage = reason;
            deployment.RecoveredAt = now;
        }
    }

    private static string? AppendNote(string? existing, string? addition)
    {
        if (string.IsNullOrWhiteSpace(addition))
            return existing;
        if (string.IsNullOrWhiteSpace(existing))
            return addition;
        return existing.Contains(addition, StringComparison.Ordinal)
            ? existing
            : $"{existing} {addition}";
    }

    private static string? StripNote(string? existing, string marker)
    {
        if (string.IsNullOrWhiteSpace(existing))
            return null;
        var cleaned = existing.Replace(marker, string.Empty, StringComparison.Ordinal).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    private static string? ExtractSecretNote(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return null;
        var index = message.IndexOf("Secret '", StringComparison.Ordinal);
        return index >= 0 ? message[index..] : null;
    }

    private static string[]? MergeWarnings(string[]? primary, string[]? extra)
    {
        var count = (primary?.Length ?? 0) + (extra?.Length ?? 0);
        if (count == 0)
            return null;
        var merged = new List<string>(count);
        if (primary is { Length: > 0 })
            merged.AddRange(primary);
        if (extra is { Length: > 0 })
            merged.AddRange(extra);
        return merged.ToArray();
    }

    private static Dictionary<string, DockerSecret> BuildSyntheticSecretMetadataMap(
        IReadOnlyDictionary<string, DockerSecret>? existing,
        string secretId,
        string dockerSecretName,
        Dictionary<string, string> labels)
    {
        var map = existing is not null
            ? new Dictionary<string, DockerSecret>(existing, StringComparer.Ordinal)
            : new Dictionary<string, DockerSecret>(StringComparer.Ordinal);
        map[secretId] = new DockerSecret(
            secretId,
            null,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            new DockerSecretSpec(dockerSecretName, labels));
        return map;
    }

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PemPrivateKeyRegex();

    [GeneratedRegex(@"(https?://)[^/\s:@]+:[^@\s/]+@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlCredentialsRegex();

    [GeneratedRegex(@"\b(authorization|proxy-authorization)\s*[:=]\s*[^\r\n]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AuthorizationHeaderRegex();

    [GeneratedRegex(@"""(authorization|proxy-authorization|x-registry-auth|password|passwd|token|secret|api[_-]?key|access_token|refresh_token|client_secret)""\s*:\s*""(?:\\.|[^""\\])*""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JsonSensitiveFieldRegex();

    [GeneratedRegex(@"\bBearer\s+[A-Za-z0-9._~+/=-]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"\bBasic\s+[A-Za-z0-9+/=]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BasicAuthRegex();

    [GeneratedRegex(@"\b(authorization|x-registry-auth|password|passwd|token|secret|api[_-]?key)\s*[:=]\s*(?:""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*'|\S+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveKeyValueRegex();

    [GeneratedRegex(@"[\x00-\x1F\x7F]+")]
    private static partial Regex ControlCharsRegex();
}
