using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Unhost.Caddy;

public static class IngressDiagnostics
{
    public static async Task<(string[] Addresses, string? Error)> LookupAsync(string hostname, CancellationToken cancellation)
    {
        using var dnsTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        dnsTimeout.CancelAfter(TimeSpan.FromSeconds(3));
        string[] addresses = [];
        string? dnsError = null;
        try
        {
            addresses = (await Dns.GetHostAddressesAsync(hostname + ".", dnsTimeout.Token))
                .Select(address => address.ToString()).ToArray();
            if (addresses.Length == 0)
                dnsError = "The hostname has no A or AAAA records.";
        }
        catch (SocketException error)
        {
            dnsError = error.Message;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            dnsError = "The DNS lookup timed out.";
        }

        return (addresses, dnsError);
    }

    public static string? FindIssuanceError(string logs, string hostname)
    {
        foreach (var line in logs.Split('\n', StringSplitOptions.RemoveEmptyEntries).Reverse())
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var entry = document.RootElement;
                if (entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("identifier", out var identifier) &&
                    identifier.ToString().Equals(hostname, StringComparison.OrdinalIgnoreCase) &&
                    entry.TryGetProperty("logger", out var logger) && logger.ToString() == "tls.obtain")
                {
                    if (entry.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                        return error.GetString();
                    if (entry.TryGetProperty("msg", out var msg) && msg.ValueKind == JsonValueKind.String &&
                        msg.GetString()!.Contains("obtained successfully", StringComparison.OrdinalIgnoreCase))
                        return null;
                }
            }
            catch (JsonException)
            {
                // A Docker log entry can contain non-JSON startup output.
            }
        }

        return null;
    }

    public static async Task<(string? PortError, string? CertificateError, int? HttpStatus)> ProbeAsync(
        string hostname, IPAddress manager, CancellationToken cancellation)
    {
        string? certificateError = null;
        using var client = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, _, chain, errors) =>
                {
                    if (errors == SslPolicyErrors.None) return true;
                    certificateError = DescribeCertificateError(hostname, errors, chain);
                    return false;
                }
            },
            ConnectCallback = async (_, token) =>
            {
                // Use the connected Swarm's address. DNS records are diagnostic only.
                var socket = new Socket(manager.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(manager, 443, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        }) { Timeout = TimeSpan.FromSeconds(5) };

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, new UriBuilder(Uri.UriSchemeHttps, hostname).Uri);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
            var portError = response.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
                ? "Ingress returned an upstream error. Check the application's internal port and running tasks."
                : null;
            return (portError, null, (int)response.StatusCode);
        }
        catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            return (null, certificateError ?? $"TLS handshake failed for {hostname}: {error.GetBaseException().Message}", null);
        }
        catch (HttpRequestException error)
        {
            return ($"HTTPS probe failed on port 443: {error.Message}", null, null);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return ("The HTTPS probe on port 443 timed out.", null, null);
        }
    }

    private static string DescribeCertificateError(string hostname, SslPolicyErrors errors, X509Chain? chain)
    {
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable))
            return "The ingress manager did not present a TLS certificate.";
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
            return $"The TLS certificate does not cover {hostname}. Check the route hostname and the certificate served by the manager.";

        var flags = X509ChainStatusFlags.NoError;
        foreach (var status in chain?.ChainStatus ?? [])
            flags |= status.Status;

        if (flags.HasFlag(X509ChainStatusFlags.Revoked))
            return "A certificate in the TLS chain has been revoked. Replace the affected certificate.";
        if (flags.HasFlag(X509ChainStatusFlags.NotTimeValid))
            return "A certificate in the TLS chain has expired or is not yet valid. Check the certificate dates and system clock.";
        if (flags.HasFlag(X509ChainStatusFlags.PartialChain))
            return "The HTTPS probe could not build a chain to a trusted root CA. Check for missing intermediate certificates or an untrusted private CA.";
        if (flags.HasFlag(X509ChainStatusFlags.UntrustedRoot))
            return "The HTTPS probe found an untrusted root CA. Use a publicly trusted certificate or configure the probe to trust your private CA.";

        var reason = flags == X509ChainStatusFlags.NoError ? errors.ToString() : flags.ToString();
        return $"TLS certificate validation failed for {hostname} ({reason}).";
    }
}
