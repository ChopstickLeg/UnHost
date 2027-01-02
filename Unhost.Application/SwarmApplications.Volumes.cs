using System.Net;
using System.Text.Json;
using Unhost.Application.Models.Database;
using Unhost.Application.Models.DTO.Request;
using Unhost.Application.Models.DTO.Response;
using Unhost.Docker;
using Unhost.Docker.Models;
using static Unhost.Docker.SwarmServices;

namespace Unhost.Application;

public sealed partial class SwarmApplications
{
    public async Task<SwarmVolumeResponse[]> ListVolumesAsync(string swarm, CancellationToken cancellation)
    {
        await CheckClusterAsync(swarm, cancellation);
        var info = await docker.GetInfoAsync(cancellation);
        var connectedNodeId = info.Swarm?.NodeId;
        var nodes = await docker.ListNodesAsync(cancellation);
        var nodesById = nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var services = await docker.ListServicesAsync(cancellation);

        DockerVolume[] managerVolumes;
        try
        {
            managerVolumes = await docker.ListVolumesAsync(cancellation);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            managerVolumes = [];
        }

        var managerVolumesByName = managerVolumes
            .Where(v => !ApplicationVolumes.IsReservedDockerVolume(v))
            .ToDictionary(v => v.Name, StringComparer.Ordinal);

        var trackedList = volumeStore is not null
            ? await volumeStore.ListAsync(swarm, cancellation)
            : [];
        var trackedByName = trackedList.ToDictionary(v => v.Name, StringComparer.Ordinal);

        // Map volume name -> attached/reserved service info (excluding UnHost ingress service).
        var attachments = new Dictionary<string, (string ServiceId, string ServiceName, string MountPath, string? PinnedNodeId)>(StringComparer.Ordinal);
        var serviceNamesById = services.ToDictionary(s => s.Id, s => s.Spec.Name ?? s.Id, StringComparer.Ordinal);
        foreach (var service in services)
        {
            if (service.Spec.Name == SwarmIngress.IngressName &&
                service.Spec.Labels?.GetValueOrDefault(SwarmIngress.IngressOwnership) == swarm)
                continue;

            var mounts = ApplicationVolumes.ExtractNamedVolumeMounts(service.Spec);
            var pinnedNodeId = ExtractPinnedNodeId(service.Spec.TaskTemplate?.Placement?.Constraints);
            foreach (var mount in mounts)
            {
                if (!ApplicationVolumes.IsReservedVolumeName(mount.VolumeName) && !attachments.ContainsKey(mount.VolumeName))
                {
                    attachments[mount.VolumeName] = (service.Id, service.Spec.Name!, mount.MountPath, pinnedNodeId);
                }
            }

            if (service.PreviousSpec is not null &&
                service.UpdateStatus?.State is "updating" or "paused" or "rollback_started" or "rollback_paused")
            {
                var prevPinnedNodeId = ExtractPinnedNodeId(service.PreviousSpec.TaskTemplate?.Placement?.Constraints) ?? pinnedNodeId;
                foreach (var prevMount in ApplicationVolumes.ExtractNamedVolumeMounts(service.PreviousSpec))
                {
                    if (!ApplicationVolumes.IsReservedVolumeName(prevMount.VolumeName) && !attachments.ContainsKey(prevMount.VolumeName))
                    {
                        attachments[prevMount.VolumeName] = (service.Id, service.Spec.Name!, prevMount.MountPath, prevPinnedNodeId);
                    }
                }
            }
        }

        // Also mark volumes referenced by active/retiring Swarm tasks so the UI never offers deletion
        // or manual worker cleanup while a previous task is still stopping.
        foreach (var task in await docker.ListTasksAsync(cancellation))
        {
            if (task.Status?.State is not { } state || !ActiveTaskStates.Contains(state))
                continue;
            var taskMounts = task.Spec?.ContainerSpec?.Mounts;
            if (taskMounts is not { Length: > 0 })
                continue;

            var ownerName = serviceNamesById.GetValueOrDefault(task.ServiceId, task.ServiceId);
            var taskPinnedNodeId = ExtractPinnedNodeId(task.Spec?.Placement?.Constraints);
            foreach (var mount in taskMounts)
            {
                if (mount is not null && IsNamedVolumeMount(mount))
                {
                    var volName = mount.Source!.Trim();
                    if (!ApplicationVolumes.IsReservedVolumeName(volName) && !attachments.ContainsKey(volName))
                    {
                        attachments[volName] = (task.ServiceId, ownerName, mount.Target ?? string.Empty, taskPinnedNodeId);
                    }
                }
            }
        }

        // Also mark volumes referenced by pending (not yet deployed) managed application intents as attached
        // so they cannot be deleted before reconciliation completes.
        foreach (var pendingApp in await store.ListAsync(swarm, cancellation))
        {
            if (pendingApp.Removing || pendingApp.ServiceId is not null)
                continue;
            var pendingSpec = JsonSerializer.Deserialize(pendingApp.PinnedSpec, Json.DockerServiceSpec);
            var pinnedNodeId = ExtractPinnedNodeId(pendingSpec?.TaskTemplate?.Placement?.Constraints);
            foreach (var mount in ApplicationVolumes.ExtractNamedVolumeMounts(pendingSpec))
            {
                if (!ApplicationVolumes.IsReservedVolumeName(mount.VolumeName) && !attachments.ContainsKey(mount.VolumeName))
                {
                    attachments[mount.VolumeName] = (pendingApp.IntentId, pendingApp.Name, mount.MountPath, pinnedNodeId);
                }
            }
        }

        var allNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in trackedByName.Keys) allNames.Add(name);
        foreach (var name in attachments.Keys) allNames.Add(name);
        foreach (var name in managerVolumesByName.Keys) allNames.Add(name);

        // Reconcile tracked storage node locations whenever a live settled service's pinned node
        // differs from SQLite (for example, after a Docker Swarm native rollback of a relocation).
        if (volumeStore is not null)
        {
            var reconciledAny = false;
            foreach (var service in services)
            {
                if (service.Spec.Name == SwarmIngress.IngressName &&
                    service.Spec.Labels?.GetValueOrDefault(SwarmIngress.IngressOwnership) == swarm)
                    continue;
                if (service.UpdateStatus?.State is "updating" or "rollback_started")
                    continue;

                var livePinnedNodeId = ExtractPinnedNodeId(service.Spec.TaskTemplate?.Placement?.Constraints);
                if (string.IsNullOrWhiteSpace(livePinnedNodeId))
                    continue;

                foreach (var mount in ApplicationVolumes.ExtractNamedVolumeMounts(service.Spec))
                {
                    if (trackedByName.TryGetValue(mount.VolumeName, out var existingTracked) &&
                        !string.Equals(existingTracked.StorageNodeId, livePinnedNodeId, StringComparison.Ordinal))
                    {
                        var trackedEntity = await volumeStore.FindAsync(swarm, mount.VolumeName, cancellation);
                        if (trackedEntity is not null)
                        {
                            trackedEntity.StorageNodeId = livePinnedNodeId;
                            if (nodesById.TryGetValue(livePinnedNodeId, out var liveNode))
                                trackedEntity.StorageNodeHostname = ApplicationVolumes.NodeDisplayHostname(liveNode);
                            trackedEntity.LastApplicationName = service.Spec.Name;
                            trackedEntity.UpdatedAt = NowMs();
                            trackedByName[mount.VolumeName] = trackedEntity;
                            reconciledAny = true;
                        }
                    }
                }
            }

            if (reconciledAny)
                await volumeStore.SaveAsync(cancellation);
        }

        var results = new List<SwarmVolumeResponse>(allNames.Count);
        foreach (var name in allNames.OrderBy(n => n, StringComparer.Ordinal))
        {
            trackedByName.TryGetValue(name, out var tracked);
            var hasAttachment = attachments.TryGetValue(name, out var attachment);
            var existsOnManager = managerVolumesByName.TryGetValue(name, out var managerVol);

            var storageNodeId = hasAttachment && !string.IsNullOrWhiteSpace(attachment.PinnedNodeId)
                ? attachment.PinnedNodeId
                : tracked?.StorageNodeId
                    ?? (existsOnManager ? connectedNodeId : null);

            DockerNodeResponse? node = null;
            if (!string.IsNullOrWhiteSpace(storageNodeId))
                nodesById.TryGetValue(storageNodeId, out node);

            var hostname = node is not null
                ? ApplicationVolumes.NodeDisplayHostname(node)
                : tracked?.StorageNodeHostname;

            string? nodeStatus = null;
            if (!string.IsNullOrWhiteSpace(storageNodeId))
            {
                (nodeStatus, _) = ApplicationVolumes.EvaluateNodeHealth(storageNodeId, node, tracked?.StorageNodeHostname);
            }

            var isOnConnectedManager = !string.IsNullOrWhiteSpace(connectedNodeId) &&
                string.Equals(storageNodeId, connectedNodeId, StringComparison.Ordinal);

            var canDeleteViaApi = !hasAttachment && (isOnConnectedManager ||
                (string.IsNullOrWhiteSpace(storageNodeId) && existsOnManager));
            string? deleteHint = null;
            if (hasAttachment)
            {
                deleteHint = $"Attached to '{attachment.ServiceName}'. Detach or remove the application before deleting this volume.";
            }
            else if (!canDeleteViaApi)
            {
                var nodeLabel = !string.IsNullOrWhiteSpace(hostname) ? hostname : storageNodeId ?? "its storage node";
                var staleManagerNote = existsOnManager
                    ? " A stale local copy with the same name also exists on the connected manager node and will become deletable after forgetting this worker record."
                    : string.Empty;
                deleteHint = nodeStatus == "missing"
                    ? $"Storage node '{nodeLabel}' is no longer in this Swarm. You can forget this tracking record.{staleManagerNote}"
                    : $"Volume data resides on worker node '{nodeLabel}'. Run 'docker volume rm {name}' on that node, then forget this record.{staleManagerNote}";
            }

            long? createdAt = tracked?.CreatedAt;
            if (createdAt is null && managerVol?.CreatedAt is { } createdText &&
                DateTimeOffset.TryParse(createdText, out var parsedCreated))
            {
                createdAt = parsedCreated.ToUnixTimeMilliseconds();
            }

            results.Add(new SwarmVolumeResponse(
                Name: name,
                StorageNodeId: storageNodeId,
                StorageNodeHostname: hostname,
                StorageNodeStatus: nodeStatus,
                AttachedApplicationName: hasAttachment ? attachment.ServiceName : null,
                AttachedServiceId: hasAttachment ? attachment.ServiceId : null,
                MountPath: hasAttachment ? attachment.MountPath : null,
                LastApplicationName: hasAttachment ? attachment.ServiceName : tracked?.LastApplicationName,
                ExistsOnConnectedManager: existsOnManager,
                CanDeleteViaApi: canDeleteViaApi,
                DeleteHint: deleteHint,
                CreatedAt: createdAt));
        }

        return results.ToArray();
    }

    public async Task<SwarmVolumeResponse> CreateVolumeAsync(
        string swarm, CreateSwarmVolumeRequest request, CancellationToken cancellation)
    {
        var name = ApplicationVolumes.ValidateVolumeName(request.Name);

        var swarmGate = gate.ForSwarm(swarm);
        await swarmGate.WaitAsync(cancellation);
        try
        {
            await CheckClusterAsync(swarm, cancellation);
            var info = await docker.GetInfoAsync(cancellation);
            var connectedNodeId = info.Swarm?.NodeId;
            var nodes = await docker.ListNodesAsync(cancellation);
            var node = ApplicationVolumes.RequireExistingNode(request.StorageNodeId, nodes);
            var hostname = ApplicationVolumes.NodeDisplayHostname(node);
            var isConnectedManager = !string.IsNullOrWhiteSpace(connectedNodeId) &&
                string.Equals(node.Id, connectedNodeId, StringComparison.Ordinal);

            if (volumeStore is not null && await volumeStore.FindAsync(swarm, name, cancellation) is not null)
                throw new ApplicationProblem(409, $"A volume named '{name}' is already registered in this Swarm cluster.");

            var existsOnManager = false;
            if (isConnectedManager)
            {
                var existing = await docker.InspectVolumeIfPresentAsync(name, cancellation);
                if (existing is not null)
                {
                    if (ApplicationVolumes.IsReservedDockerVolume(existing))
                        throw new ApplicationProblem(409, $"Volume '{name}' is reserved for UnHost platform storage.");
                    throw new ApplicationProblem(409, $"A Docker volume named '{name}' already exists on node '{hostname}'. Attach it directly instead of creating a duplicate.");
                }

                await docker.CreateVolumeAsync(
                    name,
                    labels: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [ApplicationVolumes.VolumeSwarmLabel] = swarm,
                        [ApplicationVolumes.VolumeManagedLabel] = "true"
                    },
                    cancellationToken: cancellation);
                existsOnManager = true;
            }

            var nowMs = NowMs();
            if (volumeStore is not null)
            {
                volumeStore.Add(new SwarmVolume
                {
                    SwarmId = swarm,
                    Name = name,
                    StorageNodeId = node.Id,
                    StorageNodeHostname = hostname,
                    LastApplicationName = null,
                    CreatedAt = nowMs,
                    UpdatedAt = nowMs
                });
                await volumeStore.SaveAsync(cancellation);
            }

            var (nodeStatus, _) = ApplicationVolumes.EvaluateNodeHealth(node.Id, node, hostname);
            var canDeleteViaApi = existsOnManager || isConnectedManager;
            var deleteHint = canDeleteViaApi
                ? null
                : $"Volume data will be created on worker node '{hostname}' when attached. Run 'docker volume rm {name}' on that node to delete it, then forget this record.";

            return new SwarmVolumeResponse(
                Name: name,
                StorageNodeId: node.Id,
                StorageNodeHostname: hostname,
                StorageNodeStatus: nodeStatus,
                AttachedApplicationName: null,
                AttachedServiceId: null,
                MountPath: null,
                LastApplicationName: null,
                ExistsOnConnectedManager: existsOnManager,
                CanDeleteViaApi: canDeleteViaApi,
                DeleteHint: deleteHint,
                CreatedAt: nowMs);
        }
        finally
        {
            swarmGate.Release();
        }
    }

    public async Task RemoveVolumeAsync(
        string swarm, string rawName, bool forgetOnly, CancellationToken cancellation)
    {
        var name = ApplicationVolumes.ValidateVolumeName(rawName);

        var swarmGate = gate.ForSwarm(swarm);
        await swarmGate.WaitAsync(cancellation);
        try
        {
            await CheckClusterAsync(swarm, cancellation);
            var services = await docker.ListServicesAsync(cancellation);
            var serviceNamesById = services.ToDictionary(s => s.Id, s => s.Spec.Name ?? s.Id, StringComparer.Ordinal);
            foreach (var service in services)
            {
                var mounts = ApplicationVolumes.ExtractNamedVolumeMounts(service.Spec);
                if (mounts.Any(m => string.Equals(m.VolumeName, name, StringComparison.Ordinal)))
                {
                    throw new ApplicationProblem(409,
                        $"Volume '{name}' is currently mounted by service '{service.Spec.Name}'. Detach the volume or remove the application before deleting it.");
                }

                if (service.PreviousSpec is not null &&
                    service.UpdateStatus?.State is "updating" or "paused" or "rollback_started" or "rollback_paused" &&
                    ApplicationVolumes.ExtractNamedVolumeMounts(service.PreviousSpec)
                        .Any(m => string.Equals(m.VolumeName, name, StringComparison.Ordinal)))
                {
                    throw new ApplicationProblem(409,
                        $"Volume '{name}' is still referenced by the previous revision of service '{service.Spec.Name}' while its rollout is '{service.UpdateStatus.State}'. Wait for the rollout to settle before deleting it.");
                }
            }

            foreach (var pendingApp in await store.ListAsync(swarm, cancellation))
            {
                if (pendingApp.Removing || pendingApp.ServiceId is not null)
                    continue;
                var pendingSpec = JsonSerializer.Deserialize(pendingApp.PinnedSpec, Json.DockerServiceSpec);
                if (ApplicationVolumes.ExtractNamedVolumeMounts(pendingSpec)
                    .Any(m => string.Equals(m.VolumeName, name, StringComparison.Ordinal)))
                {
                    throw new ApplicationProblem(409,
                        $"Volume '{name}' is referenced by pending application '{pendingApp.Name}'. Wait for it to finish or remove that application record before deleting the volume.");
                }
            }

            foreach (var task in await docker.ListTasksAsync(cancellation))
            {
                if (task.Status?.State is not { } state || !ActiveTaskStates.Contains(state))
                    continue;
                if (task.Spec?.ContainerSpec?.Mounts?.Any(m =>
                    m is not null && IsNamedVolumeMount(m) &&
                    string.Equals(m.Source!.Trim(), name, StringComparison.Ordinal)) == true)
                {
                    var ownerName = serviceNamesById.GetValueOrDefault(task.ServiceId, task.ServiceId);
                    throw new ApplicationProblem(409,
                        $"Volume '{name}' is still in use by active task '{task.Id}' of service '{ownerName}' (state: {state}). Wait for the task to stop before deleting the volume.");
                }
            }

            var info = await docker.GetInfoAsync(cancellation);
            var connectedNodeId = info.Swarm?.NodeId;
            var tracked = volumeStore is not null
                ? await volumeStore.FindAsync(swarm, name, cancellation)
                : null;

            var isTrackedOnWorker = tracked is not null &&
                !string.IsNullOrWhiteSpace(connectedNodeId) &&
                !string.Equals(tracked.StorageNodeId, connectedNodeId, StringComparison.Ordinal);

            if (isTrackedOnWorker)
            {
                if (!forgetOnly)
                {
                    var nodeLabel = !string.IsNullOrWhiteSpace(tracked!.StorageNodeHostname)
                        ? $"'{tracked.StorageNodeHostname}' ({tracked.StorageNodeId})"
                        : $"'{tracked.StorageNodeId}'";
                    throw new ApplicationProblem(409,
                        $"Volume '{name}' resides on worker node {nodeLabel} and cannot be removed through the Swarm manager API. Run 'docker volume rm {name}' on that node, then forget the volume record.");
                }

                volumeStore!.Remove(tracked!);
                await volumeStore.SaveAsync(cancellation);
                return;
            }

            var existing = await docker.InspectVolumeIfPresentAsync(name, cancellation);
            if (existing is not null)
            {
                if (ApplicationVolumes.IsReservedDockerVolume(existing))
                    throw new ApplicationProblem(403, $"Volume '{name}' is reserved for UnHost platform storage and cannot be deleted.");

                if (!forgetOnly)
                {
                    try
                    {
                        await docker.RemoveVolumeAsync(name, force: false, cancellationToken: cancellation);
                    }
                    catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
                    {
                        // Already deleted out-of-band.
                    }
                    catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Conflict)
                    {
                        throw new ApplicationProblem(409,
                            $"Docker reports volume '{name}' is still in use by a container or stopped task. Wait for stopped tasks to clear before deleting it.");
                    }
                }
            }
            else if (tracked is null)
            {
                throw new ApplicationProblem(404, $"Volume '{name}' was not found on this Swarm cluster.");
            }

            if (tracked is not null)
            {
                volumeStore!.Remove(tracked);
                await volumeStore.SaveAsync(cancellation);
            }
        }
        finally
        {
            swarmGate.Release();
        }
    }

    public async Task<UpdateServiceResponse> UpdateVolumesAsync(
        string swarm, string id, ulong version, UpdateApplicationVolumesRequest request, CancellationToken cancellation)
    {
        if (request.Volumes is null)
            throw new ApplicationProblem(400, "Provide a volumes array (pass an empty array to detach all named volumes).");

        var validatedVolumes = ApplicationVolumes.ValidateVolumeInputs(request.Volumes);

        var swarmGate = gate.ForSwarm(swarm);
        await swarmGate.WaitAsync(cancellation);
        var credentialGateHeld = false;
        try
        {
            await CheckClusterAsync(swarm, cancellation);
            var service = await GetManagedAsync(swarm, id, cancellation);
            if (version != service.Version?.Index)
                throw new ApplicationProblem(409, "The application changed. Refresh it before updating storage volumes.");

            var current = service.Spec;
            var currentTask = current.TaskTemplate ?? new();
            var currentContainer = currentTask.ContainerSpec ?? new();
            var hasWritable = validatedVolumes.Any(v => !v.ReadOnly);
            var currentReplicas = current.Mode?.Replicated?.Replicas ?? 1;

            if (hasWritable && currentReplicas > 1)
            {
                throw new ApplicationProblem(400,
                    "Scale the application to at most 1 replica before attaching a writable local named volume.");
            }

            DockerNodeResponse? selectedNode = null;
            if (validatedVolumes.Length > 0)
            {
                var nodes = await docker.ListNodesAsync(cancellation);
                var existingConstraints = currentTask.Placement?.Constraints;
                var constraintsToValidate = string.IsNullOrWhiteSpace(request.StorageNodeId)
                    ? existingConstraints
                    : existingConstraints?.Where(c => !TryParsePinnedNodeId(c, out _)).ToArray();
                var requestedNodeId = ApplicationVolumes.ResolveRequestedStorageNodeId(
                    request.StorageNodeId,
                    constraintsToValidate);
                selectedNode = ApplicationVolumes.RequireExistingNode(requestedNodeId, nodes);

                await EnsureWritableVolumesUnclaimedByOtherServicesAsync(
                    swarm, validatedVolumes, excludeServiceId: service.Id, excludeApplicationName: service.Spec.Name, cancellation);
                await EnsureManagerVolumesExistAsync(swarm, validatedVolumes, selectedNode, currentContainer.Mounts, cancellation);
            }

            var mergedMounts = ApplicationVolumes.MergeNonVolumeMounts(currentContainer.Mounts, validatedVolumes);
            var updatedPlacement = validatedVolumes.Length > 0
                ? WithPinnedNodeConstraint(currentTask.Placement, selectedNode!.Id)
                : WithPinnedNodeConstraint(currentTask.Placement, null);

            var updatedSpec = current with
            {
                TaskTemplate = currentTask with
                {
                    Placement = updatedPlacement,
                    ContainerSpec = currentContainer with
                    {
                        Mounts = mergedMounts.Length > 0 ? mergedMounts : null
                    }
                }
            };

            if (hasWritable)
                updatedSpec = EnforceSingleWriterUpdatePolicy(updatedSpec);

            if (DockerService.MeasureServiceSpecBytes(updatedSpec) > 15 * 1024 * 1024)
                throw new ApplicationProblem(413, "Application specification exceeds the 15 MiB limit.");

            var (authHeader, authFrom, heldGate) = await ResolveManagedPullAuthAsync(swarm, service, cancellation);
            credentialGateHeld = heldGate;

            var application = await store.FindAsync(swarm, service.Spec.Name!, cancellation);
            var hasEvictedSecrets = HasEvictedPreviousSecrets(service, updatedSpec);

            await CheckClusterAsync(swarm, cancellation);
            cancellation.ThrowIfCancellationRequested();

            var storageChanged = !ApplicationVolumes.HasSameVolumeConfiguration(current, updatedSpec);
            IReadOnlyDictionary<string, DockerSecret>? updateSecrets = null;
            ApplicationDeployment? attempt = null;
            List<SupersededPriorAttempt>? priors = null;
            if (storageChanged && deploymentStore is not null && application is not null)
            {
                updateSecrets = service.Spec.TaskTemplate?.ContainerSpec?.Secrets is { Length: > 0 }
                    ? await LoadApplicationSecretsAsync(swarm, application.Name, application.IntentId, cancellation)
                    : new Dictionary<string, DockerSecret>(StringComparer.Ordinal);
                await PreparePreUpdateDeploymentStateAsync(swarm, application, service, updateSecrets, cancellation);
                var willRollout = currentReplicas > 0;
                (attempt, priors) = await BeginDeploymentAttemptAsync(
                    swarm, application, service.Id, updatedSpec, updateSecrets,
                    trigger: "volume_update",
                    registryCredentialId: application.RegistryCredentialId,
                    previousServiceVersion: checked((long)version),
                    baselineUpdateStartedAt: willRollout ? service.UpdateStatus?.StartedAt?.ToUnixTimeMilliseconds() : null,
                    source: null,
                    sourceDeploymentId: null,
                    sourceConfigVersion: null,
                    notes: selectedNode is not null
                        ? $"Pinned {validatedVolumes.Length} volume(s) to node '{ApplicationVolumes.NodeDisplayHostname(selectedNode)}'."
                        : "Detached local named volumes (volume data preserved).",
                    cancellation: cancellation);
            }

            var (prePersistedHold, priorHold) = await PrepareEvictingUpdateHoldAsync(application, hasEvictedSecrets, cancellation);

            DockerServiceUpdateResponse result;
            try
            {
                result = await docker.UpdateServiceAsync(
                    service.Id, version, updatedSpec, authFrom, registryAuth: authHeader, cancellationToken: CancellationToken.None);
            }
            catch (HttpRequestException error) when (error.StatusCode is { } status && (int)status is >= 400 and < 500)
            {
                await RecordDefinitiveDispatchFailureAsync(attempt, error, priors);
                if (prePersistedHold)
                    await SetSecretHoldAsync(application, priorHold, CancellationToken.None);
                throw;
            }
            catch
            {
                if (hasEvictedSecrets)
                    await RefreshEvictingUpdateHoldAsync(swarm, service.Spec.Name!, application, priorHold);
                throw;
            }

            await ClearPreservedPreviousSpecIfSetAsync(application);

            if (validatedVolumes.Length > 0 && selectedNode is not null)
            {
                await RecordTrackedVolumesAsync(swarm, service.Spec.Name!, validatedVolumes, selectedNode, CancellationToken.None);
            }
            else if (validatedVolumes.Length == 0)
            {
                // Reconcile any detached volumes against the settled pre-detach live spec so a prior
                // Swarm native rollback cannot leave stale relocation metadata behind after detachment.
                await RecordTrackedVolumesFromSpecAsync(swarm, service.Spec.Name!, current, CancellationToken.None);
            }

            if (hasEvictedSecrets || priorHold is not null)
                await ResolvePostUpdateSecretHoldAsync(swarm, service, updatedSpec, service.Spec, application, priorHold);

            return new(result.Warnings);
        }
        finally
        {
            if (credentialGateHeld)
                gate.CredentialGate.Release();
            swarmGate.Release();
        }
    }

    private static readonly HashSet<string> ActiveTaskStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "new", "allocated", "pending", "assigned", "accepted", "preparing", "ready", "starting", "running"
    };

    private async Task EnsureWritableVolumesUnclaimedByOtherServicesAsync(
        string swarm,
        ApplicationVolumes.ValidatedVolumeMount[] volumes,
        string? excludeServiceId,
        string? excludeApplicationName,
        CancellationToken cancellation)
    {
        var writableNames = volumes
            .Where(v => !v.ReadOnly)
            .Select(v => v.VolumeName)
            .ToHashSet(StringComparer.Ordinal);
        if (writableNames.Count == 0)
            return;

        // 1. Check live Swarm services.
        var services = await docker.ListServicesAsync(cancellation);
        var serviceNamesById = services.ToDictionary(s => s.Id, s => s.Spec.Name ?? s.Id, StringComparer.Ordinal);
        foreach (var other in services)
        {
            if (excludeServiceId is not null && string.Equals(other.Id, excludeServiceId, StringComparison.Ordinal))
                continue;
            if (excludeApplicationName is not null && string.Equals(other.Spec.Name, excludeApplicationName, StringComparison.Ordinal))
                continue;
            if (other.Spec.Name == SwarmIngress.IngressName &&
                other.Spec.Labels?.GetValueOrDefault(SwarmIngress.IngressOwnership) == swarm)
                continue;

            foreach (var mount in ApplicationVolumes.ExtractNamedVolumeMounts(other.Spec))
            {
                if (!mount.ReadOnly && writableNames.Contains(mount.VolumeName))
                {
                    throw new ApplicationProblem(409,
                        $"Volume '{mount.VolumeName}' is already mounted writable by service '{other.Spec.Name}'. Detach it or remove that service first so only one writer accesses the volume.");
                }
            }

            if (other.PreviousSpec is not null &&
                other.UpdateStatus?.State is "updating" or "paused" or "rollback_started" or "rollback_paused")
            {
                foreach (var prevMount in ApplicationVolumes.ExtractNamedVolumeMounts(other.PreviousSpec))
                {
                    if (!prevMount.ReadOnly && writableNames.Contains(prevMount.VolumeName))
                    {
                        throw new ApplicationProblem(409,
                            $"Volume '{prevMount.VolumeName}' is still referenced by the previous revision of service '{other.Spec.Name}' while its rollout is '{other.UpdateStatus.State}'. Wait for the rollout to settle before attaching it elsewhere.");
                    }
                }
            }
        }

        // 2. Check pending (not yet deployed) managed application intents so concurrent/reconciled creates cannot dual-claim.
        var pendingApps = await store.ListAsync(swarm, cancellation);
        foreach (var otherApp in pendingApps)
        {
            if (otherApp.Removing || otherApp.ServiceId is not null)
                continue;
            if (excludeApplicationName is not null && string.Equals(otherApp.Name, excludeApplicationName, StringComparison.Ordinal))
                continue;

            var pendingSpec = JsonSerializer.Deserialize(otherApp.PinnedSpec, Json.DockerServiceSpec);
            foreach (var mount in ApplicationVolumes.ExtractNamedVolumeMounts(pendingSpec))
            {
                if (!mount.ReadOnly && writableNames.Contains(mount.VolumeName))
                {
                    throw new ApplicationProblem(409,
                        $"Volume '{mount.VolumeName}' is already reserved by pending application '{otherApp.Name}'. Wait for it to finish or remove that record first.");
                }
            }
        }

        // 3. Check non-terminal (still running or retiring) tasks on other services so a new writer cannot overlap a stopping old writer.
        var tasks = await docker.ListTasksAsync(cancellation);
        foreach (var task in tasks)
        {
            if (excludeServiceId is not null && string.Equals(task.ServiceId, excludeServiceId, StringComparison.Ordinal))
                continue;
            if (task.Status?.State is not { } state || !ActiveTaskStates.Contains(state))
                continue;

            var mounts = task.Spec?.ContainerSpec?.Mounts;
            if (mounts is not { Length: > 0 })
                continue;

            foreach (var mount in mounts)
            {
                if (mount is not null && IsWritableLocalVolumeMount(mount) && writableNames.Contains(mount.Source!.Trim()))
                {
                    var ownerName = serviceNamesById.GetValueOrDefault(task.ServiceId, task.ServiceId);
                    throw new ApplicationProblem(409,
                        $"Volume '{mount.Source!.Trim()}' is still in use by active task '{task.Id}' of service '{ownerName}' (state: {state}). Wait for the previous writer task to stop before attaching it elsewhere.");
                }
            }
        }
    }

    private async Task RecordTrackedVolumesFromSpecAsync(
        string swarm,
        string applicationName,
        DockerServiceSpec spec,
        CancellationToken cancellation)
    {
        if (volumeStore is null)
            return;

        var mounts = ApplicationVolumes.ExtractNamedVolumeMounts(spec);
        var pinnedNodeId = ExtractPinnedNodeId(spec.TaskTemplate?.Placement?.Constraints);
        if (mounts.Length == 0 || string.IsNullOrWhiteSpace(pinnedNodeId))
            return;

        DockerNodeResponse? node = null;
        try
        {
            var nodes = await docker.ListNodesAsync(cancellation);
            node = nodes.FirstOrDefault(n => string.Equals(n.Id, pinnedNodeId, StringComparison.Ordinal));
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or TimeoutException)
        {
            node = null;
        }

        var hostname = node is not null ? ApplicationVolumes.NodeDisplayHostname(node) : null;
        var nowMs = NowMs();
        foreach (var mount in mounts)
        {
            var existing = await volumeStore.FindAsync(swarm, mount.VolumeName, cancellation);
            if (existing is null)
            {
                volumeStore.Add(new SwarmVolume
                {
                    SwarmId = swarm,
                    Name = mount.VolumeName,
                    StorageNodeId = pinnedNodeId,
                    StorageNodeHostname = hostname,
                    LastApplicationName = applicationName,
                    CreatedAt = nowMs,
                    UpdatedAt = nowMs
                });
            }
            else
            {
                existing.StorageNodeId = pinnedNodeId;
                if (!string.IsNullOrWhiteSpace(hostname))
                    existing.StorageNodeHostname = hostname;
                existing.LastApplicationName = applicationName;
                existing.UpdatedAt = nowMs;
            }
        }

        await volumeStore.SaveAsync(cancellation);
    }

    private async Task EnsureManagerVolumesExistAsync(
        string swarm,
        ApplicationVolumes.ValidatedVolumeMount[] volumes,
        DockerNodeResponse selectedNode,
        DockerMount[]? sourceMounts,
        CancellationToken cancellation)
    {
        if (volumes.Length == 0)
            return;

        var info = await docker.GetInfoAsync(cancellation);
        if (string.IsNullOrWhiteSpace(info.Swarm?.NodeId) ||
            !string.Equals(info.Swarm.NodeId, selectedNode.Id, StringComparison.Ordinal))
        {
            // Worker node volumes are created or attached by Docker Swarm when the pinned task schedules there.
            return;
        }

        var customDriverVolumes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mount in sourceMounts ?? [])
        {
            if (mount is null || !IsNamedVolumeMount(mount))
                continue;
            var volOpts = mount.VolumeOptions;
            var hasCustomDriver = volOpts?.DriverConfig is { } driver &&
                (!string.IsNullOrWhiteSpace(driver.Name) || driver.Options is { Count: > 0 });
            var hasCustomLabels = volOpts?.Labels is { Count: > 0 };
            if (hasCustomDriver || hasCustomLabels)
                customDriverVolumes.Add(mount.Source!.Trim());
        }

        foreach (var volume in volumes)
        {
            var existing = await docker.InspectVolumeIfPresentAsync(volume.VolumeName, cancellation);
            if (existing is not null)
            {
                if (ApplicationVolumes.IsReservedDockerVolume(existing))
                {
                    throw new ApplicationProblem(409,
                        $"Volume '{volume.VolumeName}' is reserved for UnHost platform storage and cannot be attached to an application.");
                }
                continue;
            }

            if (customDriverVolumes.Contains(volume.VolumeName))
            {
                // Leave volume creation to Docker Swarm so custom VolumeOptions.DriverConfig and Labels are honored.
                continue;
            }

            await docker.CreateVolumeAsync(
                volume.VolumeName,
                labels: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [ApplicationVolumes.VolumeSwarmLabel] = swarm,
                    [ApplicationVolumes.VolumeManagedLabel] = "true"
                },
                cancellationToken: cancellation);
        }
    }

    private async Task RecordTrackedVolumesAsync(
        string swarm,
        string applicationName,
        ApplicationVolumes.ValidatedVolumeMount[] volumes,
        DockerNodeResponse selectedNode,
        CancellationToken cancellation)
    {
        if (volumeStore is null || volumes.Length == 0)
            return;

        var hostname = ApplicationVolumes.NodeDisplayHostname(selectedNode);
        var nowMs = NowMs();
        foreach (var volume in volumes)
        {
            var existing = await volumeStore.FindAsync(swarm, volume.VolumeName, cancellation);
            if (existing is null)
            {
                volumeStore.Add(new SwarmVolume
                {
                    SwarmId = swarm,
                    Name = volume.VolumeName,
                    StorageNodeId = selectedNode.Id,
                    StorageNodeHostname = hostname,
                    LastApplicationName = applicationName,
                    CreatedAt = nowMs,
                    UpdatedAt = nowMs
                });
            }
            else
            {
                existing.StorageNodeId = selectedNode.Id;
                existing.StorageNodeHostname = hostname;
                existing.LastApplicationName = applicationName;
                existing.UpdatedAt = nowMs;
            }
        }

        await volumeStore.SaveAsync(cancellation);
    }

    private async Task<(DockerNodeResponse[]? Nodes, IReadOnlyDictionary<string, SwarmVolume>? TrackedVolumes)>
        LoadStorageContextIfNeededAsync(string swarm, bool needed, CancellationToken cancellation)
    {
        if (!needed)
            return (null, null);

        DockerNodeResponse[]? nodes = null;
        try
        {
            nodes = await docker.ReadCache.CoalesceAsync("nodes", docker.ListNodesAsync, cancellation);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or TimeoutException)
        {
            docker.ReadCache.InvalidateNodeHostnames();
            nodes = null;
        }

        IReadOnlyDictionary<string, SwarmVolume>? tracked = null;
        if (volumeStore is not null)
        {
            var list = await volumeStore.ListAsync(swarm, cancellation);
            tracked = list.ToDictionary(v => v.Name, StringComparer.Ordinal);
        }

        return (nodes, tracked);
    }
}
