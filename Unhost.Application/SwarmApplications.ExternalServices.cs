using System.Text.Json;
using Unhost.Application.Models.DTO.Response;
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

    internal static ServiceTaskResponse[] DescribeTasks(DockerSwarmTask[] tasks, DockerNodeResponse[]? nodes)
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

        return DescribeTasks(tasks, hostnames);
    }

    internal static ServiceTaskResponse[] DescribeTasks(
        DockerSwarmTask[] tasks,
        IReadOnlyDictionary<string, string>? hostnames)
    {
        if (tasks.Length == 0)
            return [];

        var active = new List<DockerSwarmTask>(tasks.Length);
        List<DockerSwarmTask>? inactive = null;
        for (var i = 0; i < tasks.Length; i++)
        {
            var task = tasks[i];
            if (IsActiveTask(task))
                active.Add(task);
            else
                (inactive ??= []).Add(task);
        }

        if (active.Count > 1)
        {
            active.Sort(static (a, b) =>
            {
                var cmp = a.Slot.CompareTo(b.Slot);
                if (cmp != 0) return cmp;
                cmp = Nullable.Compare(b.CreatedAt ?? b.UpdatedAt, a.CreatedAt ?? a.UpdatedAt);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.Id, b.Id);
            });
        }

        var inactiveCount = 0;
        if (inactive is { Count: > 0 })
        {
            if (inactive.Count > 1)
            {
                inactive.Sort(static (a, b) =>
                {
                    var cmp = Nullable.Compare(
                        b.UpdatedAt ?? b.Status?.Timestamp ?? b.CreatedAt,
                        a.UpdatedAt ?? a.Status?.Timestamp ?? a.CreatedAt);
                    if (cmp != 0) return cmp;
                    cmp = a.Slot.CompareTo(b.Slot);
                    return cmp != 0 ? cmp : string.CompareOrdinal(a.Id, b.Id);
                });
            }
            inactiveCount = Math.Min(inactive.Count, MaxInactiveTasksReturned);
        }

        var result = new ServiceTaskResponse[active.Count + inactiveCount];
        var index = 0;
        for (var i = 0; i < active.Count; i++)
            result[index++] = MapTaskResponse(active[i], hostnames);
        if (inactive is not null)
        {
            for (var i = 0; i < inactiveCount; i++)
                result[index++] = MapTaskResponse(inactive[i], hostnames);
        }

        return result;
    }

    private static ServiceTaskResponse MapTaskResponse(
        DockerSwarmTask task,
        IReadOnlyDictionary<string, string>? hostnames)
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
    }

    private async Task<IReadOnlyDictionary<string, string>?> TryLoadNodeHostnamesForTasksAsync(
        string swarm,
        DockerNodeResponse[]? existingNodes,
        DockerSwarmTask[] tasks,
        CancellationToken cancellation)
    {
        var hasNodeId = false;
        for (var i = 0; i < tasks.Length; i++)
        {
            if (!string.IsNullOrWhiteSpace(tasks[i].NodeId))
            {
                hasNodeId = true;
                break;
            }
        }

        if (!hasNodeId)
            return null;

        if (existingNodes is not null)
            return docker.ReadCache.CacheNodeHostnames(swarm, existingNodes);

        if (docker.ReadCache.TryGetNodeHostnames(swarm, tasks, out var cachedHostnames))
            return cachedHostnames;

        try
        {
            var nodes = await docker.ReadCache.CoalesceAsync("nodes", docker.ListNodesAsync, cancellation);
            return docker.ReadCache.CacheNodeHostnames(swarm, nodes);
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested &&
            error is HttpRequestException or JsonException or TimeoutException or OperationCanceledException)
        {
            docker.ReadCache.InvalidateNodeHostnames();
            return null;
        }
    }
}
