using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Unhost.Application.Models.Database;
using Unhost.Application.Models.DTO.Response;
using Unhost.Docker;
using Unhost.Docker.Models;

namespace Unhost.Application;

public sealed partial class SwarmApplications
{
    private const string StackNamespaceLabel = "com.docker.stack.namespace";
    private const int MaxInactiveTasksReturned = 25;

    private static (string ServiceMode, bool CanScale, bool CanRestart) ClassifyServiceMode(DockerServiceMode? mode)
    {
        if (mode?.Replicated is not null)
            return ("replicated", true, true);
        if (mode?.Global is not null)
            return ("global", false, true);
        if (mode?.ReplicatedJob is not null)
            return ("replicated-job", false, false);
        if (mode?.GlobalJob is not null)
            return ("global-job", false, false);
        return ("unknown", false, false);
    }

    private static bool IsJobMode(string serviceMode) =>
        serviceMode is "replicated-job" or "global-job";

    private static bool IsActiveTask(DockerSwarmTask task) =>
        task.Status?.State is "new" or "allocated" or "pending" or "assigned" or "accepted" or "preparing" or "ready" or "starting" or "running"
        || string.Equals(task.DesiredState, "running", StringComparison.Ordinal);

    private static ServiceTaskResponse[] DescribeTasks(DockerSwarmTask[] tasks, DockerNodeResponse[]? nodes)
    {
        if (tasks.Length == 0)
            return [];

        Dictionary<string, string>? hostnames = null;
        if (nodes is { Length: > 0 })
        {
            hostnames = new Dictionary<string, string>(nodes.Length, StringComparer.Ordinal);
            foreach (var node in nodes)
            {
                if (!string.IsNullOrWhiteSpace(node.Id) && !string.IsNullOrWhiteSpace(node.Description?.Hostname))
                    hostnames[node.Id] = node.Description.Hostname;
            }
        }

        var active = tasks
            .Where(IsActiveTask)
            .OrderBy(task => task.Slot)
            .ThenByDescending(task => task.CreatedAt ?? task.UpdatedAt)
            .ThenBy(task => task.Id, StringComparer.Ordinal);

        var inactive = tasks
            .Where(task => !IsActiveTask(task))
            .OrderByDescending(task => task.UpdatedAt ?? task.Status?.Timestamp ?? task.CreatedAt)
            .ThenBy(task => task.Slot)
            .ThenBy(task => task.Id, StringComparer.Ordinal)
            .Take(MaxInactiveTasksReturned);

        return active.Concat(inactive)
            .Select(task =>
            {
                string? hostname = null;
                if (!string.IsNullOrWhiteSpace(task.NodeId) && hostnames is not null)
                    hostnames.TryGetValue(task.NodeId, out hostname);

                return new ServiceTaskResponse(
                    task.Id,
                    task.Slot > 0 ? task.Slot : null,
                    string.IsNullOrWhiteSpace(task.NodeId) ? null : task.NodeId,
                    hostname,
                    task.DesiredState,
                    task.Status?.State,
                    string.IsNullOrWhiteSpace(task.Status?.Message) ? null : task.Status.Message,
                    string.IsNullOrWhiteSpace(task.Status?.Err) ? null : task.Status.Err,
                    task.Spec?.ContainerSpec?.Image,
                    task.CreatedAt,
                    task.UpdatedAt ?? task.Status?.Timestamp);
            })
            .ToArray();
    }

    private async Task<DockerNodeResponse[]?> TryLoadNodesForTasksAsync(
        DockerNodeResponse[]? existingNodes, DockerSwarmTask[] tasks, CancellationToken cancellation)
    {
        if (existingNodes is not null || !tasks.Any(task => !string.IsNullOrWhiteSpace(task.NodeId)))
            return existingNodes;

        try
        {
            return await docker.ListNodesAsync(cancellation);
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested &&
            error is HttpRequestException or JsonException or TimeoutException or OperationCanceledException)
        {
            return null;
        }
    }

    private async Task ChangeExternalAsync(
        string swarm,
        DockerServiceInspection inspection,
        ulong? replicas,
        string? restartKey,
        ulong? expectedVersion,
        CancellationToken cancellation)
    {
        var service = inspection.Service;
        var rawSpec = inspection.RawSpec;
        var (serviceMode, canScale, canRestart) = ClassifyServiceMode(service.Spec.Mode);

        if (replicas is { } count)
        {
            if (expectedVersion is null)
                throw new ApplicationProblem(400, "Provide the current service version when scaling an external Swarm service.");

            if (!canScale)
                throw new ApplicationProblem(409, ScaleUnsupportedMessage(serviceMode));

            if (service.Version!.Index != expectedVersion.Value)
                throw new ApplicationProblem(409, "This external service changed in Docker since you last inspected it. Refresh before scaling.");

            var currentReplicas = service.Spec.Mode?.Replicated?.Replicas ?? 1;
            if (currentReplicas == count)
                return;

            PatchRawReplicas(rawSpec, count);
            await CheckClusterAsync(swarm, cancellation);
            cancellation.ThrowIfCancellationRequested();

            try
            {
                await docker.UpdateServiceRawSpecAsync(
                    service.Id, service.Version.Index, rawSpec, registryAuthFrom: "spec", cancellationToken: CancellationToken.None);
            }
            catch (HttpRequestException error) when (DockerService.IsUpdateOutOfSequence(error))
            {
                throw new ApplicationProblem(409, "This external service was modified concurrently in Docker. Refresh before retrying.");
            }

            return;
        }

        if (expectedVersion is null)
            throw new ApplicationProblem(400, "Provide the current service version when restarting an external Swarm service.");

        if (!canRestart)
            throw new ApplicationProblem(409, RestartUnsupportedMessage(serviceMode));

        var taskTemplate = service.Spec.TaskTemplate
            ?? throw new JsonException("Docker returned a service without a task template.");
        var currentForceUpdate = taskTemplate.ForceUpdate.GetValueOrDefault();
        var restart = await store.FindRestartAsync(swarm, service.Id, restartKey!, cancellation);
        var isRetry = restart is not null;
        var baselineKey = (swarm, service.Id, restartKey!);

        if (isRetry && currentForceUpdate >= restart!.ForceUpdate)
        {
            gate.RestartBaselines.TryRemove(baselineKey, out _);
            return;
        }

        if (isRetry && service.UpdateStatus?.State?.StartsWith("rollback", StringComparison.Ordinal) == true &&
            (!gate.RestartBaselines.TryGetValue(baselineKey, out var baseline) ||
             service.UpdateStatus.StartedAt != baseline))
        {
            gate.RestartBaselines.TryRemove(baselineKey, out _);
            throw new ApplicationProblem(422, "A previous restart rolled back. Refresh the service and start a new restart.");
        }

        if (service.Version!.Index != expectedVersion.Value)
            throw new ApplicationProblem(409, "This external service changed in Docker since you last inspected it. Refresh before restarting.");

        if (!isRetry)
        {
            var highest = Math.Max(currentForceUpdate, await store.MaxRestartForceUpdateAsync(swarm, service.Id, cancellation));
            restart = new SwarmRestart
            {
                SwarmId = swarm,
                ServiceId = service.Id,
                RequestKey = restartKey!,
                ForceUpdate = checked(highest + 1)
            };
            store.Add(restart);
            await store.SaveAsync(cancellation);
            gate.RestartBaselines[baselineKey] = service.UpdateStatus?.StartedAt;
        }

        PatchRawForceUpdate(rawSpec, restart!.ForceUpdate);
        await CheckClusterAsync(swarm, cancellation);
        cancellation.ThrowIfCancellationRequested();

        try
        {
            await docker.UpdateServiceRawSpecAsync(
                service.Id, service.Version.Index, rawSpec, registryAuthFrom: "spec", cancellationToken: CancellationToken.None);
        }
        catch (HttpRequestException error) when (DockerService.IsUpdateOutOfSequence(error))
        {
            await CleanupRejectedRestartAsync(isRetry, restart, baselineKey);
            throw new ApplicationProblem(409, "This external service was modified concurrently in Docker. Refresh before retrying.");
        }
        catch (HttpRequestException error) when (error.StatusCode is { } status && (int)status is >= 400 and < 500)
        {
            await CleanupRejectedRestartAsync(isRetry, restart, baselineKey);
            throw;
        }

        gate.RestartBaselines.TryRemove(baselineKey, out _);
    }

    private async Task CleanupRejectedRestartAsync(
        bool isRetry, SwarmRestart? restart, (string SwarmId, string ServiceId, string Key) baselineKey)
    {
        if (isRetry || restart is null)
            return;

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

    private static string ScaleUnsupportedMessage(string serviceMode) => serviceMode switch
    {
        "global" => "Global services run one task per eligible node and cannot be scaled by replica count.",
        "replicated-job" or "global-job" => "Job services do not support replica scaling.",
        _ => "This service mode does not support replica scaling."
    };

    private static string RestartUnsupportedMessage(string serviceMode) => serviceMode switch
    {
        "replicated-job" or "global-job" => "Job services do not support rolling restarts.",
        _ => "This service mode does not support rolling restarts."
    };

    private static void PatchRawReplicas(JsonObject rawSpec, ulong replicas)
    {
        var modeObject = FindChildObject(rawSpec, "Mode")
            ?? throw new JsonException("Docker returned a replicated service without a Mode object.");
        var replicatedObject = FindChildObject(modeObject, "Replicated")
            ?? throw new JsonException("Docker returned a replicated service without a Mode.Replicated object.");
        var key = FindPropertyKey(replicatedObject, "Replicas") ?? "Replicas";
        replicatedObject[key] = JsonValue.Create(replicas);
    }

    private static void PatchRawForceUpdate(JsonObject rawSpec, ulong forceUpdate)
    {
        var taskTemplateObject = FindChildObject(rawSpec, "TaskTemplate")
            ?? throw new JsonException("Docker returned a service without a TaskTemplate object.");
        var key = FindPropertyKey(taskTemplateObject, "ForceUpdate") ?? "ForceUpdate";
        taskTemplateObject[key] = JsonValue.Create(forceUpdate);
    }

    private static JsonObject? FindChildObject(JsonObject parent, string canonicalName)
    {
        foreach (var property in parent)
        {
            if (string.Equals(property.Key, canonicalName, StringComparison.OrdinalIgnoreCase))
                return property.Value as JsonObject;
        }
        return null;
    }

    private static string? FindPropertyKey(JsonObject parent, string canonicalName)
    {
        foreach (var property in parent)
        {
            if (string.Equals(property.Key, canonicalName, StringComparison.OrdinalIgnoreCase))
                return property.Key;
        }
        return null;
    }
}
