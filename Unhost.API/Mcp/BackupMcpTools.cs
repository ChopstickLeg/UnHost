using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Unhost.Application;
using Unhost.Application.Models.DTO.Request;

namespace Unhost.API.Mcp;

[McpServerToolType]
public sealed class BackupMcpTools
{
    [McpServerTool(Name = "list_backup_locations", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists saved S3 backup locations (metadata only; secret access keys are never returned).")]
    public static Task<CallToolResult> ListBackupLocations(
        BackupLocations backups,
        CancellationToken cancellationToken) =>
        McpToolExecution.RunAsync(async () =>
        {
            var locations = await backups.ListAsync(cancellationToken);
            return McpToolExecution.Ok(locations, McpJsonSerializerContext.Default.BackupLocationResponseArray);
        }, cancellationToken);

    [McpServerTool(Name = "test_s3_connection", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Tests S3-compatible bucket connectivity and write access before saving a backup location.")]
    public static Task<CallToolResult> TestS3Connection(
        BackupLocations backups,
        [Description("S3 bucket name.")] string bucket,
        [Description("S3 region (e.g. 'us-east-1' or 'auto').")] string region,
        [Description("S3 access key ID.")] string accessKeyId,
        [Description("S3 secret access key (write-only; never returned).")] string secretAccessKey,
        [Description("Optional custom S3 endpoint URL for S3-compatible providers.")] string? endpointUrl = null,
        [Description("Optional object key prefix inside the bucket.")] string? prefix = null,
        [Description("Use path-style S3 URLs instead of virtual-hosted style.")] bool forcePathStyle = false,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var result = await backups.TestConnectionAsync(
                new TestS3ConnectionRequest(bucket, region, endpointUrl, prefix, accessKeyId, secretAccessKey, forcePathStyle),
                cancellationToken);
            return McpToolExecution.Ok(result, McpJsonSerializerContext.Default.S3ConnectionTestResponse);
        }, cancellationToken);

    [McpServerTool(Name = "create_backup_location", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Tests and saves a new S3 backup location for encrypted control-plane backups.")]
    public static Task<CallToolResult> CreateBackupLocation(
        BackupLocations backups,
        [Description("Unique name for the backup location.")] string name,
        [Description("S3 bucket name.")] string bucket,
        [Description("S3 region.")] string region,
        [Description("S3 access key ID.")] string accessKeyId,
        [Description("S3 secret access key (write-only; never returned).")] string secretAccessKey,
        [Description("Optional custom S3 endpoint URL.")] string? endpointUrl = null,
        [Description("Optional object key prefix.")] string? prefix = null,
        [Description("Use path-style S3 URLs.")] bool forcePathStyle = false,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var created = await backups.CreateAsync(
                new CreateBackupLocationRequest(name, bucket, region, endpointUrl, prefix, accessKeyId, secretAccessKey, forcePathStyle),
                cancellationToken);
            return McpToolExecution.Ok(created, McpJsonSerializerContext.Default.BackupLocationResponse);
        }, cancellationToken);

    [McpServerTool(Name = "update_backup_location", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Updates a saved S3 backup location. Re-supply secretAccessKey when changing bucket, region, endpointUrl, accessKeyId, or forcePathStyle.")]
    public static Task<CallToolResult> UpdateBackupLocation(
        BackupLocations backups,
        [Description("Backup location ID from list_backup_locations.")] string id,
        [Description("Updated location name.")] string name,
        [Description("S3 bucket name.")] string bucket,
        [Description("S3 region.")] string region,
        [Description("S3 access key ID.")] string accessKeyId,
        [Description("Optional custom S3 endpoint URL.")] string? endpointUrl = null,
        [Description("Optional object key prefix.")] string? prefix = null,
        [Description("Optional new S3 secret access key.")] string? secretAccessKey = null,
        [Description("Use path-style S3 URLs.")] bool forcePathStyle = false,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var updated = await backups.UpdateAsync(
                id,
                new UpdateBackupLocationRequest(name, bucket, region, endpointUrl, prefix, accessKeyId, secretAccessKey, forcePathStyle),
                cancellationToken);
            return McpToolExecution.Ok(updated, McpJsonSerializerContext.Default.BackupLocationResponse);
        }, cancellationToken);

    [McpServerTool(Name = "test_backup_location", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Tests connectivity and write access for an existing saved backup location.")]
    public static Task<CallToolResult> TestBackupLocation(
        BackupLocations backups,
        [Description("Backup location ID from list_backup_locations.")] string id,
        [Description("Optional prefix override to test instead of the saved prefix.")] string? prefix = null,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var result = await backups.TestSavedAsync(id, cancellationToken, prefixOverride: prefix);
            return McpToolExecution.Ok(result, McpJsonSerializerContext.Default.S3ConnectionTestResponse);
        }, cancellationToken);

    [McpServerTool(Name = "remove_backup_location", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Removes a saved backup location from UnHost (does not delete existing S3 backup objects).")]
    public static Task<CallToolResult> RemoveBackupLocation(
        BackupLocations backups,
        [Description("Backup location ID from list_backup_locations.")] string id,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            await backups.RemoveAsync(id, cancellationToken);
            return McpToolExecution.Ok(
                new McpActionResultResponse(true, $"Removed backup location '{id}'.", Resource: id),
                McpJsonSerializerContext.Default.McpActionResultResponse);
        }, cancellationToken);

    [McpServerTool(Name = "list_backup_snapshots", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Lists encrypted control-plane backup snapshots stored in a saved S3 backup location.")]
    public static Task<CallToolResult> ListBackupSnapshots(
        BackupLocations backups,
        [Description("Backup location ID from list_backup_locations.")] string id,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var snapshots = await backups.ListSnapshotsAsync(id, cancellationToken);
            return McpToolExecution.Ok(snapshots, McpJsonSerializerContext.Default.BackupSnapshotResponseArray);
        }, cancellationToken);

    [McpServerTool(Name = "export_backup", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Exports an encrypted control-plane backup archive to a saved S3 backup location.")]
    public static Task<CallToolResult> ExportBackup(
        BackupLocations backups,
        [Description("Backup location ID from list_backup_locations.")] string id,
        [Description("Encryption passphrase for the backup archive (minimum 12 characters; never stored by UnHost).")] string passphrase,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var exported = await backups.ExportAsync(id, new ExportBackupRequest(passphrase), cancellationToken);
            return McpToolExecution.Ok(exported, McpJsonSerializerContext.Default.ExportBackupResponse);
        }, cancellationToken);

    [McpServerTool(Name = "restore_backup", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Authorize(Policy = McpPolicies.Write)]
    [Description("Stages a control-plane restore from an encrypted snapshot in a saved S3 backup location and triggers an UnHost restart. Overwrites current control-plane state.")]
    public static Task<CallToolResult> RestoreBackup(
        BackupLocations backups,
        [Description("Backup location ID from list_backup_locations.")] string id,
        [Description("Snapshot objectKey from list_backup_snapshots.")] string objectKey,
        [Description("Passphrase that encrypted the snapshot.")] string passphrase,
        CancellationToken cancellationToken = default) =>
        McpToolExecution.RunAsync(async () =>
        {
            var restored = await backups.RestoreFromSavedAsync(
                id,
                new RestoreFromLocationRequest(objectKey, passphrase),
                cancellationToken);
            return McpToolExecution.Ok(restored, McpJsonSerializerContext.Default.RestoreBackupResponse);
        }, cancellationToken);
}
