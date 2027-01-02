namespace Unhost.Application.Models.DTO.Request;

public sealed record UpdateInternalRegistryRequest(
    bool? Enabled = null,
    int? LocalPort = null,
    string? PublicHostname = null,
    bool ClearPublicHostname = false,
    bool? ManageCaddyRoute = null,
    int? RetentionKeepCount = null,
    bool? AutoGcEnabled = null,
    int? GcIntervalHours = null);
