namespace Unhost.Application.Models.DTO.Response;

public sealed record InternalRegistryAgentAccessResponse(
    string ClusterId,
    string? Label,
    string Hostname,
    bool Connected,
    bool RegistryProxyEnabled,
    int? RegistryProxyPort,
    bool Accessible,
    string AccessMode,
    string? Note);

public sealed record InternalRegistryStatusResponse(
    bool Enabled,
    bool Provisioned,
    bool Running,
    bool Healthy,
    string State,
    string? Error,
    int LocalPort,
    string? PublicHostname,
    bool ManageCaddyRoute,
    bool CaddyRouteActive,
    string? CaddyRouteError,
    string EffectiveHost,
    string AccessMode,
    string Username,
    int RetentionKeepCount,
    bool AutoGcEnabled,
    int GcIntervalHours,
    long? DiskUsageBytes,
    int? RepositoryCount,
    int? ImageCount,
    long? LastGcAt,
    string? LastGcStatus,
    string? LastGcSummary,
    int? LastGcManifestsDeleted,
    long? LastGcReclaimedBytes,
    InternalRegistryAgentAccessResponse[] Agents);

public sealed record InternalRegistryGcResponse(
    bool Succeeded,
    int ManifestsDeleted,
    int ProtectedDigests,
    int RepositoriesScanned,
    long? ReclaimedBytes,
    long? DiskUsageBytes,
    string Summary,
    long CompletedAt);
