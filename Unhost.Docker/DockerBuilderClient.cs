using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Unhost.Docker.Models;

namespace Unhost.Docker;

public sealed record DockerBuilderEndpointOptions(
    string? DockerHost,
    string? TlsCaFile = null,
    string? TlsCertFile = null,
    string? TlsKeyFile = null);

public sealed partial class DockerBuilderClient : IDisposable
{
    private static readonly Version MinimumApiVersion = new(1, 42);
    private static readonly Version MaximumApiVersion = new(1, 57);
    private static readonly DockerJsonContext Json = DockerJsonContext.Default;

    private readonly HttpClient _controlHttp;
    private readonly HttpClient _streamHttp;
    private readonly X509Certificate2? _clientCert;
    private readonly X509Certificate2Collection? _caCerts;
    private volatile string? _apiPrefix;

    public DockerBuilderClient(DockerBuilderEndpointOptions options)
    {
        var (handler, baseAddress, clientCert, caCerts) = CreateHandler(options);
        _clientCert = clientCert;
        _caCerts = caCerts;
        _controlHttp = new HttpClient(handler)
        {
            BaseAddress = baseAddress,
            Timeout = TimeSpan.FromSeconds(10)
        };
        _streamHttp = new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = baseAddress,
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public DockerBuilderClient(HttpMessageHandler handler, Uri? baseAddress = null)
    {
        var resolvedBase = baseAddress ?? new Uri("http://localhost");
        _controlHttp = new HttpClient(handler)
        {
            BaseAddress = resolvedBase,
            Timeout = TimeSpan.FromSeconds(10)
        };
        _streamHttp = new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = resolvedBase,
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public async Task<DockerVersionResponse> GetVersionAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _controlHttp.GetAsync("/version", cancellationToken);
        await DockerService.EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync(Json.DockerVersionResponse, cancellationToken)
            ?? throw new JsonException("Docker builder returned a null version response.");
    }

    public async Task BuildImageAsync(
        Stream tarContext,
        string dockerfilePath,
        string imageTag,
        Dictionary<string, string>? labels,
        string? registryConfigHeader,
        Func<string, Task> onLogLine,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tarContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(dockerfilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(imageTag);

        var prefix = await GetApiPrefixAsync(cancellationToken);
        var query = new StringBuilder();
        query.Append("t=").Append(Uri.EscapeDataString(imageTag));
        query.Append("&dockerfile=").Append(Uri.EscapeDataString(dockerfilePath));
        query.Append("&rm=true&forcerm=true");
        if (labels is { Count: > 0 })
        {
            var labelsJson = JsonSerializer.Serialize(labels, Json.DictionaryStringString);
            query.Append("&labels=").Append(Uri.EscapeDataString(labelsJson));
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{prefix}/build?{query}");
        var content = new StreamContent(tarContext);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-tar");
        if (tarContext.CanSeek)
            content.Headers.ContentLength = tarContext.Length - tarContext.Position;
        request.Content = content;

        if (!string.IsNullOrEmpty(registryConfigHeader))
            request.Headers.TryAddWithoutValidation("X-Registry-Config", registryConfigHeader);

        try
        {
            using var response = await _streamHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                await DockerService.EnsureSuccessAsync(response, cancellationToken);
            }

            await ReadBuildStreamAsync(response, onLogLine, cancellationToken);
        }
        catch (HttpRequestException error)
        {
            _apiPrefix = null;
            throw new DockerOperationException(MapStatusCode(error.StatusCode), error.Message);
        }
    }

    public async Task<string> PushImageAsync(
        string repository,
        string tag,
        string? registryAuthHeader,
        Func<string, Task> onLogLine,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repository);
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);

        var prefix = await GetApiPrefixAsync(cancellationToken);
        var path = $"{prefix}/images/{Uri.EscapeDataString(repository)}/push?tag={Uri.EscapeDataString(tag)}";

        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        // Docker Engine requires X-Registry-Auth on /images/{name}/push even for unauthenticated registries.
        request.Headers.TryAddWithoutValidation(
            "X-Registry-Auth",
            string.IsNullOrEmpty(registryAuthHeader) ? DockerRegistryAuthConfig.EmptyHeader : registryAuthHeader);

        try
        {
            using var response = await _streamHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                await DockerService.EnsureSuccessAsync(response, cancellationToken);
            }

            var digest = await ReadPushStreamAsync(response, onLogLine, cancellationToken);
            if (string.IsNullOrWhiteSpace(digest) || !Sha256Digest().IsMatch(digest))
            {
                throw new DockerOperationException(502,
                    $"The registry push for '{repository}:{tag}' finished without returning a valid SHA-256 image digest.");
            }

            return digest.ToLowerInvariant();
        }
        catch (HttpRequestException error)
        {
            _apiPrefix = null;
            throw new DockerOperationException(MapStatusCode(error.StatusCode), error.Message);
        }
    }

    public async Task RemoveImageTagAsync(string imageTag, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(imageTag))
            return;

        try
        {
            var prefix = await GetApiPrefixAsync(cancellationToken);
            using var response = await _controlHttp.DeleteAsync(
                $"{prefix}/images/{Uri.EscapeDataString(imageTag)}?noprune=true",
                cancellationToken);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict)
                return;
        }
        catch
        {
            // Best-effort cleanup of ephemeral build tags on the builder.
        }
    }

    private static async Task ReadBuildStreamAsync(
        HttpResponseMessage response,
        Func<string, Task> onLogLine,
        CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var lastStatusById = new Dictionary<string, string>(StringComparer.Ordinal);
        string? line;
        while ((line = await reader.ReadLineAsync(cancellationToken)) is not null)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            DockerStreamMessage? message;
            try
            {
                message = JsonSerializer.Deserialize(line, Json.DockerStreamMessage);
            }
            catch (JsonException)
            {
                await onLogLine(line);
                continue;
            }

            if (message is null)
                continue;

            var errorText = message.ErrorDetail?.Message ?? message.Error;
            if (!string.IsNullOrWhiteSpace(errorText))
            {
                var trimmedError = errorText.Trim();
                await onLogLine($"ERROR: {trimmedError}");
                throw new DockerOperationException(422, trimmedError);
            }

            if (message.Stream is not null)
            {
                foreach (var segment in SplitLogLines(message.Stream))
                {
                    await onLogLine(segment);
                }
            }
            else if (!string.IsNullOrWhiteSpace(message.Status))
            {
                if (IsNoisyProgressStatus(message.Status))
                    continue;

                var id = message.Id ?? string.Empty;
                if (lastStatusById.TryGetValue(id, out var prev) && string.Equals(prev, message.Status, StringComparison.Ordinal))
                    continue;
                lastStatusById[id] = message.Status;

                var formatted = string.IsNullOrWhiteSpace(message.Id)
                    ? message.Status
                    : $"{message.Id}: {message.Status}";
                await onLogLine(formatted);
            }
        }
    }

    private static async Task<string?> ReadPushStreamAsync(
        HttpResponseMessage response,
        Func<string, Task> onLogLine,
        CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var lastStatusById = new Dictionary<string, string>(StringComparer.Ordinal);
        string? digest = null;
        string? line;
        while ((line = await reader.ReadLineAsync(cancellationToken)) is not null)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            DockerStreamMessage? message;
            try
            {
                message = JsonSerializer.Deserialize(line, Json.DockerStreamMessage);
            }
            catch (JsonException)
            {
                await onLogLine(line);
                continue;
            }

            if (message is null)
                continue;

            var errorText = message.ErrorDetail?.Message ?? message.Error;
            if (!string.IsNullOrWhiteSpace(errorText))
            {
                var trimmedError = errorText.Trim();
                await onLogLine($"ERROR: {trimmedError}");
                throw new DockerOperationException(422, trimmedError);
            }

            if (!string.IsNullOrWhiteSpace(message.Aux?.Digest) && Sha256Digest().IsMatch(message.Aux.Digest))
            {
                digest = message.Aux.Digest;
            }

            if (!string.IsNullOrWhiteSpace(message.Status))
            {
                var digestMatch = StatusDigestPattern().Match(message.Status);
                if (digestMatch.Success)
                {
                    digest = digestMatch.Groups["digest"].Value;
                }

                if (IsNoisyProgressStatus(message.Status))
                    continue;

                var id = message.Id ?? string.Empty;
                if (lastStatusById.TryGetValue(id, out var prev) && string.Equals(prev, message.Status, StringComparison.Ordinal))
                    continue;
                lastStatusById[id] = message.Status;

                var formatted = string.IsNullOrWhiteSpace(message.Id)
                    ? message.Status
                    : $"{message.Id}: {message.Status}";
                await onLogLine(formatted);
            }
        }

        return digest;
    }

    private static bool IsNoisyProgressStatus(string status) =>
        status is "Downloading" or "Extracting" or "Pushing" or "Verifying Checksum" or "Download complete";

    private static IEnumerable<string> SplitLogLines(string text)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var parts = normalized.Split('\n');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            // Skip only the trailing empty element produced by a final newline.
            if (i == parts.Length - 1 && part.Length == 0)
                continue;
            yield return part;
        }
    }

    private async Task<string> GetApiPrefixAsync(CancellationToken cancellationToken)
    {
        if (_apiPrefix is { } prefix)
            return prefix;

        var daemon = await GetVersionAsync(cancellationToken);
        if (!Version.TryParse(daemon.ApiVersion, out var daemonMax) ||
            !Version.TryParse(daemon.MinApiVersion, out var daemonMin))
        {
            throw new JsonException("Docker builder returned an invalid Engine API version range.");
        }

        var selected = daemonMax < MaximumApiVersion ? daemonMax : MaximumApiVersion;
        if (selected < MinimumApiVersion || selected < daemonMin)
        {
            throw new NotSupportedException(
                $"Docker builder Engine API {daemonMin} to {daemonMax} is incompatible with {MinimumApiVersion} to {MaximumApiVersion}.");
        }

        return _apiPrefix = $"/v{selected}";
    }

    private static int MapStatusCode(HttpStatusCode? status) => status switch
    {
        HttpStatusCode.BadRequest => 400,
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => 422,
        HttpStatusCode.NotFound => 422,
        { } code when (int)code >= 500 => 502,
        { } code => (int)code,
        null => 503
    };

    private static (SocketsHttpHandler Handler, Uri BaseAddress, X509Certificate2? ClientCert, X509Certificate2Collection? CaCerts) CreateHandler(
        DockerBuilderEndpointOptions options)
    {
        var endpoint = string.IsNullOrWhiteSpace(options.DockerHost)
            ? "/var/run/docker.sock"
            : options.DockerHost.Trim();

        if (endpoint.StartsWith("unix://", StringComparison.OrdinalIgnoreCase))
        {
            var socketPath = endpoint["unix://".Length..];
            return (CreateUnixSocketHandler(socketPath), new Uri("http://localhost"), null, null);
        }

        if (!endpoint.Contains("://", StringComparison.Ordinal))
        {
            return (CreateUnixSocketHandler(endpoint), new Uri("http://localhost"), null, null);
        }

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException(
                $"Unsupported Docker builder endpoint '{endpoint}'. Use a Unix socket path, unix://, https://, or loopback http://.",
                nameof(options));
        }

        if (uri.Scheme == Uri.UriSchemeHttp &&
            !uri.IsLoopback &&
            !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Plaintext HTTP Docker builder endpoint '{endpoint}' is only permitted for loopback hosts. Use https:// with TLS certificates or a Unix socket.",
                nameof(options));
        }

        X509Certificate2? clientCert = null;
        X509Certificate2Collection? caCerts = null;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };

        if (uri.Scheme == Uri.UriSchemeHttps)
        {
            var ssl = new SslClientAuthenticationOptions();
            if (!string.IsNullOrWhiteSpace(options.TlsCertFile) && !string.IsNullOrWhiteSpace(options.TlsKeyFile))
            {
                clientCert = X509Certificate2.CreateFromPemFile(options.TlsCertFile, options.TlsKeyFile);
                ssl.ClientCertificates = [clientCert];
            }

            if (!string.IsNullOrWhiteSpace(options.TlsCaFile))
            {
                caCerts = [];
                caCerts.ImportFromPemFile(options.TlsCaFile);
                var pinnedCas = caCerts;
                ssl.RemoteCertificateValidationCallback = (_, cert, chain, sslPolicyErrors) =>
                {
                    if (cert is null)
                        return false;
                    // Reject missing certificates and hostname mismatches before validating custom CA trust.
                    if ((sslPolicyErrors & (SslPolicyErrors.RemoteCertificateNotAvailable | SslPolicyErrors.RemoteCertificateNameMismatch)) != 0)
                        return false;

                    using var customChain = new X509Chain();
                    customChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                    customChain.ChainPolicy.CustomTrustStore.AddRange(pinnedCas);
                    customChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    customChain.ChainPolicy.ApplicationPolicy.Add(new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.1"));
                    if (chain is not null)
                    {
                        foreach (var element in chain.ChainElements)
                        {
                            customChain.ChainPolicy.ExtraStore.Add(element.Certificate);
                        }
                    }

                    using var serverCert = new X509Certificate2(cert);
                    return customChain.Build(serverCert);
                };
            }

            handler.SslOptions = ssl;
        }

        return (handler, uri, clientCert, caCerts);
    }

    private static SocketsHttpHandler CreateUnixSocketHandler(string socketPath)
    {
        var endpoint = new UnixDomainSocketEndPoint(socketPath);
        return new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectCallback = async (_, cancellationToken) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(endpoint, cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
    }

    public void Dispose()
    {
        _streamHttp.Dispose();
        _controlHttp.Dispose();
        _clientCert?.Dispose();
        if (_caCerts is not null)
        {
            foreach (var cert in _caCerts)
                cert.Dispose();
        }
    }

    [GeneratedRegex(@"\Asha256:[0-9a-f]{64}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Digest();

    [GeneratedRegex(@"digest:\s*(?<digest>sha256:[0-9a-f]{64})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StatusDigestPattern();
}
