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
}
