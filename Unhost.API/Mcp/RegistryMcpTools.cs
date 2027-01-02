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

    [McpServerTool(Name = "get_internal_registry", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Inspects the UnHost-managed internal container registry status, endpoint, Caddy HTTPS route state, storage usage, retention policy, and remote agent access readiness.")]
    public static Task<CallToolResult> GetInternalRegistry(
        InternalRegistryService internalRegistry,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var status = await internalRegistry.GetStatusAsync(includeDiskUsage: true, cancellationToken);
            return McpToolExecution.Ok(status, McpJsonSerializerContext.Default.InternalRegistryStatusResponse);
        }, cancellationToken);

    [McpServerTool(Name = "configure_internal_registry", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Updates configuration for the UnHost-managed internal container registry (enable/disable, local port, optional HTTPS domain via Caddy, retention keep count, and scheduled GC).")]
    public static Task<CallToolResult> ConfigureInternalRegistry(
        InternalRegistryService internalRegistry,
        [Description("Enable or disable the internal container registry.")] bool? enabled = null,
        [Description("Loopback port for the internal registry (1024-65535, default 5050).")] int? localPort = null,
        [Description("Optional DNS hostname for HTTPS access across all clusters (e.g. 'registry.example.com').")] string? publicHostname = null,
        [Description("Set true to clear the configured public HTTPS hostname and return to loopback + agent gRPC tunnel mode.")] bool clearPublicHostname = false,
        [Description("When true and publicHostname is set, automatically manage the Caddy HTTPS route on the control-plane Swarm.")] bool? manageCaddyRoute = null,
        [Description("Number of recent build images to retain per application (1-100, default 5). Active and rollback digests are always protected.")] int? retentionKeepCount = null,
        [Description("Enable or disable scheduled background garbage collection.")] bool? autoGcEnabled = null,
        [Description("Scheduled garbage collection interval in hours (1-168, default 24).")] int? gcIntervalHours = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var updated = await internalRegistry.UpdateSettingsAsync(
                new UpdateInternalRegistryRequest(
                    enabled,
                    localPort,
                    publicHostname,
                    clearPublicHostname,
                    manageCaddyRoute,
                    retentionKeepCount,
                    autoGcEnabled,
                    gcIntervalHours),
                cancellationToken);
            return McpToolExecution.Ok(updated, McpJsonSerializerContext.Default.InternalRegistryStatusResponse);
        }, cancellationToken);

    [McpServerTool(Name = "provision_internal_registry", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Provisions, starts, or repairs the UnHost-managed internal container registry container (and Caddy route when configured).")]
    public static Task<CallToolResult> ProvisionInternalRegistry(
        InternalRegistryService internalRegistry,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var status = await internalRegistry.ProvisionOrRepairAsync(cancellationToken);
            return McpToolExecution.Ok(status, McpJsonSerializerContext.Default.InternalRegistryStatusResponse);
        }, cancellationToken);

    [McpServerTool(Name = "run_internal_registry_gc", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Prunes expired unreferenced build manifests from the UnHost internal container registry (protecting active and rollback-eligible digests) and runs registry garbage collection to reclaim disk space.")]
    public static Task<CallToolResult> RunInternalRegistryGc(
        InternalRegistryService internalRegistry,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var result = await internalRegistry.RunGarbageCollectionAsync(isScheduled: false, cancellationToken);
            return McpToolExecution.Ok(result!, McpJsonSerializerContext.Default.InternalRegistryGcResponse);
        }, cancellationToken);

    [McpServerTool(Name = "rotate_internal_registry_credentials", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Rotates the UnHost-managed internal container registry authentication password and reloads the registry container.")]
    public static Task<CallToolResult> RotateInternalRegistryCredentials(
        InternalRegistryService internalRegistry,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var status = await internalRegistry.RotateCredentialsAsync(cancellationToken);
            return McpToolExecution.Ok(status, McpJsonSerializerContext.Default.InternalRegistryStatusResponse);
        }, cancellationToken);
}
