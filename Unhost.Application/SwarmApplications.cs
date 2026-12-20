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
    CaddyService caddy, bool isRemote = false)
{
    private const string ApplicationLabel = "unhost.application";
    private const string KindLabel = "unhost.kind";
    private const string SwarmLabel = "unhost.swarm";
    private const string IntentLabel = "unhost.intent";
    private const string RoutePublishedLabel = "unhost.ingress.published";
    private const string AttachmentOwnershipLabel = "unhost.ingress.attachment";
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
        var requestHash = Convert.ToHexString(SHA256.HashData(serializedSpec));

        var swarmGate = gate.ForSwarm(swarm);
        await swarmGate.WaitAsync(cancellation);
        try
        {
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

                return await DeployAsync(application, registryAuth, cancellation);
            }

            if (await docker.InspectByExactNameAsync(name, cancellation) is not null)
                throw new ApplicationProblem(409, "A Docker service already uses this application name. Choose another name.");

            var intentId = Guid.NewGuid().ToString("N");
            spec.Labels![IntentLabel] = intentId;
            spec = await docker.PinImageAsync(spec, registryAuth, cancellation);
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
                PinnedSpec = pinnedSpec
            };
            store.Add(application);
            await store.SaveAsync(cancellation);
            return await DeployAsync(application, registryAuth, cancellation);
        }
        finally
        {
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
                    owned = candidate;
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
            spec?.Labels?.GetValueOrDefault(KindLabel));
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
        return new(service.Id, service.Spec.Name!, image, service.Version?.Index,
            separator < 0 ? null : image![(separator + 1)..], desired, running, status, service.UpdateStatus?.Message,
            errors, managed, managed ? service.Spec.Labels?.GetValueOrDefault(KindLabel) : null);
    }

    public async Task<UpdateServiceResponse> UpdateAsync(string swarm, string id, ulong version, DockerServiceSpec spec,
        string? registryAuthFrom, string? rollback, string? registryAuth, CancellationToken cancellation)
    {
        var swarmGate = gate.ForSwarm(swarm);
        await swarmGate.WaitAsync(cancellation);
        try
        {
            await CheckClusterAsync(swarm, cancellation);
            var service = await GetManagedAsync(swarm, id, cancellation);
            if (version != service.Version?.Index)
                throw new ApplicationProblem(409, "The application changed. Refresh it before updating.");

            var current = service.Spec;
            if (spec.Name is not null && spec.Name != current.Name)
                throw new ApplicationProblem(400, "An application name cannot be changed.");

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
            spec = await docker.PinImageAsync(spec, registryAuth, cancellation);
            await CheckClusterAsync(swarm, cancellation);
            var result = await docker.UpdateServiceAsync(id, version, spec, registryAuthFrom, rollback, registryAuth, cancellation);
            if (rollback == "previous")
            {
                // SwarmKit's rollback=previous restores PreviousSpec, which may disagree with current publication state.
                // SwarmKit also bumps the service version asynchronously to record rollback status, so retry on sequence conflicts.
                for (var attempt = 1; ; attempt++)
                {
                    var rolledBack = await docker.InspectIfPresentAsync(service.Id, cancellation);
                    if (rolledBack?.Version is null)
                        break;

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
            swarmGate.Release();
        }
    }

    public async Task ChangeAsync(string swarm, string id, ulong? replicas, string? restartKey, CancellationToken cancellation)
    {
        var swarmGate = gate.ForSwarm(swarm);
        await swarmGate.WaitAsync(cancellation);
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

            await docker.UpdateServiceAsync(id, service.Version!.Index, spec, "spec", cancellationToken: cancellation);
            if (completedBaseline is { } applied)
                gate.RestartBaselines.TryRemove(applied, out _);
        }
        finally
        {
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
                    else
                        await DeployAsync(application, null, cancellation);
                }
                catch (Exception error) when (error is HttpRequestException or ApplicationProblem or JsonException)
                {
                    logger.LogWarning(error, "Could not reconcile application {ApplicationName}", application.Name);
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
    public SemaphoreSlim ForSwarm(string swarmId) => _swarms.GetOrAdd(swarmId, static _ => new SemaphoreSlim(1, 1));
    public ConcurrentDictionary<(string SwarmId, string Name), Task> InFlightCreates { get; } = new();
    public ConcurrentDictionary<(string SwarmId, string ServiceId, string Key), DateTimeOffset?> RestartBaselines { get; } = new();
    public void Dispose()
    {
        foreach (var semaphore in _swarms.Values)
            semaphore.Dispose();
    }
}


// Stored specs and request hashes use default JSON options, including null properties.
[JsonSerializable(typeof(DockerServiceSpec))]
internal partial class ApplicationJsonContext : JsonSerializerContext;
