using System.Net;
using System.Net.Sockets;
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
        using var client = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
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
            return (null, error.InnerException?.Message ?? error.Message, null);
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
}
