# Remote MCP Server and Operator API Keys

UnHost exposes its public operator surface over Streamable HTTP Model Context Protocol (MCP) at `/mcp`, authenticated by independently revocable operator API keys.

## Connecting Codex (or another HTTP MCP client)

1. Sign in to the UnHost web UI and open **API keys** (`/api-keys`).
2. Create an API key with either:
   - **Read-only (`read`)** — can inspect clusters, applications, logs, deployments, volumes, ingress diagnostics, Git sources/builds, registries, and backup locations/snapshots. Write tools are neither listed nor callable.
   - **Read & write (`write`)** — full operator control including deploying, updating, scaling, restarting, removing, secret management, Git builds, ingress changes, PKI rotation, registry/backup mutations, and Swarm join commands.
3. Copy the generated `unhost_...` bearer token (shown once at creation time).
4. Configure your MCP client to connect to `https://<your-unhost-host>/mcp` with `Authorization: Bearer <token>`.

Example Codex configuration (`~/.codex/config.toml`):

```toml
[mcp_servers.unhost]
url = "https://unhost.example.com/mcp"
bearer_token_env_var = "UNHOST_MCP_TOKEN"
```

```bash
export UNHOST_MCP_TOKEN="unhost_..."
```

## Authentication, Scope Enforcement, and Auditing

- **Separate auth scheme:** `/mcp` uses the `ApiKey` bearer authentication scheme; browser cookies cannot authenticate `/mcp`, and API keys cannot authenticate cookie-protected `/api/*` endpoints (including `/api/api-keys`).
- **Storage & verification:** Raw keys are never stored. UnHost stores a display prefix (`KeyPrefix`) and a SHA-256 hex digest (`KeyHash`).
- **Revocation, expiration, and lockout:** Revoked keys (`RevokedAt != null`), expired keys (`ExpiresAt <= now`), and keys owned by a locked-out operator account are rejected with `401 Unauthorized`.
- **Tool filtering:** `ModelContextProtocol.AspNetCore`'s authorization filters enforce `[Authorize(Policy = "McpWrite")]` on every write tool, omitting write tools from `tools/list` and denying `tools/call` for read-only keys.
- **Write audit logging:** Every write tool invocation (including canceled or failed calls) records a structured audit log entry (`Unhost.API.Mcp.Audit`) containing the tool name, API key ID and name, operator user ID and email, MCP client name (falling back to the HTTP `User-Agent` header in stateless HTTP mode), sanitized non-secret target identifiers (URLs have userinfo, query, and fragment stripped), outcome, and duration, and updates the key's `LastUsedAt` timestamp monotonically. Secret parameters (`value`, `secret`, `secretAccessKey`, `passphrase`, `gitToken`) are never logged.
- **Secrets never returned:** Stored application secrets, container registry passwords/tokens, Git access tokens, S3 secret access keys, and API key secrets are never returned by any MCP tool.

## Tool Catalog

Local and remote Swarm endpoints are collapsed into single tools with an optional `clusterId` parameter (`null`/omitted targets the local Swarm; a cluster ID from `list_clusters` targets a remote agent). Streaming SSE endpoints are replaced by bounded snapshots (`get_application_logs`, `get_git_build`), and raw `DockerServiceSpec` updates are replaced by focused parameters (`update_application`).

### Clusters, Agents, and PKI (`Unhost.API/Mcp/ClusterMcpTools.cs`)

| Tool | Scope | Description |
| --- | --- | --- |
| `list_clusters` | `read` | Unified overview of the local Swarm and all enrolled remote agents. |
| `get_cluster` | `read` | Detailed cluster status, nodes, and ingress health (local or remote). |
| `ping_agent` | `read` | Measures round-trip latency to a connected remote agent. |
| `get_agent_pki_status` | `read` | Inspects agent mTLS CA rotation phase, server cert SANs, and agent convergence. |
| `init_swarm` | `write` | Initializes Docker Swarm and Caddy ingress on local or remote host. |
| `import_local_swarm` | `write` | Imports an existing local Swarm manager and ensures Caddy ingress is set up. |
| `setup_remote_ingress` | `write` | Configures or repairs Caddy ingress on a remote agent cluster. |
| `get_join_commands` | `write` | Returns `docker swarm join` commands for worker/manager nodes (local or remote). |
| `create_agent_token` | `write` | Issues a one-time enrollment token and CA bundle for a new remote agent. |
| `revoke_agent` | `write` | Revokes and disconnects a remote agent (destructive). |
| `delete_revoked_agent` | `write` | Deletes a previously revoked remote agent record (destructive). |
| `manage_agent_pki` | `write` | Performs `renew_server_certificate`, `stage_next_ca`, `promote_next_ca`, or `retire_previous_ca`. |

### Applications, Settings, Secrets, and Deployments (`Unhost.API/Mcp/ApplicationMcpTools.cs`)

| Tool | Scope | Description |
| --- | --- | --- |
| `list_applications` | `read` | Lists managed applications and external Swarm services (local or remote). |
| `inspect_application` | `read` | Detailed status, tasks, env vars, secret metadata, storage, Git source, and deployments. |
| `get_application_logs` | `read` | Bounded snapshot of recent stdout/stderr logs (up to 500 lines / 32 KiB). |
| `list_deployments` | `read` | Lists deployment history and last-working deployment for an application. |
| `get_deployment` | `read` | Gets a specific deployment snapshot and rollout status. |
| `deploy_application` | `write` | Deploys a new container application using optional saved `registryCredentialId`. |
| `update_application` | `write` | Updates image, replicas, command/args, or registry credential, or rolls back (`rollback=true`). |
| `scale_application` | `write` | Scales replica count. |
| `restart_application` | `write` | Performs a rolling restart (auto-generates idempotency key if omitted). |
| `remove_application` | `write` | Permanently removes a managed application and its Swarm service (destructive). |
| `update_application_env` | `write` | Replaces non-secret environment variables. |
| `update_application_volumes` | `write` | Replaces named volume mounts and storage node pinning. |
| `manage_application_secret` | `write` | Creates, rotates, or removes a Docker Swarm secret (`action`: `create` \| `rotate` \| `remove`). |
| `redeploy_deployment` | `write` | Redeploys or rolls back to a historical deployment snapshot. |

### Volumes (`Unhost.API/Mcp/VolumeMcpTools.cs`)

| Tool | Scope | Description |
| --- | --- | --- |
| `list_volumes` | `read` | Lists managed Swarm named volumes (local or remote). |
| `create_volume` | `write` | Creates a node-pinned Swarm named volume. |
| `remove_volume` | `write` | Removes an unattached volume (or forgets UnHost tracking with `forgetOnly=true`). |

### Public Ingress Routes (`Unhost.API/Mcp/IngressMcpTools.cs`)

| Tool | Scope | Description |
| --- | --- | --- |
| `get_ingress_route` | `read` | Gets public HTTPS route status and live DNS/port/TLS diagnostics. |
| `set_ingress_route` | `write` | Publishes or updates a public HTTPS Caddy route. |
| `remove_ingress_route` | `write` | Removes a public HTTPS Caddy route. |

### Git Builds (`Unhost.API/Mcp/GitBuildMcpTools.cs`)

| Tool | Scope | Description |
| --- | --- | --- |
| `get_builder_status` | `read` | Checks whether the Git/Dockerfile builder is configured and reachable. |
| `get_git_source` | `read` | Gets an application's configured Git source (without stored tokens). |
| `list_git_builds` | `read` | Lists recent Git builds for an application. |
| `get_git_build` | `read` | Polls build status, stage, commit, error, and bounded trailing logs. |
| `deploy_from_git` | `write` | Starts building a new application from a Git repository and Dockerfile. |
| `configure_git_source` | `write` | Creates or updates an application's Git source. |
| `remove_git_source` | `write` | Removes an application's Git source. |
| `trigger_git_build` | `write` | Triggers a new Git build and deploy for an existing application. |
| `cancel_git_build` | `write` | Cancels an in-progress Git build. |

### GitHub Apps & Push Webhooks (`Unhost.API/Mcp/GitHubMcpTools.cs`)

| Tool | Scope | Description |
| --- | --- | --- |
| `list_github_apps` | `read` | Lists connected GitHub Apps, synced installations, webhook URLs, and linked counts (no secrets). |
| `get_github_app` | `read` | Gets details for a connected GitHub App. |
| `list_github_repositories` | `read` | Lists repositories accessible to a connected GitHub App. |
| `list_github_branches` | `read` | Lists branches for a repository accessible to a GitHub App installation. |
| `list_github_dockerfiles` | `read` | Discovers Dockerfile paths and suggested build contexts in a GitHub repository branch. |
| `list_github_webhook_deliveries` | `read` | Lists recent verified GitHub webhook deliveries processed for a GitHub App. |
| `sync_github_app_installations` | `write` | Synchronizes installations from GitHub for a connected GitHub App. |
| `remove_github_app` | `write` | Removes an unlinked GitHub App connection (destructive). |

### Container Registries (`Unhost.API/Mcp/RegistryMcpTools.cs`)

| Tool | Scope | Description |
| --- | --- | --- |
| `list_registries` | `read` | Lists saved container registries (no secrets). |
| `validate_registry` | `read` | Tests authentication for a saved registry credential. |
| `create_registry` | `write` | Validates and saves a new container registry credential. |
| `update_registry` | `write` | Updates a saved container registry credential. |
| `remove_registry` | `write` | Removes an unused registry credential. |
| `get_internal_registry` | `read` | Inspects the UnHost-managed internal container registry status, storage usage, and agent access. |
| `configure_internal_registry` | `write` | Updates internal container registry settings (enable/disable, port, optional HTTPS domain, retention, GC schedule). |
| `provision_internal_registry` | `write` | Provisions, starts, or repairs the UnHost-managed internal container registry container and Caddy route. |
| `run_internal_registry_gc` | `write` | Prunes expired unreferenced manifests (protecting active and rollback digests) and runs garbage collection. |
| `rotate_internal_registry_credentials` | `write` | Rotates internal registry credentials and reloads registry authentication. |

### Control-Plane Backups (`Unhost.API/Mcp/BackupMcpTools.cs`)

| Tool | Scope | Description |
| --- | --- | --- |
| `list_backup_locations` | `read` | Lists saved S3 backup locations (no secrets). |
| `list_backup_snapshots` | `read` | Lists encrypted backup snapshots in a saved location. |
| `test_s3_connection` | `write` | Tests S3 bucket connectivity and write access. |
| `create_backup_location` | `write` | Tests and saves a new S3 backup location. |
| `update_backup_location` | `write` | Updates a saved S3 backup location. |
| `test_backup_location` | `write` | Tests connectivity and write access for a saved backup location. |
| `remove_backup_location` | `write` | Removes a saved backup location (does not delete S3 objects). |
| `export_backup` | `write` | Exports an encrypted control-plane backup archive to S3. |
| `restore_backup` | `write` | Stages a restore from a saved S3 snapshot and triggers an UnHost restart (destructive). |

## Checkable Endpoint-to-Tool Mapping

`Unhost.API/Mcp/McpToolCatalog.cs` maintains an authoritative mapping from every HTTP route under `/api/*` to its corresponding MCP tool (or explicit exclusion reason). Integration tests in `Unhost.Tests/Integration/McpApiTests.cs` inspect ASP.NET Core's live `EndpointDataSource` and fail if any new `/api/*` endpoint is added without being mapped or explicitly excluded in `McpToolCatalog`, or if any tool listed in `McpToolCatalog` does not match the registered MCP server tools and scope policies.

### Intentionally Excluded Endpoints

- Browser auth & setup: `POST /api/auth/setup`, `POST /api/auth/login`, `GET /api/auth/me`, `POST /api/auth/logout`
- Health / readiness probe: `GET /api/status`
- API key lifecycle (cookie-only so a leaked MCP key cannot mint or revoke keys): `/api/api-keys*`
- Uninitialized bootstrap restore: `POST /api/backups/restore/snapshots`, `POST /api/backups/restore`
- GitHub App Manifest browser redirects & incoming HMAC-verified push webhooks: `POST /api/github/apps/manifest`, `GET /api/github/apps/callback`, `GET /api/github/apps/{id}/setup`, `POST /api/webhooks/github/{appId}`
- Raw `X-Registry-Auth` header passthrough (MCP tools reference saved `registryCredentialId` entries instead)
