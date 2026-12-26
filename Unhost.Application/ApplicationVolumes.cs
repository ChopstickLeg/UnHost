using System.Text.RegularExpressions;
using Unhost.Application.Models.Database;
using Unhost.Application.Models.DTO.Request;
using Unhost.Application.Models.DTO.Response;
using Unhost.Docker;
using Unhost.Docker.Models;

namespace Unhost.Application;

public static partial class ApplicationVolumes
{
    public const int MaxVolumeCount = 16;
    public const int MaxVolumeNameLength = 128;
    public const int MaxMountPathLength = 512;

    public const string VolumeSwarmLabel = "unhost.swarm";
    public const string VolumeManagedLabel = "unhost.volume.managed";
    public const string IngressSwarmLabel = "unhost.ingress.swarm";
    public const string IngressAdminLabel = "unhost.ingress.admin";

    public const string SingleWriterReplicaMessage =
        "Writable local named volumes require at most 1 replica so only one writer accesses the volume at a time.";

    public readonly record struct ValidatedVolumeMount(string VolumeName, string MountPath, bool ReadOnly);

    public static string ValidateVolumeName(string? rawName)
    {
        var name = rawName?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(name) || name.Length > MaxVolumeNameLength ||
            !VolumeNamePattern().IsMatch(name) || name.Contains("..", StringComparison.Ordinal))
        {
            throw new ApplicationProblem(400,
                $"Enter a Docker volume name of up to {MaxVolumeNameLength} characters starting with a letter or digit, without '..', and containing only letters, digits, hyphens, underscores, or periods.");
        }

        if (IsReservedVolumeName(name))
        {
            throw new ApplicationProblem(400,
                $"Volume name '{name}' is reserved for UnHost platform storage. Choose a different volume name.");
        }

        return name;
    }

    public static bool IsReservedVolumeName(string name) =>
        name.StartsWith("unhost-caddy-", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("unhost-agent-", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "unhost-data", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith("_unhost-data", StringComparison.OrdinalIgnoreCase);

    public static bool IsReservedDockerVolume(DockerVolume volume) =>
        IsReservedVolumeName(volume.Name) ||
        volume.Labels?.ContainsKey(IngressSwarmLabel) == true ||
        volume.Labels?.ContainsKey(IngressAdminLabel) == true ||
        string.Equals(volume.Labels?.GetValueOrDefault("com.docker.compose.volume"), "unhost-data", StringComparison.OrdinalIgnoreCase) ||
        (string.Equals(volume.Labels?.GetValueOrDefault("com.docker.compose.project"), "unhost", StringComparison.OrdinalIgnoreCase) &&
         !string.Equals(volume.Labels?.GetValueOrDefault(VolumeManagedLabel), "true", StringComparison.OrdinalIgnoreCase));

    public static string ValidateMountPath(string? rawPath)
    {
        var path = rawPath?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(path) || path.Length > MaxMountPathLength)
            throw new ApplicationProblem(400, $"Enter an absolute container mount path of up to {MaxMountPathLength} characters (for example /data).");

        if (!path.StartsWith('/'))
            throw new ApplicationProblem(400, $"Mount path '{path}' must be an absolute path starting with '/'.");

        if (path.Contains('\0') || path.Any(char.IsControl))
            throw new ApplicationProblem(400, "Mount paths cannot contain control characters.");

        var rawSegments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Length == 0)
            throw new ApplicationProblem(400, "Cannot mount a volume directly at the container root '/'. Choose a subdirectory such as '/data'.");

        foreach (var segment in rawSegments)
        {
            if (segment is "." or "..")
                throw new ApplicationProblem(400, $"Mount path '{path}' cannot contain relative '.' or '..' segments.");
        }

        var normalized = "/" + string.Join('/', rawSegments);
        if (string.Equals(normalized, "/run/secrets", StringComparison.Ordinal) ||
            normalized.StartsWith("/run/secrets/", StringComparison.Ordinal))
        {
            throw new ApplicationProblem(400, "Mount path cannot overlap with '/run/secrets', which is reserved for Swarm secrets.");
        }

        return normalized;
    }

    public static ValidatedVolumeMount[] ValidateVolumeInputs(VolumeMountInput[]? inputs)
    {
        if (inputs is null || inputs.Length == 0)
            return [];

        if (inputs.Length > MaxVolumeCount)
            throw new ApplicationProblem(400, $"An application can attach at most {MaxVolumeCount} named volumes.");

        var result = new ValidatedVolumeMount[inputs.Length];
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < inputs.Length; i++)
        {
            var input = inputs[i]
                ?? throw new ApplicationProblem(400, "Volume mount entries cannot be null.");
            var volumeName = ValidateVolumeName(input.VolumeName);
            var mountPath = ValidateMountPath(input.MountPath);

            if (!seenNames.Add(volumeName))
                throw new ApplicationProblem(400, $"Volume '{volumeName}' is listed more than once on this application.");
            if (!seenPaths.Add(mountPath))
                throw new ApplicationProblem(400, $"Mount path '{mountPath}' is used by more than one volume on this application.");

            result[i] = new ValidatedVolumeMount(volumeName, mountPath, input.ReadOnly);
        }

        return result;
    }

    public static ValidatedVolumeMount[] ExtractNamedVolumeMounts(DockerServiceSpec? spec) =>
        ExtractNamedVolumeMounts(spec?.TaskTemplate?.ContainerSpec?.Mounts);

    public static ValidatedVolumeMount[] ExtractNamedVolumeMounts(DockerMount[]? mounts)
    {
        if (mounts is not { Length: > 0 })
            return [];

        var list = new List<ValidatedVolumeMount>();
        foreach (var mount in mounts)
        {
            if (mount is null || !SwarmServices.IsNamedVolumeMount(mount))
                continue;
            list.Add(new ValidatedVolumeMount(
                mount.Source!.Trim(),
                string.IsNullOrWhiteSpace(mount.Target) ? string.Empty : mount.Target.Trim(),
                mount.ReadOnly == true));
        }

        return list.ToArray();
    }

    public static ValidatedVolumeMount[] ValidateRawNamedVolumeMounts(DockerMount[]? mounts)
    {
        if (mounts is not { Length: > 0 })
            return [];

        var inputs = new List<VolumeMountInput>();
        foreach (var mount in mounts)
        {
            if (mount is null)
                continue;
            if (mount.Type is null || string.Equals(mount.Type, "volume", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(mount.Source))
                    throw new ApplicationProblem(400, "Anonymous local volumes are not supported. Provide a named Docker volume and storage node.");
                inputs.Add(new VolumeMountInput(mount.Source, mount.Target, mount.ReadOnly == true));
            }
        }

        return ValidateVolumeInputs(inputs.ToArray());
    }

    public static DockerMount ToDockerMount(ValidatedVolumeMount mount) =>
        new()
        {
            Type = "volume",
            Source = mount.VolumeName,
            Target = mount.MountPath,
            ReadOnly = mount.ReadOnly ? true : null
        };

    public static DockerMount[] MergeNonVolumeMounts(DockerMount[]? existingMounts, ValidatedVolumeMount[] volumes)
    {
        var nonVolume = new List<DockerMount>();
        var existingBySourceAndTarget = new Dictionary<(string Source, string Target), DockerMount>();
        var existingBySource = new Dictionary<string, DockerMount>(StringComparer.Ordinal);
        var duplicateSources = new HashSet<string>(StringComparer.Ordinal);

        foreach (var mount in existingMounts ?? [])
        {
            if (mount is null)
                continue;

            if (mount.Type is not null && !string.Equals(mount.Type, "volume", StringComparison.OrdinalIgnoreCase))
            {
                nonVolume.Add(mount);
                continue;
            }

            if (!string.IsNullOrWhiteSpace(mount.Source))
            {
                var source = mount.Source.Trim();
                var target = string.IsNullOrWhiteSpace(mount.Target) ? string.Empty : NormalizeExistingMountTarget(mount.Target);
                existingBySourceAndTarget.TryAdd((source, target), mount);
                if (!existingBySource.TryAdd(source, mount))
                    duplicateSources.Add(source);
            }
        }

        foreach (var volume in volumes)
        {
            DockerMount? preserved = null;
            if (!existingBySourceAndTarget.TryGetValue((volume.VolumeName, volume.MountPath), out preserved) &&
                !duplicateSources.Contains(volume.VolumeName))
            {
                existingBySource.TryGetValue(volume.VolumeName, out preserved);
            }

            nonVolume.Add(preserved is not null
                ? preserved with
                {
                    Type = "volume",
                    Source = volume.VolumeName,
                    Target = volume.MountPath,
                    ReadOnly = volume.ReadOnly ? true : null
                }
                : ToDockerMount(volume));
        }

        return nonVolume.ToArray();
    }

    internal static string NormalizeExistingMountTarget(string rawTarget)
    {
        var trimmed = rawTarget.Trim();
        var segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 0 ? trimmed : "/" + string.Join('/', segments);
    }

    public static string? ResolveRequestedStorageNodeId(string? explicitNodeId, string[]? placementConstraints)
    {
        var trimmed = string.IsNullOrWhiteSpace(explicitNodeId) ? null : explicitNodeId.Trim();
        var constraintNodeIds = (placementConstraints ?? [])
            .Select(c => SwarmServices.TryParsePinnedNodeId(c, out var id) ? id : null)
            .Where(id => !string.IsNullOrEmpty(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (constraintNodeIds.Length > 1)
            throw new ApplicationProblem(400, "An application with local volumes cannot be pinned to multiple Swarm nodes simultaneously.");

        var fromConstraint = constraintNodeIds.Length == 1 ? constraintNodeIds[0] : null;
        if (trimmed is not null && fromConstraint is not null && !string.Equals(trimmed, fromConstraint, StringComparison.Ordinal))
            throw new ApplicationProblem(400, "Conflicting storage node IDs were supplied in storageNodeId and placement constraints.");

        var hasOtherNodeIdentityConstraint = (placementConstraints ?? [])
            .Any(c => SwarmServices.IsNodeIdentityConstraint(c) && !SwarmServices.TryParsePinnedNodeId(c, out _));
        if (hasOtherNodeIdentityConstraint)
            throw new ApplicationProblem(400, "Do not combine local volume pinning with additional node.id or node.hostname placement constraints.");

        return trimmed ?? fromConstraint;
    }

    public static DockerNodeResponse RequireExistingNode(string? storageNodeId, DockerNodeResponse[] nodes)
    {
        if (string.IsNullOrWhiteSpace(storageNodeId))
            throw new ApplicationProblem(400, "Select the Swarm storage node that holds the named volume data.");

        var trimmed = storageNodeId.Trim();
        return nodes.FirstOrDefault(node => string.Equals(node.Id, trimmed, StringComparison.Ordinal))
            ?? throw new ApplicationProblem(400, $"Swarm node '{trimmed}' was not found in this cluster. Refresh cluster nodes and select an existing storage node.");
    }

    public static string NodeDisplayHostname(DockerNodeResponse node) =>
        string.IsNullOrWhiteSpace(node.Description?.Hostname) ? node.Id : node.Description.Hostname;

    public static (string Status, string? WaitingReason) EvaluateNodeHealth(
        string storageNodeId,
        DockerNodeResponse? node,
        string? fallbackHostname)
    {
        if (node is null)
        {
            var label = !string.IsNullOrWhiteSpace(fallbackHostname) && !string.Equals(fallbackHostname, storageNodeId, StringComparison.Ordinal)
                ? $"'{fallbackHostname}' ({storageNodeId})"
                : $"'{storageNodeId}'";
            return (
                "missing",
                $"Waiting for storage node {label}, which is no longer present in this Swarm cluster. The application stays pinned to avoid starting with an empty volume on another node. Restore the volume onto another node and reattach it in Storage.");
        }

        var hostname = NodeDisplayHostname(node);
        var nodeLabel = string.Equals(hostname, node.Id, StringComparison.Ordinal)
            ? $"'{node.Id}'"
            : $"'{hostname}' ({node.Id})";

        if (!string.Equals(node.Status?.State, "ready", StringComparison.OrdinalIgnoreCase))
        {
            var state = string.IsNullOrWhiteSpace(node.Status?.State) ? "unavailable" : node.Status.State;
            return (
                "unavailable",
                $"Waiting for storage node {nodeLabel}, which is currently '{state}'. The application stays pinned so Swarm does not start it with an empty volume on another node.");
        }

        if (string.Equals(node.Spec?.Availability, "drain", StringComparison.OrdinalIgnoreCase))
        {
            return (
                "drained",
                $"Waiting for storage node {nodeLabel}, which is set to 'drain'. Return the node to 'active' availability, or restore and reattach the volume onto another node.");
        }

        if (string.Equals(node.Spec?.Availability, "pause", StringComparison.OrdinalIgnoreCase))
        {
            return (
                "paused",
                $"Waiting for storage node {nodeLabel}, which is set to 'pause' and will not accept new tasks. Return the node to 'active' availability, or restore and reattach the volume onto another node.");
        }

        return ("ready", null);
    }

    public static ApplicationStorageResponse? DescribeStorage(
        DockerServiceSpec? spec,
        DockerNodeResponse[]? nodes,
        IReadOnlyDictionary<string, SwarmVolume>? trackedVolumes,
        DockerSwarmTask[]? tasks = null)
    {
        var mounts = ExtractNamedVolumeMounts(spec);
        var pinnedNodeId = SwarmServices.ExtractPinnedNodeId(spec?.TaskTemplate?.Placement?.Constraints);
        if (mounts.Length == 0 && pinnedNodeId is null)
            return null;

        var volumeResponses = mounts
            .Select(m => new ApplicationVolumeMountResponse(m.VolumeName, m.MountPath, m.ReadOnly))
            .ToArray();
        var singleWriterEnforced = mounts.Any(m => !m.ReadOnly);
        var updateOrder = spec?.UpdateConfig?.Order;

        string? fallbackHostname = null;
        if (trackedVolumes is not null)
        {
            foreach (var mount in mounts)
            {
                if (trackedVolumes.TryGetValue(mount.VolumeName, out var tracked))
                {
                    pinnedNodeId ??= tracked.StorageNodeId;
                    fallbackHostname ??= tracked.StorageNodeHostname;
                }
            }
        }

        string? nodeHostname = fallbackHostname;
        string? nodeStatus = null;
        string? nodeAvailability = null;
        string? nodeReadiness = null;
        string? waitingReason = null;

        if (!string.IsNullOrWhiteSpace(pinnedNodeId))
        {
            if (nodes is not null)
            {
                var node = nodes.FirstOrDefault(n => string.Equals(n.Id, pinnedNodeId, StringComparison.Ordinal));
                if (node is not null)
                {
                    nodeHostname = NodeDisplayHostname(node);
                    nodeAvailability = node.Spec?.Availability;
                    nodeReadiness = node.Status?.State;
                }
                (nodeStatus, waitingReason) = EvaluateNodeHealth(pinnedNodeId, node, fallbackHostname);
            }
            else
            {
                nodeStatus = "unknown";
            }
        }
        else if (singleWriterEnforced)
        {
            nodeStatus = "unpinned";
            waitingReason = "Writable local volume is not pinned to a storage node. Reattach the volume with a storage node to prevent data loss on rescheduling.";
        }

        // Also surface pending Swarm scheduling constraint failures (excluding resource exhaustion) even if the node just transitioned.
        if (waitingReason is null && tasks is { Length: > 0 } && !string.IsNullOrWhiteSpace(pinnedNodeId))
        {
            var pendingConstraintErr = tasks
                .Where(t => string.Equals(t.DesiredState, "running", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(t.Status?.State, "running", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(t.Status?.Err) &&
                    t.Status.Err.Contains("no suitable node", StringComparison.OrdinalIgnoreCase) &&
                    (t.Status.Err.Contains("scheduling constraints not satisfied", StringComparison.OrdinalIgnoreCase) ||
                     t.Status.Err.Contains("node not available", StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(t => t.UpdatedAt ?? t.CreatedAt)
                .FirstOrDefault();
            if (pendingConstraintErr is not null)
            {
                waitingReason = $"Waiting for storage node '{nodeHostname ?? pinnedNodeId}' ({pinnedNodeId}): {pendingConstraintErr.Status!.Err}";
            }
        }

        return new ApplicationStorageResponse(
            volumeResponses,
            pinnedNodeId,
            nodeHostname,
            nodeStatus,
            nodeAvailability,
            nodeReadiness,
            waitingReason,
            singleWriterEnforced,
            updateOrder);
    }

    public static bool HasSameVolumeConfiguration(
        DockerServiceSpec? current,
        DockerServiceSpec? desired) =>
        HasSameVolumeConfiguration(current?.TaskTemplate, desired?.TaskTemplate);

    public static bool HasSameVolumeConfiguration(
        DockerServiceTaskTemplate? current,
        DockerServiceTaskTemplate? desired)
    {
        var currentMounts = ExtractNamedVolumeMounts(current?.ContainerSpec?.Mounts);
        var desiredMounts = ExtractNamedVolumeMounts(desired?.ContainerSpec?.Mounts);
        if (currentMounts.Length != desiredMounts.Length)
            return false;

        var currentNode = SwarmServices.ExtractPinnedNodeId(current?.Placement?.Constraints);
        var desiredNode = SwarmServices.ExtractPinnedNodeId(desired?.Placement?.Constraints);
        if (!string.Equals(currentNode, desiredNode, StringComparison.Ordinal))
            return false;

        var currentMap = new Dictionary<string, ValidatedVolumeMount>(StringComparer.Ordinal);
        foreach (var mount in currentMounts)
        {
            if (!currentMap.TryAdd(NormalizeExistingMountTarget(mount.MountPath), mount))
                return false;
        }

        foreach (var mount in desiredMounts)
        {
            if (!currentMap.TryGetValue(NormalizeExistingMountTarget(mount.MountPath), out var existing) ||
                !string.Equals(existing.VolumeName, mount.VolumeName, StringComparison.Ordinal) ||
                existing.ReadOnly != mount.ReadOnly)
            {
                return false;
            }
        }

        return true;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,127}\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex VolumeNamePattern();
}
