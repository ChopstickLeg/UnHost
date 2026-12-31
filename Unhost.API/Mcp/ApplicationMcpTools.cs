using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Unhost.Application;
using Unhost.Application.Models.DTO.Request;
using Unhost.Docker.Models;

namespace Unhost.API.Mcp;

[McpServerToolType]
public sealed class ApplicationMcpTools
{
    [McpServerTool(Name = "list_applications", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists deployed applications and external Swarm services on the local Swarm (when clusterId is omitted) or on a remote cluster.")]
    public static Task<CallToolResult> ListApplications(
        McpClusterResolver resolver,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: true, cancellationToken);
            var services = await cluster.Applications.ListAsync(cluster.SwarmId, cancellationToken);
            return McpToolExecution.Ok(services, McpJsonSerializerContext.Default.ServiceListItemResponseArray);
        }, cancellationToken);

    [McpServerTool(Name = "inspect_application", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Inspects an application by ID or name, returning rollout status, tasks, environment variables, secret metadata (never secret values), volume mounts, Git source, and latest/last-working deployments.")]
    public static Task<CallToolResult> InspectApplication(
        McpClusterResolver resolver,
        [Description("Application name or Swarm service ID.")] string application,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: true, cancellationToken);
            var serviceId = await resolver.ResolveServiceIdAsync(cluster, application, cancellationToken);
            var details = await cluster.Applications.InspectAsync(cluster.SwarmId, serviceId, cancellationToken);
            return McpToolExecution.Ok(details, McpJsonSerializerContext.Default.ServiceListItemResponse);
        }, cancellationToken);

    [McpServerTool(Name = "get_application_logs", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Fetches a bounded snapshot of recent stdout/stderr logs for an application (up to 500 lines / 32 KiB).")]
    public static Task<CallToolResult> GetApplicationLogs(
        McpClusterResolver resolver,
        [Description("Application name or Swarm service ID.")] string application,
        [Description("Number of recent log lines to return (1-500, default 100).")] int tail = 100,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: true, cancellationToken);
            var serviceId = await resolver.ResolveServiceIdAsync(cluster, application, cancellationToken);
            var logs = await McpClusterResolver.ReadApplicationLogsAsync(cluster, serviceId, tail, cancellationToken);
            return McpToolExecution.Ok(logs, McpJsonSerializerContext.Default.McpApplicationLogsResponse);
        }, cancellationToken);

    [McpServerTool(Name = "deploy_application", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Creates and deploys a new container application on the local Swarm or a remote cluster. Uses saved registryCredentialId for private images (call list_registries to find IDs).")]
    public static Task<CallToolResult> DeployApplication(
        McpClusterResolver resolver,
        [Description("Lowercase application name (up to 63 chars, letters/digits/hyphens).")] string name,
        [Description("Container image reference (e.g. 'nginx:1.27-alpine' or 'ghcr.io/org/app:v1').")] string image,
        [Description("Application kind: 'web' (default) or 'worker'.")] string kind = "web",
        [Description("Desired replica count (default 1). Must be 1 when attaching writable local named volumes.")] ulong replicas = 1,
        [Description("Optional saved registry credential ID from list_registries for private images.")] string? registryCredentialId = null,
        [Description("Optional initial non-secret environment variables.")] EnvironmentVariableInput[]? environmentVariables = null,
        [Description("Optional initial Docker Swarm secrets (values are never returned after creation).")] InitialSecretInput[]? secrets = null,
        [Description("Optional Swarm node ID for pinning named volumes (required when volumes are supplied).")] string? storageNodeId = null,
        [Description("Optional named volume mounts.")] VolumeMountInput[]? volumes = null,
        [Description("Optional container command override.")] string[]? command = null,
        [Description("Optional container arguments override.")] string[]? args = null,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: false, cancellationToken);
            DockerServiceTaskTemplate? taskTemplate = null;
            if (command is not null || args is not null)
            {
                taskTemplate = new DockerServiceTaskTemplate
                {
                    ContainerSpec = new DockerServiceContainerSpec
                    {
                        Image = image,
                        Command = command,
                        Args = args
                    }
                };
            }

            var request = new CreateServiceRequest
            {
                Name = name,
                Image = image,
                Kind = kind,
                RegistryCredentialId = registryCredentialId,
                EnvironmentVariables = environmentVariables,
                Secrets = secrets,
                StorageNodeId = storageNodeId,
                Volumes = volumes,
                Mode = new DockerServiceMode { Replicated = new DockerReplicatedService { Replicas = replicas } },
                TaskTemplate = taskTemplate
            };

            var created = await cluster.Applications.CreateAsync(cluster.SwarmId, request, registryAuth: null, cancellationToken);
            return McpToolExecution.Ok(created, McpJsonSerializerContext.Default.CreateServiceResponse);
        }, cancellationToken);

    [McpServerTool(Name = "update_application", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Updates an existing managed application's image, replica count, command/args, or saved registry credential, or rolls back to the previous Swarm revision (rollback=true).")]
    public static Task<CallToolResult> UpdateApplication(
        McpClusterResolver resolver,
        [Description("Application name or Swarm service ID.")] string application,
        [Description("Optional new container image reference.")] string? image = null,
        [Description("Optional new replica count.")] ulong? replicas = null,
        [Description("Optional container command override.")] string[]? command = null,
        [Description("Optional container arguments override.")] string[]? args = null,
        [Description("Optional saved registry credential ID from list_registries. Pass empty string '' to clear a saved credential.")] string? registryCredentialId = null,
        [Description("When true, rolls back to the previous Swarm service spec instead of applying new image/config changes.")] bool rollback = false,
        [Description("Optional Swarm service version for optimistic concurrency; auto-fetched if omitted.")] ulong? version = null,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: false, cancellationToken);
            var serviceId = await resolver.ResolveServiceIdAsync(cluster, application, cancellationToken);
            var resolvedVersion = await resolver.ResolveVersionAsync(cluster, serviceId, version, cancellationToken);

            DockerServiceTaskTemplate? taskTemplate = null;
            if (!rollback && (image is not null || command is not null || args is not null))
            {
                taskTemplate = new DockerServiceTaskTemplate
                {
                    ContainerSpec = new DockerServiceContainerSpec
                    {
                        Image = image,
                        Command = command,
                        Args = args
                    }
                };
            }

            var spec = new DockerServiceSpec
            {
                Mode = !rollback && replicas is { } r
                    ? new DockerServiceMode { Replicated = new DockerReplicatedService { Replicas = r } }
                    : null,
                TaskTemplate = taskTemplate
            };

            var updated = await cluster.Applications.UpdateAsync(
                cluster.SwarmId,
                serviceId,
                resolvedVersion,
                spec,
                registryAuthFrom: null,
                rollback: rollback ? "previous" : null,
                registryAuth: null,
                cancellationToken,
                registryCredentialId: registryCredentialId);
            return McpToolExecution.Ok(updated, McpJsonSerializerContext.Default.UpdateServiceResponse);
        }, cancellationToken);

    [McpServerTool(Name = "scale_application", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Scales a replicated application to the specified replica count.")]
    public static Task<CallToolResult> ScaleApplication(
        McpClusterResolver resolver,
        [Description("Application name or Swarm service ID.")] string application,
        [Description("Desired number of replicas (0 or greater).")] ulong replicas,
        [Description("Optional Swarm service version for optimistic concurrency.")] ulong? version = null,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: false, cancellationToken);
            var serviceId = await resolver.ResolveServiceIdAsync(cluster, application, cancellationToken);
            await cluster.Applications.ChangeAsync(cluster.SwarmId, serviceId, replicas, null, cancellationToken, version);
            return McpToolExecution.Ok(
                new McpActionResultResponse(true, $"Scaled '{application}' to {replicas} replica(s).", cluster.ClusterId, cluster.SwarmId, application),
                McpJsonSerializerContext.Default.McpActionResultResponse);
        }, cancellationToken);

    [McpServerTool(Name = "restart_application", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Performs a rolling restart of an application's Swarm tasks.")]
    public static Task<CallToolResult> RestartApplication(
        McpClusterResolver resolver,
        [Description("Application name or Swarm service ID.")] string application,
        [Description("Optional idempotency key (up to 128 chars) to safely deduplicate retried restarts; generated automatically if omitted.")] string? idempotencyKey = null,
        [Description("Optional Swarm service version for optimistic concurrency.")] ulong? version = null,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var key = string.IsNullOrWhiteSpace(idempotencyKey) ? $"mcp-{Guid.NewGuid():N}" : idempotencyKey.Trim();
            if (key.Length > 128)
                return McpToolExecution.Error("idempotencyKey must be 128 characters or fewer.");

            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: false, cancellationToken);
            var serviceId = await resolver.ResolveServiceIdAsync(cluster, application, cancellationToken);
            await cluster.Applications.ChangeAsync(cluster.SwarmId, serviceId, replicas: null, key, cancellationToken, version);
            return McpToolExecution.Ok(
                new McpActionResultResponse(true, $"Restarted '{application}'.", cluster.ClusterId, cluster.SwarmId, application),
                McpJsonSerializerContext.Default.McpActionResultResponse);
        }, cancellationToken);

    [McpServerTool(Name = "remove_application", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Permanently removes a managed application, its Swarm service, managed secrets, and ingress route. Named volumes are retained.")]
    public static Task<CallToolResult> RemoveApplication(
        McpClusterResolver resolver,
        [Description("Application name or Swarm service ID.")] string application,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: false, cancellationToken);
            var serviceId = await resolver.ResolveServiceIdAsync(cluster, application, cancellationToken);
            await cluster.Applications.RemoveAsync(cluster.SwarmId, serviceId, cancellationToken);
            return McpToolExecution.Ok(
                new McpActionResultResponse(true, $"Removed application '{application}'.", cluster.ClusterId, cluster.SwarmId, application),
                McpJsonSerializerContext.Default.McpActionResultResponse);
        }, cancellationToken);

    [McpServerTool(Name = "update_application_env", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Replaces the full set of non-secret environment variables on a managed application and triggers a rolling update.")]
    public static Task<CallToolResult> UpdateApplicationEnv(
        McpClusterResolver resolver,
        [Description("Application name or Swarm service ID.")] string application,
        [Description("Complete list of desired environment variables (pass an empty array to clear all).")] EnvironmentVariableInput[] variables,
        [Description("Optional Swarm service version for optimistic concurrency; auto-fetched if omitted.")] ulong? version = null,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: false, cancellationToken);
            var serviceId = await resolver.ResolveServiceIdAsync(cluster, application, cancellationToken);
            var resolvedVersion = await resolver.ResolveVersionAsync(cluster, serviceId, version, cancellationToken);
            var updated = await cluster.Applications.UpdateEnvironmentAsync(
                cluster.SwarmId,
                serviceId,
                resolvedVersion,
                new UpdateEnvironmentRequest(variables),
                cancellationToken);
            return McpToolExecution.Ok(updated, McpJsonSerializerContext.Default.UpdateServiceResponse);
        }, cancellationToken);

    [McpServerTool(Name = "update_application_volumes", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Replaces the named volume mounts and storage node pinning on a managed application.")]
    public static Task<CallToolResult> UpdateApplicationVolumes(
        McpClusterResolver resolver,
        [Description("Application name or Swarm service ID.")] string application,
        [Description("Complete list of desired named volume mounts (pass an empty array to detach all volumes).")] VolumeMountInput[] volumes,
        [Description("Swarm node ID that owns the volume data (required when attaching one or more volumes).")] string? storageNodeId = null,
        [Description("Optional Swarm service version for optimistic concurrency; auto-fetched if omitted.")] ulong? version = null,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: false, cancellationToken);
            var serviceId = await resolver.ResolveServiceIdAsync(cluster, application, cancellationToken);
            var resolvedVersion = await resolver.ResolveVersionAsync(cluster, serviceId, version, cancellationToken);
            var updated = await cluster.Applications.UpdateVolumesAsync(
                cluster.SwarmId,
                serviceId,
                resolvedVersion,
                new UpdateApplicationVolumesRequest(storageNodeId, volumes),
                cancellationToken);
            return McpToolExecution.Ok(updated, McpJsonSerializerContext.Default.UpdateServiceResponse);
        }, cancellationToken);

    [McpServerTool(Name = "manage_application_secret", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Creates, rotates, or removes a Docker Swarm secret on a managed application. Secret values are write-only and never returned.")]
    public static Task<CallToolResult> ManageApplicationSecret(
        McpClusterResolver resolver,
        [Description("Action to perform: 'create', 'rotate', or 'remove'.")] string action,
        [Description("Application name or Swarm service ID.")] string application,
        [Description("Logical secret name.")] string secretName,
        [Description("Secret value (required for 'create' and 'rotate').")] string? value = null,
        [Description("Optional target filename under /run/secrets/ (used for 'create').")] string? target = null,
        [Description("Optional Swarm service version for optimistic concurrency; auto-fetched if omitted.")] ulong? version = null,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: false, cancellationToken);
            var serviceId = await resolver.ResolveServiceIdAsync(cluster, application, cancellationToken);
            var resolvedVersion = await resolver.ResolveVersionAsync(cluster, serviceId, version, cancellationToken);

            switch (action?.Trim().ToLowerInvariant())
            {
                case "create":
                {
                    var created = await cluster.Applications.CreateSecretAsync(
                        cluster.SwarmId,
                        serviceId,
                        resolvedVersion,
                        new CreateApplicationSecretRequest(secretName, value, target),
                        cancellationToken);
                    return McpToolExecution.Ok(created, McpJsonSerializerContext.Default.ApplicationSecretMutationResponse);
                }
                case "rotate":
                {
                    var rotated = await cluster.Applications.RotateSecretAsync(
                        cluster.SwarmId,
                        serviceId,
                        secretName,
                        resolvedVersion,
                        new RotateApplicationSecretRequest(value),
                        cancellationToken);
                    return McpToolExecution.Ok(rotated, McpJsonSerializerContext.Default.ApplicationSecretMutationResponse);
                }
                case "remove":
                {
                    var removed = await cluster.Applications.RemoveSecretAsync(
                        cluster.SwarmId,
                        serviceId,
                        secretName,
                        resolvedVersion,
                        cancellationToken);
                    return McpToolExecution.Ok(removed, McpJsonSerializerContext.Default.UpdateServiceResponse);
                }
                default:
                    return McpToolExecution.Error("Unsupported secret action. Use 'create', 'rotate', or 'remove'.");
            }
        }, cancellationToken);

    [McpServerTool(Name = "list_deployments", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists deployment history, rollout states, and last-working deployment for an application.")]
    public static Task<CallToolResult> ListDeployments(
        McpClusterResolver resolver,
        [Description("Application name or Swarm service ID.")] string application,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: true, cancellationToken);
            var serviceId = await resolver.ResolveServiceIdAsync(cluster, application, cancellationToken);
            var history = await cluster.Applications.ListDeploymentsAsync(cluster.SwarmId, serviceId, cancellationToken);
            return McpToolExecution.Ok(history, McpJsonSerializerContext.Default.ApplicationDeploymentHistoryResponse);
        }, cancellationToken);

    [McpServerTool(Name = "get_deployment", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Gets details and current rollout status for a specific deployment snapshot.")]
    public static Task<CallToolResult> GetDeployment(
        McpClusterResolver resolver,
        [Description("Application name or Swarm service ID.")] string application,
        [Description("Deployment ID from list_deployments.")] string deploymentId,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: true, cancellationToken);
            var serviceId = await resolver.ResolveServiceIdAsync(cluster, application, cancellationToken);
            var deployment = await cluster.Applications.GetDeploymentAsync(cluster.SwarmId, serviceId, deploymentId, cancellationToken);
            return McpToolExecution.Ok(deployment, McpJsonSerializerContext.Default.ApplicationDeploymentResponse);
        }, cancellationToken);

    [McpServerTool(Name = "redeploy_deployment", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Redeploys or rolls back a managed application to a historical deployment snapshot.")]
    public static Task<CallToolResult> RedeployDeployment(
        McpClusterResolver resolver,
        [Description("Application name or Swarm service ID.")] string application,
        [Description("Historical deployment ID from list_deployments.")] string deploymentId,
        [Description("When true, keeps the application's currently attached secrets instead of restoring the snapshot's secret references.")] bool keepCurrentSecrets = false,
        [Description("Optional Swarm service version for optimistic concurrency; auto-fetched if omitted.")] ulong? version = null,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: false, cancellationToken);
            var serviceId = await resolver.ResolveServiceIdAsync(cluster, application, cancellationToken);
            var resolvedVersion = await resolver.ResolveVersionAsync(cluster, serviceId, version, cancellationToken);
            var redeployed = await cluster.Applications.RedeployDeploymentAsync(
                cluster.SwarmId,
                serviceId,
                deploymentId,
                resolvedVersion,
                new RedeployDeploymentRequest(keepCurrentSecrets),
                cancellationToken);
            return McpToolExecution.Ok(redeployed, McpJsonSerializerContext.Default.RedeployDeploymentResponse);
        }, cancellationToken);
}
