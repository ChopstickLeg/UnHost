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
    CaddyService caddy, bool isRemote = false, RegistryCredentials? registries = null)
{
    private const string ApplicationLabel = "unhost.application";
    private const string KindLabel = "unhost.kind";
    private const string SwarmLabel = "unhost.swarm";
    private const string IntentLabel = "unhost.intent";
    private const string RoutePublishedLabel = "unhost.ingress.published";
    private const string AttachmentOwnershipLabel = "unhost.ingress.attachment";
    private const string RegistryCredentialLabel = "unhost.registry.credential";
    private static readonly ApplicationJsonContext Json = ApplicationJsonContext.Default;

    public async Task<string> CheckClusterAsync(string? selected, CancellationToken cancellation)
    {
        if ((await docker.GetInfoAsync(cancellation)).Swarm is not { LocalNodeState: "active", ControlAvailable: true })
            throw new ApplicationProblem(409, "Connect UnHost to an active Swarm manager.");

        var swarm = await docker.GetSwarmAsync(cancellation);
        if (selected != swarm.Id)
            throw new ApplicationProblem(409, "The selected Swarm does not match the connected cluster. Refresh the cluster selection.");

        if (!await clusters.ContainsAsync(swarm.Id, cancellation, isRemote))
            throw new ApplicationProblem(409, "Import this Swarm before managing its applications.");

        return swarm.Id;
    }

    public async Task<CreateServiceResponse> CreateAsync(
        string swarm, CreateServiceRequest request, string? registryAuth, CancellationToken cancellation)
    {
        if (request.Name is not { } name || !ApplicationName().IsMatch(name))
            throw new ApplicationProblem(400, "Enter an application name of up to 63 lowercase letters, digits or hyphens. Start and end with a letter or digit.");

        var kind = request.Kind ?? "web";
        if (kind is not ("web" or "worker"))
            throw new ApplicationProblem(400, "Choose application kind 'web' or 'worker'.");

        var image = request.TaskTemplate?.ContainerSpec?.Image ?? request.Image;
        if (request.TaskTemplate?.ContainerSpec?.Image is null && !string.IsNullOrWhiteSpace(request.RegistryUrl))
            image = $"{request.RegistryUrl.TrimEnd('/')}/{image}";

        var task = request.TaskTemplate ?? new();
        var spec = ((DockerServiceSpec)request) with
        {
            Labels = StampLabels(request.Labels, name, kind, swarm, ""),
            Mode = ReplicatedMode(request.Mode),
            TaskTemplate = task with { ContainerSpec = (task.ContainerSpec ?? new()) with { Image = image } }
        };
        RejectUnsupportedMounts(spec);
        var serializedSpec = JsonSerializer.SerializeToUtf8Bytes(spec, Json.DockerServiceSpec);
        if (serializedSpec.Length > 15 * 1024 * 1024)
            throw new ApplicationProblem(413, "Application specification exceeds the 15 MiB limit.");
        var requestHash = string.IsNullOrWhiteSpace(request.RegistryCredentialId)
            ? Convert.ToHexString(SHA256.HashData(serializedSpec))
            : Convert.ToHexString(SHA256.HashData([.. serializedSpec, .. System.Text.Encoding.UTF8.GetBytes($"\0{request.RegistryCredentialId.Trim()}")]));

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

                return await DeployAsync(application, resolvedAuth.EncodedHeader, cancellation);
            }

            if (await docker.InspectByExactNameAsync(name, cancellation) is not null)
                throw new ApplicationProblem(409, "A Docker service already uses this application name. Choose another name.");

            var intentId = Guid.NewGuid().ToString("N");
            spec.Labels![IntentLabel] = intentId;
            if (!string.IsNullOrWhiteSpace(resolvedAuth.CredentialId))
                spec.Labels[RegistryCredentialLabel] = resolvedAuth.CredentialId;
            else
                spec.Labels.Remove(RegistryCredentialLabel);
            spec = await docker.PinImageAsync(
                spec,
                resolvedAuth.EncodedHeader,
                cancellation,
                resolvedAuth.CredentialName,
                verifyDigest: !string.IsNullOrWhiteSpace(resolvedAuth.CredentialId));
            await CheckClusterAsync(swarm, cancellation);
            if (DockerService.MeasureServiceSpecBytes(spec) > 15 * 1024 * 1024)
                throw new ApplicationProblem(413, "Application specification exceeds the 15 MiB limit.");
            var pinnedSpec = JsonSerializer.Serialize(spec, Json.DockerServiceSpec);
            if (System.Text.Encoding.UTF8.GetByteCount(pinnedSpec) > 15 * 1024 * 1024)
                throw new ApplicationProblem(413, "Application specification exceeds the 15 MiB limit.");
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
            await store.SaveAsync(cancellation);
            return await DeployAsync(application, resolvedAuth.EncodedHeader, cancellation);
        }
        finally
        {
            if (credentialGateHeld)
                gate.CredentialGate.Release();
            swarmGate.Release();
        }
    }

    private async Task<CreateServiceResponse> DeployAsync(
        SwarmApplication application, string? registryAuth, CancellationToken cancellation)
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
        if (service is null)
        {
            await CheckClusterAsync(application.SwarmId, cancellation);
            var spec = JsonSerializer.Deserialize(application.PinnedSpec, Json.DockerServiceSpec)!;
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
                // Docker rejected the specification. Let the operator submit a corrected one.
                store.Remove(application);
                await store.SaveAsync(cancellation);
                throw;
            }
        }
        else
        {
            RequireOwnership(application, service);
            result = new(service.Id, null);
        }

        await CheckClusterAsync(application.SwarmId, cancellation);
        application.ServiceId = result.Id;
        await store.SaveAsync(cancellation);
        return new(result.Id, result.Warnings);
    }

    private async Task<DockerServiceCreateResponse> CreateAndVerifyInSwarmAsync(
        string swarmId, DockerServiceSpec spec, string? registryAuth)
    {
        var created = await docker.CreateServiceAsync(spec, CancellationToken.None, registryAuth);
        try
        {
            var info = await docker.GetInfoAsync(CancellationToken.None);
            if (info.Swarm is not { LocalNodeState: "active", ControlAvailable: true } ||
                (await docker.GetSwarmAsync(CancellationToken.None)).Id != swarmId)
            {
                throw new ApplicationProblem(409, "The selected Swarm does not match the connected cluster. Refresh the cluster selection.");
            }
        }
        catch (ApplicationProblem)
        {
            try { await docker.RemoveServiceAsync(created.Id, CancellationToken.None); }
            catch { /* Best-effort cleanup of service created in switched Swarm. */ }
            throw;
        }

        return created;
    }

    public async Task<ServiceListItemResponse> InspectAsync(
        string swarm, string id, CancellationToken cancellation)
    {
        if (await store.FindByIntentIdAsync(swarm, id, cancellation) is { } byIntent)
        {
            if (byIntent.ServiceId is { } serviceId && await docker.InspectIfPresentAsync(serviceId, cancellation) is { } live && IsOwned(byIntent, live))
                return await DescribeAsync(swarm, live, cancellation);

            var existing = await docker.InspectByExactNameAsync(byIntent.Name, cancellation);
            if (existing is not null && IsOwned(byIntent, existing))
                return await DescribeAsync(swarm, existing, cancellation);

            return DescribeRecord(byIntent, nameConflict: existing is not null);
        }

        if (await docker.InspectIfPresentAsync(id, cancellation) is { } service)
            return await DescribeAsync(swarm, service, cancellation);

        var application = await store.FindByServiceIdAsync(swarm, id, cancellation)
            ?? await store.FindAsync(swarm, id, cancellation);
        if (application is not null)
            return DescribeRecord(application, nameConflict: false);

        throw new ApplicationProblem(404, "The application was not found in this Swarm cluster.");
    }

    public async Task<ServiceListItemResponse> DescribeAsync(
        string swarm, DockerServiceListItem service, CancellationToken cancellation)
    {
        var tasks = (await docker.ListTasksAsync(service.Id, cancellation))
            .Where(task => task.ServiceId == service.Id).ToArray();
        var application = await store.FindAsync(swarm, service.Spec.Name!, cancellation);
        application = await ReconcileLiveCredentialReadPathAsync(swarm, application, service, cancellation);
        return Describe(service, tasks, application);
    }

    public async Task<ServiceListItemResponse[]> ListAsync(string swarm, CancellationToken cancellation)
    {
        var services = await docker.ListServicesAsync(cancellation);
        var applications = (await store.ListAsync(swarm, cancellation)).ToDictionary(application => application.Name);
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
                results.Add(Describe(service, tasks[service.Id].ToArray(), owned));
            }
        }

        foreach (var orphaned in applications.Values.OrderBy(application => application.Name, StringComparer.Ordinal))
        {
            results.Add(DescribeRecord(orphaned, liveNames.Contains(orphaned.Name)));
        }

        return results.ToArray();
    }

    private static ServiceListItemResponse DescribeRecord(SwarmApplication application, bool nameConflict)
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
        return new(application.IntentId, application.Name, image, null,
            separator < 0 ? null : image![(separator + 1)..], desired, 0, status, message, [], true,
            spec?.Labels?.GetValueOrDefault(KindLabel), application.RegistryCredentialId);
    }

    private static ServiceListItemResponse Describe(
        DockerServiceListItem service, DockerSwarmTask[] tasks, SwarmApplication? application)
    {
        var image = service.Spec.TaskTemplate?.ContainerSpec?.Image;
        var separator = image?.IndexOf('@') ?? -1;
        var desired = service.ServiceStatus?.DesiredTasks ?? service.Spec.Mode?.Replicated?.Replicas ??
            (ulong)tasks.Count(task => task.DesiredState == "running");
        var running = service.ServiceStatus?.RunningTasks ??
            (ulong)tasks.Count(task => task.Status?.State == "running");
        var template = service.Spec.TaskTemplate;
        var updateState = service.UpdateStatus?.State;
        var rolledBack = updateState?.StartsWith("rollback", StringComparison.Ordinal) == true;
        var currentTemplateTasks = tasks
            .Where(task => rolledBack || task.Spec is null || template is null ||
                (task.Spec.ForceUpdate.GetValueOrDefault() == template.ForceUpdate.GetValueOrDefault() &&
                 task.Spec.ContainerSpec?.Image == template.ContainerSpec?.Image))
            .Where(task => service.UpdateStatus?.StartedAt is not { } started || task.CreatedAt is not { } created ||
                created >= started)
            .ToArray();

        // Keep the latest failure per unavailable slot even when SwarmKit spawns a preparing replacement,
        // and retain rollback-causing task errors after SwarmKit restores the previous spec.
        var slotErrors = new List<DockerSwarmTask>();
        foreach (var slot in currentTemplateTasks.GroupBy(task => (task.Slot, UnslottedId: task.Slot == 0 ? task.Id : null)))
        {
            var ordered = slot.OrderByDescending(task => task.CreatedAt ?? task.UpdatedAt)
                .ThenByDescending(task => task.DesiredState == "running")
                .ToArray();
            var latest = ordered[0];
            if (latest.Status?.State == "running" && !rolledBack)
                continue;

            var failure = ordered.FirstOrDefault(task =>
                (!string.IsNullOrWhiteSpace(task.Status?.Err) || task.Status?.State is "rejected" or "failed") &&
                (rolledBack || task.DesiredState == "running" ||
                    ((running < desired || updateState is "updating" or "paused") &&
                     (service.Spec.Mode?.Replicated?.Replicas is not { } replicas || task.Slot <= replicas))));
            if (failure is not null)
                slotErrors.Add(failure);
        }

        var errors = slotErrors
            .OrderByDescending(task => task.UpdatedAt ?? task.CreatedAt)
            .Select(task => new ServiceTaskError(task.Id, task.Status?.State, task.Status?.Message, task.Status?.Err))
            .ToArray();
        var status = updateState is not null && (updateState != "completed" || running == desired)
            ? updateState
            : (errors.Length > 0 && running < desired ? "degraded" :
                running == desired ? "ready" : "deploying");
        var managed = application is not null && IsOwned(application, service);
        var effectiveCredentialId = managed ? application?.RegistryCredentialId : null;
        return new(service.Id, service.Spec.Name!, image, service.Version?.Index,
            separator < 0 ? null : image![(separator + 1)..], desired, running, status, service.UpdateStatus?.Message,
            errors, managed, managed ? service.Spec.Labels?.GetValueOrDefault(KindLabel) : null,
            effectiveCredentialId);
    }

    public async Task<UpdateServiceResponse> UpdateAsync(string swarm, string id, ulong version, DockerServiceSpec spec,
        string? registryAuthFrom, string? rollback, string? registryAuth, CancellationToken cancellation,
        string? registryCredentialId = null)
    {
        var swarmGate = gate.ForSwarm(swarm);
        await swarmGate.WaitAsync(cancellation);
        var credentialGateHeld = false;
        try
        {
            await CheckClusterAsync(swarm, cancellation);
            var service = await GetManagedAsync(swarm, id, cancellation);
            if (version != service.Version?.Index)
                throw new ApplicationProblem(409, "The application changed. Refresh it before updating.");

            var current = service.Spec;
            if (spec.Name is not null && spec.Name != current.Name)
                throw new ApplicationProblem(400, "An application name cannot be changed.");

            var incomingImage = spec.TaskTemplate?.ContainerSpec?.Image;
            var imageChanged = !string.IsNullOrWhiteSpace(incomingImage) &&
                !string.Equals(incomingImage, current.TaskTemplate?.ContainerSpec?.Image, StringComparison.Ordinal);

            spec = MergeSpec(current, spec);
            spec = spec with
            {
                Mode = ReplicatedMode(spec.Mode),
                Labels = StampLabels(spec.Labels, current.Name!, current.Labels![KindLabel], swarm, current.Labels[IntentLabel])
            };
            var ingress = IngressAttachment(service, ManagedRoute.RouteId(service.Id));
            if (ingress is not null)
                spec = AttachIngress(spec, ingress);
            RejectUnsupportedMounts(spec);

            var application = await store.FindAsync(swarm, current.Name!, cancellation);
            var targetImage = spec.TaskTemplate?.ContainerSpec?.Image;
            var isRollback = string.Equals(rollback, "previous", StringComparison.Ordinal);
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
                !string.IsNullOrWhiteSpace(application?.RegistryCredentialId) ||
                !string.IsNullOrWhiteSpace(application?.PreviousRegistryCredentialId) ||
                !string.IsNullOrWhiteSpace(application?.PendingRegistryCredentialId) ||
                application?.PendingUpdateVersion is not null;
            if (needsCredentialGate)
            {
                await gate.CredentialGate.WaitAsync(cancellation);
                credentialGateHeld = true;
            }

            // Reconcile any divergence between live Docker state and SQLite (e.g., automatic rollback
            // or an interrupted prior update) before deciding which credential to inherit.
            if (application is not null && HasCredentialLabelMismatch(swarm, application, service))
            {
                await SyncCredentialFromSpecLabelAsync(application, service, cancellation);
            }

            RegistryCredentials.ResolvedRegistryAuth resolvedAuth;
            if (registryCredentialId is not null)
            {
                resolvedAuth = explicitClear || registries is null
                    ? new RegistryCredentials.ResolvedRegistryAuth(registryAuth, null, null, null)
                    : await registries.ResolveAuthForImageAsync(registryCredentialId, registryAuth, targetImage, cancellation);
            }
            else if (!string.IsNullOrWhiteSpace(registryAuth))
            {
                resolvedAuth = new RegistryCredentials.ResolvedRegistryAuth(registryAuth, null, null, null);
            }
            else if (!isRollback && !string.IsNullOrWhiteSpace(application?.RegistryCredentialId) && registries is not null)
            {
                resolvedAuth = await registries.ResolveAuthForImageAsync(application.RegistryCredentialId, null, targetImage, cancellation);
            }
            else
            {
                resolvedAuth = default;
            }

            var headerToSend = resolvedAuth.EncodedHeader;
            var effectiveAuthFrom = registryAuthFrom;
            var effectiveRollback = rollback;
            var usesNativeRollback = isRollback && service.PreviousSpec is null;
            if (isRollback)
            {
                if (service.PreviousSpec is { } previousSpec)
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
                        resolvedAuth = default;
                        previousSpec = await docker.PinImageAsync(previousSpec, null, cancellation, null, verifyDigest: true);
                        headerToSend = DockerRegistryAuthConfig.EmptyHeader;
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

                    spec = previousSpec with
                    {
                        Name = current.Name,
                        Mode = ReplicatedMode(previousSpec.Mode),
                        Labels = restoredLabels
                    };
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
                    RejectUnsupportedMounts(spec);
                    effectiveRollback = null;
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(resolvedAuth.CredentialId))
                    spec.Labels![RegistryCredentialLabel] = resolvedAuth.CredentialId;
                else
                    spec.Labels!.Remove(RegistryCredentialLabel);

                var verifyDigest = imageChanged || explicitClear || !string.IsNullOrWhiteSpace(resolvedAuth.CredentialId);
                spec = await docker.PinImageAsync(spec, resolvedAuth.EncodedHeader, cancellation, resolvedAuth.CredentialName, verifyDigest);

                if (explicitClear && string.IsNullOrWhiteSpace(registryAuth))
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

            var updatingCredential = application is not null && !usesNativeRollback &&
                (isRollback || registryCredentialId is not null || !string.IsNullOrWhiteSpace(registryAuth));
            var oldCredentialId = application?.RegistryCredentialId;
            var priorPendingCredentialId = application?.PendingRegistryCredentialId;
            var priorPendingVersion = application?.PendingUpdateVersion;
            var priorPendingExpectsRollout = application?.PendingExpectsRollout ?? false;
            var priorPendingExpiresAt = application?.PendingExpiresAt;
            var nextCredentialId = isRollback
                ? resolvedAuth.CredentialId
                : (explicitClear ? null : resolvedAuth.CredentialId);
            var prePersistedPending = false;
            if (updatingCredential && !string.Equals(nextCredentialId, oldCredentialId, StringComparison.Ordinal))
            {
                // Persist transition intent separately from PreviousRegistryCredentialId so an in-flight
                // update never overwrites a prior rollout's rollback credential and survives restarts.
                application!.PendingRegistryCredentialId = nextCredentialId;
                application.PendingUpdateVersion = checked((long)version);
                application.PendingExpectsRollout = willRollout;
                application.PendingExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeMilliseconds();
                await store.SaveAsync(cancellation);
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

            DockerServiceUpdateResponse result;
            try
            {
                // Decouple the dispatched Swarm mutation from caller cancellation so an aborted HTTP
                // request does not leave an in-flight update racing with credential deletion.
                result = await docker.UpdateServiceAsync(id, version, spec, effectiveAuthFrom, effectiveRollback, headerToSend, CancellationToken.None);
            }
            catch (HttpRequestException error) when ((prePersistedPending || recordedBaseline) &&
                error.StatusCode is { } status && (int)status is >= 400 and < 500)
            {
                if (prePersistedPending)
                {
                    application!.PendingRegistryCredentialId = priorPendingCredentialId;
                    application.PendingUpdateVersion = priorPendingVersion;
                    application.PendingExpectsRollout = priorPendingExpectsRollout;
                    application.PendingExpiresAt = priorPendingExpiresAt;
                    await store.SaveAsync(CancellationToken.None);
                }

                if (recordedBaseline)
                {
                    if (hadPriorBaseline)
                        gate.UpdateBaselines[(swarm, service.Id)] = priorBaseline;
                    else
                        gate.UpdateBaselines.TryRemove((swarm, service.Id), out _);
                }

                throw;
            }

            if (updatingCredential)
            {
                var nextPrevious = willRollout && !string.Equals(oldCredentialId, nextCredentialId, StringComparison.Ordinal)
                    ? oldCredentialId
                    : null;
                if (!string.Equals(application!.RegistryCredentialId, nextCredentialId, StringComparison.Ordinal) ||
                    !string.Equals(application.PreviousRegistryCredentialId, nextPrevious, StringComparison.Ordinal) ||
                    application.PendingRegistryCredentialId is not null ||
                    application.PendingUpdateVersion is not null ||
                    application.PendingExpectsRollout ||
                    application.PendingExpiresAt is not null)
                {
                    application.RegistryCredentialId = nextCredentialId;
                    application.PreviousRegistryCredentialId = nextPrevious;
                    application.PendingRegistryCredentialId = null;
                    application.PendingUpdateVersion = null;
                    application.PendingExpectsRollout = false;
                    application.PendingExpiresAt = null;
                    await store.SaveAsync(CancellationToken.None);
                }

                if (nextPrevious is null || service.UpdateStatus?.StartedAt is null)
                    gate.UpdateBaselines.TryRemove((swarm, service.Id), out _);
            }
            if (usesNativeRollback)
            {
                // Native rollback=previous fallback when PreviousSpec was not present on inspect.
                for (var attempt = 1; ; attempt++)
                {
                    var rolledBack = await docker.InspectIfPresentAsync(service.Id, CancellationToken.None);
                    if (rolledBack?.Version is null)
                        break;

                    await SyncCredentialFromSpecLabelAsync(application, rolledBack, CancellationToken.None);

                    try
                    {
                        if (ingress is not null && IngressAttachment(rolledBack, ManagedRoute.RouteId(rolledBack.Id)) is null)
                        {
                            await docker.UpdateServiceAsync(rolledBack.Id, rolledBack.Version.Index,
                                AttachIngress(rolledBack.Spec, ingress), registryAuthFrom: "spec", cancellationToken: cancellation);
                        }
                        else if (ingress is null && IngressAttachment(rolledBack, ManagedRoute.RouteId(rolledBack.Id)) is { } restoredIngress &&
                            !await IsRoutePublishedAsync(swarm, service.Spec.Name!, cancellation))
                        {
                            var removeEmpty = await IsIngressAttachmentOwnedAsync(swarm, service.Spec.Name!, cancellation);
                            await docker.RemoveIngressAliasAsync(rolledBack.Id, restoredIngress.Target, removeEmpty, ManagedRoute.RouteId(rolledBack.Id), cancellation);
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
        }

        if (nextPrevious is null)
            gate.UpdateBaselines.TryRemove((application.SwarmId, service.Id), out _);
    }

    public async Task ChangeAsync(string swarm, string id, ulong? replicas, string? restartKey, CancellationToken cancellation)
    {
        var swarmGate = gate.ForSwarm(swarm);
        await swarmGate.WaitAsync(cancellation);
        var credentialGateHeld = false;
        try
        {
            await CheckClusterAsync(swarm, cancellation);
            var service = await GetManagedAsync(swarm, id, cancellation);
            var spec = service.Spec;
            (string SwarmId, string ServiceId, string Key)? completedBaseline = null;
            if (replicas is { } count)
            {
                if (count > 1)
                    RejectUnsupportedMounts(spec);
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
                if (restart is null)
                {
                    var highest = Math.Max(current, await store.MaxRestartForceUpdateAsync(swarm, id, cancellation));
                    restart = new() { SwarmId = swarm, ServiceId = id, RequestKey = restartKey!, ForceUpdate = checked(highest + 1) };
                    store.Add(restart);
                    await store.SaveAsync(cancellation);
                    gate.RestartBaselines[baselineKey] = service.UpdateStatus?.StartedAt;
                }
                if (current >= restart.ForceUpdate)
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

                completedBaseline = baselineKey;
                spec = spec with { TaskTemplate = task with { ForceUpdate = restart.ForceUpdate } };
            }

            var application = await store.FindAsync(swarm, service.Spec.Name!, cancellation);
            var isScalingDown = replicas is { } targetCount &&
                targetCount <= (service.Spec.Mode?.Replicated?.Replicas ?? 0);
            if (HasCredentialLabelMismatch(swarm, application, service) ||
                (!isScalingDown && !string.IsNullOrWhiteSpace(application?.RegistryCredentialId)))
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
            if (!isScalingDown && !string.IsNullOrWhiteSpace(application?.RegistryCredentialId) && registries is not null)
            {
                var resolved = await registries.ResolveAuthForImageAsync(
                    application.RegistryCredentialId,
                    null,
                    spec.TaskTemplate?.ContainerSpec?.Image,
                    cancellation);
                changeRegistryAuth = resolved.EncodedHeader;
                changeAuthFrom = null;
            }

            await docker.UpdateServiceAsync(id, service.Version!.Index, spec, changeAuthFrom, registryAuth: changeRegistryAuth, cancellationToken: cancellation);
            if (completedBaseline is { } applied)
                gate.RestartBaselines.TryRemove(applied, out _);
        }
        finally
        {
            if (credentialGateHeld)
                gate.CredentialGate.Release();
            swarmGate.Release();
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

                byIntent.Removing = true;
                await store.SaveAsync(cancellation);
                await FinishRemovalAsync(byIntent, cancellation);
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

            application.Removing = true;
            await store.SaveAsync(cancellation);
            await FinishRemovalAsync(application, cancellation);
        }
        finally
        {
            swarmGate.Release();
        }
    }

    private async Task FinishRemovalAsync(SwarmApplication application, CancellationToken cancellation)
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
    }

    public async Task ReconcileAsync(ILogger logger, CancellationToken cancellation, string? expectedSwarmId = null)
    {
        if (!await store.HasPendingAsync(cancellation))
            return;

        if ((await docker.GetInfoAsync(cancellation)).Swarm is not { LocalNodeState: "active", ControlAvailable: true })
            return;

        var swarm = await docker.GetSwarmAsync(cancellation);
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
                        await FinishRemovalAsync(application, cancellation);
                    else if (application.ServiceId is not null)
                    {
                        if (application.PreviousRegistryCredentialId is not null ||
                            application.PendingRegistryCredentialId is not null ||
                            application.PendingUpdateVersion is not null)
                        {
                            var live = await docker.InspectIfPresentAsync(application.ServiceId, cancellation);
                            if (live is not null && IsOwned(application, live) && HasCredentialLabelMismatch(swarm.Id, application, live))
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
                        }
                    }
                    else
                    {
                        string? auth = null;
                        if (!string.IsNullOrWhiteSpace(application.RegistryCredentialId) && registries is not null)
                        {
                            var pinnedSpec = JsonSerializer.Deserialize(application.PinnedSpec, Json.DockerServiceSpec);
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
        string swarm, string id, CancellationToken cancellation)
    {
        var service = await docker.InspectServiceAsync(id, cancellation);
        var application = await store.FindAsync(swarm, service.Spec.Name!, cancellation);
        if (id != service.Id || application is null)
            throw new ApplicationProblem(403, "Only UnHost applications can be changed. Use the application service ID.");

        RequireOwnership(application, service);
        if (application.Removing)
            throw new ApplicationProblem(409, "This application is being removed.");

        return service.Version is not null
            ? service
            : throw new JsonException("Docker returned a managed service without its version.");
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

    private static void RejectUnsupportedMounts(DockerServiceSpec spec)
    {
        if (spec.TaskTemplate?.ContainerSpec?.Mounts is not { Length: > 0 } mounts)
            return;

        if (mounts.Any(mount => (mount.Type is null or "volume") && mount.ReadOnly != true &&
            !string.IsNullOrWhiteSpace(mount.Source)))
        {
            throw new ApplicationProblem(400, "Writable local named volumes are not supported yet.");
        }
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
    public SemaphoreSlim CredentialGate { get; } = new(1, 1);
    public SemaphoreSlim ForSwarm(string swarmId) => _swarms.GetOrAdd(swarmId, static _ => new SemaphoreSlim(1, 1));
    public ConcurrentDictionary<(string SwarmId, string Name), Task> InFlightCreates { get; } = new();
    public ConcurrentDictionary<(string SwarmId, string ServiceId, string Key), DateTimeOffset?> RestartBaselines { get; } = new();
    public ConcurrentDictionary<(string SwarmId, string ServiceId), DateTimeOffset> UpdateBaselines { get; } = new();
    public void Dispose()
    {
        CredentialGate.Dispose();
        foreach (var semaphore in _swarms.Values)
            semaphore.Dispose();
    }
}


// Stored specs and request hashes use default JSON options, including null properties.
[JsonSerializable(typeof(DockerServiceSpec))]
[JsonSerializable(typeof(DockerServiceTaskTemplate))]
internal partial class ApplicationJsonContext : JsonSerializerContext;
