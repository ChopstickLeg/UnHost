namespace Unhost.Application.Models.DTO.Response;

public record StatusResponse(DateTimeOffset Timestamp, bool SetupComplete, string? InstanceId = null);
