using System.ComponentModel;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Unhost.Application;
using Unhost.Application.Models.DTO.Request;

namespace Unhost.API.Mcp;

[McpServerToolType]
public sealed class GitBuildMcpTools
{
    private const int DefaultLogTailLines = 100;
    private const int MaxLogTailLines = 500;
    private const int MaxLogTailBytes = 32 * 1024;

    [McpServerTool(Name = "get_builder_status", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Checks whether the Git/Dockerfile image builder is enabled, configured, and reachable.")]
    public static Task<CallToolResult> GetBuilderStatus(
        GitBuilds builds,
        CancellationToken cancellationToken) =>
        McpToolExecution.RunAsync(async () =>
        {
            var status = await builds.GetBuilderStatusAsync(cancellationToken);
            return McpToolExecution.Ok(status, McpJsonSerializerContext.Default.BuilderStatusResponse);
        }, cancellationToken);

    [McpServerTool(Name = "deploy_from_git", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Starts building a Dockerfile from a Git repository, pushing it to a container registry, and deploying a new application. Returns a build ID to poll with get_git_build.")]
    public static Task<CallToolResult> DeployFromGit(
        McpClusterResolver resolver,
        GitBuilds builds,
        [Description("Lowercase application name (up to 63 chars).")] string name,
        [Description("Optional custom target image repository to push the built image (e.g. 'ghcr.io/org/app'). Omit to use the UnHost-managed internal registry automatically.")] string? targetRepository = null,
        [Description("HTTPS Git repository URL (required unless gitHubAppId is provided).")] string? repositoryUrl = null,
        [Description("Application kind: 'web' (default) or 'worker'.")] string kind = "web",
        [Description("Desired replica count (default 1).")] ulong replicas = 1,
        [Description("Git branch, tag, or commit ref (defaults to repository default branch if omitted).")] string? gitRef = null,
        [Description("Relative path to Dockerfile (default 'Dockerfile').")] string? dockerfilePath = null,
        [Description("Relative build context directory (default '.').")] string? buildContext = null,
        [Description("Saved registry credential ID from list_registries for pushing/pulling the built image.")] string? registryCredentialId = null,
        [Description("Optional Git username for private repositories.")] string? gitUsername = null,
        [Description("Optional Git access token for private repositories (write-only; never returned).")] string? gitToken = null,
        [Description("Optional initial non-secret environment variables.")] EnvironmentVariableInput[]? environmentVariables = null,
        [Description("Optional initial Docker Swarm secrets (write-only; never returned).")] InitialSecretInput[]? secrets = null,
        [Description("Optional Swarm storage node ID when attaching named volumes.")] string? storageNodeId = null,
        [Description("Optional named volume mounts.")] VolumeMountInput[]? volumes = null,
        [Description("Optional connected GitHub App ID from list_github_apps.")] string? gitHubAppId = null,
        [Description("Optional GitHub App installation ID when linking a GitHub App repository.")] long? gitHubInstallationId = null,
        [Description("Optional GitHub numeric repository ID when linking a GitHub App repository.")] long? gitHubRepositoryId = null,
        [Description("Optional GitHub repository full name ('owner/repo') when linking a GitHub App repository.")] string? gitHubRepositoryFullName = null,
        [Description("When true (and linked to a GitHub App), automatically build and deploy on verified GitHub push webhooks.")] bool autoDeployEnabled = false,
        [Description("Branch name watched for automatic GitHub push deployments (defaults to gitRef).")] string? autoDeployBranch = null,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: false, cancellationToken);
            var request = new CreateGitApplicationRequest(
                name,
                kind,
                replicas,
                repositoryUrl,
                gitRef,
                dockerfilePath,
                buildContext,
                targetRepository,
                registryCredentialId,
                gitUsername,
                gitToken,
                environmentVariables,
                secrets,
                storageNodeId,
                volumes,
                gitHubAppId,
                gitHubInstallationId,
                gitHubRepositoryId,
                gitHubRepositoryFullName,
                autoDeployEnabled,
                autoDeployBranch);
            var created = await builds.StartNewApplicationBuildAsync(
                cluster.Applications,
                cluster.SwarmId,
                cluster.ClusterId,
                request,
                cancellationToken);
            return McpToolExecution.Ok(created, McpJsonSerializerContext.Default.GitBuildResponse);
        }, cancellationToken);

    [McpServerTool(Name = "get_git_source", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Gets the saved Git repository source configuration for an application (never returns stored Git tokens).")]
    public static Task<CallToolResult> GetGitSource(
        McpClusterResolver resolver,
        GitBuilds builds,
        [Description("Application name or Swarm service ID.")] string application,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: true, cancellationToken);
            var serviceId = await resolver.ResolveServiceIdAsync(cluster, application, cancellationToken);
            var source = await builds.GetGitSourceAsync(cluster.Applications, cluster.SwarmId, serviceId, cancellationToken);
            if (source is null)
                return McpToolExecution.Error($"No Git source is configured for application '{application}'.");

            return McpToolExecution.Ok(source, McpJsonSerializerContext.Default.ApplicationGitSourceResponse);
        }, cancellationToken);

    [McpServerTool(Name = "configure_git_source", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Creates or updates the Git repository and Dockerfile build configuration for an existing managed application.")]
    public static Task<CallToolResult> ConfigureGitSource(
        McpClusterResolver resolver,
        GitBuilds builds,
        [Description("Application name or Swarm service ID.")] string application,
        [Description("Optional custom target image repository (e.g. 'ghcr.io/org/app'). Omit to use the UnHost-managed internal registry automatically.")] string? targetRepository = null,
        [Description("HTTPS Git repository URL (required unless gitHubAppId is provided).")] string? repositoryUrl = null,
        [Description("Default Git branch or ref.")] string? defaultRef = null,
        [Description("Relative path to Dockerfile (default 'Dockerfile').")] string? dockerfilePath = null,
        [Description("Relative build context directory (default '.').")] string? buildContext = null,
        [Description("Optional saved registry credential ID from list_registries.")] string? registryCredentialId = null,
        [Description("Optional Git username for private repositories.")] string? gitUsername = null,
        [Description("Optional Git access token for private repositories (write-only; never returned).")] string? gitToken = null,
        [Description("When true, clears any stored Git credentials for this application.")] bool clearGitCredentials = false,
        [Description("Optional connected GitHub App ID from list_github_apps.")] string? gitHubAppId = null,
        [Description("Optional GitHub App installation ID when linking a GitHub App repository.")] long? gitHubInstallationId = null,
        [Description("Optional GitHub numeric repository ID when linking a GitHub App repository.")] long? gitHubRepositoryId = null,
        [Description("Optional GitHub repository full name ('owner/repo') when linking a GitHub App repository.")] string? gitHubRepositoryFullName = null,
        [Description("When true (and linked to a GitHub App), automatically build and deploy on verified GitHub push webhooks.")] bool autoDeployEnabled = false,
        [Description("Branch name watched for automatic GitHub push deployments (defaults to defaultRef).")] string? autoDeployBranch = null,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: false, cancellationToken);
            var serviceId = await resolver.ResolveServiceIdAsync(cluster, application, cancellationToken);
            var request = new UpsertApplicationGitSourceRequest(
                repositoryUrl,
                defaultRef,
                dockerfilePath,
                buildContext,
                targetRepository,
                registryCredentialId,
                gitUsername,
                gitToken,
                clearGitCredentials,
                gitHubAppId,
                gitHubInstallationId,
                gitHubRepositoryId,
                gitHubRepositoryFullName,
                autoDeployEnabled,
                autoDeployBranch);
            var saved = await builds.UpsertGitSourceAsync(cluster.Applications, cluster.SwarmId, serviceId, request, cancellationToken);
            return McpToolExecution.Ok(saved, McpJsonSerializerContext.Default.ApplicationGitSourceResponse);
        }, cancellationToken);

    [McpServerTool(Name = "remove_git_source", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Removes the configured Git build source from an application (the running application is unaffected).")]
    public static Task<CallToolResult> RemoveGitSource(
        McpClusterResolver resolver,
        GitBuilds builds,
        [Description("Application name or Swarm service ID.")] string application,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: false, cancellationToken);
            var serviceId = await resolver.ResolveServiceIdAsync(cluster, application, cancellationToken);
            await builds.RemoveGitSourceAsync(cluster.Applications, cluster.SwarmId, serviceId, cancellationToken);
            return McpToolExecution.Ok(
                new McpActionResultResponse(true, $"Removed Git source for application '{application}'.", cluster.ClusterId, cluster.SwarmId, application),
                McpJsonSerializerContext.Default.McpActionResultResponse);
        }, cancellationToken);

    [McpServerTool(Name = "list_git_builds", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists recent Git build history (status, stage, commit, image reference, and errors) for an application.")]
    public static Task<CallToolResult> ListGitBuilds(
        McpClusterResolver resolver,
        GitBuilds builds,
        [Description("Application name or Swarm service ID.")] string application,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: true, cancellationToken);
            var serviceId = await resolver.ResolveServiceIdAsync(cluster, application, cancellationToken);
            var list = await builds.ListBuildsAsync(cluster.Applications, cluster.SwarmId, serviceId, cancellationToken);
            return McpToolExecution.Ok(list, McpJsonSerializerContext.Default.GitBuildSummaryResponseArray);
        }, cancellationToken);

    [McpServerTool(Name = "trigger_git_build", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Triggers a new Git build and rolling deploy for an application that has a configured Git source. Poll progress with get_git_build.")]
    public static Task<CallToolResult> TriggerGitBuild(
        McpClusterResolver resolver,
        GitBuilds builds,
        [Description("Application name or Swarm service ID.")] string application,
        [Description("Optional Git branch, tag, or commit ref override (defaults to the application's configured defaultRef).")] string? gitRef = null,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var cluster = await resolver.ResolveAsync(clusterId, isReadOnly: false, cancellationToken);
            var serviceId = await resolver.ResolveServiceIdAsync(cluster, application, cancellationToken);
            var created = await builds.StartExistingApplicationBuildAsync(
                cluster.Applications,
                cluster.SwarmId,
                cluster.ClusterId,
                serviceId,
                new TriggerGitBuildRequest(gitRef),
                cancellationToken);
            return McpToolExecution.Ok(created, McpJsonSerializerContext.Default.GitBuildResponse);
        }, cancellationToken);

    [McpServerTool(Name = "get_git_build", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Gets the current status, stage, commit, error, and a bounded tail of build logs for a Git build. Use this to poll builds started by deploy_from_git or trigger_git_build.")]
    public static Task<CallToolResult> GetGitBuild(
        McpClusterResolver resolver,
        GitBuilds builds,
        [Description("Git build ID from deploy_from_git, trigger_git_build, or list_git_builds.")] string buildId,
        [Description("Maximum number of trailing log lines to return (1-500, default 100).")] int tailLines = DefaultLogTailLines,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var swarmId = await resolver.ResolveSwarmIdForBuildCoordinatorAsync(clusterId, buildId, cancellationToken);
            var build = await builds.GetBuildAsync(swarmId, buildId, cancellationToken);
            var clampedTail = Math.Clamp(tailLines, 1, MaxLogTailLines);
            var (tailedLogs, totalLines, truncated) = TailLogs(build.Logs, clampedTail, MaxLogTailBytes);
            var snapshot = new McpGitBuildSnapshotResponse(
                build with { Logs = tailedLogs, LogTruncated = build.LogTruncated || truncated },
                build.LogTruncated || truncated,
                totalLines);
            return McpToolExecution.Ok(snapshot, McpJsonSerializerContext.Default.McpGitBuildSnapshotResponse);
        }, cancellationToken);

    [McpServerTool(Name = "cancel_git_build", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Cancels an in-progress Git build.")]
    public static Task<CallToolResult> CancelGitBuild(
        McpClusterResolver resolver,
        GitBuilds builds,
        [Description("Git build ID to cancel.")] string buildId,
        [Description("Remote cluster ID from list_clusters. Omit or pass null for the local Swarm.")] string? clusterId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var swarmId = await resolver.ResolveSwarmIdForBuildCoordinatorAsync(clusterId, buildId, cancellationToken);
            var canceled = await builds.CancelBuildAsync(swarmId, buildId, cancellationToken);
            return McpToolExecution.Ok(canceled, McpJsonSerializerContext.Default.GitBuildResponse);
        }, cancellationToken);

    private static (string Logs, int TotalLines, bool Truncated) TailLogs(string logs, int maxLines, int maxBytes)
    {
        if (string.IsNullOrEmpty(logs))
            return (string.Empty, 0, false);

        var trimmed = logs.EndsWith('\n')
            ? (logs.EndsWith("\r\n", StringComparison.Ordinal) ? logs[..^2] : logs[..^1])
            : logs;
        if (trimmed.Length == 0)
            return (string.Empty, 0, false);

        var allLines = trimmed.Split('\n');
        var totalLines = allLines.Length;
        var truncated = totalLines > maxLines;
        var start = Math.Max(0, totalLines - maxLines);

        var selected = new List<string>(totalLines - start);
        var byteCount = 0;
        for (var i = totalLines - 1; i >= start; i--)
        {
            var line = allLines[i];
            var lineBytes = Encoding.UTF8.GetByteCount(line) + (selected.Count > 0 ? 1 : 0);
            if (byteCount + lineBytes > maxBytes)
            {
                truncated = true;
                break;
            }
            byteCount += lineBytes;
            selected.Add(line);
        }

        selected.Reverse();
        return (string.Join('\n', selected), totalLines, truncated);
    }
}
