namespace Unhost.Application.Models.DTO.Request;

public sealed record AddRouteRequest(string Name, int Port, string Hostname, string? ServiceId = null);
