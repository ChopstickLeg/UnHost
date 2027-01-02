using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Unhost.Application;

namespace Unhost.API.Mcp;

[McpServerToolType]
public sealed class GitHubMcpTools
{
    [McpServerTool(Name = "list_github_apps", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists connected GitHub Apps, their synced installations, webhook URLs, and linked application counts (never returns private keys or webhook secrets).")]
    public static Task<CallToolResult> ListGitHubApps(
        GitHubApps apps,
        CancellationToken cancellationToken) =>
        McpToolExecution.RunAsync(async () =>
        {
            var list = await apps.ListAsync(cancellationToken);
            return McpToolExecution.Ok(list, McpJsonSerializerContext.Default.GitHubAppConnectionResponseArray);
        }, cancellationToken);

    [McpServerTool(Name = "get_github_app", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Gets details for a connected GitHub App including its webhook URL and synced installations.")]
    public static Task<CallToolResult> GetGitHubApp(
        GitHubApps apps,
        [Description("UnHost GitHub App connection ID from list_github_apps.")] string id,
        CancellationToken cancellationToken) =>
        McpToolExecution.RunAsync(async () =>
        {
            var item = await apps.GetAsync(id, cancellationToken);
            return McpToolExecution.Ok(item, McpJsonSerializerContext.Default.GitHubAppConnectionResponse);
        }, cancellationToken);

    [McpServerTool(Name = "sync_github_app_installations", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Refreshes the list of GitHub account/organization installations for a connected GitHub App.")]
    public static Task<CallToolResult> SyncGitHubAppInstallations(
        GitHubApps apps,
        [Description("UnHost GitHub App connection ID from list_github_apps.")] string id,
        CancellationToken cancellationToken) =>
        McpToolExecution.RunAsync(async () =>
        {
            var updated = await apps.SyncInstallationsAsync(id, cancellationToken);
            return McpToolExecution.Ok(updated, McpJsonSerializerContext.Default.GitHubAppConnectionResponse);
        }, cancellationToken);

    [McpServerTool(Name = "remove_github_app", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Removes a connected GitHub App from UnHost when no applications are linked to it.")]
    public static Task<CallToolResult> RemoveGitHubApp(
        GitHubApps apps,
        [Description("UnHost GitHub App connection ID from list_github_apps.")] string id,
        CancellationToken cancellationToken) =>
        McpToolExecution.RunAsync(async () =>
        {
            await apps.RemoveAsync(id, cancellationToken);
            return McpToolExecution.Ok(
                new McpActionResultResponse(true, $"Removed GitHub App connection '{id}'.", Resource: id),
                McpJsonSerializerContext.Default.McpActionResultResponse);
        }, cancellationToken);

    [McpServerTool(Name = "list_github_repositories", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Lists GitHub repositories accessible to a connected GitHub App (optionally filtered to one installation).")]
    public static Task<CallToolResult> ListGitHubRepositories(
        GitHubApps apps,
        [Description("UnHost GitHub App connection ID from list_github_apps.")] string id,
        [Description("Optional GitHub installation ID to filter repositories.")] long? installationId = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var repos = await apps.ListRepositoriesAsync(id, installationId, cancellationToken);
            return McpToolExecution.Ok(repos, McpJsonSerializerContext.Default.GitHubRepositoryResponseArray);
        }, cancellationToken);

    [McpServerTool(Name = "list_github_branches", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Lists branches for a repository accessible to a connected GitHub App installation.")]
    public static Task<CallToolResult> ListGitHubBranches(
        GitHubApps apps,
        [Description("UnHost GitHub App connection ID from list_github_apps.")] string id,
        [Description("GitHub installation ID that grants access to the repository.")] long installationId,
        [Description("Full repository name in 'owner/repo' format.")] string repository,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var branches = await apps.ListBranchesAsync(id, installationId, repository, cancellationToken);
            return McpToolExecution.Ok(branches, McpJsonSerializerContext.Default.GitHubBranchResponseArray);
        }, cancellationToken);

    [McpServerTool(Name = "list_github_dockerfiles", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Discovers Dockerfile paths and suggested build contexts in a repository branch accessible to a connected GitHub App installation.")]
    public static Task<CallToolResult> ListGitHubDockerfiles(
        GitHubApps apps,
        [Description("UnHost GitHub App connection ID from list_github_apps.")] string id,
        [Description("GitHub installation ID that grants access to the repository.")] long installationId,
        [Description("Full repository name in 'owner/repo' format.")] string repository,
        [Description("Optional Git branch, tag, or commit ref (defaults to repository HEAD).")] string? gitRef = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var discovered = await apps.ListDockerfilesAsync(id, installationId, repository, gitRef, cancellationToken);
            return McpToolExecution.Ok(discovered, McpJsonSerializerContext.Default.GitHubDockerfileListResponse);
        }, cancellationToken);

    [McpServerTool(Name = "list_github_webhook_deliveries", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists recent verified GitHub webhook deliveries processed for a connected GitHub App.")]
    public static Task<CallToolResult> ListGitHubWebhookDeliveries(
        GitHubApps apps,
        [Description("UnHost GitHub App connection ID from list_github_apps.")] string id,
        [Description("Maximum number of recent deliveries to return (1-200, default 50).")] int limit = 50,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var deliveries = await apps.ListWebhookDeliveriesAsync(id, limit, cancellationToken);
            return McpToolExecution.Ok(deliveries, McpJsonSerializerContext.Default.GitHubWebhookDeliveryResponseArray);
        }, cancellationToken);
}
