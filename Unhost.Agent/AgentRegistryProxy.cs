using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Grpc.Core;
using Grpc.Net.Client;
using Unhost.Agent.V1;

namespace Unhost.Agent;

/// <summary>
/// Lightweight, Native AOT-safe HTTP/1.1 read-only OCI Distribution v2 reverse proxy
/// that forwards remote Docker Engine pulls over the agent's mTLS gRPC channel to the
/// control plane's internal container registry.
/// </summary>
public sealed class AgentRegistryProxy : IAsyncDisposable
{
    private const int MaxHeaderBytes = 16 * 1024;
    private const int MaxConcurrentConnections = 32;
    private static readonly TimeSpan RequestHeaderTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StreamIdleTimeout = TimeSpan.FromSeconds(60);

    private static readonly HashSet<string> ForwardedRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization",
        "Accept",
        "Range",
        "If-None-Match"
    };

    private static readonly HashSet<string> SuppressedResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Transfer-Encoding",
        "Connection",
        "Keep-Alive",
        "Proxy-Connection",
        "Content-Length"
    };

    private readonly TcpListener _listener;
    private readonly SemaphoreSlim _concurrencyGate = new(MaxConcurrentConnections, MaxConcurrentConnections);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly Lock _channelLock = new();
    private GrpcChannel? _channel;
    private int _disposed;

    public int BoundPort { get; }

    public AgentRegistryProxy(IPEndPoint listenEndPoint)
    {
        if (!IPAddress.IsLoopback(listenEndPoint.Address) &&
            !string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine(
                $"Warning: Internal registry pull proxy is binding to non-loopback address {listenEndPoint.Address}. " +
                "Prefer loopback (127.0.0.1) on the host or publish with -p 127.0.0.1:<port>:<port> in Docker.");
        }

        _listener = new TcpListener(listenEndPoint);
        _listener.Start();
        BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptConnectionsAsync);
    }

    public static bool TryParseListenEndPoint(string? listenAddress, out IPEndPoint? endPoint)
    {
        endPoint = null;
        if (string.IsNullOrWhiteSpace(listenAddress))
            return false;

        var trimmed = listenAddress.Trim();
        if (trimmed is "0" or "disabled" or "off" or "false")
            return false;

        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var portOnly))
        {
            if (portOnly is <= 0 or > 65535)
                return false;
            endPoint = new IPEndPoint(IPAddress.Loopback, portOnly);
            return true;
        }

        if (IPEndPoint.TryParse(trimmed, out var parsed) && parsed.Port is >= 0 and <= 65535)
        {
            endPoint = parsed;
            return true;
        }

        return false;
    }

    public void SetActiveChannel(GrpcChannel? channel)
    {
        lock (_channelLock)
            _channel = channel;
    }

    private GrpcChannel? GetActiveChannel()
    {
        lock (_channelLock)
            return _channel;
    }

    private async Task AcceptConnectionsAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (_cts.IsCancellationRequested)
                    break;
                await Task.Delay(50);
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        var slotAcquired = false;
        using (client)
        {
            client.NoDelay = true;
            await using var stream = client.GetStream();
            var headersWritten = false;

            try
            {
                if (!await _concurrencyGate.WaitAsync(TimeSpan.FromSeconds(5), _cts.Token))
                {
                    await WriteSimpleResponseAsync(stream, 503, "Service Unavailable",
                        "Internal registry pull proxy is busy; retry shortly.", _cts.Token);
                    return;
                }
                slotAcquired = true;

                using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                headerTimeout.CancelAfter(RequestHeaderTimeout);
                var parsed = await ReadHttpRequestHeadAsync(stream, headerTimeout.Token);
                if (parsed is null)
                    return;

                var (method, target, headers) = parsed.Value;
                if (method is not ("GET" or "HEAD"))
                {
                    await WriteSimpleResponseAsync(stream, 405, "Method Not Allowed",
                        "Internal registry pull proxy only supports GET and HEAD.", _cts.Token);
                    return;
                }

                if (!IsSafeV2Path(target))
                {
                    await WriteSimpleResponseAsync(stream, 404, "Not Found",
                        "Only OCI Distribution /v2/ paths are served.", _cts.Token);
                    return;
                }

                var channel = GetActiveChannel();
                if (channel is null)
                {
                    await WriteSimpleResponseAsync(stream, 503, "Service Unavailable",
                        "UnHost agent is not currently connected to the control plane.", _cts.Token);
                    return;
                }

                var grpcRequest = new RegistryProxyRequest
                {
                    Method = method,
                    PathAndQuery = target
                };
                foreach (var pair in headers)
                {
                    if (ForwardedRequestHeaders.Contains(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
                    {
                        grpcRequest.Headers[pair.Key] = pair.Value;
                    }
                }

                var grpcClient = new AgentControl.AgentControlClient(channel);
                using var call = grpcClient.ProxyRegistry(grpcRequest, cancellationToken: _cts.Token);
                var useChunked = false;

                while (true)
                {
                    bool hasNext;
                    using (var idleCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
                    {
                        idleCts.CancelAfter(StreamIdleTimeout);
                        hasNext = await call.ResponseStream.MoveNext(idleCts.Token);
                    }
                    if (!hasNext)
                        break;

                    var chunk = call.ResponseStream.Current;
                    if (!headersWritten)
                    {
                        headersWritten = true;
                        var statusCode = chunk.StatusCode is >= 100 and <= 599 ? chunk.StatusCode : 502;
                        var isHead = string.Equals(method, "HEAD", StringComparison.Ordinal);
                        var hasKnownLength = chunk.ContentLength >= 0;
                        useChunked = !isHead && !hasKnownLength;

                        var sb = new StringBuilder(512);
                        sb.Append("HTTP/1.1 ").Append(statusCode).Append(' ').Append(ReasonPhrase(statusCode)).Append("\r\n");
                        foreach (var hdr in chunk.Headers)
                        {
                            if (SuppressedResponseHeaders.Contains(hdr.Key))
                                continue;
                            if (hdr.Key.IndexOfAny(['\r', '\n']) >= 0 || hdr.Value.IndexOfAny(['\r', '\n']) >= 0)
                                continue;
                            sb.Append(hdr.Key).Append(": ").Append(hdr.Value).Append("\r\n");
                        }

                        if (hasKnownLength)
                        {
                            sb.Append("Content-Length: ").Append(chunk.ContentLength.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
                        }
                        else if (useChunked)
                        {
                            sb.Append("Transfer-Encoding: chunked\r\n");
                        }

                        sb.Append("Connection: close\r\n\r\n");
                        var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
                        await stream.WriteAsync(headerBytes, _cts.Token);
                    }

                    if (!string.Equals(method, "HEAD", StringComparison.Ordinal) && chunk.Data.Length > 0)
                    {
                        if (useChunked)
                        {
                            var prefix = Encoding.ASCII.GetBytes($"{chunk.Data.Length:x}\r\n");
                            await stream.WriteAsync(prefix, _cts.Token);
                            await stream.WriteAsync(chunk.Data.Memory, _cts.Token);
                            await stream.WriteAsync("\r\n"u8.ToArray(), _cts.Token);
                        }
                        else
                        {
                            await stream.WriteAsync(chunk.Data.Memory, _cts.Token);
                        }
                    }
                }

                if (!headersWritten)
                {
                    await WriteSimpleResponseAsync(stream, 502, "Bad Gateway",
                        "Control plane closed the registry tunnel without sending a response.", _cts.Token);
                }
                else if (useChunked)
                {
                    await stream.WriteAsync("0\r\n\r\n"u8.ToArray(), _cts.Token);
                }

                await stream.FlushAsync(_cts.Token);
            }
            catch (RpcException ex)
            {
                if (!headersWritten)
                {
                    var status = ex.StatusCode switch
                    {
                        StatusCode.Unavailable => 503,
                        StatusCode.Unauthenticated or StatusCode.PermissionDenied => 503,
                        StatusCode.InvalidArgument => 400,
                        StatusCode.DeadlineExceeded => 504,
                        StatusCode.ResourceExhausted => 503,
                        _ => 502
                    };
                    try
                    {
                        await WriteSimpleResponseAsync(stream, status, ReasonPhrase(status), ex.Status.Detail, CancellationToken.None);
                    }
                    catch { /* Client already closed. */ }
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // Client disconnected, stream timed out, or proxy shutting down.
            }
            finally
            {
                if (slotAcquired)
                {
                    try { _concurrencyGate.Release(); }
                    catch (ObjectDisposedException) { }
                }
            }
        }
    }

    private static async Task<(string Method, string Target, Dictionary<string, string> Headers)?> ReadHttpRequestHeadAsync(
        NetworkStream stream,
        CancellationToken ct)
    {
        var rented = ArrayPool<byte>.Shared.Rent(MaxHeaderBytes);
        try
        {
            var total = 0;
            var headerEnd = -1;
            while (total < MaxHeaderBytes)
            {
                var read = await stream.ReadAsync(rented.AsMemory(total, MaxHeaderBytes - total), ct);
                if (read == 0)
                    return null;
                total += read;

                headerEnd = FindHeaderTerminator(rented.AsSpan(0, total));
                if (headerEnd >= 0)
                    break;
            }

            if (headerEnd < 0)
                return null;

            var headerText = Encoding.ASCII.GetString(rented, 0, headerEnd);
            var lines = headerText.Split("\r\n");
            if (lines.Length == 0)
                return null;

            var requestParts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (requestParts.Length < 2)
                return null;

            var method = requestParts[0].ToUpperInvariant();
            var target = requestParts[1];
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            for (var i = 1; i < lines.Length; i++)
            {
                var line = lines[i];
                var colon = line.IndexOf(':');
                if (colon <= 0)
                    continue;

                var key = line[..colon].Trim();
                var value = line[(colon + 1)..].Trim();
                if (headers.TryGetValue(key, out var existing))
                    headers[key] = $"{existing}, {value}";
                else
                    headers[key] = value;
            }

            return (method, target, headers);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static int FindHeaderTerminator(ReadOnlySpan<byte> buffer)
    {
        for (var i = 0; i <= buffer.Length - 4; i++)
        {
            if (buffer[i] == (byte)'\r' &&
                buffer[i + 1] == (byte)'\n' &&
                buffer[i + 2] == (byte)'\r' &&
                buffer[i + 3] == (byte)'\n')
            {
                return i;
            }
        }
        return -1;
    }

    private static bool IsSafeV2Path(string? pathAndQuery)
    {
        if (string.IsNullOrWhiteSpace(pathAndQuery))
            return false;
        if (!pathAndQuery.StartsWith('/') || pathAndQuery.StartsWith("//", StringComparison.Ordinal))
            return false;
        if (pathAndQuery.Contains("..", StringComparison.Ordinal) ||
            pathAndQuery.Contains("%2e", StringComparison.OrdinalIgnoreCase) ||
            pathAndQuery.Contains("%2f", StringComparison.OrdinalIgnoreCase) ||
            pathAndQuery.Contains("%5c", StringComparison.OrdinalIgnoreCase) ||
            pathAndQuery.Contains("%00", StringComparison.OrdinalIgnoreCase) ||
            pathAndQuery.IndexOfAny(['\\', '\r', '\n', '\0', '#']) >= 0 ||
            pathAndQuery.Any(char.IsControl))
        {
            return false;
        }

        if (!Uri.TryCreate(new Uri("http://registry.invalid"), pathAndQuery, out var resolved))
            return false;
        if (!string.Equals(resolved.Host, "registry.invalid", StringComparison.Ordinal))
            return false;

        var absPath = resolved.AbsolutePath;
        return absPath.Equals("/v2", StringComparison.Ordinal) ||
               absPath.StartsWith("/v2/", StringComparison.Ordinal);
    }

    private static async Task WriteSimpleResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        string message,
        CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(message ?? string.Empty);
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {statusCode} {reason}\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Docker-Distribution-Api-Version: registry/2.0\r\n" +
            "Connection: close\r\n\r\n");
        await stream.WriteAsync(header, ct);
        if (body.Length > 0)
            await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }

    private static string ReasonPhrase(int statusCode) => statusCode switch
    {
        200 => "OK",
        206 => "Partial Content",
        304 => "Not Modified",
        307 => "Temporary Redirect",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        416 => "Range Not Satisfiable",
        502 => "Bad Gateway",
        503 => "Service Unavailable",
        504 => "Gateway Timeout",
        _ => "Status"
    };

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        SetActiveChannel(null);
        await _cts.CancelAsync();
        try { _listener.Stop(); }
        catch { }
        try { await _acceptLoop; }
        catch { }
        _concurrencyGate.Dispose();
        _cts.Dispose();
    }
}
