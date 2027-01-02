using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Unhost.Application.Models.Database;
using Unhost.Application.Models.DTO.Request;
using Unhost.Application.Models.DTO.Response;
using Unhost.Caddy;
using Unhost.Docker;
using Unhost.Docker.Models;
using Microsoft.Extensions.Logging;
using System.Text.Json.Serialization;
using static Unhost.Docker.SwarmServices;

namespace Unhost.Application;

public sealed partial class SwarmApplications(
    DockerService docker, ILocalSwarmStore clusters, ISwarmApplicationStore store, ApplicationMutationGate gate,
    CaddyService caddy, bool isRemote = false, RegistryCredentials? registries = null,
    TimeSpan? ambiguousSecretHoldDuration = null, TimeProvider? timeProvider = null,
    IGitBuildStore? gitBuildStore = null, Func<string, string, bool>? hasActiveGitBuild = null,
    IApplicationDeploymentStore? deploymentStore = null, string? clusterId = null,
    DeploymentTrackingOptions? deploymentOptions = null,
    ISwarmVolumeStore? volumeStore = null)
{
    private static readonly TimeSpan DefaultAmbiguousSecretHold = TimeSpan.FromSeconds(65);
    private TimeSpan AmbiguousSecretHold => ambiguousSecretHoldDuration ?? DefaultAmbiguousSecretHold;
    private TimeProvider Clock => timeProvider ?? TimeProvider.System;
    private long NowMs() => Clock.GetUtcNow().ToUnixTimeMilliseconds();
    private long NextHoldDeadlineMs() => Clock.GetUtcNow().Add(AmbiguousSecretHold).ToUnixTimeMilliseconds();
    private const string ApplicationLabel = "unhost.application";
    private const string KindLabel = "unhost.kind";
    private const string SwarmLabel = "unhost.swarm";
    private const string IntentLabel = "unhost.intent";
    private const string RoutePublishedLabel = "unhost.ingress.published";
    private const string AttachmentOwnershipLabel = "unhost.ingress.attachment";
    private const string RegistryCredentialLabel = "unhost.registry.credential";
    private static readonly ApplicationJsonContext Json = ApplicationJsonContext.Default;
    private static readonly IReadOnlyDictionary<string, DockerSecret> EmptySecretMap =
        new Dictionary<string, DockerSecret>(StringComparer.Ordinal);

    public async Task<string> CheckClusterAsync(
        string? selected, CancellationToken cancellation, bool coalesce = false)
    {
        DockerSwarmResponse swarm;
        try
        {
            swarm = coalesce
                ? await docker.GetSwarmCoalescedAsync(cancellation)
                : await docker.GetSwarmAsync(cancellation);
        }
        catch (HttpRequestException error) when (DockerService.IsNotActiveSwarmManagerError(error))
        {
            docker.ReadCache.ClearAll();
            throw new ApplicationProblem(409, "Connect UnHost to an active Swarm manager.");
        }

        if (selected != swarm.Id)
        {
            docker.ReadCache.ClearAll();
            throw new ApplicationProblem(409, "The selected Swarm does not match the connected cluster. Refresh the cluster selection.");
        }

        if (!await clusters.ContainsAsync(swarm.Id, cancellation, isRemote))
            throw new ApplicationProblem(409, "Import this Swarm before managing its applications.");

        return swarm.Id;
    }

    public async Task<CreateServiceResponse> CreateAsync(
        string swarm, CreateServiceRequest request, string? registryAuth, CancellationToken cancellation,
        DeploymentSourceMetadata? deploymentSource = null)
    {
        if (request.Name is not { } name || !ApplicationName().IsMatch(name))
            throw new ApplicationProblem(400, "Enter an application name of up to 63 lowercase letters, digits or hyphens. Start and end with a letter or digit.");

        var kind = request.Kind ?? "web";
        if (kind is not ("web" or "worker"))
            throw new ApplicationProblem(400, "Choose application kind 'web' or 'worker'.");

        var image = request.TaskTemplate?.ContainerSpec?.Image ?? request.Image;
        if (request.TaskTemplate?.ContainerSpec?.Image is null && !string.IsNullOrWhiteSpace(request.RegistryUrl))
            image = $"{request.RegistryUrl.TrimEnd('/')}/{image}";

        if (request.EnvironmentVariables is not null && request.TaskTemplate?.ContainerSpec?.Env is not null)
            throw new ApplicationProblem(400, "Supply either environmentVariables or taskTemplate.containerSpec.env, not both.");

        if (request.TaskTemplate?.ContainerSpec?.Secrets is { Length: > 0 })
            throw new ApplicationProblem(400, "Manage application secrets through the dedicated secrets field or secrets endpoints.");

        var normalizedEnv = request.EnvironmentVariables is not null
            ? ApplicationSettings.NormalizeAndValidateEnv(request.EnvironmentVariables)
            : ApplicationSettings.NormalizeAndValidateRawEnv(request.TaskTemplate?.ContainerSpec?.Env);
        var effectiveEnv = normalizedEnv is { Length: > 0 } ? normalizedEnv : null;
        var initialSecrets = ApplicationSettings.ValidateInitialSecrets(request.Secrets);

        var rawMounts = request.TaskTemplate?.ContainerSpec?.Mounts;
        var hasRawVolumeMounts = rawMounts?.Any(m => m is not null && (m.Type is null || string.Equals(m.Type, "volume", StringComparison.OrdinalIgnoreCase))) == true;
        if (request.Volumes is not null && hasRawVolumeMounts)
            throw new ApplicationProblem(400, "Supply either volumes or taskTemplate.containerSpec.mounts for named volumes, not both.");

        var validatedVolumes = request.Volumes is not null
            ? ApplicationVolumes.ValidateVolumeInputs(request.Volumes)
            : ApplicationVolumes.ValidateRawNamedVolumeMounts(rawMounts);
        var hasWritableLocalVolume = validatedVolumes.Any(v => !v.ReadOnly);
        var mode = ReplicatedMode(request.Mode);
        if (hasWritableLocalVolume && (mode.Replicated?.Replicas ?? 1) > 1)
            throw new ApplicationProblem(400, ApplicationVolumes.SingleWriterReplicaMessage);

        var task = request.TaskTemplate ?? new();
        string? requestedStorageNodeId = null;
        var updatedPlacement = task.Placement;
        var mergedMounts = rawMounts;
        if (validatedVolumes.Length > 0)
        {
            requestedStorageNodeId = ApplicationVolumes.ResolveRequestedStorageNodeId(request.StorageNodeId, task.Placement?.Constraints);
            if (string.IsNullOrWhiteSpace(requestedStorageNodeId))
                throw new ApplicationProblem(400, "Select the Swarm storage node that holds the named volume data.");
            updatedPlacement = WithPinnedNodeConstraint(task.Placement, requestedStorageNodeId);
            mergedMounts = ApplicationVolumes.MergeNonVolumeMounts(rawMounts, validatedVolumes);
        }
        else if (!string.IsNullOrWhiteSpace(request.StorageNodeId))
        {
            throw new ApplicationProblem(400, "Attach at least one named volume when specifying a storage node.");
        }

        var spec = new DockerServiceSpec
        {
            Name = name,
            Labels = StampLabels(request.Labels, name, kind, swarm, ""),
            Mode = mode,
            TaskTemplate = task with
            {
                Placement = updatedPlacement,
                ContainerSpec = (task.ContainerSpec ?? new()) with
                {
                    Image = image,
                    Env = effectiveEnv,
                    Secrets = null,
                    Mounts = mergedMounts is { Length: > 0 } ? mergedMounts : null
                }
            },
            UpdateConfig = request.UpdateConfig,
            RollbackConfig = request.RollbackConfig,
            Networks = request.Networks,
            EndpointSpec = request.EndpointSpec
        };
        if (hasWritableLocalVolume)
            spec = EnforceSingleWriterUpdatePolicy(spec);
        var serializedSpec = JsonSerializer.SerializeToUtf8Bytes(spec, Json.DockerServiceSpec);
        if (serializedSpec.Length > 15 * 1024 * 1024)
            throw new ApplicationProblem(413, "Application specification exceeds the 15 MiB limit.");
        var requestHash = ComputeCreateRequestHash(serializedSpec, request.RegistryCredentialId, initialSecrets);

        var swarmGate = gate.ForSwarm(swarm);
        await swarmGate.WaitAsync(cancellation);
        var credentialGateHeld = false;
        try
        {
            if (!string.IsNullOrWhiteSpace(request.RegistryCredentialId))
            {
                await gate.CredentialGate.WaitAsync(cancellation);
                credentialGateHeld = true;
            }

            var resolvedAuth = registries is not null
                ? await registries.ResolveAuthForImageAsync(request.RegistryCredentialId, registryAuth, image, cancellation)
                : new RegistryCredentials.ResolvedRegistryAuth(registryAuth, null, null, null);

            await CheckClusterAsync(swarm, cancellation);
            var application = await store.FindAsync(swarm, name, cancellation);
            if (application is not null)
            {
                if (application.Removing || application.RequestHash != requestHash)
                    throw new ApplicationProblem(409, "An application with this name already exists. Use its update action or choose another name.");

                if (application.ServiceId is { } serviceId)
                {
                    var service = await docker.InspectIfPresentAsync(serviceId, cancellation)
                        ?? throw new ApplicationProblem(409, "The application service is missing. Remove the application by its service ID before deploying it again.");
                    RequireOwnership(application, service);
                    return new(serviceId, null);
                }

                return await DeployAsync(
                    application, resolvedAuth.EncodedHeader, cancellation,
                    deploymentSource: deploymentSource);
            }

            if (await docker.InspectByExactNameAsync(name, cancellation) is not null)
                throw new ApplicationProblem(409, "A Docker service already uses this application name. Choose another name.");

            DockerNodeResponse? selectedStorageNode = null;
            if (validatedVolumes.Length > 0)
            {
                var nodes = await docker.ListNodesAsync(cancellation);
                selectedStorageNode = ApplicationVolumes.RequireExistingNode(requestedStorageNodeId, nodes);
                await EnsureWritableVolumesUnclaimedByOtherServicesAsync(swarm, validatedVolumes, excludeServiceId: null, excludeApplicationName: name, cancellation);
                await EnsureManagerVolumesExistAsync(swarm, validatedVolumes, selectedStorageNode, spec.TaskTemplate?.ContainerSpec?.Mounts, cancellation);
            }

            var intentId = Guid.NewGuid().ToString("N");
            spec.Labels![IntentLabel] = intentId;
            if (!string.IsNullOrWhiteSpace(resolvedAuth.CredentialId))
                spec.Labels[RegistryCredentialLabel] = resolvedAuth.CredentialId;
            else
                spec.Labels.Remove(RegistryCredentialLabel);
            var isInternalRegistryAuth = resolvedAuth.IsManagedInternalRegistry;
            spec = await docker.PinImageAsync(
                spec,
                resolvedAuth.EncodedHeader,
                cancellation,
                resolvedAuth.CredentialName,
                verifyDigest: !string.IsNullOrWhiteSpace(resolvedAuth.CredentialId) || isInternalRegistryAuth);
            await CheckClusterAsync(swarm, cancellation);

            var readyToDeploy = false;
            var createOutcomeAmbiguous = false;
            SwarmApplication? persistedIntent = null;
            Dictionary<string, DockerSecret>? initialSecretMetadata = null;
            try
            {
                if (initialSecrets.Length > 0)
                {
                    if (isRemote)
                        await LoadApplicationSecretsAsync(swarm, name, intentId, cancellation);

                    // Persist a Removing=true ownership record with a pre-set hold deadline before creating any
                    // Swarm secrets so a crash, timeout, or failed cleanup always remains recoverable by reconciliation.
                    var placeholderSpec = JsonSerializer.Serialize(spec, Json.DockerServiceSpec);
                    persistedIntent = new()
                    {
                        SwarmId = swarm,
                        Name = name,
                        IntentId = intentId,
                        RequestHash = requestHash,
                        PinnedSpec = placeholderSpec,
                        Removing = true,
                        SecretHoldExpiresAt = NextHoldDeadlineMs(),
                        RegistryCredentialId = resolvedAuth.CredentialId
                    };
                    store.Add(persistedIntent);
                    await store.SaveAsync(cancellation);
                    gate.MarkApplicationsDirty();

                    var nowMs = NowMs();
                    var references = new DockerSecretReference[initialSecrets.Length];
                    initialSecretMetadata = new Dictionary<string, DockerSecret>(initialSecrets.Length, StringComparer.Ordinal);
                    for (var i = 0; i < initialSecrets.Length; i++)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        // Revalidate cluster identity before every secret create so a mid-batch Swarm switch
                        // can never send secrets to the wrong cluster.
                        await CheckClusterAsync(swarm, cancellation);
                        if (i > 0)
                        {
                            persistedIntent.SecretHoldExpiresAt = NextHoldDeadlineMs();
                            await store.SaveAsync(cancellation);
                        }

                        var secret = initialSecrets[i];
                        var dockerSecretName = ApplicationSettings.BuildDockerSecretName(intentId, secret.Name, 1);
                        var labels = ApplicationSettings.BuildSecretLabels(
                            swarm, name, intentId, secret.Name, secret.Target, 1, nowMs,
                            SwarmLabel, ApplicationLabel, IntentLabel);
                        DockerSecretCreateResponse created;
                        try
                        {
                            // Decouple dispatched creation from caller cancellation so we await the real outcome
                            // before cleaning up and never delete the Removing record ahead of a late remote create.
                            created = await docker.CreateSecretAsync(
                                new DockerSecretCreateRequest(dockerSecretName, Convert.ToBase64String(secret.ValueBytes), labels),
                                CancellationToken.None);
                        }
                        catch (HttpRequestException error) when (error.StatusCode is { } status && (int)status is >= 400 and < 500)
                        {
                            throw;
                        }
                        catch
                        {
                            createOutcomeAmbiguous = true;
                            throw;
                        }

                        references[i] = ApplicationSettings.BuildSecretReference(created.Id, dockerSecretName, secret.Target);
                        var createdSecret = new DockerSecret(
                            created.Id, null,
                            DateTimeOffset.FromUnixTimeMilliseconds(nowMs),
                            DateTimeOffset.FromUnixTimeMilliseconds(nowMs),
                            new DockerSecretSpec(dockerSecretName, labels));
                        initialSecretMetadata[created.Id] = createdSecret;
                        docker.ReadCache.CacheManagedSecret(swarm, name, intentId, createdSecret);
                    }

                    cancellation.ThrowIfCancellationRequested();
                    spec = spec with
                    {
                        TaskTemplate = spec.TaskTemplate! with
                        {
                            ContainerSpec = spec.TaskTemplate.ContainerSpec! with { Secrets = references }
                        }
                    };
                }

                await CheckClusterAsync(swarm, cancellation);
                if (DockerService.MeasureServiceSpecBytes(spec) > 15 * 1024 * 1024)
                    throw new ApplicationProblem(413, "Application specification exceeds the 15 MiB limit.");
                var pinnedSpec = JsonSerializer.Serialize(spec, Json.DockerServiceSpec);
                if (System.Text.Encoding.UTF8.GetByteCount(pinnedSpec) > 15 * 1024 * 1024)
                    throw new ApplicationProblem(413, "Application specification exceeds the 15 MiB limit.");

                if (persistedIntent is not null)
                {
                    persistedIntent.PinnedSpec = pinnedSpec;
                    persistedIntent.Removing = false;
                    persistedIntent.SecretHoldExpiresAt = null;
                    application = persistedIntent;
                }
                else
                {
                    application = new()
                    {
                        SwarmId = swarm,
                        Name = name,
                        IntentId = intentId,
                        RequestHash = requestHash,
                        PinnedSpec = pinnedSpec,
                        RegistryCredentialId = resolvedAuth.CredentialId
                    };
                    store.Add(application);
                }

                await store.SaveAsync(cancellation);
                gate.MarkApplicationsDirty();
                if (validatedVolumes.Length > 0 && selectedStorageNode is not null)
                    await RecordTrackedVolumesAsync(swarm, name, validatedVolumes, selectedStorageNode, cancellation);
                readyToDeploy = true;
                return await DeployAsync(
                    application, resolvedAuth.EncodedHeader, cancellation,
                    initialSecretMetadata: initialSecretMetadata,
                    deploymentSource: deploymentSource);
            }
            catch
            {
                if (!readyToDeploy && persistedIntent is not null)
                {
                    if (createOutcomeAmbiguous)
                    {
                        // Refresh the hold deadline so neither reconciliation nor immediate removal can delete
                        // the record ahead of a late Docker commit (the pre-dispatch deadline already guards crashes).
                        try
                        {
                            persistedIntent.SecretHoldExpiresAt = NextHoldDeadlineMs();
                            await store.SaveAsync(CancellationToken.None);
                        }
                        catch
                        {
                            // Best-effort refresh; Removing = true and the pre-dispatch SecretHoldExpiresAt are already persisted.
                        }
                    }
                    else
                    {
                        try
                        {
                            // Verify we are still connected to the original Swarm before and after cleanup before discarding ownership.
                            await CheckClusterAsync(swarm, CancellationToken.None);
                            await RemoveOwnedApplicationSecretsAsync(persistedIntent, CancellationToken.None);
                            await CheckClusterAsync(swarm, CancellationToken.None);
                            store.Remove(persistedIntent);
                            await store.SaveAsync(CancellationToken.None);
                        }
                        catch
                        {
                            // Leave persistedIntent with Removing = true so reconciliation finishes secret cleanup on the original Swarm.
                        }
                    }
                }
                throw;
            }
        }
        finally
        {
            if (credentialGateHeld)
                gate.CredentialGate.Release();
            swarmGate.Release();
        }
    }

    private async Task<CreateServiceResponse> DeployAsync(
        SwarmApplication application, string? registryAuth, CancellationToken cancellation,
        IReadOnlyDictionary<string, DockerSecret>? initialSecretMetadata = null,
        DeploymentSourceMetadata? deploymentSource = null)
    {
        await CheckClusterAsync(application.SwarmId, cancellation);
        var key = (application.SwarmId, application.Name);
        if (gate.InFlightCreates.TryGetValue(key, out var existingCreate))
        {
            try { await existingCreate.WaitAsync(cancellation); }
            catch (Exception) when (!cancellation.IsCancellationRequested) { }
        }

        var service = await docker.InspectByExactNameAsync(application.Name, cancellation);
        DockerServiceCreateResponse result;
        ApplicationDeployment? trackedAttempt = null;
        if (service is null)
        {
            await CheckClusterAsync(application.SwarmId, cancellation);
            var spec = JsonSerializer.Deserialize(application.PinnedSpec, Json.DockerServiceSpec)!;
            var pinnedVolumes = ApplicationVolumes.ExtractNamedVolumeMounts(spec);
            if (pinnedVolumes.Length > 0)
            {
                await EnsureWritableVolumesUnclaimedByOtherServicesAsync(
                    application.SwarmId, pinnedVolumes, excludeServiceId: null, excludeApplicationName: application.Name, cancellation);
            }
            var secretMetadata = initialSecretMetadata;
            if (secretMetadata is null && spec.TaskTemplate?.ContainerSpec?.Secrets is { Length: > 0 })
                secretMetadata = await LoadApplicationSecretsAsync(application.SwarmId, application.Name, application.IntentId, cancellation);

            List<SupersededPriorAttempt>? initialPriors = null;
            if (deploymentStore is not null)
            {
                var latestForIntent = await deploymentStore.FindLatestForIntentAsync(
                    application.SwarmId, application.Name, application.IntentId, cancellation);
                if (latestForIntent is not null &&
                    latestForIntent.Status == "deploying" &&
                    string.IsNullOrEmpty(latestForIntent.ServiceId))
                {
                    // Resume an active pre-dispatch attempt that crashed before Docker received the create.
                    trackedAttempt = latestForIntent;
                }
                else
                {
                    // No active pre-dispatch attempt exists (fresh create, or prior attempt already finished or
                    // belonged to a vanished service): persist a fresh attempt before dispatching to Docker.
                    (trackedAttempt, initialPriors) = await BeginDeploymentAttemptAsync(
                        application.SwarmId, application, serviceId: null, spec, secretMetadata,
                        trigger: "deploy", registryCredentialId: application.RegistryCredentialId,
                        previousServiceVersion: null, baselineUpdateStartedAt: null,
                        source: deploymentSource, sourceDeploymentId: null, sourceConfigVersion: null,
                        notes: null, cancellation: cancellation);
                }
            }

            var createTask = CreateAndVerifyInSwarmAsync(application.SwarmId, spec, registryAuth);
            gate.InFlightCreates[key] = createTask;
            _ = createTask.ContinueWith(_ => gate.InFlightCreates.TryRemove(KeyValuePair.Create(key, (Task)createTask)), TaskScheduler.Default);
            try
            {
                result = await createTask.WaitAsync(cancellation);
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Conflict)
            {
                service = await docker.InspectByExactNameAsync(application.Name, cancellation);
                if (service is null)
                    throw;

                RequireOwnership(application, service);
                result = new(service.Id, null);
            }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.BadRequest or
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or
                HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnprocessableEntity)
            {
                await RecordDefinitiveDispatchFailureAsync(
                    trackedAttempt, error, initialPriors,
                    recoveryMessage: "Initial deployment was rejected before creating the service.");
                // Docker rejected the specification. Verify cluster identity before cleaning up any
                // application-owned Swarm secrets and removing the record; on mismatch or transient
                // secret-deletion failure, mark Removing so reconciliation finishes cleanup on the original Swarm.
                // A fresh, secret-free intent with no ServiceId and no secret hold has never created Swarm secrets,
                // so skip secret listing to stay compatible with older remote agents that reject /secrets.
                var mayOwnSecrets =
                    spec.TaskTemplate?.ContainerSpec?.Secrets is { Length: > 0 } ||
                    application.SecretHoldExpiresAt is not null ||
                    application.ServiceId is not null;
                try
                {
                    await CheckClusterAsync(application.SwarmId, CancellationToken.None);
                    if (mayOwnSecrets)
                    {
                        await RemoveOwnedApplicationSecretsAsync(application, CancellationToken.None);
                        await CheckClusterAsync(application.SwarmId, CancellationToken.None);
                    }
                    store.Remove(application);
                    await store.SaveAsync(CancellationToken.None);
                }
                catch
                {
                    application.Removing = true;
                    await store.SaveAsync(CancellationToken.None);
                    gate.MarkApplicationsDirty();
                }
                throw;
            }
        }
        else
        {
            // Adopting an existing owned Docker service without issuing a Docker create mutation:
            // reuse any existing deployment record for this intent regardless of terminal status
            // (deploying, succeeded, failed, or superseded) instead of creating a phantom version.
            RequireOwnership(application, service);
            result = new(service.Id, null);
            if (deploymentStore is not null)
            {
                var latestForIntent = await deploymentStore.FindLatestForIntentAsync(
                    application.SwarmId, application.Name, application.IntentId, cancellation);
                if (latestForIntent is not null)
                {
                    trackedAttempt = latestForIntent;
                }
                else
                {
                    var secretMetadata = initialSecretMetadata;
                    if (secretMetadata is null && service.Spec.TaskTemplate?.ContainerSpec?.Secrets is { Length: > 0 })
                        secretMetadata = await LoadApplicationSecretsAsync(application.SwarmId, application.Name, application.IntentId, cancellation);
                    (trackedAttempt, _) = await BeginDeploymentAttemptAsync(
                        application.SwarmId, application, serviceId: service.Id, service.Spec, secretMetadata,
                        trigger: "deploy", registryCredentialId: application.RegistryCredentialId,
                        previousServiceVersion: null, baselineUpdateStartedAt: null,
                        source: deploymentSource, sourceDeploymentId: null, sourceConfigVersion: null,
                        notes: null, cancellation: cancellation);
                }
            }
        }

        await CheckClusterAsync(application.SwarmId, cancellation);
        application.ServiceId = result.Id;
        if (trackedAttempt is not null && string.IsNullOrEmpty(trackedAttempt.ServiceId))
            trackedAttempt.ServiceId = result.Id;
        await store.SaveAsync(cancellation);
        var deployedSpec = service?.Spec ?? JsonSerializer.Deserialize(application.PinnedSpec, Json.DockerServiceSpec);
        if (deployedSpec is not null)
            await RecordTrackedVolumesFromSpecAsync(application.SwarmId, application.Name, deployedSpec, CancellationToken.None);
        return new(result.Id, result.Warnings);
    }

    private async Task<DockerServiceCreateResponse> CreateAndVerifyInSwarmAsync(
        string swarmId, DockerServiceSpec spec, string? registryAuth)
    {
        var created = await docker.CreateServiceAsync(spec, CancellationToken.None, registryAuth);
        try
        {
            var liveSwarm = await docker.GetSwarmAsync(CancellationToken.None);
            if (liveSwarm.Id != swarmId)
            {
                docker.ReadCache.ClearAll();
                throw new ApplicationProblem(409, "The selected Swarm does not match the connected cluster. Refresh the cluster selection.");
            }
        }
        catch (HttpRequestException error) when (DockerService.IsNotActiveSwarmManagerError(error))
        {
            docker.ReadCache.ClearAll();
            try { await docker.RemoveServiceAsync(created.Id, CancellationToken.None); }
            catch { /* Best-effort cleanup of service created in switched Swarm. */ }
            throw new ApplicationProblem(409, "The selected Swarm does not match the connected cluster. Refresh the cluster selection.");
        }
        catch (ApplicationProblem)
        {
            try { await docker.RemoveServiceAsync(created.Id, CancellationToken.None); }
            catch { /* Best-effort cleanup of service created in switched Swarm. */ }
            throw;
        }

        return created;
    }

    private static bool LooksLikeGeneratedIntentId(string id)
    {
        if (id.Length != 32)
            return false;
        for (var i = 0; i < id.Length; i++)
        {
            var ch = id[i];
            if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f')))
                return false;
        }
        return true;
    }

    public async Task<ServiceListItemResponse> InspectAsync(
        string swarm, string id, CancellationToken cancellation)
    {
        if (LooksLikeGeneratedIntentId(id) &&
            await store.FindByIntentIdReadOnlyAsync(swarm, id, cancellation) is { } byIntent)
        {
            return await DescribeByIntentRecordAsync(swarm, byIntent, cancellation);
        }

        if (await InspectServiceCoalescedAsync(id, cancellation) is { } service)
            return await DescribeAsync(swarm, service, cancellation);

        if (!LooksLikeGeneratedIntentId(id) &&
            await store.FindByIntentIdReadOnlyAsync(swarm, id, cancellation) is { } fallbackIntent)
        {
            return await DescribeByIntentRecordAsync(swarm, fallbackIntent, cancellation);
        }

        var application = await store.FindByServiceIdReadOnlyAsync(swarm, id, cancellation)
            ?? await store.FindReadOnlyAsync(swarm, id, cancellation);
        if (application is not null)
            return await DescribeRecordAsync(swarm, application, nameConflict: false, cancellation);

        throw new ApplicationProblem(404, "The application was not found in this Swarm cluster.");
    }

    private async Task<ServiceListItemResponse> DescribeByIntentRecordAsync(
        string swarm, SwarmApplication byIntent, CancellationToken cancellation)
    {
        if (byIntent.ServiceId is { } serviceId &&
            await InspectServiceCoalescedAsync(serviceId, cancellation) is { } live &&
            IsOwned(byIntent, live))
        {
            return await DescribeAsync(swarm, live, cancellation);
        }

        var existing = await docker.InspectByExactNameAsync(byIntent.Name, cancellation);
        if (existing is not null && IsOwned(byIntent, existing))
            return await DescribeAsync(swarm, existing, cancellation);

        return await DescribeRecordAsync(swarm, byIntent, nameConflict: existing is not null, cancellation);
    }

    private Task<DockerServiceListItem?> InspectServiceCoalescedAsync(string id, CancellationToken cancellation) =>
        docker.ReadCache.CoalesceAsync($"service:{id}", ct => docker.InspectIfPresentAsync(id, ct), cancellation);

    private async Task<DockerSwarmTask[]> ListServiceTasksCoalescedAsync(string serviceId, CancellationToken cancellation)
    {
        var raw = await docker.ReadCache.CoalesceAsync($"tasks:{serviceId}", ct => docker.ListTasksAsync(serviceId, ct), cancellation);
        var count = 0;
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i].ServiceId == serviceId)
                count++;
        }

        if (count == raw.Length)
            return raw;

        var filtered = new DockerSwarmTask[count];
        var index = 0;
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i].ServiceId == serviceId)
                filtered[index++] = raw[i];
        }
        return filtered;
    }

    public async Task<ServiceListItemResponse> DescribeAsync(
        string swarm, DockerServiceListItem service, CancellationToken cancellation)
    {
        // Overlap independent Docker task fetch with the SQLite application record lookup
        // while keeping all EF Core queries on the scoped DbContext strictly sequential.
        var tasksTask = ListServiceTasksCoalescedAsync(service.Id, cancellation);
        SwarmApplication? application;
        try
        {
            application = await store.FindReadOnlyAsync(swarm, service.Spec.Name!, cancellation);
        }
        catch
        {
            ObserveFaultedTask(tasksTask);
            throw;
        }
        var tasks = await tasksTask;

        application = await ReconcileLiveCredentialReadPathAsync(swarm, application, service, cancellation);
        var needsStorageContext =
            ApplicationVolumes.ExtractNamedVolumeMounts(service.Spec).Length > 0 ||
            ExtractPinnedNodeId(service.Spec.TaskTemplate?.Placement?.Constraints) is not null;
        var (nodes, trackedVolumes) = await LoadStorageContextIfNeededAsync(swarm, needsStorageContext, cancellation);
        var storage = ApplicationVolumes.DescribeStorage(service.Spec, nodes, trackedVolumes, tasks);
        var taskNodeHostnames = await TryLoadNodeHostnamesForTasksAsync(swarm, nodes, tasks, cancellation);
        var taskResponses = DescribeTasks(tasks, taskNodeHostnames);
        ApplicationSettingsResponse? settings = null;
        ApplicationGitSourceResponse? gitSource = null;
        ApplicationDeploymentResponse? latestDeployment = null;
        ApplicationDeploymentResponse? lastWorkingDeployment = null;
        IReadOnlyDictionary<string, DockerSecret>? swarmSecrets = null;
        if (application is not null && IsOwned(application, service))
        {
            var desired = service.ServiceStatus?.DesiredTasks ?? service.Spec.Mode?.Replicated?.Replicas ??
                (ulong)tasks.Count(task => task.DesiredState == "running");
            swarmSecrets = await LoadApplicationSecretsForReadAsync(
                swarm, application.Name, application.IntentId, service, tasks, cancellation);
            settings = ApplicationSettings.DescribeSettings(service, tasks, swarmSecrets, desired);
            if (gitBuildStore is not null)
            {
                var source = await gitBuildStore.FindSourceReadOnlyAsync(swarm, application.Name, cancellation);
                if (source is not null)
                {
                    var effectiveRepo = source.UseInternalRegistry && registries is not null
                        ? await registries.TryGetEffectiveInternalRepositoryAsync(swarm, application.Name, cancellation)
                        : source.TargetRepository;
                    gitSource = GitBuilds.ToSourceResponse(source, effectiveRepo);
                }
            }
            if (deploymentStore is not null)
            {
                var latest = await deploymentStore.FindLatestAsync(swarm, application.Name, cancellation);
                if (latest is not null &&
                    (latest.Status == "deploying" || latest.Status == "failed" || latest.RecoveryStatus == "recovering"))
                {
                    await TryPromoteReadyDeploymentOnReadAsync(
                        swarm, application, service, cancellation, tasks, swarmSecrets,
                        knownActive: latest.Status == "deploying");
                    // Always reload latest after attempting promotion so a concurrent inspection that
                    // lost the swarmGate race never returns its pre-promotion snapshot alongside a newer lastWorking.
                    latest = await deploymentStore.FindLatestAsync(swarm, application.Name, cancellation);
                }

                if (latest is not null)
                {
                    if (string.Equals(latest.Status, "succeeded", StringComparison.Ordinal) &&
                        string.Equals(latest.IntentId, application.IntentId, StringComparison.Ordinal))
                    {
                        var response = DeploymentSnapshots.ToResponse(latest, latest.Id);
                        latestDeployment = response;
                        lastWorkingDeployment = response;
                    }
                    else
                    {
                        var lastWorking = await deploymentStore.FindLastWorkingAsync(
                            swarm, application.Name, application.IntentId, beforeConfigVersion: null, cancellation);
                        var lastWorkingId = lastWorking?.Id;
                        latestDeployment = DeploymentSnapshots.ToResponse(latest, lastWorkingId);
                        if (lastWorking is not null)
                            lastWorkingDeployment = DeploymentSnapshots.ToResponse(lastWorking, lastWorkingId);
                    }
                }
            }
        }

        return Describe(service, tasks, application, settings, swarmSecrets, gitSource, latestDeployment, lastWorkingDeployment, storage, taskResponses);
    }

    public async Task<ServiceListItemResponse[]> ListAsync(string swarm, CancellationToken cancellation)
    {
        var servicesTask = docker.ListServicesAsync(cancellation);
        Dictionary<string, SwarmApplication> applications;
        try
        {
            applications = (await store.ListReadOnlyAsync(swarm, cancellation)).ToDictionary(application => application.Name);
        }
        catch
        {
            ObserveFaultedTask(servicesTask);
            throw;
        }
        var services = await servicesTask;
        var needsStorageContext = services.Any(s =>
            ApplicationVolumes.ExtractNamedVolumeMounts(s.Spec).Length > 0 ||
            ExtractPinnedNodeId(s.Spec.TaskTemplate?.Placement?.Constraints) is not null);
        var (nodes, trackedVolumes) = await LoadStorageContextIfNeededAsync(swarm, needsStorageContext, cancellation);
        var results = new List<ServiceListItemResponse>(services.Length + applications.Count);
        var liveNames = new HashSet<string>(StringComparer.Ordinal);
        if (services.Length > 0)
        {
            var tasks = (await docker.ListTasksAsync(cancellation)).ToLookup(task => task.ServiceId);
            foreach (var service in services)
            {
                liveNames.Add(service.Spec.Name!);
                if (service.Spec.Name == SwarmIngress.IngressName &&
                    service.Spec.Labels?.GetValueOrDefault(SwarmIngress.IngressOwnership) == swarm)
                    continue;

                SwarmApplication? owned = null;
                if (applications.TryGetValue(service.Spec.Name!, out var candidate) && IsOwned(candidate, service))
                {
                    applications.Remove(service.Spec.Name!);
                    owned = await ReconcileLiveCredentialReadPathAsync(swarm, candidate, service, cancellation);
                }
                var serviceTasks = tasks[service.Id].ToArray();
                IReadOnlyDictionary<string, DockerSecret>? swarmSecrets = null;
                if (owned is not null && HasSecretWithMissingFileName(service, serviceTasks))
                {
                    try
                    {
                        swarmSecrets = await LoadApplicationSecretsAsync(swarm, owned.Name, owned.IntentId, cancellation);
                    }
                    catch (Exception error) when (error is ApplicationProblem or HttpRequestException or JsonException or TimeoutException ||
                        (error is OperationCanceledException && !cancellation.IsCancellationRequested))
                    {
                        // Best-effort metadata lookup for empty File.Name fallback during list polling.
                    }
                }
                var storage = ApplicationVolumes.DescribeStorage(service.Spec, nodes, trackedVolumes, serviceTasks);
                results.Add(Describe(service, serviceTasks, owned, swarmSecrets: swarmSecrets, storage: storage));
            }
        }

        foreach (var orphaned in applications.Values.OrderBy(application => application.Name, StringComparer.Ordinal))
        {
            results.Add(DescribeRecord(orphaned, liveNames.Contains(orphaned.Name), nodes, trackedVolumes));
        }

        return results.ToArray();
    }

    private async Task<ServiceListItemResponse> DescribeRecordAsync(
        string swarm, SwarmApplication application, bool nameConflict, CancellationToken cancellation)
    {
        var spec = JsonSerializer.Deserialize(application.PinnedSpec, Json.DockerServiceSpec);
        var needsStorage = ApplicationVolumes.ExtractNamedVolumeMounts(spec).Length > 0 ||
            ExtractPinnedNodeId(spec?.TaskTemplate?.Placement?.Constraints) is not null;
        var (nodes, tracked) = await LoadStorageContextIfNeededAsync(swarm, needsStorage, cancellation);
        return DescribeRecord(application, nameConflict, nodes, tracked);
    }

    private static ServiceListItemResponse DescribeRecord(
        SwarmApplication application,
        bool nameConflict,
        DockerNodeResponse[]? nodes = null,
        IReadOnlyDictionary<string, SwarmVolume>? trackedVolumes = null)
    {
        var spec = JsonSerializer.Deserialize(application.PinnedSpec, Json.DockerServiceSpec);
        var image = spec?.TaskTemplate?.ContainerSpec?.Image;
        var separator = image?.IndexOf('@') ?? -1;
        var desired = spec?.Mode?.Replicated?.Replicas ?? 1;
        var status = application.Removing ? "removing" : application.ServiceId is null ? "pending" : "missing";
        var message = application.Removing
            ? "Removal is in progress."
            : nameConflict
                ? "Another service in this Swarm cluster uses this name. Remove this UnHost record to clear the conflict."
                : application.ServiceId is null
                    ? "Deployment is pending reconciliation."
                    : "The Docker service is missing from this Swarm cluster. Remove this record to redeploy.";
        var storage = ApplicationVolumes.DescribeStorage(spec, nodes, trackedVolumes);
        return new(application.IntentId, application.Name, image, null,
            separator < 0 ? null : image![(separator + 1)..], desired, 0, status, message, [], true,
            spec?.Labels?.GetValueOrDefault(KindLabel), application.RegistryCredentialId,
            Storage: storage, ServiceMode: "replicated", CanScale: false, CanRestart: false);
    }

    private static bool HasSecretWithMissingFileName(DockerServiceListItem service, DockerSwarmTask[] tasks)
    {
        if (service.Spec.TaskTemplate?.ContainerSpec?.Secrets?.Any(r => string.IsNullOrWhiteSpace(r.File?.Name)) == true)
            return true;
        return tasks.Any(t => t.Spec?.ContainerSpec?.Secrets?.Any(r => string.IsNullOrWhiteSpace(r.File?.Name)) == true);
    }

    private static bool HasRunningTaskSettingsMismatch(
        DockerServiceListItem service,
        DockerSwarmTask[] tasks,
        IReadOnlyDictionary<string, DockerSecret>? swarmSecrets)
    {
        var desiredContainer = service.Spec.TaskTemplate?.ContainerSpec;
        if (desiredContainer is null)
            return false;

        var sawRunningTask = false;
        foreach (var task in tasks)
        {
            if (!string.Equals(task.Status?.State, "running", StringComparison.Ordinal))
                continue;
            sawRunningTask = true;
            if (task.Spec?.ContainerSpec is not { } runningContainer)
                return true;
            if (!ApplicationSettings.EnvEquals(runningContainer.Env, desiredContainer.Env) ||
                !ApplicationSettings.SecretRefsEqual(runningContainer.Secrets, desiredContainer.Secrets, swarmSecrets))
            {
                return true;
            }
        }

        return !sawRunningTask;
    }

    internal static ServiceListItemResponse Describe(
        DockerServiceListItem service, DockerSwarmTask[] tasks, SwarmApplication? application,
        ApplicationSettingsResponse? settings = null,
        IReadOnlyDictionary<string, DockerSecret>? swarmSecrets = null,
        ApplicationGitSourceResponse? gitSource = null,
        ApplicationDeploymentResponse? latestDeployment = null,
        ApplicationDeploymentResponse? lastWorkingDeployment = null,
        ApplicationStorageResponse? storage = null,
        ServiceTaskResponse[]? taskResponses = null)
    {
        var image = service.Spec.TaskTemplate?.ContainerSpec?.Image;
        var separator = image?.IndexOf('@') ?? -1;
        var (serviceMode, canScale, canRestart) = ClassifyServiceMode(service.Spec.Mode);
        var isJob = IsJobMode(serviceMode);
        var currentJobIteration = isJob ? service.JobStatus?.JobIteration?.Index : null;
        var relevantTasks = currentJobIteration is { } iteration
            ? tasks.Where(task => task.JobIteration?.Index == iteration).ToArray()
            : tasks;

        ulong desired;
        ulong running;
        ulong? completedTasks;
        if (serviceMode == "replicated-job")
        {
            desired = service.Spec.Mode?.ReplicatedJob?.TotalCompletions
                ?? service.Spec.Mode?.ReplicatedJob?.MaxConcurrent
                ?? 1UL;
            running = service.ServiceStatus?.RunningTasks
                ?? (ulong)relevantTasks.Count(task => task.Status?.State == "running");
            completedTasks = service.ServiceStatus?.CompletedTasks
                ?? (ulong)relevantTasks.Count(task => task.Status?.State == "complete");
        }
        else if (serviceMode == "global-job")
        {
            running = service.ServiceStatus?.RunningTasks
                ?? (ulong)relevantTasks.Count(task => task.Status?.State == "running");
            var completed = service.ServiceStatus?.CompletedTasks
                ?? (ulong)relevantTasks.Count(task => task.Status?.State == "complete");
            completedTasks = completed;
            if (service.ServiceStatus is { } statusSummary)
            {
                // SwarmKit's DesiredTasks for global jobs counts outstanding (non-completed) tasks.
                desired = checked(completed + statusSummary.DesiredTasks);
            }
            else
            {
                var outstanding = (ulong)relevantTasks.Count(task =>
                    task.DesiredState is "running" or "complete" && task.Status?.State != "complete");
                desired = checked(completed + outstanding);
            }
        }
        else
        {
            desired = service.ServiceStatus?.DesiredTasks
                ?? service.Spec.Mode?.Replicated?.Replicas
                ?? (ulong)tasks.Count(task => task.DesiredState == "running");
            running = service.ServiceStatus?.RunningTasks
                ?? (ulong)tasks.Count(task => task.Status?.State == "running");
            completedTasks = null;
        }

        var template = service.Spec.TaskTemplate;
        var updateState = service.UpdateStatus?.State;
        var rolledBack = updateState?.StartsWith("rollback", StringComparison.Ordinal) == true;
        var runningTasksInSync = settings is { InSync: true, TaskSpecsComplete: true };
        var startedAt = service.UpdateStatus?.StartedAt;
        var templateForceUpdate = template?.ForceUpdate.GetValueOrDefault() ?? 0UL;
        var templateImage = template?.ContainerSpec?.Image;
        var templateEnv = template?.ContainerSpec?.Env;
        var templateSecrets = template?.ContainerSpec?.Secrets;

        var currentTemplateTasks = new List<DockerSwarmTask>(relevantTasks.Length);
        for (var i = 0; i < relevantTasks.Length; i++)
        {
            var task = relevantTasks[i];
            if (startedAt is { } started && task.CreatedAt is { } created && created < started)
                continue;

            if (!rolledBack && task.Spec is not null && template is not null)
            {
                if (task.Spec.ForceUpdate.GetValueOrDefault() != templateForceUpdate ||
                    !string.Equals(task.Spec.ContainerSpec?.Image, templateImage, StringComparison.Ordinal))
                {
                    continue;
                }

                // When DescribeSettings already proved every running task matches desired Env & Secrets,
                // skip repeating EnvEquals/SecretRefsEqual for running tasks.
                var skipSettingsCheck = runningTasksInSync &&
                    string.Equals(task.Status?.State, "running", StringComparison.Ordinal);
                if (!skipSettingsCheck &&
                    (!ApplicationSettings.EnvEquals(task.Spec.ContainerSpec?.Env, templateEnv) ||
                     !ApplicationSettings.SecretRefsEqual(task.Spec.ContainerSpec?.Secrets, templateSecrets, swarmSecrets)))
                {
                    continue;
                }
            }

            currentTemplateTasks.Add(task);
        }

        var managed = application is not null && IsOwned(application, service);
        var settingsMismatch = managed && !rolledBack && desired > 0 &&
            (settings is not null
                ? !settings.InSync
                : HasRunningTaskSettingsMismatch(service, tasks, swarmSecrets));
        var jobCompleted = isJob && completedTasks is { } done && done >= desired && running == 0;
        var ready = isJob ? jobCompleted : running == desired && !settingsMismatch;

        // Keep the latest failure per unavailable slot even when SwarmKit spawns a preparing replacement,
        // and retain rollback-causing task errors after SwarmKit restores the previous spec.
        var slotErrors = new List<DockerSwarmTask>();
        if (currentTemplateTasks.Count > 0)
        {
            var allRunningClean = !rolledBack && !isJob;
            if (allRunningClean)
            {
                for (var i = 0; i < currentTemplateTasks.Count; i++)
                {
                    if (!string.Equals(currentTemplateTasks[i].Status?.State, "running", StringComparison.Ordinal))
                    {
                        allRunningClean = false;
                        break;
                    }
                }
            }

            if (!allRunningClean)
            {
                foreach (var slot in currentTemplateTasks.GroupBy(task => (task.Slot, UnslottedId: task.Slot == 0 ? task.Id : null)))
                {
                    var ordered = slot.OrderByDescending(task => task.CreatedAt ?? task.UpdatedAt)
                        .ThenByDescending(task => task.DesiredState == "running")
                        .ToArray();
                    var latest = ordered[0];
                    if ((latest.Status?.State == "running" || (isJob && latest.Status?.State == "complete")) && !rolledBack)
                        continue;

                    var failure = ordered.FirstOrDefault(task =>
                        (!string.IsNullOrWhiteSpace(task.Status?.Err) || task.Status?.State is "rejected" or "failed") &&
                        (rolledBack || task.DesiredState == "running" || (isJob && task.DesiredState == "complete") ||
                            ((!ready || updateState is "updating" or "paused") &&
                             (service.Spec.Mode?.Replicated?.Replicas is not { } replicas || task.Slot <= replicas))));
                    if (failure is not null)
                        slotErrors.Add(failure);
                }
            }
        }

        var errors = slotErrors.Count == 0
            ? []
            : slotErrors
                .OrderByDescending(task => task.UpdatedAt ?? task.CreatedAt)
                .Select(task => new ServiceTaskError(task.Id, task.Status?.State, task.Status?.Message, task.Status?.Err))
                .ToArray();
        var storageWaiting = storage?.WaitingReason is { Length: > 0 } && desired > 0 && running < desired;
        var status = storageWaiting && updateState is not ("paused" or "rollback_paused" or "rollback_started")
            ? "waiting"
            : updateState is not null && (updateState != "completed" || ready)
                ? updateState
                : (errors.Length > 0 && !ready ? "degraded" :
                    isJob ? (jobCompleted ? "completed" : "running") :
                    ready ? "ready" : "deploying");
        var rolloutMessage = storageWaiting
            ? (string.IsNullOrWhiteSpace(service.UpdateStatus?.Message)
                ? storage!.WaitingReason
                : $"{storage!.WaitingReason} ({service.UpdateStatus.Message})")
            : service.UpdateStatus?.Message;
        var effectiveCredentialId = managed ? application?.RegistryCredentialId : null;
        var stackName = service.Spec.Labels?.GetValueOrDefault(StackNamespaceLabel);
        if (string.IsNullOrWhiteSpace(stackName)) stackName = null;
        var logDriver = service.Spec.TaskTemplate?.LogDriver?.Name;
        if (string.IsNullOrWhiteSpace(logDriver)) logDriver = null;

        return new(service.Id, service.Spec.Name!, image, service.Version?.Index,
            separator < 0 ? null : image![(separator + 1)..], desired, running, status, rolloutMessage,
            errors, managed, managed ? service.Spec.Labels?.GetValueOrDefault(KindLabel) : null,
            effectiveCredentialId, managed ? settings : null, managed ? gitSource : null,
            managed ? latestDeployment : null, managed ? lastWorkingDeployment : null,
            storage, serviceMode, managed && canScale, managed && canRestart, stackName, logDriver,
            completedTasks, taskResponses);
    }

    public async Task<UpdateServiceResponse> UpdateAsync(string swarm, string id, ulong version, DockerServiceSpec spec,
        string? registryAuthFrom, string? rollback, string? registryAuth, CancellationToken cancellation,
        string? registryCredentialId = null, DeploymentSourceMetadata? deploymentSource = null)
    {
        var swarmGate = gate.ForSwarm(swarm);
        await swarmGate.WaitAsync(cancellation);
        var credentialGateHeld = false;
        try
        {
            await CheckClusterAsync(swarm, cancellation);
            var (service, application) = await GetManagedApplicationAsync(swarm, id, cancellation);
            if (version != service.Version?.Index)
                throw new ApplicationProblem(409, "The application changed. Refresh it before updating.");

            var current = service.Spec;
            if (spec.Name is not null && spec.Name != current.Name)
                throw new ApplicationProblem(400, "An application name cannot be changed.");

            var isRollback = string.Equals(rollback, "previous", StringComparison.Ordinal);
            if (!isRollback && spec.TaskTemplate?.ContainerSpec?.Secrets is not null)
                throw new ApplicationProblem(400, "Manage application secrets through the dedicated secrets endpoints.");

            if (!isRollback && spec.TaskTemplate?.ContainerSpec?.Env is { } incomingEnv)
            {
                var validatedEnv = ApplicationSettings.NormalizeAndValidateRawEnv(incomingEnv);
                spec = spec with
                {
                    TaskTemplate = spec.TaskTemplate with
                    {
                        ContainerSpec = spec.TaskTemplate.ContainerSpec with
                        {
                            Env = validatedEnv
                        }
                    }
                };
            }

            var incomingImage = spec.TaskTemplate?.ContainerSpec?.Image;
            var imageChanged = !string.IsNullOrWhiteSpace(incomingImage) &&
                !string.Equals(incomingImage, current.TaskTemplate?.ContainerSpec?.Image, StringComparison.Ordinal);

            var incomingMountsProvided = !isRollback && spec.TaskTemplate?.ContainerSpec?.Mounts is not null;
            var incomingPlacementProvided = !isRollback && spec.TaskTemplate?.Placement is not null;
            ApplicationVolumes.ValidatedVolumeMount[] incomingNamedVolumes = [];
            if (incomingMountsProvided)
                incomingNamedVolumes = ApplicationVolumes.ValidateRawNamedVolumeMounts(spec.TaskTemplate!.ContainerSpec!.Mounts);

            spec = MergeSpec(current, spec);
            if (spec.TaskTemplate?.ContainerSpec?.Env is { Length: 0 })
            {
                spec = spec with
                {
                    TaskTemplate = spec.TaskTemplate with
                    {
                        ContainerSpec = spec.TaskTemplate.ContainerSpec with { Env = null }
                    }
                };
            }
            spec = spec with
            {
                Mode = ReplicatedMode(spec.Mode),
                Labels = StampLabels(spec.Labels, current.Name!, current.Labels![KindLabel], swarm, current.Labels[IntentLabel])
            };

            DockerNodeResponse? updatedStorageNode = null;
            ApplicationVolumes.ValidatedVolumeMount[] resultingNamedVolumes = [];
            if (!isRollback)
            {
                resultingNamedVolumes = incomingMountsProvided
                    ? incomingNamedVolumes
                    : ApplicationVolumes.ExtractNamedVolumeMounts(spec);
                if (resultingNamedVolumes.Length > 0 && (incomingMountsProvided || incomingPlacementProvided))
                {
                    var requestedNodeId = ApplicationVolumes.ResolveRequestedStorageNodeId(null, spec.TaskTemplate?.Placement?.Constraints);
                    var nodes = await docker.ListNodesAsync(cancellation);
                    updatedStorageNode = ApplicationVolumes.RequireExistingNode(requestedNodeId, nodes);
                    await EnsureWritableVolumesUnclaimedByOtherServicesAsync(
                        swarm, resultingNamedVolumes, excludeServiceId: service.Id, excludeApplicationName: current.Name, cancellation);
                    await EnsureManagerVolumesExistAsync(swarm, resultingNamedVolumes, updatedStorageNode, spec.TaskTemplate?.ContainerSpec?.Mounts, cancellation);
                    spec = spec with
                    {
                        TaskTemplate = (spec.TaskTemplate ?? new()) with
                        {
                            Placement = WithPinnedNodeConstraint(spec.TaskTemplate?.Placement, updatedStorageNode.Id)
                        }
                    };
                }

                if (HasWritableLocalVolume(spec))
                {
                    if ((spec.Mode?.Replicated?.Replicas ?? 1) > 1)
                        throw new ApplicationProblem(400, ApplicationVolumes.SingleWriterReplicaMessage);
                    spec = EnforceSingleWriterUpdatePolicy(spec);
                }
            }
            var ingress = IngressAttachment(service, ManagedRoute.RouteId(service.Id));
            if (ingress is not null)
                spec = AttachIngress(spec, ingress);

            var targetImage = spec.TaskTemplate?.ContainerSpec?.Image;
            if (isRollback && registryCredentialId is not null)
            {
                throw new ApplicationProblem(400,
                    "Do not specify registryCredentialId when rolling back to the previous revision.");
            }
            if (!isRollback && string.Equals(registryAuthFrom, "previous-spec", StringComparison.OrdinalIgnoreCase))
            {
                throw new ApplicationProblem(400,
                    "Use a saved registry credential instead of registryAuthFrom=previous-spec on managed updates.");
            }

            var explicitClear = registryCredentialId is not null && string.IsNullOrWhiteSpace(registryCredentialId);

            var needsCredentialGate = registryCredentialId is not null ||
                !string.IsNullOrWhiteSpace(registryAuth) ||
                isRollback ||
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

            // Reconcile any divergence between live Docker state and SQLite (e.g., automatic rollback
            // or an interrupted prior update) before deciding which credential to inherit.
            if (HasCredentialLabelMismatch(swarm, application, service))
            {
                await SyncCredentialFromSpecLabelAsync(application, service, cancellation);
            }

            RegistryCredentials.ResolvedRegistryAuth resolvedAuth;
            if (registryCredentialId is not null)
            {
                resolvedAuth = explicitClear
                    ? (!string.IsNullOrWhiteSpace(registryAuth)
                        ? new RegistryCredentials.ResolvedRegistryAuth(registryAuth, null, null, null)
                        : (registries is not null
                            ? await registries.ResolveAuthForImageAsync(null, null, targetImage, cancellation)
                            : default))
                    : (registries is null
                        ? new RegistryCredentials.ResolvedRegistryAuth(registryAuth, null, null, null)
                        : await registries.ResolveAuthForImageAsync(registryCredentialId, registryAuth, targetImage, cancellation));
            }
            else if (!string.IsNullOrWhiteSpace(registryAuth))
            {
                resolvedAuth = new RegistryCredentials.ResolvedRegistryAuth(registryAuth, null, null, null);
            }
            else if (!isRollback && !string.IsNullOrWhiteSpace(application.RegistryCredentialId) && registries is not null)
            {
                resolvedAuth = await registries.ResolveAuthForImageAsync(application.RegistryCredentialId, null, targetImage, cancellation);
            }
            else if (!isRollback && registries is not null)
            {
                resolvedAuth = await registries.ResolveAuthForImageAsync(null, null, targetImage, cancellation);
            }
            else
            {
                resolvedAuth = default;
            }

            var headerToSend = resolvedAuth.EncodedHeader;
            var effectiveAuthFrom = registryAuthFrom;
            DockerServiceSpec? preservedPreviousSpec = null;
            if (!string.IsNullOrWhiteSpace(application.PreservedPreviousSpec))
            {
                try
                {
                    preservedPreviousSpec = JsonSerializer.Deserialize(application.PreservedPreviousSpec, Json.DockerServiceSpec);
                }
                catch (JsonException)
                {
                    preservedPreviousSpec = null;
                }
            }
            var effectivePreviousSpec = preservedPreviousSpec ?? service.PreviousSpec;
            var effectiveRollback = rollback;
            var usesNativeRollback = isRollback && effectivePreviousSpec is null;
            if (usesNativeRollback)
            {
                var touchesLocalVolumes = HasWritableLocalVolume(current) ||
                    ApplicationVolumes.ExtractNamedVolumeMounts(current).Length > 0 ||
                    (volumeStore is not null && (await volumeStore.ListAsync(swarm, cancellation))
                        .Any(v => string.Equals(v.LastApplicationName, current.Name, StringComparison.Ordinal)));
                if (touchesLocalVolumes)
                {
                    throw new ApplicationProblem(409,
                        "Cannot perform a blind Docker rollback without an inspectable PreviousSpec for an application with local volume history. Redeploy a previous version from Deployments history instead.");
                }
            }
            if (isRollback)
            {
                if (effectivePreviousSpec is { } previousSpec)
                {
                    var previousCredId = previousSpec.Labels?.GetValueOrDefault(RegistryCredentialLabel)?.Trim();
                    var previousImage = previousSpec.TaskTemplate?.ContainerSpec?.Image;
                    if (!string.IsNullOrWhiteSpace(previousCredId))
                    {
                        if (registries is null)
                            throw new ApplicationProblem(422, "The previous revision's registry credential is no longer available.");

                        resolvedAuth = await registries.ResolveAuthForImageAsync(previousCredId, null, previousImage, cancellation);
                        previousSpec = await docker.PinImageAsync(previousSpec, resolvedAuth.EncodedHeader, cancellation, resolvedAuth.CredentialName, verifyDigest: true);
                        headerToSend = resolvedAuth.EncodedHeader;
                        effectiveAuthFrom = null;
                    }
                    else if (!string.IsNullOrWhiteSpace(registryAuth))
                    {
                        resolvedAuth = new RegistryCredentials.ResolvedRegistryAuth(registryAuth, null, null, null);
                        previousSpec = await docker.PinImageAsync(previousSpec, registryAuth, cancellation, null, verifyDigest: true);
                        headerToSend = registryAuth;
                        effectiveAuthFrom = null;
                    }
                    else
                    {
                        resolvedAuth = registries is not null
                            ? await registries.ResolveAuthForImageAsync(null, null, previousImage, cancellation)
                            : default;
                        previousSpec = await docker.PinImageAsync(
                            previousSpec, resolvedAuth.EncodedHeader, cancellation, resolvedAuth.CredentialName, verifyDigest: true);
                        headerToSend = !string.IsNullOrWhiteSpace(resolvedAuth.EncodedHeader)
                            ? resolvedAuth.EncodedHeader
                            : DockerRegistryAuthConfig.EmptyHeader;
                        effectiveAuthFrom = null;
                    }

                    // Apply the verified PreviousSpec as a normal versioned update with refreshed pull credentials.
                    // Native rollback=previous replaces the submitted spec with SwarmKit's stored PreviousSpec
                    // (including stale/expired pull auth), ignoring the refreshed X-Registry-Auth header.
                    var restoredLabels = StampLabels(previousSpec.Labels, current.Name!, current.Labels![KindLabel], swarm, current.Labels[IntentLabel]);
                    if (!string.IsNullOrWhiteSpace(resolvedAuth.CredentialId))
                        restoredLabels[RegistryCredentialLabel] = resolvedAuth.CredentialId;
                    else
                        restoredLabels.Remove(RegistryCredentialLabel);

                    // Preserve live named-volume attachments and node pin during rollback (preventing
                    // dual-writer reattachment or unpinning), while restoring non-volume mounts (e.g.
                    // bind/tmpfs) from PreviousSpec.
                    var previousTask = previousSpec.TaskTemplate ?? new();
                    var previousContainer = previousTask.ContainerSpec ?? new();
                    var liveNamedVolumeMounts = (current.TaskTemplate?.ContainerSpec?.Mounts ?? [])
                        .Where(m => m is not null && IsNamedVolumeMount(m))
                        .ToArray();
                    var liveNamedVolumeTargets = liveNamedVolumeMounts
                        .Where(m => !string.IsNullOrWhiteSpace(m.Target))
                        .Select(m => ApplicationVolumes.NormalizeExistingMountTarget(m.Target!))
                        .ToHashSet(StringComparer.Ordinal);
                    var previousNonVolumeMounts = (previousContainer.Mounts ?? [])
                        .Where(m => m is not null && !IsNamedVolumeMount(m) &&
                            (string.IsNullOrWhiteSpace(m.Target) ||
                             !liveNamedVolumeTargets.Contains(ApplicationVolumes.NormalizeExistingMountTarget(m.Target!))))
                        .ToArray();
                    var restoredMounts = previousNonVolumeMounts.Length > 0 || liveNamedVolumeMounts.Length > 0
                        ? [.. previousNonVolumeMounts, .. liveNamedVolumeMounts]
                        : (DockerMount[]?)null;
                    var livePinnedNodeId = ExtractPinnedNodeId(current.TaskTemplate?.Placement?.Constraints);
                    var previousHadNamedVolumes = (previousContainer.Mounts ?? [])
                        .Any(m => m is not null && IsNamedVolumeMount(m));
                    var restoredPlacement = liveNamedVolumeMounts.Length > 0
                        ? WithPinnedNodeConstraint(previousTask.Placement, livePinnedNodeId, stripAllNodeIdentityConstraints: true)
                        : (previousHadNamedVolumes
                            ? WithPinnedNodeConstraint(previousTask.Placement, null)
                            : previousTask.Placement);
                    spec = previousSpec with
                    {
                        Name = current.Name,
                        Mode = ReplicatedMode(previousSpec.Mode),
                        Labels = restoredLabels,
                        TaskTemplate = previousTask with
                        {
                            Placement = restoredPlacement,
                            ContainerSpec = previousContainer with
                            {
                                Mounts = restoredMounts
                            }
                        }
                    };
                    if (HasWritableLocalVolume(spec))
                    {
                        if ((spec.Mode?.Replicated?.Replicas ?? 1) > 1)
                        {
                            spec = spec with
                            {
                                Mode = new DockerServiceMode { Replicated = new DockerReplicatedService { Replicas = 1 } }
                            };
                        }
                        spec = EnforceSingleWriterUpdatePolicy(spec);
                    }
                    if (ingress is not null)
                    {
                        spec = AttachIngress(spec, ingress);
                    }
                    else if (IngressAttachment(spec, ManagedRoute.RouteId(service.Id)) is { } restoredIngress &&
                        !await IsRoutePublishedAsync(swarm, current.Name!, cancellation))
                    {
                        var removeEmpty = await IsIngressAttachmentOwnedAsync(swarm, current.Name!, cancellation);
                        if (RemoveIngressAliasFromSpec(spec, restoredIngress.Target, removeEmpty, ManagedRoute.RouteId(service.Id)) is { } detachedSpec)
                            spec = detachedSpec;
                    }
                    effectiveRollback = null;
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(resolvedAuth.CredentialId))
                    spec.Labels![RegistryCredentialLabel] = resolvedAuth.CredentialId;
                else
                    spec.Labels!.Remove(RegistryCredentialLabel);

                var isInternalRegistryAuth = resolvedAuth.IsManagedInternalRegistry;
                var verifyDigest = imageChanged || explicitClear ||
                    !string.IsNullOrWhiteSpace(resolvedAuth.CredentialId) ||
                    isInternalRegistryAuth;
                spec = await docker.PinImageAsync(spec, resolvedAuth.EncodedHeader, cancellation, resolvedAuth.CredentialName, verifyDigest);

                if (isInternalRegistryAuth)
                {
                    headerToSend = resolvedAuth.EncodedHeader;
                    effectiveAuthFrom = null;
                }
                else if (explicitClear && string.IsNullOrWhiteSpace(registryAuth))
                {
                    headerToSend = DockerRegistryAuthConfig.EmptyHeader;
                    effectiveAuthFrom = null;
                }
                else if (!string.IsNullOrEmpty(resolvedAuth.CredentialId))
                {
                    effectiveAuthFrom = null;
                }
            }

            await CheckClusterAsync(swarm, cancellation);

            var taskTemplateChanged = !JsonSerializer.SerializeToUtf8Bytes(current.TaskTemplate, Json.DockerServiceTaskTemplate)
                .AsSpan()
                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(spec.TaskTemplate, Json.DockerServiceTaskTemplate));
            var previousReplicas = current.Mode?.Replicated?.Replicas ?? 1;
            var desiredReplicas = spec.Mode?.Replicated?.Replicas ?? 1;
            var willRollout = taskTemplateChanged && previousReplicas > 0 && desiredReplicas > 0;

            var updatingCredential = !usesNativeRollback &&
                (isRollback || registryCredentialId is not null || !string.IsNullOrWhiteSpace(registryAuth));
            var oldCredentialId = application.RegistryCredentialId;
            var priorPendingCredentialId = application.PendingRegistryCredentialId;
            var priorPendingVersion = application.PendingUpdateVersion;
            var priorPendingExpectsRollout = application.PendingExpectsRollout;
            var priorPendingExpiresAt = application.PendingExpiresAt;
            var nextCredentialId = isRollback
                ? resolvedAuth.CredentialId
                : (explicitClear ? null : resolvedAuth.CredentialId);
            var prePersistedPending = false;
            if (updatingCredential && !string.Equals(nextCredentialId, oldCredentialId, StringComparison.Ordinal))
            {
                // Persist transition intent separately from PreviousRegistryCredentialId so an in-flight
                // update never overwrites a prior rollout's rollback credential and survives restarts.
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
            if (updatingCredential && willRollout && oldCredentialId is not null &&
                !string.Equals(oldCredentialId, nextCredentialId, StringComparison.Ordinal) &&
                service.UpdateStatus?.StartedAt is { } priorStartedAt)
            {
                gate.UpdateBaselines[(swarm, service.Id)] = priorStartedAt;
                recordedBaseline = true;
            }

            var hasEvictedSecrets = !usesNativeRollback && HasEvictedPreviousSecrets(service, spec);
            var hasIntroducedSecrets = !usesNativeRollback && HasIntroducedSecrets(service, spec);
            var trackSecretTransition = hasEvictedSecrets || hasIntroducedSecrets || usesNativeRollback;
            IReadOnlyDictionary<string, DockerSecret>? preUpdateSecrets = null;
            ApplicationDeployment? pendingAttempt = null;
            List<SupersededPriorAttempt>? pendingPriors = null;
            if (deploymentStore is not null)
            {
                var needsSecrets =
                    service.Spec.TaskTemplate?.ContainerSpec?.Secrets is { Length: > 0 } ||
                    spec.TaskTemplate?.ContainerSpec?.Secrets is { Length: > 0 };
                preUpdateSecrets = needsSecrets
                    ? await LoadApplicationSecretsAsync(swarm, application.Name, application.IntentId, cancellation)
                    : new Dictionary<string, DockerSecret>(StringComparer.Ordinal);
                await PreparePreUpdateDeploymentStateAsync(swarm, application, service, preUpdateSecrets, cancellation);
                var attemptCredId = usesNativeRollback
                    ? application.RegistryCredentialId
                    : (updatingCredential ? nextCredentialId : application.RegistryCredentialId);
                var expectsSwarmRollout = willRollout || (usesNativeRollback && previousReplicas > 0 && desiredReplicas > 0);
                (pendingAttempt, pendingPriors) = await BeginDeploymentAttemptAsync(
                    swarm, application, service.Id, spec, preUpdateSecrets,
                    trigger: isRollback ? "rollback" : "image_update",
                    registryCredentialId: attemptCredId,
                    previousServiceVersion: checked((long)version),
                    baselineUpdateStartedAt: expectsSwarmRollout ? service.UpdateStatus?.StartedAt?.ToUnixTimeMilliseconds() : null,
                    source: deploymentSource,
                    sourceDeploymentId: null,
                    sourceConfigVersion: null,
                    notes: null,
                    cancellation: cancellation);
            }
            var (prePersistedSecretHold, priorSecretHold) = await PrepareEvictingUpdateHoldAsync(application, trackSecretTransition, cancellation);
            DockerServiceUpdateResponse result;
            try
            {
                // Decouple the dispatched Swarm mutation from caller cancellation so an aborted HTTP
                // request does not leave an in-flight update racing with credential deletion.
                result = await docker.UpdateServiceAsync(id, version, spec, effectiveAuthFrom, effectiveRollback, headerToSend, CancellationToken.None);
            }
            catch (HttpRequestException error) when (error.StatusCode is { } status && (int)status is >= 400 and < 500)
            {
                await RecordDefinitiveDispatchFailureAsync(pendingAttempt, error, pendingPriors);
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
                    await RefreshEvictingUpdateHoldAsync(swarm, service.Spec.Name!, application, priorSecretHold);
                throw;
            }

            if (updatingCredential)
            {
                var nextPrevious = willRollout && !string.Equals(oldCredentialId, nextCredentialId, StringComparison.Ordinal)
                    ? oldCredentialId
                    : null;
                if (!string.Equals(application.RegistryCredentialId, nextCredentialId, StringComparison.Ordinal) ||
                    !string.Equals(application.PreviousRegistryCredentialId, nextPrevious, StringComparison.Ordinal) ||
                    application.PendingRegistryCredentialId is not null ||
                    application.PendingUpdateVersion is not null ||
                    application.PendingExpectsRollout ||
                    application.PendingExpiresAt is not null ||
                    application.PreservedPreviousSpec is not null)
                {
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
                }

                if (nextPrevious is null || service.UpdateStatus?.StartedAt is null)
                    gate.UpdateBaselines.TryRemove((swarm, service.Id), out _);
            }
            else if (application.PreservedPreviousSpec is not null)
            {
                application.PreservedPreviousSpec = null;
                await store.SaveAsync(CancellationToken.None);
            }
            DockerServiceListItem? rolledBackService = null;
            var ingressAdjusted = false;
            if (usesNativeRollback)
            {
                // Native rollback=previous fallback when PreviousSpec was not present on inspect.
                for (var attempt = 1; ; attempt++)
                {
                    var rolledBack = await docker.InspectIfPresentAsync(service.Id, CancellationToken.None);
                    if (rolledBack?.Version is null)
                        break;

                    RequireOwnership(application, rolledBack);
                    rolledBackService = rolledBack;
                    await SyncCredentialFromSpecLabelAsync(application, rolledBack, CancellationToken.None);

                    try
                    {
                        var nativeChanged = HasNativeRollbackSecretChanges(service, rolledBack);
                        if (ingress is not null && IngressAttachment(rolledBack, ManagedRoute.RouteId(rolledBack.Id)) is null)
                        {
                            var attachRollback = await AttachIngressWithSecretCleanupAsync(
                                swarm, rolledBack, ingress.Target!, ManagedRoute.RouteId(rolledBack.Id), cancellation,
                                overridePriorHold: true, priorHoldOverride: priorSecretHold,
                                forceResolveHold: nativeChanged, requireSettledRollout: nativeChanged);
                            ingressAdjusted = attachRollback.Changed;
                        }
                        else if (ingress is null && IngressAttachment(rolledBack, ManagedRoute.RouteId(rolledBack.Id)) is { } restoredIngress &&
                            !await IsRoutePublishedAsync(swarm, service.Spec.Name!, cancellation))
                        {
                            var removeEmpty = await IsIngressAttachmentOwnedAsync(swarm, service.Spec.Name!, cancellation);
                            ingressAdjusted = await RemoveIngressAliasWithSecretCleanupAsync(
                                swarm, rolledBack.Id, restoredIngress.Target, removeEmpty, ManagedRoute.RouteId(rolledBack.Id), cancellation,
                                overridePriorHold: true, priorHoldOverride: priorSecretHold,
                                forceResolveHold: nativeChanged, requireSettledRollout: nativeChanged);
                        }
                        break;
                    }
                    catch (HttpRequestException error) when (attempt < 5 &&
                        (error.StatusCode == HttpStatusCode.Conflict ||
                         error.Message.Contains("update out of sequence", StringComparison.OrdinalIgnoreCase)))
                    {
                        await Task.Delay(100 * attempt, cancellation);
                    }
                }
            }

            if (!usesNativeRollback && (trackSecretTransition || priorSecretHold is not null))
            {
                await ResolvePostUpdateSecretHoldAsync(
                    swarm, service, spec, service.Spec, application, priorSecretHold,
                    requireSettledRollout: hasIntroducedSecrets);
            }
            else if (usesNativeRollback && !ingressAdjusted && rolledBackService is not null)
            {
                var nativeRollbackChangedSecrets = HasNativeRollbackSecretChanges(service, rolledBackService);
                if (priorSecretHold is not null || nativeRollbackChangedSecrets)
                {
                    await ResolvePostUpdateSecretHoldAsync(
                        swarm, rolledBackService, rolledBackService.Spec, rolledBackService.PreviousSpec,
                        application, priorSecretHold, requireSettledRollout: nativeRollbackChangedSecrets);
                }
                else if (prePersistedSecretHold)
                {
                    await SetSecretHoldAsync(application, priorSecretHold, CancellationToken.None);
                }
            }
            if (usesNativeRollback && rolledBackService is not null && pendingAttempt is not null)
            {
                await UpdateDeploymentSnapshotAfterNativeRollbackAsync(pendingAttempt, rolledBackService, application, preUpdateSecrets);
            }
            if ((incomingMountsProvided || incomingPlacementProvided) && resultingNamedVolumes.Length > 0 && updatedStorageNode is not null)
            {
                await RecordTrackedVolumesAsync(swarm, current.Name!, resultingNamedVolumes, updatedStorageNode, CancellationToken.None);
            }

            return new(result.Warnings);
        }
        finally
        {
            if (credentialGateHeld)
                gate.CredentialGate.Release();
            swarmGate.Release();
        }
    }

    private bool IsRolloutSettled(SwarmApplication application, DockerServiceListItem service)
    {
        var updateState = service.UpdateStatus?.State;

        if (application.PendingUpdateVersion is { } pendingVersion)
        {
            var liveVersion = service.Version?.Index;
            // Keep an ambiguous pending update protected until the in-flight window expires
            // (including for scaled-to-zero services) so a still-committing remote call cannot race deletion.
            if (liveVersion == (ulong)pendingVersion)
            {
                if (application.PendingExpiresAt is not { } expiresAt ||
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < expiresAt)
                {
                    return false;
                }
            }

            if (liveVersion > (ulong)pendingVersion && !application.PendingExpectsRollout)
                return true;
        }

        // Scaled-to-zero services have no active rollout tasks to transition UpdateStatus.
        if ((service.Spec.Mode?.Replicated?.Replicas ?? 1) == 0 &&
            (service.ServiceStatus?.RunningTasks ?? 0) == 0)
        {
            return true;
        }

        if (gate.UpdateBaselines.TryGetValue((application.SwarmId, service.Id), out var baseline) &&
            service.UpdateStatus?.StartedAt == baseline)
        {
            return false;
        }

        return updateState is "completed" or "rollback_completed";
    }

    private static bool IsPendingTransitionResolvable(SwarmApplication application, DockerServiceListItem service)
    {
        if (application.PendingUpdateVersion is not { } pendingVersion)
            return application.PendingRegistryCredentialId is not null;

        var liveVersion = service.Version?.Index;
        if (liveVersion > (ulong)pendingVersion)
            return true;

        return liveVersion == (ulong)pendingVersion &&
            application.PendingExpiresAt is { } expiresAt &&
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= expiresAt;
    }

    private bool HasCredentialLabelMismatch(string swarm, SwarmApplication? application, DockerServiceListItem service)
    {
        if (application is null || !IsOwned(application, service))
            return false;

        var rawLabel = service.Spec.Labels?.GetValueOrDefault(RegistryCredentialLabel);
        var normalized = string.IsNullOrWhiteSpace(rawLabel) ? null : rawLabel.Trim();
        if (!string.Equals(application.RegistryCredentialId, normalized, StringComparison.Ordinal))
            return true;

        if (IsPendingTransitionResolvable(application, service))
            return true;

        return IsRolloutSettled(application, service) && application.PreviousRegistryCredentialId is not null;
    }

    private async Task<SwarmApplication?> ReconcileLiveCredentialReadPathAsync(
        string swarm, SwarmApplication? application, DockerServiceListItem service, CancellationToken cancellation)
    {
        if (!HasCredentialLabelMismatch(swarm, application, service))
            return application;

        // Avoid repeated lock acquisition on polls when Docker retains a label for a deleted credential
        // and SQLite already settled to null.
        if (application is { RegistryCredentialId: null, PreviousRegistryCredentialId: null, PendingRegistryCredentialId: null, PendingUpdateVersion: null })
        {
            var rawLabel = service.Spec.Labels?.GetValueOrDefault(RegistryCredentialLabel);
            var normalized = string.IsNullOrWhiteSpace(rawLabel) ? null : rawLabel.Trim();
            if (normalized is not null && (registries is null || !await registries.ExistsAsync(normalized, cancellation)))
                return application;
        }

        var swarmGate = gate.ForSwarm(swarm);
        await swarmGate.WaitAsync(cancellation);
        var credentialGateHeld = false;
        try
        {
            await gate.CredentialGate.WaitAsync(cancellation);
            credentialGateHeld = true;

            var live = await docker.InspectIfPresentAsync(service.Id, cancellation);
            if (live is null || application is null)
                return null;

            var reloaded = await store.ReloadAsync(application, cancellation);
            if (reloaded is null || !IsOwned(reloaded, live))
                return null;

            await SyncCredentialFromSpecLabelAsync(reloaded, live, cancellation);
            return reloaded;
        }
        finally
        {
            if (credentialGateHeld)
                gate.CredentialGate.Release();
            swarmGate.Release();
        }
    }

    private async Task SyncCredentialFromSpecLabelAsync(
        SwarmApplication? application, DockerServiceListItem service, CancellationToken cancellation)
    {
        if (application is null)
            return;

        var rawLabel = service.Spec.Labels?.GetValueOrDefault(RegistryCredentialLabel);
        var restoredCredentialId = string.IsNullOrWhiteSpace(rawLabel) ? null : rawLabel.Trim();
        if (restoredCredentialId is not null &&
            (registries is null || !await registries.ExistsAsync(restoredCredentialId, cancellation)))
        {
            restoredCredentialId = null;
        }

        var rolloutSettled = IsRolloutSettled(application, service);
        var credentialChanged = !string.Equals(application.RegistryCredentialId, restoredCredentialId, StringComparison.Ordinal);
        var nextPrevious = rolloutSettled
            ? null
            : credentialChanged
                ? application.RegistryCredentialId ?? application.PreviousRegistryCredentialId
                : application.PreviousRegistryCredentialId;

        var clearPending = rolloutSettled || IsPendingTransitionResolvable(application, service);
        var nextPendingCredentialId = clearPending ? null : application.PendingRegistryCredentialId;
        var nextPendingVersion = clearPending ? null : application.PendingUpdateVersion;
        var nextPendingExpectsRollout = clearPending ? false : application.PendingExpectsRollout;
        var nextPendingExpiresAt = clearPending ? null : application.PendingExpiresAt;

        if (credentialChanged ||
            !string.Equals(application.PreviousRegistryCredentialId, nextPrevious, StringComparison.Ordinal) ||
            !string.Equals(application.PendingRegistryCredentialId, nextPendingCredentialId, StringComparison.Ordinal) ||
            application.PendingUpdateVersion != nextPendingVersion ||
            application.PendingExpectsRollout != nextPendingExpectsRollout ||
            application.PendingExpiresAt != nextPendingExpiresAt)
        {
            application.RegistryCredentialId = restoredCredentialId;
            application.PreviousRegistryCredentialId = nextPrevious;
            application.PendingRegistryCredentialId = nextPendingCredentialId;
            application.PendingUpdateVersion = nextPendingVersion;
            application.PendingExpectsRollout = nextPendingExpectsRollout;
            application.PendingExpiresAt = nextPendingExpiresAt;
            await store.SaveAsync(CancellationToken.None);
            if (nextPrevious is not null || nextPendingCredentialId is not null || nextPendingVersion is not null)
                gate.MarkApplicationsDirty();
        }

        if (nextPrevious is null)
            gate.UpdateBaselines.TryRemove((application.SwarmId, service.Id), out _);
    }

    public async Task<UpdateServiceResponse> UpdateEnvironmentAsync(
        string swarm, string id, ulong version, UpdateEnvironmentRequest request, CancellationToken cancellation)
    {
        if (request.Variables is null)
            throw new ApplicationProblem(400, "Provide a variables array (pass an empty array to clear all environment variables).");

        var normalizedEnv = ApplicationSettings.NormalizeAndValidateEnv(request.Variables);
        var effectiveEnv = normalizedEnv.Length > 0 ? normalizedEnv : null;

        var swarmGate = gate.ForSwarm(swarm);
        await swarmGate.WaitAsync(cancellation);
        var credentialGateHeld = false;
        try
        {
            await CheckClusterAsync(swarm, cancellation);
            var service = await GetManagedAsync(swarm, id, cancellation);
            if (version != service.Version?.Index)
                throw new ApplicationProblem(409, "The application changed. Refresh it before updating environment variables.");

            var current = service.Spec;
            var currentTask = current.TaskTemplate ?? new();
            var currentContainer = currentTask.ContainerSpec ?? new();
            var updatedSpec = current with
            {
                TaskTemplate = currentTask with
                {
                    ContainerSpec = currentContainer with { Env = effectiveEnv }
                }
            };

            if (DockerService.MeasureServiceSpecBytes(updatedSpec) > 15 * 1024 * 1024)
                throw new ApplicationProblem(413, "Application specification exceeds the 15 MiB limit.");

            var (authHeader, authFrom, heldGate) = await ResolveManagedPullAuthAsync(swarm, service, cancellation);
            credentialGateHeld = heldGate;

            var application = await store.FindAsync(swarm, service.Spec.Name!, cancellation);
            var hasEvictedSecrets = HasEvictedPreviousSecrets(service, updatedSpec);

            await CheckClusterAsync(swarm, cancellation);
            cancellation.ThrowIfCancellationRequested();
            IReadOnlyDictionary<string, DockerSecret>? envUpdateSecrets = null;
            ApplicationDeployment? envAttempt = null;
            List<SupersededPriorAttempt>? envPriors = null;
            if (deploymentStore is not null && application is not null)
            {
                envUpdateSecrets = service.Spec.TaskTemplate?.ContainerSpec?.Secrets is { Length: > 0 }
                    ? await LoadApplicationSecretsAsync(swarm, application.Name, application.IntentId, cancellation)
                    : new Dictionary<string, DockerSecret>(StringComparer.Ordinal);
                await PreparePreUpdateDeploymentStateAsync(swarm, application, service, envUpdateSecrets, cancellation);
                var envWillRollout = !ApplicationSettings.EnvEquals(currentContainer.Env, effectiveEnv) &&
                    (current.Mode?.Replicated?.Replicas ?? 1) > 0;
                (envAttempt, envPriors) = await BeginDeploymentAttemptAsync(
                    swarm, application, service.Id, updatedSpec, envUpdateSecrets,
                    trigger: "env_update",
                    registryCredentialId: application.RegistryCredentialId,
                    previousServiceVersion: checked((long)version),
                    baselineUpdateStartedAt: envWillRollout ? service.UpdateStatus?.StartedAt?.ToUnixTimeMilliseconds() : null,
                    source: null,
                    sourceDeploymentId: null,
                    sourceConfigVersion: null,
                    notes: null,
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
                await RecordDefinitiveDispatchFailureAsync(envAttempt, error, envPriors);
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

    public async Task<ApplicationSecretMutationResponse> CreateSecretAsync(
        string swarm, string id, ulong version, CreateApplicationSecretRequest request, CancellationToken cancellation)
    {
        var logicalName = ApplicationSettings.ValidateSecretName(request.Name);
        var target = ApplicationSettings.ValidateSecretTarget(request.Target, logicalName);
        var valueBytes = ApplicationSettings.ValidateSecretValue(request.Value);

        var swarmGate = gate.ForSwarm(swarm);
        await swarmGate.WaitAsync(cancellation);
        var credentialGateHeld = false;
        string? createdSecretId = null;
        var createOutcomeAmbiguous = false;
        var updateOutcomeAmbiguous = false;
        SwarmApplication? applicationRecord = null;
        long? priorSecretHoldExpiresAt = null;
        try
        {
            await CheckClusterAsync(swarm, cancellation);
            var service = await GetManagedAsync(swarm, id, cancellation);
            if (version != service.Version?.Index)
                throw new ApplicationProblem(409, "The application changed. Refresh it before adding a secret.");

            var intentId = service.Spec.Labels![IntentLabel];
            var swarmSecrets = await LoadApplicationSecretsAsync(swarm, service.Spec.Name!, intentId, cancellation);
            var currentRefs = service.Spec.TaskTemplate?.ContainerSpec?.Secrets ?? [];
            if (currentRefs.Length >= ApplicationSettings.MaxSecretCount)
                throw new ApplicationProblem(400, $"An application can define at most {ApplicationSettings.MaxSecretCount} secrets.");

            var desiredMountPath = ApplicationSettings.MountPath(target);
            foreach (var existingRef in currentRefs)
            {
                var (existingName, existingTarget, _, _, existingManaged) = ApplicationSettings.ResolveSecretMetadata(existingRef, swarmSecrets);
                if (existingManaged && string.Equals(existingName, logicalName, StringComparison.Ordinal))
                    throw new ApplicationProblem(409, $"A secret named '{logicalName}' already exists on this application. Rotate it to update its value.");
                if (string.Equals(ApplicationSettings.MountPath(existingTarget), desiredMountPath, StringComparison.Ordinal))
                    throw new ApplicationProblem(409, $"Another secret already mounts at '{desiredMountPath}'. Choose a different target filename.");
            }

            var (authHeader, authFrom, heldGate) = await ResolveManagedPullAuthAsync(swarm, service, cancellation);
            credentialGateHeld = heldGate;

            var nextVersion = NextSecretVersion(logicalName, currentRefs, swarmSecrets);
            var nowMs = NowMs();
            var dockerSecretName = ApplicationSettings.BuildDockerSecretName(intentId, logicalName, nextVersion);
            var labels = ApplicationSettings.BuildSecretLabels(
                swarm, service.Spec.Name!, intentId, logicalName, target, nextVersion, nowMs,
                SwarmLabel, ApplicationLabel, IntentLabel);

            await CheckClusterAsync(swarm, cancellation);
            cancellation.ThrowIfCancellationRequested();

            // Persist a dedicated secret hold deadline before dispatching secret creation so a late commit
            // after a transport timeout or crash cannot be stranded by an immediate app deletion or missed by cleanup.
            applicationRecord = await store.FindAsync(swarm, service.Spec.Name!, cancellation);
            if (deploymentStore is not null && applicationRecord is not null)
            {
                await PreparePreUpdateDeploymentStateAsync(swarm, applicationRecord, service, swarmSecrets, cancellation);
            }
            if (applicationRecord is not null)
            {
                priorSecretHoldExpiresAt = applicationRecord.SecretHoldExpiresAt;
                var deadline = NextHoldDeadlineMs();
                applicationRecord.SecretHoldExpiresAt = priorSecretHoldExpiresAt is { } existing && existing > deadline
                    ? existing
                    : deadline;
                await store.SaveAsync(cancellation);
                gate.MarkApplicationsDirty();
            }

            // Decouple dispatched secret creation and service update from caller cancellation so
            // cancellation never strands a created secret without awaiting its ID for cleanup.
            DockerSecretCreateResponse created;
            try
            {
                created = await docker.CreateSecretAsync(
                    new DockerSecretCreateRequest(dockerSecretName, Convert.ToBase64String(valueBytes), labels),
                    CancellationToken.None);
            }
            catch (HttpRequestException error) when (error.StatusCode is { } status && (int)status is >= 400 and < 500)
            {
                throw;
            }
            catch
            {
                createOutcomeAmbiguous = true;
                throw;
            }
            createdSecretId = created.Id;
            docker.ReadCache.CacheManagedSecret(swarm, service.Spec.Name!, intentId, new DockerSecret(
                created.Id, null,
                DateTimeOffset.FromUnixTimeMilliseconds(nowMs),
                DateTimeOffset.FromUnixTimeMilliseconds(nowMs),
                new DockerSecretSpec(dockerSecretName, labels)));

            cancellation.ThrowIfCancellationRequested();
            await CheckClusterAsync(swarm, cancellation);
            var newReference = ApplicationSettings.BuildSecretReference(created.Id, dockerSecretName, target);
            var currentTask = service.Spec.TaskTemplate ?? new();
            var currentContainer = currentTask.ContainerSpec ?? new();
            var updatedSpec = service.Spec with
            {
                TaskTemplate = currentTask with
                {
                    ContainerSpec = currentContainer with
                    {
                        Secrets = [.. currentRefs, newReference]
                    }
                }
            };

            if (DockerService.MeasureServiceSpecBytes(updatedSpec) > 15 * 1024 * 1024)
                throw new ApplicationProblem(413, "Application specification exceeds the 15 MiB limit.");

            ApplicationDeployment? secretCreateAttempt = null;
            List<SupersededPriorAttempt>? secretCreatePriors = null;
            if (deploymentStore is not null && applicationRecord is not null)
            {
                var updatedSecretsMap = BuildSyntheticSecretMetadataMap(swarmSecrets, created.Id, dockerSecretName, labels);
                var secretWillRollout = (service.Spec.Mode?.Replicated?.Replicas ?? 1) > 0;
                (secretCreateAttempt, secretCreatePriors) = await BeginDeploymentAttemptAsync(
                    swarm, applicationRecord, service.Id, updatedSpec, updatedSecretsMap,
                    trigger: "secret_create",
                    registryCredentialId: applicationRecord.RegistryCredentialId,
                    previousServiceVersion: checked((long)version),
                    baselineUpdateStartedAt: secretWillRollout ? service.UpdateStatus?.StartedAt?.ToUnixTimeMilliseconds() : null,
                    source: null,
                    sourceDeploymentId: null,
                    sourceConfigVersion: null,
                    notes: null,
                    cancellation: cancellation);
            }

            DockerServiceUpdateResponse result;
            try
            {
                result = await docker.UpdateServiceAsync(
                    service.Id, version, updatedSpec, authFrom, registryAuth: authHeader, cancellationToken: CancellationToken.None);
            }
            catch (HttpRequestException error) when (error.StatusCode is { } status && (int)status is >= 400 and < 500)
            {
                await RecordDefinitiveDispatchFailureAsync(secretCreateAttempt, error, secretCreatePriors);
                throw;
            }
            catch
            {
                updateOutcomeAmbiguous = true;
                throw;
            }
            createdSecretId = null;
            await ClearPreservedPreviousSpecIfSetAsync(applicationRecord);

            var pruneStartedAtMs = NowMs();
            var pruned = await PruneUnreferencedSecretsAsync(
                swarm, service.Spec.Name!, intentId, service.Id, updatedSpec, service.Spec,
                CancellationToken.None, requireSettledRollout: true);
            var nextHold = pruned
                ? (priorSecretHoldExpiresAt is null || pruneStartedAtMs >= priorSecretHoldExpiresAt
                    ? null
                    : priorSecretHoldExpiresAt)
                : (priorSecretHoldExpiresAt ?? 0);
            await SetSecretHoldAsync(applicationRecord, nextHold, CancellationToken.None);

            var response = new ApplicationSecretResponse(
                logicalName, target, ApplicationSettings.MountPath(target), nextVersion, nowMs,
                created.Id, ActiveOnRunningTasks: false, ActiveVersion: null);
            return new(response, result.Warnings);
        }
        catch
        {
            if (createdSecretId is not null && !updateOutcomeAmbiguous)
            {
                if (await TryRemoveSecretOnVerifiedSwarmAsync(swarm, createdSecretId, CancellationToken.None))
                    await SetSecretHoldAsync(applicationRecord, priorSecretHoldExpiresAt, CancellationToken.None);
                else if (applicationRecord is not null)
                {
                    var deadline = NextHoldDeadlineMs();
                    var nextHold = priorSecretHoldExpiresAt is { } existing && existing > deadline ? existing : deadline;
                    await SetSecretHoldAsync(applicationRecord, nextHold, CancellationToken.None);
                }
            }
            else if (!createOutcomeAmbiguous && !updateOutcomeAmbiguous)
            {
                await SetSecretHoldAsync(applicationRecord, priorSecretHoldExpiresAt, CancellationToken.None);
            }
            else if (applicationRecord is not null)
            {
                var deadline = NextHoldDeadlineMs();
                var nextHold = priorSecretHoldExpiresAt is { } existing && existing > deadline ? existing : deadline;
                await SetSecretHoldAsync(applicationRecord, nextHold, CancellationToken.None);
            }
            throw;
        }
        finally
        {
            if (credentialGateHeld)
                gate.CredentialGate.Release();
            swarmGate.Release();
        }
    }

    public async Task<ApplicationSecretMutationResponse> RotateSecretAsync(
        string swarm, string id, string secretName, ulong version, RotateApplicationSecretRequest request,
        CancellationToken cancellation)
    {
        var logicalName = ApplicationSettings.ValidateSecretName(secretName);
        var valueBytes = ApplicationSettings.ValidateSecretValue(request.Value);

        var swarmGate = gate.ForSwarm(swarm);
        await swarmGate.WaitAsync(cancellation);
        var credentialGateHeld = false;
        string? createdSecretId = null;
        var createOutcomeAmbiguous = false;
        var updateOutcomeAmbiguous = false;
        SwarmApplication? applicationRecord = null;
        long? priorSecretHoldExpiresAt = null;
        try
        {
            await CheckClusterAsync(swarm, cancellation);
            var service = await GetManagedAsync(swarm, id, cancellation);
            if (version != service.Version?.Index)
                throw new ApplicationProblem(409, "The application changed. Refresh it before rotating a secret.");

            var intentId = service.Spec.Labels![IntentLabel];
            var swarmSecrets = await LoadApplicationSecretsAsync(swarm, service.Spec.Name!, intentId, cancellation);
            var currentRefs = service.Spec.TaskTemplate?.ContainerSpec?.Secrets ?? [];

            var (matchIndex, rawTarget) = FindUniqueManagedSecretReference(currentRefs, swarmSecrets, logicalName);
            var target = ApplicationSettings.ValidateSecretTarget(rawTarget, logicalName);

            var (authHeader, authFrom, heldGate) = await ResolveManagedPullAuthAsync(swarm, service, cancellation);
            credentialGateHeld = heldGate;

            var nextVersion = NextSecretVersion(logicalName, currentRefs, swarmSecrets);
            var nowMs = NowMs();
            var dockerSecretName = ApplicationSettings.BuildDockerSecretName(intentId, logicalName, nextVersion);
            var labels = ApplicationSettings.BuildSecretLabels(
                swarm, service.Spec.Name!, intentId, logicalName, target, nextVersion, nowMs,
                SwarmLabel, ApplicationLabel, IntentLabel);

            await CheckClusterAsync(swarm, cancellation);
            cancellation.ThrowIfCancellationRequested();

            applicationRecord = await store.FindAsync(swarm, service.Spec.Name!, cancellation);
            if (deploymentStore is not null && applicationRecord is not null)
            {
                await PreparePreUpdateDeploymentStateAsync(swarm, applicationRecord, service, swarmSecrets, cancellation);
            }
            if (applicationRecord is not null)
            {
                priorSecretHoldExpiresAt = applicationRecord.SecretHoldExpiresAt;
                var deadline = NextHoldDeadlineMs();
                applicationRecord.SecretHoldExpiresAt = priorSecretHoldExpiresAt is { } existing && existing > deadline
                    ? existing
                    : deadline;
                await store.SaveAsync(cancellation);
                gate.MarkApplicationsDirty();
            }

            // Decouple dispatched secret creation and service update from caller cancellation so
            // cancellation never strands a created secret without awaiting its ID for cleanup.
            DockerSecretCreateResponse created;
            try
            {
                created = await docker.CreateSecretAsync(
                    new DockerSecretCreateRequest(dockerSecretName, Convert.ToBase64String(valueBytes), labels),
                    CancellationToken.None);
            }
            catch (HttpRequestException error) when (error.StatusCode is { } status && (int)status is >= 400 and < 500)
            {
                throw;
            }
            catch
            {
                createOutcomeAmbiguous = true;
                throw;
            }
            createdSecretId = created.Id;
            docker.ReadCache.CacheManagedSecret(swarm, service.Spec.Name!, intentId, new DockerSecret(
                created.Id, null,
                DateTimeOffset.FromUnixTimeMilliseconds(nowMs),
                DateTimeOffset.FromUnixTimeMilliseconds(nowMs),
                new DockerSecretSpec(dockerSecretName, labels)));

            cancellation.ThrowIfCancellationRequested();
            await CheckClusterAsync(swarm, cancellation);
            var updatedRefs = currentRefs.ToArray();
            updatedRefs[matchIndex] = ApplicationSettings.BuildSecretReference(created.Id, dockerSecretName, target);

            var currentTask = service.Spec.TaskTemplate ?? new();
            var currentContainer = currentTask.ContainerSpec ?? new();
            var updatedSpec = service.Spec with
            {
                TaskTemplate = currentTask with
                {
                    ContainerSpec = currentContainer with { Secrets = updatedRefs }
                }
            };

            if (DockerService.MeasureServiceSpecBytes(updatedSpec) > 15 * 1024 * 1024)
                throw new ApplicationProblem(413, "Application specification exceeds the 15 MiB limit.");

            ApplicationDeployment? secretRotateAttempt = null;
            List<SupersededPriorAttempt>? secretRotatePriors = null;
            if (deploymentStore is not null && applicationRecord is not null)
            {
                var updatedSecretsMap = BuildSyntheticSecretMetadataMap(swarmSecrets, created.Id, dockerSecretName, labels);
                var secretWillRollout = (service.Spec.Mode?.Replicated?.Replicas ?? 1) > 0;
                (secretRotateAttempt, secretRotatePriors) = await BeginDeploymentAttemptAsync(
                    swarm, applicationRecord, service.Id, updatedSpec, updatedSecretsMap,
                    trigger: "secret_rotate",
                    registryCredentialId: applicationRecord.RegistryCredentialId,
                    previousServiceVersion: checked((long)version),
                    baselineUpdateStartedAt: secretWillRollout ? service.UpdateStatus?.StartedAt?.ToUnixTimeMilliseconds() : null,
                    source: null,
                    sourceDeploymentId: null,
                    sourceConfigVersion: null,
                    notes: null,
                    cancellation: cancellation);
            }

            DockerServiceUpdateResponse result;
            try
            {
                result = await docker.UpdateServiceAsync(
                    service.Id, version, updatedSpec, authFrom, registryAuth: authHeader, cancellationToken: CancellationToken.None);
            }
            catch (HttpRequestException error) when (error.StatusCode is { } status && (int)status is >= 400 and < 500)
            {
                await RecordDefinitiveDispatchFailureAsync(secretRotateAttempt, error, secretRotatePriors);
                throw;
            }
            catch
            {
                updateOutcomeAmbiguous = true;
                throw;
            }
            createdSecretId = null;
            await ClearPreservedPreviousSpecIfSetAsync(applicationRecord);

            var pruneStartedAtMs = NowMs();
            var pruned = await PruneUnreferencedSecretsAsync(
                swarm, service.Spec.Name!, intentId, service.Id, updatedSpec, service.Spec,
                CancellationToken.None, requireSettledRollout: true);
            var nextHold = pruned
                ? (priorSecretHoldExpiresAt is null || pruneStartedAtMs >= priorSecretHoldExpiresAt
                    ? null
                    : priorSecretHoldExpiresAt)
                : (priorSecretHoldExpiresAt ?? 0);
            await SetSecretHoldAsync(applicationRecord, nextHold, CancellationToken.None);

            var response = new ApplicationSecretResponse(
                logicalName, target, ApplicationSettings.MountPath(target), nextVersion, nowMs,
                created.Id, ActiveOnRunningTasks: false, ActiveVersion: null);
            return new(response, result.Warnings);
        }
        catch
        {
            if (createdSecretId is not null && !updateOutcomeAmbiguous)
            {
                if (await TryRemoveSecretOnVerifiedSwarmAsync(swarm, createdSecretId, CancellationToken.None))
                    await SetSecretHoldAsync(applicationRecord, priorSecretHoldExpiresAt, CancellationToken.None);
                else if (applicationRecord is not null)
                {
                    var deadline = NextHoldDeadlineMs();
                    var nextHold = priorSecretHoldExpiresAt is { } existing && existing > deadline ? existing : deadline;
                    await SetSecretHoldAsync(applicationRecord, nextHold, CancellationToken.None);
                }
            }
            else if (!createOutcomeAmbiguous && !updateOutcomeAmbiguous)
            {
                await SetSecretHoldAsync(applicationRecord, priorSecretHoldExpiresAt, CancellationToken.None);
            }
            else if (applicationRecord is not null)
            {
                var deadline = NextHoldDeadlineMs();
                var nextHold = priorSecretHoldExpiresAt is { } existing && existing > deadline ? existing : deadline;
                await SetSecretHoldAsync(applicationRecord, nextHold, CancellationToken.None);
            }
            throw;
        }
        finally
        {
            if (credentialGateHeld)
                gate.CredentialGate.Release();
            swarmGate.Release();
        }
    }

    public async Task<UpdateServiceResponse> RemoveSecretAsync(
        string swarm, string id, string secretName, ulong version, CancellationToken cancellation)
    {
        var logicalName = ApplicationSettings.ValidateSecretName(secretName);

        var swarmGate = gate.ForSwarm(swarm);
        await swarmGate.WaitAsync(cancellation);
        var credentialGateHeld = false;
        try
        {
            await CheckClusterAsync(swarm, cancellation);
            var service = await GetManagedAsync(swarm, id, cancellation);
            if (version != service.Version?.Index)
                throw new ApplicationProblem(409, "The application changed. Refresh it before removing a secret.");

            var intentId = service.Spec.Labels![IntentLabel];
            var swarmSecrets = await LoadApplicationSecretsAsync(swarm, service.Spec.Name!, intentId, cancellation);
            var currentRefs = service.Spec.TaskTemplate?.ContainerSpec?.Secrets ?? [];

            var (matchIndex, _) = FindUniqueManagedSecretReference(currentRefs, swarmSecrets, logicalName);
            var remaining = new List<DockerSecretReference>(currentRefs.Length - 1);
            for (var i = 0; i < currentRefs.Length; i++)
            {
                if (i != matchIndex)
                    remaining.Add(currentRefs[i]);
            }

            var (authHeader, authFrom, heldGate) = await ResolveManagedPullAuthAsync(swarm, service, cancellation);
            credentialGateHeld = heldGate;

            var currentTask = service.Spec.TaskTemplate ?? new();
            var currentContainer = currentTask.ContainerSpec ?? new();
            var updatedSpec = service.Spec with
            {
                TaskTemplate = currentTask with
                {
                    ContainerSpec = currentContainer with
                    {
                        Secrets = remaining.Count > 0 ? remaining.ToArray() : null
                    }
                }
            };

            var applicationRecord = await store.FindAsync(swarm, service.Spec.Name!, cancellation);
            var hasEvictedSecrets = HasEvictedPreviousSecrets(service, updatedSpec);

            await CheckClusterAsync(swarm, cancellation);
            cancellation.ThrowIfCancellationRequested();
            ApplicationDeployment? secretRemoveAttempt = null;
            List<SupersededPriorAttempt>? secretRemovePriors = null;
            if (deploymentStore is not null && applicationRecord is not null)
            {
                await PreparePreUpdateDeploymentStateAsync(swarm, applicationRecord, service, swarmSecrets, cancellation);
                var secretWillRollout = (service.Spec.Mode?.Replicated?.Replicas ?? 1) > 0;
                (secretRemoveAttempt, secretRemovePriors) = await BeginDeploymentAttemptAsync(
                    swarm, applicationRecord, service.Id, updatedSpec, swarmSecrets,
                    trigger: "secret_remove",
                    registryCredentialId: applicationRecord.RegistryCredentialId,
                    previousServiceVersion: checked((long)version),
                    baselineUpdateStartedAt: secretWillRollout ? service.UpdateStatus?.StartedAt?.ToUnixTimeMilliseconds() : null,
                    source: null,
                    sourceDeploymentId: null,
                    sourceConfigVersion: null,
                    notes: null,
                    cancellation: cancellation);
            }
            var (prePersistedHold, priorHold) = await PrepareEvictingUpdateHoldAsync(applicationRecord, hasEvictedSecrets, cancellation);

            DockerServiceUpdateResponse result;
            try
            {
                result = await docker.UpdateServiceAsync(
                    service.Id, version, updatedSpec, authFrom, registryAuth: authHeader, cancellationToken: CancellationToken.None);
            }
            catch (HttpRequestException error) when (error.StatusCode is { } status && (int)status is >= 400 and < 500)
            {
                await RecordDefinitiveDispatchFailureAsync(secretRemoveAttempt, error, secretRemovePriors);
                if (prePersistedHold)
                    await SetSecretHoldAsync(applicationRecord, priorHold, CancellationToken.None);
                throw;
            }
            catch
            {
                if (hasEvictedSecrets)
                    await RefreshEvictingUpdateHoldAsync(swarm, service.Spec.Name!, applicationRecord, priorHold);
                throw;
            }

            await ClearPreservedPreviousSpecIfSetAsync(applicationRecord);
            await ResolvePostUpdateSecretHoldAsync(swarm, service, updatedSpec, service.Spec, applicationRecord, priorHold);

            return new(result.Warnings);
        }
        finally
        {
            if (credentialGateHeld)
                gate.CredentialGate.Release();
            swarmGate.Release();
        }
    }

    private async Task<(string? AuthHeader, string? AuthFrom, bool HeldCredentialGate)> ResolveManagedPullAuthAsync(
        string swarm, DockerServiceListItem service, CancellationToken cancellation)
    {
        var application = await store.FindAsync(swarm, service.Spec.Name!, cancellation);
        var heldGate = false;
        if (HasCredentialLabelMismatch(swarm, application, service) ||
            !string.IsNullOrWhiteSpace(application?.RegistryCredentialId))
        {
            await gate.CredentialGate.WaitAsync(cancellation);
            heldGate = true;
        }

        try
        {
            if (HasCredentialLabelMismatch(swarm, application, service))
                await SyncCredentialFromSpecLabelAsync(application, service, cancellation);

            if (registries is not null)
            {
                var resolved = await registries.ResolveAuthForImageAsync(
                    application?.RegistryCredentialId,
                    null,
                    service.Spec.TaskTemplate?.ContainerSpec?.Image,
                    cancellation);
                if (!string.IsNullOrWhiteSpace(resolved.EncodedHeader))
                    return (resolved.EncodedHeader, null, heldGate);
            }

            return (null, "spec", heldGate);
        }
        catch
        {
            if (heldGate)
                gate.CredentialGate.Release();
            throw;
        }
    }

    private async Task<IReadOnlyDictionary<string, DockerSecret>> LoadApplicationSecretsForReadAsync(
        string swarm,
        string appName,
        string intentId,
        DockerServiceListItem service,
        DockerSwarmTask[] tasks,
        CancellationToken cancellation)
    {
        HashSet<string>? requiredIds = null;
        var desiredRefs = service.Spec.TaskTemplate?.ContainerSpec?.Secrets;
        if (desiredRefs is { Length: > 0 })
        {
            requiredIds = new HashSet<string>(desiredRefs.Length, StringComparer.Ordinal);
            AddReferencedSecretIds(requiredIds, desiredRefs);
        }

        for (var i = 0; i < tasks.Length; i++)
        {
            var taskRefs = tasks[i].Spec?.ContainerSpec?.Secrets;
            if (taskRefs is { Length: > 0 })
            {
                requiredIds ??= new HashSet<string>(taskRefs.Length, StringComparer.Ordinal);
                AddReferencedSecretIds(requiredIds, taskRefs);
            }
        }

        if (requiredIds is null || requiredIds.Count == 0)
            return EmptySecretMap;

        if (docker.ReadCache.TryGetManagedSecrets(swarm, appName, intentId, requiredIds, out var cached))
            return cached;

        return await LoadApplicationSecretsAsync(swarm, appName, intentId, cancellation, coalesce: true);
    }

    private async Task<Dictionary<string, DockerSecret>> LoadApplicationSecretsAsync(
        string swarm, string appName, string intentId, CancellationToken cancellation, bool coalesce = false)
    {
        try
        {
            if (coalesce)
            {
                return await docker.ReadCache.CoalesceAsync(
                    $"secrets:{swarm}:{appName}:{intentId}",
                    ct => FetchAndPublishApplicationSecretsAsync(swarm, appName, intentId, ct),
                    cancellation);
            }

            return await FetchAndPublishApplicationSecretsAsync(swarm, appName, intentId, cancellation);
        }
        catch (HttpRequestException error) when (isRemote && error.StatusCode == HttpStatusCode.BadRequest)
        {
            throw new ApplicationProblem(502,
                "The remote UnHost agent does not support Swarm secrets yet. Upgrade the agent on this cluster and try again.");
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            throw new ApplicationProblem(502, "Docker Swarm could not list application secrets.");
        }
    }

    private async Task<Dictionary<string, DockerSecret>> FetchAndPublishApplicationSecretsAsync(
        string swarm, string appName, string intentId, CancellationToken cancellation)
    {
        var expectedRevision = docker.ReadCache.CaptureSecretRevision();
        var secrets = await docker.ListSecretsAsync(
            new Dictionary<string, string[]>
            {
                ["label"] = [$"{SwarmLabel}={swarm}", $"{ApplicationLabel}={appName}", $"{IntentLabel}={intentId}"]
            },
            cancellation);

        var map = new Dictionary<string, DockerSecret>(secrets.Length, StringComparer.Ordinal);
        foreach (var secret in secrets)
        {
            if (secret.Spec.Labels?.GetValueOrDefault(SwarmLabel) == swarm &&
                secret.Spec.Labels?.GetValueOrDefault(ApplicationLabel) == appName &&
                secret.Spec.Labels?.GetValueOrDefault(IntentLabel) == intentId)
            {
                map[secret.Id] = secret;
            }
        }

        docker.ReadCache.ReplaceApplicationSecrets(swarm, appName, intentId, map, expectedRevision);
        return map;
    }

    private static int NextSecretVersion(
        string logicalName,
        DockerSecretReference[] currentRefs,
        IReadOnlyDictionary<string, DockerSecret> swarmSecrets)
    {
        var highest = 0;
        foreach (var secret in swarmSecrets.Values)
        {
            if (!string.Equals(secret.Spec.Labels?.GetValueOrDefault(ApplicationSettings.SecretNameLabel), logicalName, StringComparison.Ordinal))
                continue;
            if (int.TryParse(secret.Spec.Labels?.GetValueOrDefault(ApplicationSettings.SecretVersionLabel), out var parsed) && parsed > highest)
                highest = parsed;
        }

        foreach (var reference in currentRefs)
        {
            var (name, _, version, _, managed) = ApplicationSettings.ResolveSecretMetadata(reference, swarmSecrets);
            if (managed && string.Equals(name, logicalName, StringComparison.Ordinal) && version > highest)
                highest = version;
        }

        return checked(highest + 1);
    }

    private static (int Index, string Target) FindUniqueManagedSecretReference(
        DockerSecretReference[] currentRefs,
        IReadOnlyDictionary<string, DockerSecret> swarmSecrets,
        string logicalName)
    {
        var matchIndex = -1;
        string? target = null;
        var hasExternalMatch = false;

        for (var i = 0; i < currentRefs.Length; i++)
        {
            var (existingName, existingTarget, _, _, managed) = ApplicationSettings.ResolveSecretMetadata(currentRefs[i], swarmSecrets);
            if (!string.Equals(existingName, logicalName, StringComparison.Ordinal))
                continue;

            if (!managed)
            {
                hasExternalMatch = true;
                continue;
            }

            if (matchIndex >= 0)
            {
                throw new ApplicationProblem(409,
                    $"Multiple UnHost-managed secrets match '{logicalName}'. Resolve the duplicate attachment before modifying it.");
            }

            matchIndex = i;
            target = existingTarget;
        }

        if (matchIndex >= 0 && target is not null)
            return (matchIndex, target);

        if (hasExternalMatch)
            throw new ApplicationProblem(403, $"Secret '{logicalName}' is managed outside UnHost and cannot be modified here.");

        throw new ApplicationProblem(404, $"Secret '{logicalName}' was not found on this application.");
    }

    private static bool HasEvictedPreviousSecrets(DockerServiceListItem previousService, DockerServiceSpec updatedSpec)
    {
        var previousSecrets = previousService.PreviousSpec?.TaskTemplate?.ContainerSpec?.Secrets;
        if (previousSecrets is not { Length: > 0 })
            return false;

        var retained = new HashSet<string>(StringComparer.Ordinal);
        AddReferencedSecretIds(retained, previousService.Spec.TaskTemplate?.ContainerSpec?.Secrets);
        AddReferencedSecretIds(retained, updatedSpec.TaskTemplate?.ContainerSpec?.Secrets);

        foreach (var reference in previousSecrets)
        {
            if (!string.IsNullOrWhiteSpace(reference.SecretID) && !retained.Contains(reference.SecretID))
                return true;
        }

        return false;
    }

    private static bool HasIntroducedSecrets(DockerServiceListItem previousService, DockerServiceSpec updatedSpec)
    {
        var updatedSecrets = updatedSpec.TaskTemplate?.ContainerSpec?.Secrets;
        if (updatedSecrets is not { Length: > 0 })
            return false;

        var current = new HashSet<string>(StringComparer.Ordinal);
        AddReferencedSecretIds(current, previousService.Spec.TaskTemplate?.ContainerSpec?.Secrets);

        foreach (var reference in updatedSecrets)
        {
            if (!string.IsNullOrWhiteSpace(reference.SecretID) && !current.Contains(reference.SecretID))
                return true;
        }

        return false;
    }

    private static bool HasNativeRollbackSecretChanges(DockerServiceListItem originalService, DockerServiceListItem rolledBackService)
    {
        if (HasIntroducedSecrets(originalService, rolledBackService.Spec))
            return true;

        var originalSecrets = originalService.Spec.TaskTemplate?.ContainerSpec?.Secrets;
        if (originalSecrets is not { Length: > 0 })
            return false;

        var retained = new HashSet<string>(StringComparer.Ordinal);
        AddReferencedSecretIds(retained, rolledBackService.Spec.TaskTemplate?.ContainerSpec?.Secrets);
        AddReferencedSecretIds(retained, rolledBackService.PreviousSpec?.TaskTemplate?.ContainerSpec?.Secrets);

        foreach (var reference in originalSecrets)
        {
            if (!string.IsNullOrWhiteSpace(reference.SecretID) && !retained.Contains(reference.SecretID))
                return true;
        }

        return false;
    }

    private async Task<(bool PrePersisted, long? PriorHoldExpiresAt)> PrepareEvictingUpdateHoldAsync(
        SwarmApplication? application, bool hasEvictedSecrets, CancellationToken cancellation)
    {
        var priorHold = application?.SecretHoldExpiresAt;
        if (!hasEvictedSecrets || application is null)
            return (false, priorHold);

        var deadline = NextHoldDeadlineMs();
        application.SecretHoldExpiresAt = priorHold is { } existing && existing > deadline
            ? existing
            : deadline;
        await store.SaveAsync(cancellation);
        gate.MarkApplicationsDirty();
        return (true, priorHold);
    }

    private async Task ResolvePostUpdateSecretHoldAsync(
        string swarm,
        DockerServiceListItem previousService,
        DockerServiceSpec currentSpec,
        DockerServiceSpec? retainedPreviousSpec,
        SwarmApplication? applicationRecord,
        long? priorHoldExpiresAt,
        bool requireSettledRollout = false)
    {
        var intentId = previousService.Spec.Labels?.GetValueOrDefault(IntentLabel);
        var appName = previousService.Spec.Name;
        if (string.IsNullOrWhiteSpace(intentId) || string.IsNullOrWhiteSpace(appName))
            return;

        applicationRecord ??= await store.FindAsync(swarm, appName, CancellationToken.None);
        var pruneStartedAtMs = NowMs();
        var pruned = await PruneUnreferencedSecretsAsync(
            swarm, appName, intentId, previousService.Id, currentSpec, retainedPreviousSpec,
            CancellationToken.None, requireSettledRollout: requireSettledRollout);
        var nextHold = pruned
            ? (priorHoldExpiresAt is null || pruneStartedAtMs >= priorHoldExpiresAt
                ? null
                : priorHoldExpiresAt)
            : (priorHoldExpiresAt ?? 0);
        await SetSecretHoldAsync(applicationRecord, nextHold, CancellationToken.None);
    }

    private async Task RefreshEvictingUpdateHoldAsync(
        string swarm, string appName, SwarmApplication? applicationRecord, long? priorHoldExpiresAt)
    {
        try
        {
            applicationRecord ??= await store.FindAsync(swarm, appName, CancellationToken.None);
            if (applicationRecord is null)
                return;

            var deadline = NextHoldDeadlineMs();
            var nextHold = priorHoldExpiresAt is { } existing && existing > deadline
                ? existing
                : deadline;
            await SetSecretHoldAsync(applicationRecord, nextHold, CancellationToken.None);
        }
        catch
        {
            // Best-effort hold refresh after an ambiguous service update failure; pre-dispatch hold remains persisted.
        }
    }

    internal async Task<IngressAttachmentRollback> AttachIngressWithSecretCleanupAsync(
        string swarm, DockerServiceListItem service, string network, string alias, CancellationToken cancellation,
        bool overridePriorHold = false, long? priorHoldOverride = null, bool forceResolveHold = false, bool requireSettledRollout = false)
    {
        if (IngressAttachment(service, alias)?.Target == network)
            return new(false, false);

        var existing = (service.Spec.TaskTemplate?.Networks ?? service.Spec.Networks)?
            .FirstOrDefault(item => item.Target == network);
        var ingress = (existing ?? new() { Target = network }) with
        {
            Aliases = [.. (existing?.Aliases ?? []).Where(value => value != alias), alias]
        };
        var updatedSpec = AttachIngress(service.Spec, ingress);

        var application = await RequireManagedApplicationAsync(swarm, service.Id, service, cancellation);
        var hasEvictedSecrets = HasEvictedPreviousSecrets(service, updatedSpec);
        cancellation.ThrowIfCancellationRequested();
        var (prePersistedHold, detectedPriorHold) = await PrepareEvictingUpdateHoldAsync(application, hasEvictedSecrets, cancellation);
        var priorHold = overridePriorHold ? priorHoldOverride : detectedPriorHold;

        try
        {
            await docker.UpdateServiceAsync(
                service.Id, service.Version!.Index, updatedSpec,
                registryAuthFrom: "spec", cancellationToken: CancellationToken.None);
        }
        catch (HttpRequestException error) when (error.StatusCode is { } status && (int)status is >= 400 and < 500)
        {
            if (prePersistedHold)
                await SetSecretHoldAsync(application, detectedPriorHold, CancellationToken.None);
            throw;
        }
        catch
        {
            if (hasEvictedSecrets && service.Spec.Name is { } name)
                await RefreshEvictingUpdateHoldAsync(swarm, name, application, priorHold);
            throw;
        }

        await ClearPreservedPreviousSpecIfSetAsync(application);

        if (hasEvictedSecrets || priorHold is not null || forceResolveHold)
        {
            await ResolvePostUpdateSecretHoldAsync(
                swarm, service, updatedSpec, service.Spec, application, priorHold,
                requireSettledRollout: requireSettledRollout);
        }
        else if (overridePriorHold)
        {
            await SetSecretHoldAsync(application, priorHold, CancellationToken.None);
        }

        return new(true, existing is null);
    }

    internal async Task<bool> RemoveIngressAliasWithSecretCleanupAsync(
        string swarm, string serviceId, string? network, bool removeEmptyAttachment, string alias, CancellationToken cancellation,
        bool overridePriorHold = false, long? priorHoldOverride = null, bool forceResolveHold = false, bool requireSettledRollout = false)
    {
        var service = await docker.InspectIfPresentAsync(serviceId, cancellation);
        if (service?.Version is null)
            return false;

        if (RemoveIngressAliasFromSpec(service.Spec, network, removeEmptyAttachment, alias) is not { } updatedSpec)
            return false;

        var application = await RequireManagedApplicationAsync(swarm, serviceId, service, cancellation);
        var hasEvictedSecrets = HasEvictedPreviousSecrets(service, updatedSpec);
        cancellation.ThrowIfCancellationRequested();
        var (prePersistedHold, detectedPriorHold) = await PrepareEvictingUpdateHoldAsync(application, hasEvictedSecrets, cancellation);
        var priorHold = overridePriorHold ? priorHoldOverride : detectedPriorHold;

        try
        {
            await docker.UpdateServiceAsync(
                service.Id, service.Version.Index, updatedSpec,
                registryAuthFrom: "spec", cancellationToken: CancellationToken.None);
        }
        catch (HttpRequestException error) when (error.StatusCode is { } status && (int)status is >= 400 and < 500)
        {
            if (prePersistedHold)
                await SetSecretHoldAsync(application, detectedPriorHold, CancellationToken.None);
            throw;
        }
        catch
        {
            if (hasEvictedSecrets && service.Spec.Name is { } name)
                await RefreshEvictingUpdateHoldAsync(swarm, name, application, priorHold);
            throw;
        }

        await ClearPreservedPreviousSpecIfSetAsync(application);

        if (hasEvictedSecrets || priorHold is not null || forceResolveHold)
        {
            await ResolvePostUpdateSecretHoldAsync(
                swarm, service, updatedSpec, service.Spec, application, priorHold,
                requireSettledRollout: requireSettledRollout);
        }
        else if (overridePriorHold)
        {
            await SetSecretHoldAsync(application, priorHold, CancellationToken.None);
        }

        return true;
    }

    private async Task<bool> PruneUnreferencedSecretsAsync(
        string swarm,
        string appName,
        string intentId,
        string serviceId,
        DockerServiceSpec currentSpec,
        DockerServiceSpec? retainedPreviousSpec,
        CancellationToken cancellation,
        bool requireSettledRollout = false,
        DockerServiceListItem? liveService = null)
    {
        try
        {
            await CheckClusterAsync(swarm, cancellation);
            var swarmSecrets = await LoadApplicationSecretsAsync(swarm, appName, intentId, cancellation);
            if (swarmSecrets.Count == 0)
            {
                await CheckClusterAsync(swarm, cancellation);
                return true;
            }

            var specReferenced = new HashSet<string>(StringComparer.Ordinal);
            AddReferencedSecretIds(specReferenced, currentSpec.TaskTemplate?.ContainerSpec?.Secrets);
            AddReferencedSecretIds(specReferenced, retainedPreviousSpec?.TaskTemplate?.ContainerSpec?.Secrets);
            var trackedApp = await store.FindReadOnlyAsync(swarm, appName, cancellation);
            if (!string.IsNullOrWhiteSpace(trackedApp?.PreservedPreviousSpec))
            {
                try
                {
                    var preserved = JsonSerializer.Deserialize(trackedApp.PreservedPreviousSpec, Json.DockerServiceSpec);
                    AddReferencedSecretIds(specReferenced, preserved?.TaskTemplate?.ContainerSpec?.Secrets);
                }
                catch (JsonException) { }
            }

            DockerSwarmTask[] tasks;
            var taskReferenced = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                tasks = await docker.ListTasksAsync(serviceId, cancellation);
                foreach (var task in tasks)
                {
                    var isActive = task.Status?.State is "new" or "allocated" or "pending" or "assigned" or "accepted" or "preparing" or "ready" or "starting" or "running"
                        || (string.IsNullOrWhiteSpace(task.Status?.State) && string.Equals(task.DesiredState, "running", StringComparison.Ordinal));
                    if (!isActive)
                        continue;

                    // If any active task lacks container spec data, we cannot prove which secrets it still mounts.
                    if (task.Spec?.ContainerSpec is null)
                        return false;

                    AddReferencedSecretIds(taskReferenced, task.Spec.ContainerSpec.Secrets);
                }
            }
            catch
            {
                // Best-effort task inspection; skip pruning if tasks could not be listed safely.
                return false;
            }

            var hasTaskOnlySecrets = swarmSecrets.Keys.Any(
                secretId => !specReferenced.Contains(secretId) && taskReferenced.Contains(secretId));
            var toRemove = swarmSecrets.Keys
                .Where(secretId => !specReferenced.Contains(secretId) && !taskReferenced.Contains(secretId))
                .ToArray();

            var allRemoved = true;
            foreach (var secretId in toRemove)
            {
                if (!await TryRemoveSecretAsync(secretId, cancellation))
                    allRemoved = false;
            }

            await CheckClusterAsync(swarm, cancellation);
            if (!allRemoved || hasTaskOnlySecrets)
                return false;

            if (requireSettledRollout)
            {
                var inspected = liveService ?? await docker.InspectIfPresentAsync(serviceId, cancellation);
                if (inspected is null || !IsSecretRolloutSettled(inspected, currentSpec, tasks, swarmSecrets))
                    return false;
            }

            return true;
        }
        catch
        {
            // Secret pruning is best-effort after the service update has already succeeded.
            return false;
        }
    }

    private static bool IsSecretRolloutSettled(
        DockerServiceListItem liveService,
        DockerServiceSpec currentSpec,
        DockerSwarmTask[] tasks,
        IReadOnlyDictionary<string, DockerSecret> swarmSecrets)
    {
        var desiredSecrets = currentSpec.TaskTemplate?.ContainerSpec?.Secrets;
        if (!ApplicationSettings.SecretRefsEqual(
            liveService.Spec.TaskTemplate?.ContainerSpec?.Secrets, desiredSecrets, swarmSecrets))
        {
            return false;
        }

        var desiredReplicas = liveService.Spec.Mode?.Replicated?.Replicas ?? 1;
        if (desiredReplicas == 0)
            return true;

        if (liveService.UpdateStatus?.State is "updating" or "paused" or "rollback_started" or "rollback_paused")
            return false;

        var runningTasks = tasks
            .Where(task => string.Equals(task.Status?.State, "running", StringComparison.Ordinal))
            .ToArray();
        if (runningTasks.Length == 0)
            return false;

        if (liveService.ServiceStatus is { DesiredTasks: > 0 } status)
        {
            if (status.RunningTasks < status.DesiredTasks)
                return false;
        }
        else if ((ulong)runningTasks.Length < desiredReplicas)
        {
            return false;
        }

        foreach (var task in runningTasks)
        {
            if (task.Spec?.ContainerSpec is not { } containerSpec)
                return false;

            if (!ApplicationSettings.SecretRefsEqual(containerSpec.Secrets, desiredSecrets, swarmSecrets))
                return false;
        }

        return true;
    }

    private async Task SetSecretHoldAsync(
        SwarmApplication? application, long? nextSecretHoldExpiresAt, CancellationToken cancellation)
    {
        if (application is null)
            return;

        try
        {
            if (application.SecretHoldExpiresAt != nextSecretHoldExpiresAt)
            {
                application.SecretHoldExpiresAt = nextSecretHoldExpiresAt;
                await store.SaveAsync(cancellation);
                if (nextSecretHoldExpiresAt is not null)
                    gate.MarkApplicationsDirty();
            }
        }
        catch
        {
            // Best-effort update of hold timestamp; pre-dispatch hold remains persisted on failure.
        }
    }

    private async Task<bool> TryRemoveSecretOnVerifiedSwarmAsync(
        string swarm, string secretId, CancellationToken cancellation)
    {
        try
        {
            await CheckClusterAsync(swarm, cancellation);
            var removed = await TryRemoveSecretAsync(secretId, cancellation);
            if (!removed)
                return false;
            await CheckClusterAsync(swarm, cancellation);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool> TryRemoveSecretAsync(string secretId, CancellationToken cancellation)
    {
        try
        {
            await docker.RemoveSecretAsync(secretId, cancellation);
            return true;
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task RemoveOwnedApplicationSecretsAsync(
        SwarmApplication application,
        CancellationToken cancellation)
    {
        // Only delete Swarm secrets whose ownership labels match this application's swarm, name, and intent.
        // Service spec references are never treated as proof of ownership.
        var ownedSecrets = await LoadApplicationSecretsAsync(
            application.SwarmId,
            application.Name,
            application.IntentId,
            cancellation);
        if (ownedSecrets.Count == 0)
            return;

        var remainingFailures = 0;
        foreach (var secretId in ownedSecrets.Keys)
        {
            var deleted = false;
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    await docker.RemoveSecretAsync(secretId, cancellation);
                    deleted = true;
                    break;
                }
                catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
                {
                    deleted = true;
                    break;
                }
                catch (HttpRequestException) when (attempt < 3)
                {
                    await Task.Delay(150 * attempt, cancellation);
                }
                catch (HttpRequestException)
                {
                    break;
                }
            }

            if (!deleted)
                remainingFailures++;
        }

        if (remainingFailures > 0)
        {
            throw new ApplicationProblem(503,
                "Could not delete all application secrets from Docker Swarm. Removal remains pending and will retry automatically.");
        }
    }

    private static void AddReferencedSecretIds(HashSet<string> target, DockerSecretReference[]? references)
    {
        if (references is null)
            return;

        foreach (var reference in references)
        {
            if (!string.IsNullOrWhiteSpace(reference.SecretID))
                target.Add(reference.SecretID);
        }
    }

    private static string ComputeCreateRequestHash(
        byte[] serializedSpec,
        string? registryCredentialId,
        ApplicationSettings.ValidatedSecretInput[] initialSecrets)
    {
        if (initialSecrets.Length == 0)
        {
            return string.IsNullOrWhiteSpace(registryCredentialId)
                ? Convert.ToHexString(SHA256.HashData(serializedSpec))
                : Convert.ToHexString(SHA256.HashData([.. serializedSpec, .. System.Text.Encoding.UTF8.GetBytes($"\0{registryCredentialId.Trim()}")]));
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(serializedSpec);
        if (!string.IsNullOrWhiteSpace(registryCredentialId))
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes($"\0{registryCredentialId.Trim()}"));
        foreach (var secret in initialSecrets.OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes($"\0secret:{secret.Name}\0{secret.Target}\0"));
            hash.AppendData(SHA256.HashData(secret.ValueBytes));
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public async Task ChangeAsync(
        string swarm, string id, ulong? replicas, string? restartKey, CancellationToken cancellation,
        ulong? expectedVersion = null)
    {
        var swarmGate = gate.ForSwarm(swarm);
        await swarmGate.WaitAsync(cancellation);
        var credentialGateHeld = false;
        try
        {
            await CheckClusterAsync(swarm, cancellation);
            var (service, application) = await GetManagedApplicationAsync(swarm, id, cancellation);
            var currentVersion = service.Version!.Index;
            var spec = service.Spec;
            (string SwarmId, string ServiceId, string Key)? completedBaseline = null;
            SwarmRestart? createdRestart = null;
            if (replicas is { } count)
            {
                if (expectedVersion is { } version && currentVersion != version)
                    throw new ApplicationProblem(409, "The application changed in Docker. Refresh before scaling.");
                if (count > 1 && HasWritableLocalVolume(spec))
                    throw new ApplicationProblem(400, ApplicationVolumes.SingleWriterReplicaMessage);
                if (spec.Mode?.Replicated?.Replicas == count)
                    return;

                spec = spec with { Mode = new() { Replicated = new() { Replicas = count } } };
            }
            else
            {
                var task = spec.TaskTemplate!;
                var current = task.ForceUpdate.GetValueOrDefault();
                var restart = await store.FindRestartAsync(swarm, id, restartKey!, cancellation);
                var isRetry = restart is not null;
                var baselineKey = (swarm, id, restartKey!);
                if (isRetry && current >= restart!.ForceUpdate)
                {
                    gate.RestartBaselines.TryRemove(baselineKey, out _);
                    return;
                }

                if (isRetry && service.UpdateStatus?.State?.StartsWith("rollback", StringComparison.Ordinal) == true &&
                    (!gate.RestartBaselines.TryGetValue(baselineKey, out var baseline) ||
                     service.UpdateStatus.StartedAt != baseline))
                {
                    gate.RestartBaselines.TryRemove(baselineKey, out _);
                    throw new ApplicationProblem(422, "A previous restart rolled back. Refresh the application and start a new restart.");
                }

                if (expectedVersion is { } version && currentVersion != version)
                    throw new ApplicationProblem(409, "The application changed in Docker. Refresh before restarting.");

                if (restart is null)
                {
                    var highest = Math.Max(current, await store.MaxRestartForceUpdateAsync(swarm, id, cancellation));
                    restart = new() { SwarmId = swarm, ServiceId = id, RequestKey = restartKey!, ForceUpdate = checked(highest + 1) };
                    store.Add(restart);
                    await store.SaveAsync(cancellation);
                    createdRestart = restart;
                    gate.RestartBaselines[baselineKey] = service.UpdateStatus?.StartedAt;
                }

                completedBaseline = baselineKey;
                spec = spec with { TaskTemplate = task with { ForceUpdate = restart.ForceUpdate } };
            }

            var isScalingDown = replicas is { } targetCount &&
                targetCount <= (service.Spec.Mode?.Replicated?.Replicas ?? 0);
            if (HasCredentialLabelMismatch(swarm, application, service) ||
                (!isScalingDown && !string.IsNullOrWhiteSpace(application.RegistryCredentialId)))
            {
                await gate.CredentialGate.WaitAsync(cancellation);
                credentialGateHeld = true;
            }

            if (HasCredentialLabelMismatch(swarm, application, service))
            {
                await SyncCredentialFromSpecLabelAsync(application, service, cancellation);
            }

            string? changeRegistryAuth = null;
            string? changeAuthFrom = "spec";
            if (!isScalingDown && registries is not null)
            {
                var resolved = await registries.ResolveAuthForImageAsync(
                    application.RegistryCredentialId,
                    null,
                    spec.TaskTemplate?.ContainerSpec?.Image,
                    cancellation);
                if (!string.IsNullOrWhiteSpace(resolved.EncodedHeader))
                {
                    changeRegistryAuth = resolved.EncodedHeader;
                    changeAuthFrom = null;
                }
            }

            var hasEvictedSecrets = HasEvictedPreviousSecrets(service, spec);
            await CheckClusterAsync(swarm, cancellation);
            cancellation.ThrowIfCancellationRequested();
            var (prePersistedHold, priorHold) = await PrepareEvictingUpdateHoldAsync(application, hasEvictedSecrets, cancellation);

            try
            {
                await docker.UpdateServiceAsync(id, currentVersion, spec, changeAuthFrom, registryAuth: changeRegistryAuth, cancellationToken: CancellationToken.None);
            }
            catch (HttpRequestException error) when (DockerService.IsUpdateOutOfSequence(error))
            {
                if (prePersistedHold)
                    await SetSecretHoldAsync(application, priorHold, CancellationToken.None);
                if (createdRestart is not null && completedBaseline is { } rejectedKey)
                    await CleanupRejectedRestartAsync(createdRestart, rejectedKey);
                throw new ApplicationProblem(409, "The application was modified concurrently in Docker. Refresh before retrying.");
            }
            catch (HttpRequestException error) when (error.StatusCode is { } status && (int)status is >= 400 and < 500)
            {
                if (prePersistedHold)
                    await SetSecretHoldAsync(application, priorHold, CancellationToken.None);
                if (createdRestart is not null && completedBaseline is { } rejectedKey)
                    await CleanupRejectedRestartAsync(createdRestart, rejectedKey);
                throw;
            }
            catch
            {
                if (hasEvictedSecrets)
                    await RefreshEvictingUpdateHoldAsync(swarm, service.Spec.Name!, application, priorHold);
                throw;
            }

            if (completedBaseline is { } applied)
                gate.RestartBaselines.TryRemove(applied, out _);

            if (application.PreservedPreviousSpec is not null)
            {
                application.PreservedPreviousSpec = null;
                await store.SaveAsync(CancellationToken.None);
            }

            if (hasEvictedSecrets || priorHold is not null)
                await ResolvePostUpdateSecretHoldAsync(swarm, service, spec, service.Spec, application, priorHold);
        }
        finally
        {
            if (credentialGateHeld)
                gate.CredentialGate.Release();
            swarmGate.Release();
        }
    }

    private async Task CleanupRejectedRestartAsync(
        SwarmRestart restart, (string SwarmId, string ServiceId, string Key) baselineKey)
    {
        gate.RestartBaselines.TryRemove(baselineKey, out _);
        try
        {
            store.Remove(restart);
            await store.SaveAsync(CancellationToken.None);
        }
        catch
        {
            // Best-effort cleanup of uncommitted restart record after definitive rejection.
        }
    }

    public async Task RemoveAsync(string swarm, string id, CancellationToken cancellation)
    {
        var swarmGate = gate.ForSwarm(swarm);
        await swarmGate.WaitAsync(cancellation);
        try
        {
            await CheckClusterAsync(swarm, cancellation);
            var byIntent = await store.FindByIntentIdAsync(swarm, id, cancellation);
            if (byIntent is not null)
            {
                if (gate.InFlightCreates.TryGetValue((swarm, byIntent.Name), out var inFlightIntent))
                {
                    try { await inFlightIntent.WaitAsync(cancellation); }
                    catch (Exception) when (!cancellation.IsCancellationRequested) { }
                }

                await BeginRemovalAsync(byIntent, cancellation);
                return;
            }

            if (gate.InFlightCreates.TryGetValue((swarm, id), out var inFlightByName))
            {
                try { await inFlightByName.WaitAsync(cancellation); }
                catch (Exception) when (!cancellation.IsCancellationRequested) { }
            }

            var service = await docker.InspectIfPresentAsync(id, cancellation);
            var application = service is null
                ? await store.FindByServiceIdAsync(swarm, id, cancellation)
                : await store.FindAsync(swarm, service.Spec.Name!, cancellation);

            if (service is null && application is null &&
                await store.FindAsync(swarm, id, cancellation) is { ServiceId: null } pending)
                application = pending;

            if (application is not null && gate.InFlightCreates.TryGetValue((swarm, application.Name), out var inFlight))
            {
                try { await inFlight.WaitAsync(cancellation); }
                catch (Exception) when (!cancellation.IsCancellationRequested) { }
                service ??= await docker.InspectIfPresentAsync(application.ServiceId ?? application.Name, cancellation);
            }

            if (service is not null)
            {
                if (application is null || (id != service.Id && (application.ServiceId is not null || id != application.Name)))
                    throw new ApplicationProblem(403, "Only UnHost applications can be removed. Use the application service ID.");

                RequireOwnership(application, service);
                application.ServiceId = service.Id;
            }

            if (application is null)
                return;

            await BeginRemovalAsync(application, cancellation);
        }
        finally
        {
            swarmGate.Release();
        }
    }

    private async Task BeginRemovalAsync(SwarmApplication application, CancellationToken cancellation)
    {
        if (hasActiveGitBuild?.Invoke(application.SwarmId, application.Name) == true)
            throw new ApplicationProblem(409, "Wait for or cancel the active Git build before removing this application.");

        if (isRemote)
            await LoadApplicationSecretsAsync(application.SwarmId, application.Name, application.IntentId, cancellation);

        application.Removing = true;
        await store.SaveAsync(cancellation);
        gate.MarkApplicationsDirty();
        await FinishRemovalAsync(application, cancellation);
    }

    private async Task FinishRemovalAsync(
        SwarmApplication application, CancellationToken cancellation, bool fromReconciler = false)
    {
        await CheckClusterAsync(application.SwarmId, cancellation);
        var target = application.ServiceId is { } id
            ? await docker.InspectIfPresentAsync(id, cancellation)
            : await docker.InspectByExactNameAsync(application.Name, cancellation);
        if (target is not null && IsOwned(application, target))
        {
            application.ServiceId = target.Id;
            await store.SaveAsync(cancellation);
        }

        if (isRemote)
            await LoadApplicationSecretsAsync(application.SwarmId, application.Name, application.IntentId, cancellation);

        var pinnedSpec = JsonSerializer.Deserialize(application.PinnedSpec, Json.DockerServiceSpec);
        var kind = (target is not null && IsOwned(application, target)
            ? target.Spec.Labels?.GetValueOrDefault(KindLabel)
            : null) ?? pinnedSpec?.Labels?.GetValueOrDefault(KindLabel);

        if (kind == "web" && application.ServiceId is { } routeServiceId)
        {
            var hasPersistedRoute = pinnedSpec?.Labels?.GetValueOrDefault(RoutePublishedLabel) == "true";
            var liveOwned = target is not null && IsOwned(application, target);
            var hasIngressAttachment = liveOwned && IngressAttachment(target!, ManagedRoute.RouteId(target!.Id)) is not null;
            if (hasPersistedRoute || hasIngressAttachment)
            {
                if (await HasOwnedIngressAsync(application.SwarmId, cancellation))
                {
                    await caddy.DeleteIngressRouteIfPresentAsync(ManagedRoute.RouteId(routeServiceId), cancellation);
                }
                else
                {
                    throw new ApplicationProblem(503,
                        "Caddy ingress is unavailable. Restore ingress before completing web application removal so its route is not orphaned.");
                }
            }
        }

        if (target is not null && IsOwned(application, target))
        {
            await RecordTrackedVolumesFromSpecAsync(application.SwarmId, application.Name, target.Spec, cancellation);
            try
            {
                await docker.RemoveServiceAsync(target.Id, cancellation);
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
            {
                // A previous request completed the deletion.
            }
        }

        await CheckClusterAsync(application.SwarmId, cancellation);
        // Record scan start time BEFORE listing secrets so a slow scan started before expiry cannot
        // miss a late Docker commit and still allow ownership deletion.
        var scanStartedAtMs = NowMs();
        await RemoveOwnedApplicationSecretsAsync(application, cancellation);

        if (application.SecretHoldExpiresAt is { } holdUntil && scanStartedAtMs < holdUntil)
        {
            if (fromReconciler)
                return;

            throw new ApplicationProblem(409,
                "An interrupted secret creation may still be settling in Docker Swarm. Removal will complete automatically once the hold window elapses.");
        }

        await CheckClusterAsync(application.SwarmId, cancellation);
        if (application.ServiceId is { } removedId)
        {
            gate.UpdateBaselines.TryRemove((application.SwarmId, removedId), out _);
            foreach (var key in gate.RestartBaselines.Keys)
            {
                if (key.SwarmId == application.SwarmId && key.ServiceId == removedId)
                    gate.RestartBaselines.TryRemove(key, out _);
            }
        }
        await store.FinishRemovalAsync(application, cancellation);
        docker.ReadCache.EvictApplicationSecrets(application.SwarmId, application.Name, application.IntentId);
    }

    public async Task ReconcileAsync(ILogger logger, CancellationToken cancellation, string? expectedSwarmId = null)
    {
        if (!await store.HasPendingAsync(cancellation))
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

        var swarmGate = gate.ForSwarm(swarm.Id);
        await swarmGate.WaitAsync(cancellation);
        try
        {
            var liveSwarm = await docker.GetSwarmAsync(cancellation);
            if (!string.Equals(liveSwarm.Id, expectedSwarmId ?? swarm.Id, StringComparison.Ordinal))
                return;

            foreach (var application in await store.PendingAsync(swarm.Id, cancellation))
            {
                try
                {
                    if (application.Removing)
                        await FinishRemovalAsync(application, cancellation, fromReconciler: true);
                    else if (application.ServiceId is not null)
                    {
                        if (application.PreviousRegistryCredentialId is not null ||
                            application.PendingRegistryCredentialId is not null ||
                            application.PendingUpdateVersion is not null ||
                            application.SecretHoldExpiresAt is not null)
                        {
                            // Capture timestamp BEFORE inspecting Docker so a slow inspection started before hold expiry
                            // cannot return pre-commit specs after expiry and clear the hold ahead of a delayed commit.
                            var inspectStartedAtMs = NowMs();
                            var live = await docker.InspectIfPresentAsync(application.ServiceId, cancellation);
                            if (live is not null && IsOwned(application, live))
                            {
                                if (HasCredentialLabelMismatch(swarm.Id, application, live))
                                {
                                    await gate.CredentialGate.WaitAsync(cancellation);
                                    try
                                    {
                                        await SyncCredentialFromSpecLabelAsync(application, live, cancellation);
                                    }
                                    finally
                                    {
                                        gate.CredentialGate.Release();
                                    }
                                }

                                if (application.SecretHoldExpiresAt is { } secretHoldUntil &&
                                    inspectStartedAtMs >= secretHoldUntil)
                                {
                                    var pruned = await PruneUnreferencedSecretsAsync(
                                        swarm.Id, application.Name, application.IntentId, live.Id, live.Spec, live.PreviousSpec,
                                        cancellation, requireSettledRollout: true, liveService: live);
                                    if (pruned)
                                    {
                                        application.SecretHoldExpiresAt = null;
                                        await store.SaveAsync(cancellation);
                                    }
                                }
                            }
                        }
                    }
                    else
                    {
                        var pinnedSpec = JsonSerializer.Deserialize(application.PinnedSpec, Json.DockerServiceSpec);
                        string? auth = null;
                        if (registries is not null)
                        {
                            var pinnedImage = pinnedSpec?.TaskTemplate?.ContainerSpec?.Image;
                            var resolved = await registries.ResolveAuthForImageAsync(
                                application.RegistryCredentialId, null, pinnedImage, cancellation);
                            auth = resolved.EncodedHeader;
                        }
                        await DeployAsync(application, auth, cancellation);
                    }
                }
                catch (ApplicationProblem error)
                {
                    logger.LogWarning("Could not reconcile application {ApplicationName}: {Reason}", application.Name, error.Message);
                }
                catch (Exception error) when (error is HttpRequestException or JsonException)
                {
                    logger.LogWarning("Could not reconcile application {ApplicationName}: {ErrorType}", application.Name, error.GetType().Name);
                }
            }
        }
        finally
        {
            swarmGate.Release();
        }
    }

    private async Task<DockerServiceListItem> GetManagedAsync(
        string swarm, string id, CancellationToken cancellation) =>
        (await GetManagedApplicationAsync(swarm, id, cancellation)).Service;

    private async Task<(DockerServiceListItem Service, SwarmApplication Application)> GetManagedApplicationAsync(
        string swarm, string id, CancellationToken cancellation)
    {
        var service = await docker.InspectServiceAsync(id, cancellation);
        var application = await RequireManagedApplicationAsync(swarm, id, service, cancellation);
        return (service, application);
    }

    private async Task<SwarmApplication> RequireManagedApplicationAsync(
        string swarm, string id, DockerServiceListItem service, CancellationToken cancellation)
    {
        if (service.Spec.Name == SwarmIngress.IngressName &&
            service.Spec.Labels?.GetValueOrDefault(SwarmIngress.IngressOwnership) == swarm)
            throw new ApplicationProblem(403, "UnHost manages the cluster ingress service automatically.");

        var application = await store.FindAsync(swarm, service.Spec.Name!, cancellation);
        if (id != service.Id || application is null)
            throw new ApplicationProblem(403, "Only UnHost applications can be changed. Use the application service ID.");

        RequireOwnership(application, service);
        if (application.Removing)
            throw new ApplicationProblem(409, "This application is being removed.");

        if (service.Version is null)
            throw new JsonException("Docker returned a managed service without its version.");
        return application;
    }

    public async Task<DockerServiceListItem> GetIngressApplicationAsync(
        string swarm, string name, CancellationToken cancellation, string? expectedServiceId = null)
    {
        var service = await docker.InspectByExactNameAsync(name, cancellation)
            ?? throw new ApplicationProblem(404, "The application was not found in this Swarm cluster.");
        service = await GetManagedAsync(swarm, service.Id, cancellation);
        if (service.Spec.Labels?.GetValueOrDefault(KindLabel) != "web")
            throw new ApplicationProblem(409, "Only web applications can have public routes.");
        if (!string.IsNullOrEmpty(expectedServiceId) && service.Id != expectedServiceId)
            throw new ApplicationProblem(409, "The application was replaced. Refresh before modifying its public route.");

        return service;
    }

    public async Task<string> GetIngressRouteServiceIdAsync(
        string swarm, string name, CancellationToken cancellation, string? expectedServiceId = null)
    {
        try
        {
            return (await GetIngressApplicationAsync(swarm, name, cancellation, expectedServiceId)).Id;
        }
        catch (ApplicationProblem error) when (error.StatusCode == 404)
        {
            var application = await store.FindAsync(swarm, name, cancellation)
                ?? throw new ApplicationProblem(404, "The application was not found in this Swarm cluster.");
            var spec = JsonSerializer.Deserialize(application.PinnedSpec, Json.DockerServiceSpec);
            if (spec?.Labels?.GetValueOrDefault(KindLabel) != "web")
                throw new ApplicationProblem(409, "Only web applications can have public routes.");
            if (application.ServiceId is null)
                throw new ApplicationProblem(404, "The application has no deployed service ID.");
            if (!string.IsNullOrEmpty(expectedServiceId) && application.ServiceId != expectedServiceId)
                throw new ApplicationProblem(409, "The application was replaced. Refresh before modifying its public route.");

            return application.ServiceId;
        }
    }

    public async Task<bool> IsRoutePublishedAsync(string swarm, string name, CancellationToken cancellation)
    {
        var application = await store.FindAsync(swarm, name, cancellation);
        if (application is null)
            return false;

        var spec = JsonSerializer.Deserialize(application.PinnedSpec, Json.DockerServiceSpec);
        return spec?.Labels?.GetValueOrDefault(RoutePublishedLabel) == "true";
    }

    public async Task<bool> IsIngressAttachmentOwnedAsync(string swarm, string name, CancellationToken cancellation)
    {
        var application = await store.FindAsync(swarm, name, cancellation);
        if (application is null)
            return false;

        var spec = JsonSerializer.Deserialize(application.PinnedSpec, Json.DockerServiceSpec);
        return spec?.Labels?.GetValueOrDefault(AttachmentOwnershipLabel) == "owned";
    }

    public async Task<bool> MarkRoutePublishedAsync(
        string swarm, string name, bool? attachmentOwned, CancellationToken cancellation)
    {
        var application = await store.FindAsync(swarm, name, cancellation);
        if (application is null)
            return false;

        var spec = JsonSerializer.Deserialize(application.PinnedSpec, Json.DockerServiceSpec) ?? new();
        var labels = new Dictionary<string, string>(spec.Labels ?? [], StringComparer.Ordinal);
        var wasPublished = labels.GetValueOrDefault(RoutePublishedLabel) == "true";
        labels[RoutePublishedLabel] = "true";
        if (attachmentOwned.HasValue && !labels.ContainsKey(AttachmentOwnershipLabel))
            labels[AttachmentOwnershipLabel] = attachmentOwned.Value ? "owned" : "existing";

        application.PinnedSpec = JsonSerializer.Serialize(spec with { Labels = labels }, Json.DockerServiceSpec);
        await store.SaveAsync(cancellation);
        return wasPublished;
    }

    public async Task<bool> ClearRoutePublishedAsync(string swarm, string name, CancellationToken cancellation)
    {
        var application = await store.FindAsync(swarm, name, cancellation);
        if (application is null)
            return true;

        var spec = JsonSerializer.Deserialize(application.PinnedSpec, Json.DockerServiceSpec) ?? new();
        var labels = new Dictionary<string, string>(spec.Labels ?? [], StringComparer.Ordinal);
        var attachmentOwned = labels.GetValueOrDefault(AttachmentOwnershipLabel) != "existing";
        labels.Remove(RoutePublishedLabel);
        labels.Remove(AttachmentOwnershipLabel);
        application.PinnedSpec = JsonSerializer.Serialize(spec with { Labels = labels }, Json.DockerServiceSpec);
        await store.SaveAsync(cancellation);
        return attachmentOwned;
    }

    public static string SerializeServiceSpec(DockerServiceSpec spec) =>
        JsonSerializer.Serialize(spec, Json.DockerServiceSpec);

    private async Task ClearPreservedPreviousSpecIfSetAsync(SwarmApplication? application)
    {
        if (application?.PreservedPreviousSpec is null)
            return;
        application.PreservedPreviousSpec = null;
        await store.SaveAsync(CancellationToken.None);
    }

    private async Task<bool> HasOwnedIngressAsync(string swarm, CancellationToken cancellation)
    {
        var ingress = await docker.InspectIfPresentAsync(SwarmIngress.IngressName, cancellation);
        return ingress?.Spec.Labels?.GetValueOrDefault(SwarmIngress.IngressOwnership) == swarm;
    }

    private static void RequireOwnership(SwarmApplication application, DockerServiceListItem service)
    {
        if (!IsOwned(application, service))
            throw new ApplicationProblem(409, "The Docker service does not match UnHost's application record. Check the service ownership and name.");
    }

    private static bool IsOwned(SwarmApplication application, DockerServiceListItem service) =>
        (application.ServiceId is null || application.ServiceId == service.Id) &&
        service.Spec.Name == application.Name && service.Spec.Labels is { } labels &&
        labels.GetValueOrDefault(ApplicationLabel) == application.Name &&
        labels.GetValueOrDefault(SwarmLabel) == application.SwarmId &&
        labels.GetValueOrDefault(IntentLabel) == application.IntentId &&
        labels.GetValueOrDefault(KindLabel) is "web" or "worker";

    private static Dictionary<string, string> StampLabels(
        Dictionary<string, string>? labels, string name, string kind, string swarm, string intent) =>
        new Dictionary<string, string>(labels ?? [], StringComparer.Ordinal)
        {
            [ApplicationLabel] = name,
            [KindLabel] = kind,
            [SwarmLabel] = swarm,
            [IntentLabel] = intent
        };

    private static void ObserveFaultedTask(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }

        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static DockerServiceMode ReplicatedMode(DockerServiceMode? mode)
    {
        if (mode is { } && (mode.Global is not null || mode.ReplicatedJob is not null || mode.GlobalJob is not null))
            throw new ApplicationProblem(400, "UnHost applications use replicated Swarm services.");

        return new() { Replicated = new() { Replicas = mode?.Replicated?.Replicas ?? 1 } };
    }

    [GeneratedRegex(@"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z")]
    private static partial Regex ApplicationName();
}

public sealed class ApplicationMutationGate : IDisposable
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _swarms = new(StringComparer.Ordinal);
    private long _applicationsDirtyEpoch = 1;
    private long _applicationsCleanEpoch;
    private long _deploymentsDirtyEpoch = 1;
    private long _deploymentsCleanEpoch;

    public SemaphoreSlim CredentialGate { get; } = new(1, 1);
    public SemaphoreSlim SetupRestoreGate { get; } = new(1, 1);
    public SemaphoreSlim AgentPkiGate { get; } = new(1, 1);
    public SemaphoreSlim ForSwarm(string swarmId) => _swarms.GetOrAdd(swarmId, static _ => new SemaphoreSlim(1, 1));
    public ConcurrentDictionary<(string SwarmId, string Name), Task> InFlightCreates { get; } = new();
    public ConcurrentDictionary<(string SwarmId, string ServiceId, string Key), DateTimeOffset?> RestartBaselines { get; } = new();
    public ConcurrentDictionary<(string SwarmId, string ServiceId), DateTimeOffset> UpdateBaselines { get; } = new();

    public void MarkApplicationsDirty() => Interlocked.Increment(ref _applicationsDirtyEpoch);
    public long CaptureApplicationsEpoch() => Volatile.Read(ref _applicationsDirtyEpoch);
    public bool HasDirtyApplications => Volatile.Read(ref _applicationsDirtyEpoch) != Volatile.Read(ref _applicationsCleanEpoch);
    public void MarkApplicationsClean(long capturedEpoch) => Interlocked.Exchange(ref _applicationsCleanEpoch, capturedEpoch);

    public void MarkDeploymentsDirty() => Interlocked.Increment(ref _deploymentsDirtyEpoch);
    public long CaptureDeploymentsEpoch() => Volatile.Read(ref _deploymentsDirtyEpoch);
    public bool HasDirtyDeployments => Volatile.Read(ref _deploymentsDirtyEpoch) != Volatile.Read(ref _deploymentsCleanEpoch);
    public void MarkDeploymentsClean(long capturedEpoch) => Interlocked.Exchange(ref _deploymentsCleanEpoch, capturedEpoch);

    public void Dispose()
    {
        CredentialGate.Dispose();
        SetupRestoreGate.Dispose();
        AgentPkiGate.Dispose();
        foreach (var semaphore in _swarms.Values)
            semaphore.Dispose();
    }
}


// Stored specs and request hashes use default JSON options, including null properties.
[JsonSerializable(typeof(DockerServiceSpec))]
[JsonSerializable(typeof(DockerServiceTaskTemplate))]
internal partial class ApplicationJsonContext : JsonSerializerContext;
