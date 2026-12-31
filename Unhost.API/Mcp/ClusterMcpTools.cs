using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Unhost.API.Agents;
using Unhost.API.Endpoints;
using Unhost.Application;
using Unhost.Application.Models.DTO.Request;

namespace Unhost.API.Mcp;

[McpServerToolType]
public sealed class ClusterMcpTools
{
    [McpServerTool(Name = "list_clusters", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists the local Docker Swarm cluster and all enrolled remote agent clusters with their clusterId, swarmId, connection status, and node summary.")]
    public static Task<CallToolResult> ListClusters(
        ClusterOperations clusterOperations,
        AgentOperations agentOperations,
        CancellationToken cancellationToken) =>
        McpToolExecution.RunAsync(async () =>
        {
            var local = await clusterOperations.Cluster(cancellationToken);
            var remote = await agentOperations.ListAgentsAsync(cancellationToken);
            var overview = new McpClusterOverviewResponse(local, remote);
            return McpToolExecution.Ok(overview, McpJsonSerializerContext.Default.McpClusterOverviewResponse);
        }, cancellationToken);

    [McpServerTool(Name = "get_cluster", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Gets detailed Docker Swarm status, nodes, and ingress health for the local cluster (when clusterId is omitted) or a specific remote cluster.")]
    public static Task<CallToolResult> GetCluster(
        ClusterOperations clusterOperations,
        AgentOperations agentOperations,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm cluster.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var normalizedClusterId = McpClusterResolver.ValidateOptionalClusterId(clusterId);
            var result = normalizedClusterId is null
                ? await clusterOperations.Cluster(cancellationToken)
                : await agentOperations.GetRemoteClusterAsync(normalizedClusterId, cancellationToken, allowOwnershipClaim: false);
            return McpToolExecution.Ok(result, McpJsonSerializerContext.Default.LocalClusterResponse);
        }, cancellationToken);

    [McpServerTool(Name = "init_swarm", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Initializes Docker Swarm and UnHost Caddy ingress on the local host (when clusterId is omitted) or on a connected remote agent cluster.")]
    public static Task<CallToolResult> InitSwarm(
        ClusterOperations clusterOperations,
        AgentOperations agentOperations,
        [Description("Host IP address or network interface other Swarm nodes can reach (e.g. '192.168.1.10' or 'eth0').")] string advertiseAddress,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local host.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var normalizedClusterId = McpClusterResolver.ValidateOptionalClusterId(clusterId);
            var request = new InitializeLocalSwarmRequest(advertiseAddress);
            if (normalizedClusterId is null)
            {
                await clusterOperations.Init(request, cancellationToken);
                var cluster = await clusterOperations.Cluster(cancellationToken);
                return McpToolExecution.Ok(cluster, McpJsonSerializerContext.Default.LocalClusterResponse);
            }

            var remote = await agentOperations.InitRemoteSwarmAsync(normalizedClusterId, request, cancellationToken);
            return McpToolExecution.Ok(remote, McpJsonSerializerContext.Default.RemoteSwarmSetupResponse);
        }, cancellationToken);

    [McpServerTool(Name = "import_local_swarm", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Imports an existing local Docker Swarm manager into UnHost and ensures its Caddy ingress network and service are configured.")]
    public static Task<CallToolResult> ImportLocalSwarm(
        ClusterOperations clusterOperations,
        CancellationToken cancellationToken) =>
        McpToolExecution.RunAsync(async () =>
        {
            await clusterOperations.Import(cancellationToken);
            var cluster = await clusterOperations.Cluster(cancellationToken);
            return McpToolExecution.Ok(cluster, McpJsonSerializerContext.Default.LocalClusterResponse);
        }, cancellationToken);

    [McpServerTool(Name = "setup_remote_ingress", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Configures or repairs the Caddy ingress network and reverse proxy on a connected remote Swarm manager agent.")]
    public static Task<CallToolResult> SetupRemoteIngress(
        AgentOperations agentOperations,
        [Description("Remote cluster ID from list_clusters.")] string clusterId,
        [Description("Optional Swarm ID to verify before mutating ingress.")] string? swarmId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(clusterId))
                return McpToolExecution.Error("Provide a remote clusterId. Call list_clusters to see valid cluster IDs.");

            var result = await agentOperations.SetupRemoteIngressAsync(clusterId.Trim(), swarmId, cancellationToken);
            return McpToolExecution.Ok(result, McpJsonSerializerContext.Default.RemoteSwarmSetupResponse);
        }, cancellationToken);

    [McpServerTool(Name = "get_join_commands", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Returns the 'docker swarm join' commands for adding worker or manager nodes to the local Swarm or a remote cluster. Requires write scope because join tokens grant cluster membership.")]
    public static Task<CallToolResult> GetJoinCommands(
        ClusterOperations clusterOperations,
        AgentOperations agentOperations,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm cluster.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var normalizedClusterId = McpClusterResolver.ValidateOptionalClusterId(clusterId);
            var result = normalizedClusterId is null
                ? await clusterOperations.JoinCommands(cancellationToken)
                : await agentOperations.GetRemoteJoinCommandsAsync(normalizedClusterId, swarmId: null, cancellationToken);
            return McpToolExecution.Ok(result, McpJsonSerializerContext.Default.ClusterJoinCommandsResponse);
        }, cancellationToken);

    [McpServerTool(Name = "create_agent_token", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Issues a one-time enrollment token and CA bundle for connecting a new remote UnHost Swarm agent.")]
    public static Task<CallToolResult> CreateAgentToken(
        AgentOperations agentOperations,
        [Description("Optional human-readable label for the remote cluster (e.g. 'prod-eu').")] string? label = null,
        [Description("Optional HTTPS control plane origin URL (e.g. 'https://unhost.example.com:8443') to ensure its hostname is on the gRPC server certificate.")] string? controlPlaneUrl = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var token = await agentOperations.CreateTokenAsync(new CreateAgentTokenRequest(label, controlPlaneUrl), cancellationToken);
            return McpToolExecution.Ok(token, McpJsonSerializerContext.Default.AgentJoinTokenResponse);
        }, cancellationToken);

    [McpServerTool(Name = "ping_agent", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Pings a connected remote UnHost agent and reports round-trip latency in milliseconds.")]
    public static Task<CallToolResult> PingAgent(
        AgentOperations agentOperations,
        [Description("Remote cluster ID from list_clusters.")] string clusterId,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(clusterId))
                return McpToolExecution.Error("Provide a remote clusterId. Call list_clusters to see valid cluster IDs.");

            var result = await agentOperations.PingAgentAsync(clusterId.Trim(), cancellationToken);
            return McpToolExecution.Ok(result, McpJsonSerializerContext.Default.AgentPingResponse);
        }, cancellationToken);

    [McpServerTool(Name = "revoke_agent", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Revokes a remote agent's client certificate and disconnects its control-plane session.")]
    public static Task<CallToolResult> RevokeAgent(
        AgentOperations agentOperations,
        [Description("Remote cluster ID from list_clusters.")] string clusterId,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(clusterId))
                return McpToolExecution.Error("Provide a remote clusterId. Call list_clusters to see valid cluster IDs.");

            var revoked = await agentOperations.RevokeAgentAsync(clusterId.Trim(), cancellationToken);
            if (!revoked)
                return McpToolExecution.Error($"No remote agent found with clusterId '{clusterId}'. Call list_clusters to see valid cluster IDs.");

            return McpToolExecution.Ok(
                new McpActionResultResponse(true, $"Revoked remote agent '{clusterId.Trim()}'.", ClusterId: clusterId.Trim()),
                McpJsonSerializerContext.Default.McpActionResultResponse);
        }, cancellationToken);

    [McpServerTool(Name = "delete_revoked_agent", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Permanently removes a previously revoked remote agent record from UnHost.")]
    public static Task<CallToolResult> DeleteRevokedAgent(
        AgentOperations agentOperations,
        [Description("Cluster ID of a revoked remote agent from list_clusters.")] string clusterId,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(clusterId))
                return McpToolExecution.Error("Provide a remote clusterId. Call list_clusters to see valid cluster IDs.");

            var deleted = await agentOperations.DeleteRevokedAgentAsync(clusterId.Trim(), cancellationToken);
            if (!deleted)
                return McpToolExecution.Error($"Remote agent '{clusterId}' was not found or has not been revoked yet. Call revoke_agent first.");

            return McpToolExecution.Ok(
                new McpActionResultResponse(true, $"Deleted revoked remote agent '{clusterId.Trim()}'.", ClusterId: clusterId.Trim()),
                McpJsonSerializerContext.Default.McpActionResultResponse);
        }, cancellationToken);

    [McpServerTool(Name = "get_agent_pki_status", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Inspects agent mTLS PKI state including CA rotation phase, server certificate expiry/SANs, and per-agent trust bundle convergence.")]
    public static Task<CallToolResult> GetAgentPkiStatus(
        AgentOperations agentOperations,
        CancellationToken cancellationToken) =>
        McpToolExecution.RunAsync(async () =>
        {
            var status = await agentOperations.GetPkiStatusAsync(cancellationToken);
            return McpToolExecution.Ok(status, McpJsonSerializerContext.Default.AgentPkiStatusResponse);
        }, cancellationToken);

    [McpServerTool(Name = "manage_agent_pki", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Performs an agent mTLS PKI lifecycle action: 'renew_server_certificate', 'stage_next_ca', 'promote_next_ca', or 'retire_previous_ca'. Check get_agent_pki_status before promoting or retiring a CA.")]
    public static Task<CallToolResult> ManageAgentPki(
        AgentOperations agentOperations,
        [Description("Lifecycle action: 'renew_server_certificate', 'stage_next_ca', 'promote_next_ca', or 'retire_previous_ca'.")] string action,
        [Description("When true for 'promote_next_ca' or 'retire_previous_ca', proceeds even if some agents have not converged yet.")] bool force = false,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var normalized = action?.Trim().ToLowerInvariant();
            var status = normalized switch
            {
                "renew_server_certificate" => await agentOperations.RenewServerCertificateAsync(cancellationToken),
                "stage_next_ca" => await agentOperations.StageNextCaAsync(cancellationToken),
                "promote_next_ca" => await agentOperations.PromoteNextCaAsync(force, cancellationToken),
                "retire_previous_ca" => await agentOperations.RetirePreviousCaAsync(force, cancellationToken),
                _ => throw new ApplicationProblem(
                    400,
                    "Unsupported PKI action. Use 'renew_server_certificate', 'stage_next_ca', 'promote_next_ca', or 'retire_previous_ca'.")
            };
            return McpToolExecution.Ok(status, McpJsonSerializerContext.Default.AgentPkiStatusResponse);
        }, cancellationToken);
}
