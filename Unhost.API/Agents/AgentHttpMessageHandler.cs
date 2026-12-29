using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using Google.Protobuf;
using Unhost.Agent.V1;

namespace Unhost.API.Agents;

public sealed class AgentHttpMessageHandler(AgentSession session, string target, TimeSpan? timeout = null) : HttpMessageHandler
{
    public const int MaxProxyRequestBytes = 15 * 1024 * 1024;
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(65);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var proxy = new HttpProxyRequest
        {
            Target = target,
            Method = request.Method.Method,
            PathAndQuery = request.RequestUri?.PathAndQuery ?? "/"
        };

        foreach (var header in request.Headers)
        {
            proxy.Headers[header.Key] = string.Join(", ", header.Value);
        }

        if (request.Content is not null)
        {
            if (request.Content.Headers.ContentLength is { } contentLength && contentLength > MaxProxyRequestBytes)
            {
                throw new HttpRequestException(
                    $"Proxied {target} request exceeded the {MaxProxyRequestBytes / (1024 * 1024)} MiB limit.",
                    null,
                    HttpStatusCode.RequestEntityTooLarge);
            }

            var body = await request.Content.ReadAsByteArrayAsync(cancellationToken);
            if (body.Length > MaxProxyRequestBytes)
            {
                throw new HttpRequestException(
                    $"Proxied {target} request exceeded the {MaxProxyRequestBytes / (1024 * 1024)} MiB limit.",
                    null,
                    HttpStatusCode.RequestEntityTooLarge);
            }

            proxy.Body = ByteString.CopyFrom(body);
            if (request.Content.Headers.ContentType is { } contentType)
            {
                proxy.ContentType = contentType.ToString();
            }

            foreach (var header in request.Content.Headers)
            {
                if (!header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) &&
                    !header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    proxy.Headers[header.Key] = string.Join(", ", header.Value);
                }
            }
        }

        var reply = await session.SendCommandAsync(
            new ControlMessage { HttpProxy = proxy },
            _timeout,
            cancellationToken);

        if (reply.PayloadCase == AgentMessage.PayloadOneofCase.Error)
        {
            var status = reply.Error.StatusCode is >= 400 and <= 599
                ? (HttpStatusCode)reply.Error.StatusCode
                : HttpStatusCode.BadGateway;
            throw new HttpRequestException(reply.Error.Message, null, status);
        }

        if (reply.PayloadCase != AgentMessage.PayloadOneofCase.HttpProxy)
        {
            throw new HttpRequestException(
                $"Agent returned unexpected proxy payload '{reply.PayloadCase}'.",
                null,
                HttpStatusCode.BadGateway);
        }

        var proxied = reply.HttpProxy;
        HttpContent responseContent = MemoryMarshal.TryGetArray(proxied.Body.Memory, out var segment) && segment.Array is not null
            ? new ByteArrayContent(segment.Array, segment.Offset, segment.Count)
            : new ByteArrayContent(proxied.Body.ToByteArray());
        var response = new HttpResponseMessage((HttpStatusCode)proxied.StatusCode)
        {
            Content = responseContent
        };

        if (!string.IsNullOrWhiteSpace(proxied.ContentType) &&
            MediaTypeHeaderValue.TryParse(proxied.ContentType, out var mediaType))
        {
            response.Content.Headers.ContentType = mediaType;
        }

        foreach (var header in proxied.Headers)
        {
            if (!response.Headers.TryAddWithoutValidation(header.Key, header.Value))
            {
                response.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        return response;
    }
}
