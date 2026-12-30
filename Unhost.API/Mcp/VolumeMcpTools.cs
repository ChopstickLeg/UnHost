using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Unhost.Application.Models.DTO.Request;

namespace Unhost.API.Mcp;

[McpServerToolType]
public sealed class VolumeMcpTools
{
    [McpServerTool(Name = "list_volumes", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists managed Swarm named volumes, their pinned storage nodes, and attached applications on the local Swarm or a remote cluster.")]
    public static Task<CallToolResult> ListVolumes(
        McpClusterResolver resolver,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: true, cancellationToken);
            var volumes = await cluster.Applications.ListVolumesAsync(cluster.SwarmId, cancellationToken);
            return McpToolExecution.Ok(volumes, McpJsonSerializerContext.Default.SwarmVolumeResponseArray);
        }, cancellationToken);

    [McpServerTool(Name = "create_volume", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Creates a managed node-local named volume on the local Swarm or a remote cluster.")]
    public static Task<CallToolResult> CreateVolume(
        McpClusterResolver resolver,
        [Description("Volume name (letters, digits, hyphens, underscores, dots).")] string name,
        [Description("Swarm node ID where the volume resides (from get_cluster).")] string storageNodeId,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: false, cancellationToken);
            var created = await cluster.Applications.CreateVolumeAsync(
                cluster.SwarmId,
                new CreateSwarmVolumeRequest(name, storageNodeId),
                cancellationToken);
            return McpToolExecution.Ok(created, McpJsonSerializerContext.Default.SwarmVolumeResponse);
        }, cancellationToken);

    [McpServerTool(Name = "remove_volume", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Removes an unattached named volume from Docker and UnHost tracking (or forgets UnHost tracking only when forgetOnly=true).")]
    public static Task<CallToolResult> RemoveVolume(
        McpClusterResolver resolver,
        [Description("Volume name from list_volumes.")] string name,
        [Description("When true, only removes UnHost's tracking metadata without deleting the Docker volume.")] bool forgetOnly = false,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: false, cancellationToken);
            await cluster.Applications.RemoveVolumeAsync(cluster.SwarmId, name, forgetOnly, cancellationToken);
            return McpToolExecution.Ok(
                new McpActionResultResponse(
                    true,
                    forgetOnly ? $"Forgot tracking for volume '{name}'." : $"Removed volume '{name}'.",
                    cluster.ClusterId,
                    cluster.SwarmId,
                    name),
                McpJsonSerializerContext.Default.McpActionResultResponse);
        }, cancellationToken);
}
