using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Unhost.Application.Models.DTO.Request;

namespace Unhost.API.Mcp;

[McpServerToolType]
public sealed class IngressMcpTools
{
    [McpServerTool(Name = "get_ingress_route", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Gets the public HTTPS route configuration and live DNS/port/TLS diagnostics for an application.")]
    public static Task<CallToolResult> GetIngressRoute(
        McpClusterResolver resolver,
        [Description("Application name.")] string name,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: true, cancellationToken);
            var status = await cluster.Routes.GetStatus(name, cluster.SwarmId, cancellationToken);
            return McpToolExecution.Ok(status, McpJsonSerializerContext.Default.IngressStatusResponse);
        }, cancellationToken, isCaddy: true);

    [McpServerTool(Name = "set_ingress_route", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Publishes or updates a public HTTPS Caddy ingress route pointing a DNS hostname to an application's internal container port.")]
    public static Task<CallToolResult> SetIngressRoute(
        McpClusterResolver resolver,
        [Description("Application name.")] string name,
        [Description("Public DNS hostname (e.g. 'app.example.com').")] string hostname,
        [Description("Internal container port (1-65535).")] int port,
        [Description("Optional Swarm service ID to disambiguate if needed.")] string? serviceId = null,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: false, cancellationToken);
            await cluster.Routes.SetConfigForService(new AddRouteRequest(name, port, hostname, serviceId), cluster.SwarmId, cancellationToken);
            return McpToolExecution.Ok(
                new McpActionResultResponse(true, $"Published HTTPS route '{hostname}' -> '{name}:{port}'.", cluster.ClusterId, cluster.SwarmId, name),
                McpJsonSerializerContext.Default.McpActionResultResponse);
        }, cancellationToken, isCaddy: true);

    [McpServerTool(Name = "remove_ingress_route", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Removes the public HTTPS Caddy ingress route from an application.")]
    public static Task<CallToolResult> RemoveIngressRoute(
        McpClusterResolver resolver,
        [Description("Application name.")] string name,
        [Description("Optional Swarm service ID to disambiguate if needed.")] string? serviceId = null,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: false, cancellationToken);
            await cluster.Routes.RemoveRoute(name, cluster.SwarmId, string.IsNullOrEmpty(serviceId) ? null : serviceId, cancellationToken);
            return McpToolExecution.Ok(
                new McpActionResultResponse(true, $"Removed public HTTPS route for '{name}'.", cluster.ClusterId, cluster.SwarmId, name),
                McpJsonSerializerContext.Default.McpActionResultResponse);
        }, cancellationToken, isCaddy: true);
}
