namespace Unhost.API.Mcp;

public sealed record McpEndpointMappingEntry(
    string HttpMethod,
    string RoutePattern,
    string? McpToolName,
    string? Scope,
    string Notes);

/// <summary>
/// Authoritative, test-verified mapping between UnHost's HTTP API endpoints and MCP tools.
/// Every public operator route must either map to an MCP tool or have an explicit exclusion reason.
/// </summary>
public static class McpToolCatalog
{
    public static readonly IReadOnlySet<string> ReadOnlyToolNames = new HashSet<string>(StringComparer.Ordinal)
    {
        // Clusters & agents
        "list_clusters",
        "get_cluster",
        "ping_agent",
        "get_agent_pki_status",

        // Applications & deployments
        "list_applications",
        "inspect_application",
        "get_application_logs",
        "list_deployments",
        "get_deployment",

        // Volumes
        "list_volumes",

        // Ingress
        "get_ingress_route",

        // Git builds
        "get_builder_status",
        "get_git_source",
        "list_git_builds",
        "get_git_build",

        // Registries
        "list_registries",
        "validate_registry",
        "get_internal_registry",

        // Backups
        "list_backup_locations",
        "list_backup_snapshots",

        // GitHub Apps & webhooks
        "list_github_apps",
        "get_github_app",
        "list_github_repositories",
        "list_github_branches",
        "list_github_dockerfiles",
        "list_github_webhook_deliveries"
    };

    public static readonly IReadOnlySet<string> WriteToolNames = new HashSet<string>(StringComparer.Ordinal)
    {
        // Clusters & agents
        "init_swarm",
        "import_local_swarm",
        "setup_remote_ingress",
        "get_join_commands",
        "create_agent_token",
        "revoke_agent",
        "delete_revoked_agent",
        "manage_agent_pki",

        // Applications, secrets, & deployments
        "deploy_application",
        "update_application",
        "scale_application",
        "restart_application",
        "remove_application",
        "update_application_env",
        "update_application_volumes",
        "manage_application_secret",
        "redeploy_deployment",

        // Volumes
        "create_volume",
        "remove_volume",

        // Ingress
        "set_ingress_route",
        "remove_ingress_route",

        // Git builds
        "deploy_from_git",
        "configure_git_source",
        "remove_git_source",
        "trigger_git_build",
        "cancel_git_build",

        // Registries
        "create_registry",
        "update_registry",
        "remove_registry",
        "configure_internal_registry",
        "provision_internal_registry",
        "run_internal_registry_gc",
        "rotate_internal_registry_credentials",

        // Backups
        "test_s3_connection",
        "create_backup_location",
        "update_backup_location",
        "test_backup_location",
        "remove_backup_location",
        "export_backup",
        "restore_backup",

        // GitHub Apps
        "sync_github_app_installations",
        "remove_github_app"
    };

    public static bool IsWriteTool(string toolName) => WriteToolNames.Contains(toolName);

    public static readonly McpEndpointMappingEntry[] EndpointMappings =
    [
        // Browser auth, setup, health, API key management, and bootstrap restore (excluded by ADR 0010)
        new("POST", "/api/auth/setup", null, null, "Excluded: first-run installation setup."),
        new("POST", "/api/auth/login", null, null, "Excluded: browser cookie login."),
        new("GET", "/api/auth/me", null, null, "Excluded: browser cookie session check."),
        new("POST", "/api/auth/logout", null, null, "Excluded: browser cookie logout."),
        new("GET", "/api/status", null, null, "Excluded: health and setup readiness probe."),
        new("GET", "/api/api-keys", null, null, "Excluded: cookie-only operator API key management."),
        new("POST", "/api/api-keys", null, null, "Excluded: cookie-only operator API key management."),
        new("POST", "/api/api-keys/{id}/revoke", null, null, "Excluded: cookie-only operator API key management."),
        new("DELETE", "/api/api-keys/{id}", null, null, "Excluded: cookie-only operator API key management."),
        new("POST", "/api/backups/restore/snapshots", null, null, "Excluded: first-run bootstrap restore (uninitialized host)."),
        new("POST", "/api/backups/restore", null, null, "Excluded: first-run bootstrap restore (uninitialized host)."),

        // Local & remote clusters, agents, and PKI
        new("GET", "/api/docker/cluster", "get_cluster", "read", "Local cluster status (also summarized by list_clusters)."),
        new("POST", "/api/docker/init", "init_swarm", "write", "Initializes local Swarm when clusterId is omitted."),
        new("POST", "/api/docker/import", "import_local_swarm", "write", "Imports an existing local Swarm manager."),
        new("GET", "/api/docker/join-commands", "get_join_commands", "write", "Returns Swarm join commands for local cluster (requires write scope)."),
        new("GET", "/api/agents/", "list_clusters", "read", "Unified local + remote cluster overview."),
        new("POST", "/api/agents/tokens", "create_agent_token", "write", "Issues a one-time remote agent enrollment token."),
        new("GET", "/api/agents/pki", "get_agent_pki_status", "read", "Inspects agent PKI and CA rotation state."),
        new("POST", "/api/agents/pki/server-certificate/renew", "manage_agent_pki", "write", "Combined PKI lifecycle tool (action='renew_server_certificate')."),
        new("POST", "/api/agents/pki/ca/stage", "manage_agent_pki", "write", "Combined PKI lifecycle tool (action='stage_next_ca')."),
        new("POST", "/api/agents/pki/ca/promote", "manage_agent_pki", "write", "Combined PKI lifecycle tool (action='promote_next_ca')."),
        new("POST", "/api/agents/pki/ca/retire", "manage_agent_pki", "write", "Combined PKI lifecycle tool (action='retire_previous_ca')."),
        new("POST", "/api/agents/{clusterId}/ping", "ping_agent", "read", "Measures RTT to a connected remote agent."),
        new("POST", "/api/agents/{clusterId}/revoke", "revoke_agent", "write", "Revokes and disconnects a remote agent."),
        new("DELETE", "/api/agents/{clusterId}", "delete_revoked_agent", "write", "Deletes a previously revoked remote agent record."),
        new("GET", "/api/agents/{clusterId}/cluster", "get_cluster", "read", "Remote cluster status when clusterId is supplied."),
        new("POST", "/api/agents/{clusterId}/swarm/init", "init_swarm", "write", "Initializes remote Swarm when clusterId is supplied."),
        new("POST", "/api/agents/{clusterId}/ingress/setup", "setup_remote_ingress", "write", "Sets up or repairs remote agent Caddy ingress."),
        new("GET", "/api/agents/{clusterId}/swarm/join-commands", "get_join_commands", "write", "Returns Swarm join commands for remote cluster (requires write scope)."),

        // Applications (local + remote unified via optional clusterId)
        new("GET", "/api/docker/services", "list_applications", "read", "Lists local Swarm applications."),
        new("GET", "/api/agents/{clusterId}/docker/services", "list_applications", "read", "Lists remote cluster applications via clusterId."),
        new("GET", "/api/docker/service/{id}", "inspect_application", "read", "Inspects a local application."),
        new("GET", "/api/agents/{clusterId}/docker/service/{id}", "inspect_application", "read", "Inspects a remote application via clusterId."),
        new("GET", "/api/docker/service/{id}/logs", "get_application_logs", "read", "Bounded log snapshot replacing SSE stream."),
        new("GET", "/api/agents/{clusterId}/docker/service/{id}/logs", "get_application_logs", "read", "Bounded remote log snapshot replacing SSE stream."),
        new("POST", "/api/docker/service", "deploy_application", "write", "Deploys a new local container application (uses saved registryCredentialId, not raw X-Registry-Auth)."),
        new("POST", "/api/agents/{clusterId}/docker/service", "deploy_application", "write", "Deploys a new remote container application via clusterId."),
        new("POST", "/api/docker/service/{id}/update", "update_application", "write", "Focused update/rollback tool replacing raw DockerServiceSpec."),
        new("POST", "/api/agents/{clusterId}/docker/service/{id}/update", "update_application", "write", "Focused remote update/rollback tool via clusterId."),
        new("PUT", "/api/docker/service/{id}/env", "update_application_env", "write", "Replaces local application environment variables."),
        new("PUT", "/api/agents/{clusterId}/docker/service/{id}/env", "update_application_env", "write", "Replaces remote application environment variables."),
        new("PUT", "/api/docker/service/{id}/volumes", "update_application_volumes", "write", "Updates local application volume mounts."),
        new("PUT", "/api/agents/{clusterId}/docker/service/{id}/volumes", "update_application_volumes", "write", "Updates remote application volume mounts."),
        new("POST", "/api/docker/service/{id}/secrets", "manage_application_secret", "write", "Combined secret tool (action='create')."),
        new("POST", "/api/agents/{clusterId}/docker/service/{id}/secrets", "manage_application_secret", "write", "Combined remote secret tool (action='create')."),
        new("POST", "/api/docker/service/{id}/secrets/{secretName}/rotate", "manage_application_secret", "write", "Combined secret tool (action='rotate')."),
        new("POST", "/api/agents/{clusterId}/docker/service/{id}/secrets/{secretName}/rotate", "manage_application_secret", "write", "Combined remote secret tool (action='rotate')."),
        new("DELETE", "/api/docker/service/{id}/secrets/{secretName}", "manage_application_secret", "write", "Combined secret tool (action='remove')."),
        new("DELETE", "/api/agents/{clusterId}/docker/service/{id}/secrets/{secretName}", "manage_application_secret", "write", "Combined remote secret tool (action='remove')."),
        new("POST", "/api/docker/service/{id}/scale", "scale_application", "write", "Scales a local application."),
        new("POST", "/api/agents/{clusterId}/docker/service/{id}/scale", "scale_application", "write", "Scales a remote application."),
        new("POST", "/api/docker/service/{id}/restart", "restart_application", "write", "Restarts a local application."),
        new("POST", "/api/agents/{clusterId}/docker/service/{id}/restart", "restart_application", "write", "Restarts a remote application."),
        new("DELETE", "/api/docker/service/{id}", "remove_application", "write", "Removes a local application."),
        new("DELETE", "/api/agents/{clusterId}/docker/service/{id}", "remove_application", "write", "Removes a remote application."),

        // Deployments (local + remote)
        new("GET", "/api/docker/service/{id}/deployments", "list_deployments", "read", "Lists local application deployments."),
        new("GET", "/api/agents/{clusterId}/docker/service/{id}/deployments", "list_deployments", "read", "Lists remote application deployments."),
        new("GET", "/api/docker/service/{id}/deployments/{deploymentId}", "get_deployment", "read", "Gets a local deployment snapshot."),
        new("GET", "/api/agents/{clusterId}/docker/service/{id}/deployments/{deploymentId}", "get_deployment", "read", "Gets a remote deployment snapshot."),
        new("POST", "/api/docker/service/{id}/deployments/{deploymentId}/redeploy", "redeploy_deployment", "write", "Redeploys a historical local deployment."),
        new("POST", "/api/agents/{clusterId}/docker/service/{id}/deployments/{deploymentId}/redeploy", "redeploy_deployment", "write", "Redeploys a historical remote deployment."),

        // Volumes (local + remote)
        new("GET", "/api/docker/volumes", "list_volumes", "read", "Lists local Swarm named volumes."),
        new("GET", "/api/agents/{clusterId}/docker/volumes", "list_volumes", "read", "Lists remote Swarm named volumes."),
        new("POST", "/api/docker/volumes", "create_volume", "write", "Creates a local node-pinned Swarm volume."),
        new("POST", "/api/agents/{clusterId}/docker/volumes", "create_volume", "write", "Creates a remote node-pinned Swarm volume."),
        new("DELETE", "/api/docker/volumes/{name}", "remove_volume", "write", "Removes a local Swarm volume."),
        new("DELETE", "/api/agents/{clusterId}/docker/volumes/{name}", "remove_volume", "write", "Removes a remote Swarm volume."),

        // Ingress routes (local + remote)
        new("GET", "/api/caddy/{name}", "get_ingress_route", "read", "Gets local public HTTPS route diagnostics."),
        new("GET", "/api/agents/{clusterId}/caddy/{name}", "get_ingress_route", "read", "Gets remote public HTTPS route diagnostics."),
        new("POST", "/api/caddy", "set_ingress_route", "write", "Publishes or updates a local HTTPS route."),
        new("POST", "/api/agents/{clusterId}/caddy", "set_ingress_route", "write", "Publishes or updates a remote HTTPS route."),
        new("DELETE", "/api/caddy/{name}", "remove_ingress_route", "write", "Removes a local HTTPS route."),
        new("DELETE", "/api/agents/{clusterId}/caddy/{name}", "remove_ingress_route", "write", "Removes a remote HTTPS route."),

        // Git builds & sources (local + remote)
        new("GET", "/api/builder", "get_builder_status", "read", "Gets Git/Dockerfile builder availability."),
        new("POST", "/api/docker/git-builds/deploy", "deploy_from_git", "write", "Starts a local Git/Dockerfile build & deploy."),
        new("POST", "/api/agents/{clusterId}/docker/git-builds/deploy", "deploy_from_git", "write", "Starts a remote Git/Dockerfile build & deploy."),
        new("GET", "/api/docker/git-builds/{buildId}", "get_git_build", "read", "Gets local build status and bounded output."),
        new("GET", "/api/agents/{clusterId}/docker/git-builds/{buildId}", "get_git_build", "read", "Gets remote build status and bounded output."),
        new("GET", "/api/docker/git-builds/{buildId}/stream", "get_git_build", "read", "Replaced by get_git_build polling snapshot."),
        new("GET", "/api/agents/{clusterId}/docker/git-builds/{buildId}/stream", "get_git_build", "read", "Replaced by get_git_build polling snapshot."),
        new("POST", "/api/docker/git-builds/{buildId}/cancel", "cancel_git_build", "write", "Cancels a local in-progress Git build."),
        new("POST", "/api/agents/{clusterId}/docker/git-builds/{buildId}/cancel", "cancel_git_build", "write", "Cancels a remote in-progress Git build."),
        new("GET", "/api/docker/service/{id}/git-source", "get_git_source", "read", "Gets local application Git source."),
        new("GET", "/api/agents/{clusterId}/docker/service/{id}/git-source", "get_git_source", "read", "Gets remote application Git source."),
        new("PUT", "/api/docker/service/{id}/git-source", "configure_git_source", "write", "Configures local application Git source."),
        new("PUT", "/api/agents/{clusterId}/docker/service/{id}/git-source", "configure_git_source", "write", "Configures remote application Git source."),
        new("DELETE", "/api/docker/service/{id}/git-source", "remove_git_source", "write", "Removes local application Git source."),
        new("DELETE", "/api/agents/{clusterId}/docker/service/{id}/git-source", "remove_git_source", "write", "Removes remote application Git source."),
        new("GET", "/api/docker/service/{id}/builds", "list_git_builds", "read", "Lists local application Git builds."),
        new("GET", "/api/agents/{clusterId}/docker/service/{id}/builds", "list_git_builds", "read", "Lists remote application Git builds."),
        new("POST", "/api/docker/service/{id}/builds", "trigger_git_build", "write", "Triggers a local Git build."),
        new("POST", "/api/agents/{clusterId}/docker/service/{id}/builds", "trigger_git_build", "write", "Triggers a remote Git build."),

        // Registry credentials & internal registry
        new("GET", "/api/registries", "list_registries", "read", "Lists saved container registries (no secrets)."),
        new("POST", "/api/registries", "create_registry", "write", "Creates a saved container registry credential."),
        new("PUT", "/api/registries/{id}", "update_registry", "write", "Updates a saved container registry credential."),
        new("POST", "/api/registries/{id}/validate", "validate_registry", "read", "Validates a saved container registry credential."),
        new("DELETE", "/api/registries/{id}", "remove_registry", "write", "Deletes a saved container registry credential."),
        new("GET", "/api/registries/internal", "get_internal_registry", "read", "Inspects the UnHost-managed internal container registry status, storage, and agent access."),
        new("PUT", "/api/registries/internal", "configure_internal_registry", "write", "Updates UnHost internal container registry settings."),
        new("POST", "/api/registries/internal/provision", "provision_internal_registry", "write", "Provisions, starts, or repairs the UnHost internal container registry."),
        new("POST", "/api/registries/internal/gc", "run_internal_registry_gc", "write", "Runs retention pruning and garbage collection on the UnHost internal container registry."),
        new("POST", "/api/registries/internal/rotate-credentials", "rotate_internal_registry_credentials", "write", "Rotates UnHost internal container registry credentials."),

        // Backups (authenticated operator routes)
        new("POST", "/api/backups/s3/test", "test_s3_connection", "write", "Tests S3 credentials with a write probe."),
        new("GET", "/api/backups/locations", "list_backup_locations", "read", "Lists saved S3 backup locations (no secrets)."),
        new("POST", "/api/backups/locations", "create_backup_location", "write", "Creates a saved S3 backup location."),
        new("PUT", "/api/backups/locations/{id}", "update_backup_location", "write", "Updates a saved S3 backup location."),
        new("POST", "/api/backups/locations/{id}/test", "test_backup_location", "write", "Tests a saved S3 backup location with a write probe."),
        new("DELETE", "/api/backups/locations/{id}", "remove_backup_location", "write", "Deletes a saved S3 backup location."),
        new("GET", "/api/backups/locations/{id}/snapshots", "list_backup_snapshots", "read", "Lists snapshots in a saved backup location."),
        new("POST", "/api/backups/locations/{id}/export", "export_backup", "write", "Exports an encrypted control-plane backup snapshot."),
        new("POST", "/api/backups/locations/{id}/restore", "restore_backup", "write", "Restores control-plane state from a saved snapshot and restarts UnHost."),

        // GitHub Apps & verified push webhooks
        new("POST", "/api/github/apps/manifest", null, null, "Excluded: interactive browser GitHub App Manifest redirect flow."),
        new("GET", "/api/github/apps/callback", null, null, "Excluded: interactive browser callback redirect from GitHub."),
        new("GET", "/api/github/apps/{id}/setup", null, null, "Excluded: interactive browser installation setup redirect from GitHub."),
        new("POST", "/api/webhooks/github/{appId}", null, null, "Excluded: incoming HMAC-verified GitHub webhook receiver."),
        new("GET", "/api/github/apps", "list_github_apps", "read", "Lists connected GitHub Apps and installations."),
        new("GET", "/api/github/apps/{id}", "get_github_app", "read", "Gets a connected GitHub App."),
        new("POST", "/api/github/apps/{id}/sync", "sync_github_app_installations", "write", "Synchronizes installations for a GitHub App."),
        new("DELETE", "/api/github/apps/{id}", "remove_github_app", "write", "Removes an unlinked GitHub App connection."),
        new("GET", "/api/github/apps/{id}/repositories", "list_github_repositories", "read", "Lists repositories accessible to a connected GitHub App."),
        new("GET", "/api/github/apps/{id}/branches", "list_github_branches", "read", "Lists branches for a repository accessible to a GitHub App."),
        new("GET", "/api/github/apps/{id}/dockerfiles", "list_github_dockerfiles", "read", "Discovers Dockerfile paths and suggested build contexts in a GitHub repository."),
        new("GET", "/api/github/apps/{id}/deliveries", "list_github_webhook_deliveries", "read", "Lists recent verified webhook deliveries for a GitHub App.")
    ];
}
