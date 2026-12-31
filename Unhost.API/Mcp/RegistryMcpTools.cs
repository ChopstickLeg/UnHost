using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Unhost.Application;
using Unhost.Application.Models.DTO.Request;

namespace Unhost.API.Mcp;

[McpServerToolType]
public sealed class RegistryMcpTools
{
    [McpServerTool(Name = "list_registries", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists saved container registry credentials (metadata and usage counts only; stored passwords/tokens are never returned).")]
    public static Task<CallToolResult> ListRegistries(
        RegistryCredentials registries,
        CancellationToken cancellationToken) =>
        McpToolExecution.RunAsync(async () =>
        {
            var items = await registries.ListAsync(cancellationToken);
            return McpToolExecution.Ok(items, McpJsonSerializerContext.Default.RegistryCredentialResponseArray);
        }, cancellationToken);

    [McpServerTool(Name = "create_registry", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Validates and saves a new container registry credential for pulling/pushing private images.")]
    public static Task<CallToolResult> CreateRegistry(
        RegistryCredentials registries,
        [Description("Unique friendly name for the credential.")] string name,
        [Description("Registry server address (e.g. 'ghcr.io' or 'docker.io').")] string serverAddress,
        [Description("Registry username.")] string username,
        [Description("Registry password or access token (write-only; never returned).")] string secret,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var created = await registries.CreateAsync(
                new CreateRegistryCredentialRequest(name, serverAddress, username, secret),
                cancellationToken);
            return McpToolExecution.Ok(created, McpJsonSerializerContext.Default.RegistryCredentialResponse);
        }, cancellationToken);

    [McpServerTool(Name = "update_registry", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Updates a saved container registry credential. Re-supply secret when changing serverAddress or username.")]
    public static Task<CallToolResult> UpdateRegistry(
        RegistryCredentials registries,
        [Description("Registry credential ID from list_registries.")] string id,
        [Description("Updated friendly name.")] string name,
        [Description("Registry server address.")] string serverAddress,
        [Description("Registry username.")] string username,
        [Description("Optional new password or access token (required if serverAddress or username changed).")] string? secret = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var updated = await registries.UpdateAsync(
                id,
                new UpdateRegistryCredentialRequest(name, serverAddress, username, secret),
                cancellationToken);
            return McpToolExecution.Ok(updated, McpJsonSerializerContext.Default.RegistryCredentialResponse);
        }, cancellationToken);

    [McpServerTool(Name = "validate_registry", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Tests authentication against the upstream container registry using a saved registry credential.")]
    public static Task<CallToolResult> ValidateRegistry(
        RegistryCredentials registries,
        [Description("Registry credential ID from list_registries.")] string id,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var outcome = await registries.ValidateAsync(id, cancellationToken);
            return McpToolExecution.Ok(outcome, McpJsonSerializerContext.Default.RegistryValidationResponse);
        }, cancellationToken);

    [McpServerTool(Name = "remove_registry", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Deletes an unused saved container registry credential.")]
    public static Task<CallToolResult> RemoveRegistry(
        RegistryCredentials registries,
        [Description("Registry credential ID from list_registries.")] string id,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            await registries.RemoveAsync(id, cancellationToken);
            return McpToolExecution.Ok(
                new McpActionResultResponse(true, $"Removed registry credential '{id}'.", Resource: id),
                McpJsonSerializerContext.Default.McpActionResultResponse);
        }, cancellationToken);
}
