namespace Unhost.Application.Models.DTO.Response;

public sealed record IngressStatusResponse(bool Configured, string? Hostname, int? Port, string[] DnsAddresses,
    string? DnsError, string? PortError, string? CertificateError, int? HttpStatus);
