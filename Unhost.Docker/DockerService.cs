using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Unhost.Docker.Models;

namespace Unhost.Docker;

public sealed class DockerService : IDisposable
{
    private static readonly Version MinimumApiVersion = new(1, 42);
    private static readonly Version MaximumApiVersion = new(1, 57);
    private static readonly DockerJsonContext Json = DockerJsonContext.Default;

    private readonly HttpClient _http;
    private readonly HttpClient _registryHttp;
    private volatile string? _apiPrefix;

    public string? SocketPath { get; }
    public DockerReadCache ReadCache { get; } = new();

    public DockerService(string socketPath = "/var/run/docker.sock")
        : this(CreateUnixSocketHandler(socketPath))
    {
        SocketPath = socketPath;
    }

    public DockerService(HttpMessageHandler handler)
    {
        _http = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://localhost"),
            Timeout = TimeSpan.FromSeconds(10)
        };
        _registryHttp = new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = _http.BaseAddress,
            Timeout = TimeSpan.FromSeconds(60)
        };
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

    public async Task<DockerVersionResponse> GetVersionAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _http.GetAsync("/version", cancellationToken);
        return await ReadAsync(response, Json.DockerVersionResponse, cancellationToken);
    }

    public Task<HttpResponseMessage> SendRawAsync(HttpRequestMessage request, CancellationToken cancellationToken = default)
    {
        var path = request.RequestUri?.OriginalString ?? string.Empty;
        var useExtendedTimeout = path.Contains("/distribution/", StringComparison.Ordinal) ||
            path.Contains("/services/create", StringComparison.Ordinal) ||
            path.Contains("/update", StringComparison.Ordinal);
        var client = useExtendedTimeout ? _registryHttp : _http;
        return client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    public Task<DockerInfoResponse> GetInfoAsync(CancellationToken cancellationToken = default) =>
        GetAsync("/info", Json.DockerInfoResponse, cancellationToken);

    public async Task<string> EnsureIngressNetworkAsync(string swarmId, CancellationToken cancellationToken)
    {
        var network = await FindIngressNetworkAsync(swarmId, cancellationToken);
        if (network is not null)
            return network;

        using var message = new HttpRequestMessage(HttpMethod.Post, "/networks/create")
        {
            Content = JsonContent.Create(new DockerNetworkCreateRequest("unhost-ingress", "overlay", "swarm",
                new() { ["unhost.ingress.swarm"] = swarmId }), Json.DockerNetworkCreateRequest)
        };
        var created = await SendAsync(message, Json.DockerNetworkCreateResponse, cancellationToken);
        return !string.IsNullOrWhiteSpace(created.Id)
            ? created.Id
            : throw new JsonException("Docker created an ingress network without returning its ID.");
    }

    public async Task<string?> FindIngressNetworkAsync(string swarmId, CancellationToken cancellationToken)
    {
        DockerNetwork network;
        try
        {
            network = await GetAsync("/networks/unhost-ingress", Json.DockerNetwork, cancellationToken);
        }
        catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        if (network is not { Name: "unhost-ingress", Driver: "overlay", Scope: "swarm" } ||
            network.Labels?.GetValueOrDefault("unhost.ingress.swarm") != swarmId)
            throw new HttpRequestException("A network named 'unhost-ingress' is already in use. Resolve the name conflict before setting up ingress.",
                null, System.Net.HttpStatusCode.Conflict);

        return !string.IsNullOrWhiteSpace(network.Id)
            ? network.Id
            : throw new JsonException("Docker returned an ingress network without an ID.");
    }

    public async Task CheckIngressVolumeAsync(string name, string swarmId, CancellationToken cancellationToken)
    {
        DockerVolume? volume = null;
        try
        {
            volume = await GetAsync($"/volumes/{Uri.EscapeDataString(name)}", Json.DockerVolume, cancellationToken);
        }
        catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return;
        }

        if (volume.Labels?.GetValueOrDefault("unhost.ingress.swarm") != swarmId)
            throw new HttpRequestException(
                $"A volume named '{name}' is already in use. Resolve the name conflict before setting up ingress.",
                null, System.Net.HttpStatusCode.Conflict);
    }

    public async Task EnsureIngressVolumeAsync(string name, string swarmId, CancellationToken cancellationToken)
    {
        if (await VolumeExistsAsync(name, cancellationToken))
        {
            await CheckIngressVolumeAsync(name, swarmId, cancellationToken);
            return;
        }

        using var message = new HttpRequestMessage(HttpMethod.Post, "/volumes/create")
        {
            Content = JsonContent.Create(new DockerVolumeCreateRequest(name, new() { ["unhost.ingress.swarm"] = swarmId }),
                Json.DockerVolumeCreateRequest)
        };
        var created = await SendAsync(message, Json.DockerVolume, cancellationToken);
        if (created.Labels?.GetValueOrDefault("unhost.ingress.swarm") != swarmId)
            throw new HttpRequestException(
                $"A volume named '{name}' is already in use. Resolve the name conflict before setting up ingress.",
                null, System.Net.HttpStatusCode.Conflict);
    }

    public async Task CheckAdminVolumeAsync(string name, CancellationToken cancellationToken)
    {
        DockerVolume? volume = null;
        try
        {
            volume = await GetAsync($"/volumes/{Uri.EscapeDataString(name)}", Json.DockerVolume, cancellationToken);
        }
        catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return;
        }

        if (volume.Labels?.GetValueOrDefault("unhost.ingress.admin") != "true")
            throw new HttpRequestException(
                $"A volume named '{name}' already exists without UnHost admin ownership metadata (unhost.ingress.admin=true). Resolve the name conflict before setting up ingress.",
                null, System.Net.HttpStatusCode.Conflict);
    }

    public async Task EnsureAdminVolumeAsync(string name, CancellationToken cancellationToken)
    {
        if (await VolumeExistsAsync(name, cancellationToken))
        {
            await CheckAdminVolumeAsync(name, cancellationToken);
            return;
        }

        using var message = new HttpRequestMessage(HttpMethod.Post, "/volumes/create")
        {
            Content = JsonContent.Create(new DockerVolumeCreateRequest(name, new() { ["unhost.ingress.admin"] = "true" }),
                Json.DockerVolumeCreateRequest)
        };
        var created = await SendAsync(message, Json.DockerVolume, cancellationToken);
        if (created.Labels?.GetValueOrDefault("unhost.ingress.admin") != "true")
            throw new HttpRequestException(
                $"A volume named '{name}' already exists without UnHost admin ownership metadata (unhost.ingress.admin=true). Resolve the name conflict before setting up ingress.",
                null, System.Net.HttpStatusCode.Conflict);
    }

    public async Task<bool> VolumeExistsAsync(string name, CancellationToken cancellationToken)
    {
        return await InspectVolumeIfPresentAsync(name, cancellationToken) is not null;
    }

    public async Task<DockerVolume[]> ListVolumesAsync(CancellationToken cancellationToken = default)
    {
        var response = await GetAsync("/volumes", Json.DockerVolumeListResponse, cancellationToken);
        return response.Volumes?
            .Where(volume => volume is not null && !string.IsNullOrWhiteSpace(volume.Name))
            .ToArray() ?? [];
    }

    public async Task<DockerVolume?> InspectVolumeIfPresentAsync(string name, CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync($"/volumes/{Uri.EscapeDataString(name)}", Json.DockerVolume, cancellationToken);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<DockerVolume> CreateVolumeAsync(
        string name, Dictionary<string, string>? labels = null, string? driver = null,
        CancellationToken cancellationToken = default)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/volumes/create")
        {
            Content = JsonContent.Create(new DockerVolumeCreateRequest(name, labels, driver),
                Json.DockerVolumeCreateRequest)
        };
        var created = await SendAsync(message, Json.DockerVolume, cancellationToken);
        ReadCache.NotifyMutation();
        return created;
    }

    public async Task RemoveVolumeAsync(string name, bool force = false, CancellationToken cancellationToken = default)
    {
        var prefix = await GetApiPrefixAsync(cancellationToken);
        var suffix = force ? "?force=true" : string.Empty;
        try
        {
            using var response = await _http.DeleteAsync($"{prefix}/volumes/{Uri.EscapeDataString(name)}{suffix}", cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken);
            ReadCache.NotifyMutation();
        }
        catch (HttpRequestException error)
        {
            ResetPrefixIfTransportOrServerFailure(error);
            throw;
        }
    }

    public async Task<DockerSwarmResponse> GetSwarmAsync(CancellationToken cancellationToken = default)
    {
        var swarm = await GetAsync("/swarm", Json.DockerSwarmResponse, cancellationToken);
        return !string.IsNullOrWhiteSpace(swarm.Id)
            ? swarm
            : throw new JsonException("Docker returned a Swarm without an ID.");
    }

    public Task<DockerSwarmResponse> GetSwarmCoalescedAsync(CancellationToken cancellationToken = default) =>
        ReadCache.CoalesceAsync("swarm", GetSwarmAsync, cancellationToken);

    public static bool IsNotActiveSwarmManagerError(HttpRequestException error)
    {
        if (error.StatusCode is not (HttpStatusCode.ServiceUnavailable or HttpStatusCode.NotAcceptable))
            return false;

        var message = error.Message;
        return message.Contains("not a swarm manager", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("not part of a swarm", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("needs to be unlocked", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("swarm is encrypted", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<DockerNodeResponse[]> ListNodesAsync(CancellationToken cancellationToken = default)
    {
        var nodes = await GetAsync("/nodes", Json.DockerNodeResponseArray, cancellationToken);
        if (nodes.Any(node => node is null || string.IsNullOrWhiteSpace(node.Id) ||
            string.IsNullOrWhiteSpace(node.Spec?.Role) || string.IsNullOrWhiteSpace(node.Spec.Availability) ||
            string.IsNullOrWhiteSpace(node.Status?.State)))
        {
            throw new JsonException("Docker returned incomplete Swarm node information.");
        }

        return nodes;
    }

    public async Task<string> InitializeSwarmAsync(
        DockerSwarmInitRequest request, CancellationToken cancellationToken = default)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/swarm/init")
        {
            Content = JsonContent.Create(request, Json.DockerSwarmInitRequest)
        };
        var result = await SendAsync(message, Json.String, cancellationToken);
        ReadCache.ClearAll();
        return result;
    }

    public async Task<DockerDistributionInspectResponse> InspectDistributionAsync(
        string imageReference, CancellationToken cancellationToken = default, string? registryAuth = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(imageReference);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/distribution/{Uri.EscapeDataString(imageReference)}/json");
        if (!string.IsNullOrEmpty(registryAuth))
            request.Headers.TryAddWithoutValidation("X-Registry-Auth", registryAuth);

        var distribution = await SendAsync(request,
            Json.DockerDistributionInspectResponse, cancellationToken, _registryHttp);
        return !string.IsNullOrWhiteSpace(distribution.Descriptor?.Digest)
            ? distribution
            : throw new JsonException("Docker returned a registry descriptor without a digest.");
    }

    public async Task<DockerServiceListItem[]> ListServicesAsync(CancellationToken cancellationToken = default)
    {
        var services = await GetAsync("/services?status=true", Json.DockerServiceListItemArray, cancellationToken);
        if (services.Any(service => service is null || string.IsNullOrWhiteSpace(service.Id) ||
            string.IsNullOrWhiteSpace(service.Spec?.Name)))
        {
            throw new JsonException("Docker returned incomplete Swarm service information.");
        }

        return services;
    }

    public async Task<DockerServiceListItem[]> ListServicesByNameAsync(string name, CancellationToken cancellationToken = default)
    {
        var filters = Uri.EscapeDataString(JsonSerializer.Serialize(new Dictionary<string, string[]> { ["name"] = [name] }, Json.DictionaryStringStringArray));
        var services = await GetAsync($"/services?status=true&filters={filters}", Json.DockerServiceListItemArray, cancellationToken);
        if (services.Any(service => service is null || string.IsNullOrWhiteSpace(service.Id) ||
            string.IsNullOrWhiteSpace(service.Spec?.Name)))
        {
            throw new JsonException("Docker returned incomplete Swarm service information.");
        }

        return services;
    }

    public async Task<DockerServiceListItem> InspectServiceAsync(string id, CancellationToken cancellationToken)
    {
        var service = await GetAsync($"/services/{Uri.EscapeDataString(id)}", Json.DockerServiceListItem, cancellationToken);
        return !string.IsNullOrWhiteSpace(service.Id) && !string.IsNullOrWhiteSpace(service.Spec?.Name)
            ? service
            : throw new JsonException("Docker returned incomplete Swarm service information.");
    }

    public Task<DockerSwarmTask[]> ListTasksAsync(CancellationToken cancellationToken) =>
        GetAsync("/tasks", Json.DockerSwarmTaskArray, cancellationToken);

    public Task<DockerSwarmTask[]> ListTasksAsync(string serviceId, CancellationToken cancellationToken)
    {
        // A Swarm service ID consists of lowercase base36 digits.
        if (serviceId.Length == 0 || !serviceId.All(character => char.IsAsciiLetterOrDigit(character) || character == '-'))
        {
            throw new JsonException("Docker returned an invalid service ID.");
        }

        var filters = Uri.EscapeDataString($$"""{"service":["{{serviceId}}"]}""");
        return GetAsync($"/tasks?filters={filters}", Json.DockerSwarmTaskArray, cancellationToken);
    }

    public async Task RemoveServiceAsync(string id, CancellationToken cancellationToken)
    {
        var prefix = await GetApiPrefixAsync(cancellationToken);
        try
        {
            using var response = await _http.DeleteAsync($"{prefix}/services/{Uri.EscapeDataString(id)}", cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken);
            ReadCache.NotifyMutation();
        }
        catch (HttpRequestException error)
        {
            ResetPrefixIfTransportOrServerFailure(error);
            throw;
        }
    }

    public async Task<DockerSecret[]> ListSecretsAsync(
        Dictionary<string, string[]>? filters = null, CancellationToken cancellationToken = default)
    {
        var path = filters is { Count: > 0 }
            ? $"/secrets?filters={Uri.EscapeDataString(JsonSerializer.Serialize(filters, Json.DictionaryStringStringArray))}"
            : "/secrets";
        var secrets = await GetAsync(path, Json.DockerSecretArray, cancellationToken);
        if (secrets.Any(secret => secret is null || string.IsNullOrWhiteSpace(secret.Id) ||
            string.IsNullOrWhiteSpace(secret.Spec?.Name)))
        {
            throw new JsonException("Docker returned incomplete Swarm secret information.");
        }

        return secrets;
    }

    public async Task<DockerSecretCreateResponse> CreateSecretAsync(
        DockerSecretCreateRequest request, CancellationToken cancellationToken = default)
    {
        var prefix = await GetApiPrefixAsync(cancellationToken);
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, $"{prefix}/secrets/create")
            {
                Content = JsonContent.Create(request, Json.DockerSecretCreateRequest)
            };
            using var response = await _http.SendAsync(message, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    ControlledSecretCreateErrorMessage(response.StatusCode), null, response.StatusCode);
            }

            var created = await response.Content.ReadFromJsonAsync(Json.DockerSecretCreateResponse, cancellationToken)
                ?? throw new JsonException("Docker returned an empty Swarm secret creation response.");
            if (string.IsNullOrWhiteSpace(created.Id))
                throw new JsonException("Docker created a secret without returning its ID.");

            ReadCache.NotifyMutation();
            return created;
        }
        catch (HttpRequestException error)
        {
            ResetPrefixIfTransportOrServerFailure(error);
            throw new HttpRequestException(
                ControlledSecretCreateErrorMessage(error.StatusCode), null, error.StatusCode);
        }
    }

    private static string ControlledSecretCreateErrorMessage(HttpStatusCode? status) => status switch
    {
        HttpStatusCode.BadRequest => "Docker Swarm rejected the secret creation request.",
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "Docker Swarm denied permission to create the secret.",
        HttpStatusCode.Conflict => "A Docker Swarm secret with the generated name already exists. Retry the request.",
        HttpStatusCode.RequestEntityTooLarge => "Secret value exceeds Docker Swarm's maximum size limit.",
        HttpStatusCode.NotFound => "Docker Swarm secrets endpoint was not found.",
        HttpStatusCode.GatewayTimeout => "Timed out waiting for Docker Swarm to create the secret.",
        { } code when (int)code >= 500 => "Docker Swarm encountered an error while creating the secret.",
        { } code => $"Docker Swarm could not create the secret (HTTP {(int)code}).",
        null => "Could not communicate with Docker Swarm while creating the secret."
    };

    public async Task RemoveSecretAsync(string id, CancellationToken cancellationToken = default)
    {
        var prefix = await GetApiPrefixAsync(cancellationToken);
        try
        {
            using var response = await _http.DeleteAsync($"{prefix}/secrets/{Uri.EscapeDataString(id)}", cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken);
            ReadCache.EvictSecret(id);
            ReadCache.NotifyMutation();
        }
        catch (HttpRequestException error)
        {
            ResetPrefixIfTransportOrServerFailure(error);
            throw;
        }
    }

    public static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        string? message = null;
        try
        {
            if (response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                message = (await response.Content.ReadFromJsonAsync(Json.DockerErrorResponse, cancellationToken))?.Message;
            }
        }
        catch (JsonException)
        {
            // Preserve the HTTP status when the daemon returns a malformed error.
        }

        throw new HttpRequestException(message ?? $"Docker returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
    }

    public async Task<DockerServiceCreateResponse> CreateServiceAsync(
        DockerServiceSpec request, CancellationToken cancellationToken = default, string? registryAuth = null)
    {
        using var message = CreateServiceSpecMessage("/services/create", request, registryAuth);
        var service = await SendAsync(message, Json.DockerServiceCreateResponse, cancellationToken, _registryHttp);
        if (string.IsNullOrWhiteSpace(service.Id))
            throw new JsonException("Docker created a service without returning its ID.");

        ReadCache.NotifyMutation();
        return service;
    }

    public async Task<HttpResponseMessage> OpenServiceLogsAsync(
        string id, int tail, CancellationToken cancellationToken, bool follow = true)
    {
        var prefix = await GetApiPrefixAsync(cancellationToken);
        var path = FormattableString.Invariant(
            $"{prefix}/services/{Uri.EscapeDataString(id)}/logs?stdout=true&stderr=true&follow={(follow ? "true" : "false")}&tail={tail}");
        try
        {
            var response = await _http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode &&
                (response.StatusCode == HttpStatusCode.BadRequest || (int)response.StatusCode >= 500))
            {
                _apiPrefix = null;
            }
            return response;
        }
        catch (HttpRequestException error)
        {
            ResetPrefixIfTransportOrServerFailure(error);
            throw;
        }
    }

    public async Task<DockerServiceUpdateResponse> UpdateServiceAsync(
        string id, ulong version, DockerServiceSpec request, string? registryAuthFrom = null,
        string? rollback = null, string? registryAuth = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var path = FormattableString.Invariant($"/services/{Uri.EscapeDataString(id)}/update?version={version}");
        if (registryAuthFrom is not null)
        {
            path += $"&registryAuthFrom={Uri.EscapeDataString(registryAuthFrom)}";
        }

        if (rollback is not null)
        {
            path += $"&rollback={Uri.EscapeDataString(rollback)}";
        }

        using var message = CreateServiceSpecMessage(path, request, registryAuth);
        var updated = await SendAsync(message, Json.DockerServiceUpdateResponse, cancellationToken, _registryHttp);
        ReadCache.NotifyMutation();
        return updated;
    }

    public static bool IsUpdateOutOfSequence(HttpRequestException error) =>
        error.StatusCode == HttpStatusCode.Conflict ||
        error.Message.Contains("update out of sequence", StringComparison.OrdinalIgnoreCase);

    public static int MeasureServiceSpecBytes(DockerServiceSpec spec) =>
        JsonSerializer.SerializeToUtf8Bytes(spec, Json.DockerServiceSpec).Length;

    private static HttpRequestMessage CreateServiceSpecMessage(string path, DockerServiceSpec spec, string? registryAuth)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(spec, Json.DockerServiceSpec)
        };
        if (!string.IsNullOrEmpty(registryAuth))
        {
            message.Headers.TryAddWithoutValidation("X-Registry-Auth", registryAuth);
        }

        return message;
    }

    public void Dispose()
    {
        ReadCache.ClearAll();
        _registryHttp.Dispose();
        _http.Dispose();
    }

    public async Task<DockerContainerInspectResponse?> InspectContainerIfPresentAsync(
        string nameOrId, CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetAsync($"/containers/{Uri.EscapeDataString(nameOrId)}/json",
                Json.DockerContainerInspectResponse, cancellationToken);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<bool> ImageExistsAsync(string image, CancellationToken cancellationToken = default)
    {
        var prefix = await GetApiPrefixAsync(cancellationToken);
        try
        {
            using var response = await _http.GetAsync(
                $"{prefix}/images/{Uri.EscapeDataString(image)}/json", cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return false;
            await EnsureSuccessAsync(response, cancellationToken);
            return true;
        }
        catch (HttpRequestException error)
        {
            ResetPrefixIfTransportOrServerFailure(error);
            throw;
        }
    }

    public async Task PullImageAsync(string image, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(image);
        var prefix = await GetApiPrefixAsync(cancellationToken);
        var (fromImage, tag) = SplitImageAndTag(image);
        var path = $"{prefix}/images/create?fromImage={Uri.EscapeDataString(fromImage)}";
        if (!string.IsNullOrEmpty(tag))
            path += $"&tag={Uri.EscapeDataString(tag)}";

        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        try
        {
            using var response = await _registryHttp.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken);
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var reader = new StreamReader(stream);
            string? line;
            while ((line = await reader.ReadLineAsync(cancellationToken)) is not null)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                try
                {
                    var message = JsonSerializer.Deserialize(line, Json.DockerStreamMessage);
                    var err = message?.ErrorDetail?.Message ?? message?.Error;
                    if (!string.IsNullOrWhiteSpace(err))
                        throw new DockerOperationException(502, $"Could not pull image '{image}': {err.Trim()}");
                }
                catch (JsonException)
                {
                    // Ignore non-JSON progress fragments.
                }
            }
        }
        catch (HttpRequestException error)
        {
            ResetPrefixIfTransportOrServerFailure(error);
            throw;
        }
    }

    public async Task<DockerContainerCreateResponse> CreateContainerAsync(
        string name, DockerContainerCreateRequest spec, CancellationToken cancellationToken = default)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, $"/containers/create?name={Uri.EscapeDataString(name)}")
        {
            Content = JsonContent.Create(spec, Json.DockerContainerCreateRequest)
        };
        var created = await SendAsync(message, Json.DockerContainerCreateResponse, cancellationToken);
        if (string.IsNullOrWhiteSpace(created.Id))
            throw new JsonException("Docker created a container without returning its ID.");
        return created;
    }

    public async Task PutContainerArchiveAsync(
        string containerId, string path, Stream tarStream, CancellationToken cancellationToken = default)
    {
        var prefix = await GetApiPrefixAsync(cancellationToken);
        using var request = new HttpRequestMessage(
            HttpMethod.Put,
            $"{prefix}/containers/{Uri.EscapeDataString(containerId)}/archive?path={Uri.EscapeDataString(path)}")
        {
            Content = new StreamContent(tarStream)
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-tar");
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken);
        }
        catch (HttpRequestException error)
        {
            ResetPrefixIfTransportOrServerFailure(error);
            throw;
        }
    }

    public async Task StartContainerAsync(string containerId, CancellationToken cancellationToken = default)
    {
        var prefix = await GetApiPrefixAsync(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{prefix}/containers/{Uri.EscapeDataString(containerId)}/start");
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotModified)
                return;
            await EnsureSuccessAsync(response, cancellationToken);
        }
        catch (HttpRequestException error)
        {
            ResetPrefixIfTransportOrServerFailure(error);
            throw;
        }
    }

    public async Task StopContainerAsync(string containerId, int timeoutSeconds = 10, CancellationToken cancellationToken = default)
    {
        var prefix = await GetApiPrefixAsync(cancellationToken);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{prefix}/containers/{Uri.EscapeDataString(containerId)}/stop?t={timeoutSeconds}");
        try
        {
            using var response = await _registryHttp.SendAsync(request, cancellationToken);
            if (response.StatusCode is HttpStatusCode.NotModified or HttpStatusCode.NotFound)
                return;
            await EnsureSuccessAsync(response, cancellationToken);
        }
        catch (HttpRequestException error)
        {
            ResetPrefixIfTransportOrServerFailure(error);
            throw;
        }
    }

    public async Task RestartContainerAsync(string containerId, int timeoutSeconds = 10, CancellationToken cancellationToken = default)
    {
        var prefix = await GetApiPrefixAsync(cancellationToken);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{prefix}/containers/{Uri.EscapeDataString(containerId)}/restart?t={timeoutSeconds}");
        try
        {
            using var response = await _registryHttp.SendAsync(request, cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken);
        }
        catch (HttpRequestException error)
        {
            ResetPrefixIfTransportOrServerFailure(error);
            throw;
        }
    }

    public async Task RemoveContainerAsync(string containerId, bool force = false, CancellationToken cancellationToken = default)
    {
        var prefix = await GetApiPrefixAsync(cancellationToken);
        var suffix = force ? "?force=true" : string.Empty;
        try
        {
            using var response = await _http.DeleteAsync(
                $"{prefix}/containers/{Uri.EscapeDataString(containerId)}{suffix}", cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return;
            await EnsureSuccessAsync(response, cancellationToken);
        }
        catch (HttpRequestException error)
        {
            ResetPrefixIfTransportOrServerFailure(error);
            throw;
        }
    }

    public async Task<(int ExitCode, string Output)> ExecContainerAsync(
        string containerId, string[] cmd, CancellationToken cancellationToken = default)
    {
        using var createRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"/containers/{Uri.EscapeDataString(containerId)}/exec")
        {
            Content = JsonContent.Create(
                new DockerExecCreateRequest(AttachStdout: true, AttachStderr: true, Cmd: cmd, Tty: false),
                Json.DockerExecCreateRequest)
        };
        var created = await SendAsync(createRequest, Json.DockerExecCreateResponse, cancellationToken);
        if (string.IsNullOrWhiteSpace(created.Id))
            throw new JsonException("Docker exec creation did not return an ID.");

        var prefix = await GetApiPrefixAsync(cancellationToken);
        using var startRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"{prefix}/exec/{Uri.EscapeDataString(created.Id)}/start")
        {
            Content = JsonContent.Create(new DockerExecStartRequest(Detach: false, Tty: false), Json.DockerExecStartRequest)
        };

        var output = new System.Text.StringBuilder();
        try
        {
            using var response = await _registryHttp.SendAsync(
                startRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken);
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            await foreach (var entry in DockerLogReader.ReadAsync(stream, multiplexed: true, cancellationToken))
            {
                if (output.Length < 64 * 1024)
                    output.Append(entry.Text);
            }
        }
        catch (HttpRequestException error)
        {
            ResetPrefixIfTransportOrServerFailure(error);
            throw;
        }

        var inspect = await GetAsync($"/exec/{Uri.EscapeDataString(created.Id)}/json",
            Json.DockerExecInspectResponse, cancellationToken);
        return (inspect.ExitCode, output.ToString());
    }

    public async Task EnsureLabeledVolumeAsync(
        string name, string labelKey, string labelValue, CancellationToken cancellationToken = default)
    {
        var existing = await InspectVolumeIfPresentAsync(name, cancellationToken);
        if (existing is not null)
        {
            if (existing.Labels?.GetValueOrDefault(labelKey) != labelValue)
            {
                throw new DockerOperationException(
                    409,
                    $"A volume named '{name}' already exists without UnHost ownership metadata ({labelKey}={labelValue}). Resolve the name conflict before continuing.");
            }
            return;
        }

        var created = await CreateVolumeAsync(name, new() { [labelKey] = labelValue }, cancellationToken: cancellationToken);
        if (created.Labels?.GetValueOrDefault(labelKey) != labelValue)
        {
            throw new DockerOperationException(
                409,
                $"A volume named '{name}' already exists without UnHost ownership metadata ({labelKey}={labelValue}). Resolve the name conflict before continuing.");
        }
    }

    public async Task<string> EnsureBridgeNetworkAsync(
        string name, string labelKey, string labelValue, CancellationToken cancellationToken = default)
    {
        try
        {
            var existing = await GetAsync($"/networks/{Uri.EscapeDataString(name)}", Json.DockerNetwork, cancellationToken);
            if (!string.Equals(existing.Driver, "bridge", StringComparison.Ordinal) ||
                existing.Labels?.GetValueOrDefault(labelKey) != labelValue)
            {
                throw new DockerOperationException(
                    409,
                    $"A Docker network named '{name}' already exists and is not managed by UnHost.");
            }

            return !string.IsNullOrWhiteSpace(existing.Id)
                ? existing.Id
                : throw new JsonException($"Docker returned network '{name}' without an ID.");
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            // Create below.
        }

        using var message = new HttpRequestMessage(HttpMethod.Post, "/networks/create")
        {
            Content = JsonContent.Create(
                new DockerNetworkCreateRequest(name, "bridge", "local", new() { [labelKey] = labelValue }),
                Json.DockerNetworkCreateRequest)
        };
        var created = await SendAsync(message, Json.DockerNetworkCreateResponse, cancellationToken);
        return !string.IsNullOrWhiteSpace(created.Id)
            ? created.Id
            : throw new JsonException($"Docker created network '{name}' without returning its ID.");
    }

    public async Task<string> EnsureAttachableOverlayNetworkAsync(
        string name, string swarmId, string labelKey, string labelValue, CancellationToken cancellationToken = default)
    {
        try
        {
            var existing = await GetAsync($"/networks/{Uri.EscapeDataString(name)}", Json.DockerNetwork, cancellationToken);
            if (!string.Equals(existing.Driver, "overlay", StringComparison.Ordinal) ||
                !string.Equals(existing.Scope, "swarm", StringComparison.Ordinal) ||
                existing.Attachable != true ||
                existing.Labels?.GetValueOrDefault(labelKey) != labelValue ||
                existing.Labels?.GetValueOrDefault("unhost.registry.swarm") != swarmId)
            {
                throw new DockerOperationException(
                    409,
                    $"A Docker network named '{name}' already exists and is not a compatible UnHost attachable overlay network.");
            }

            return !string.IsNullOrWhiteSpace(existing.Id)
                ? existing.Id
                : throw new JsonException($"Docker returned network '{name}' without an ID.");
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            // Create below.
        }

        using var message = new HttpRequestMessage(HttpMethod.Post, "/networks/create")
        {
            Content = JsonContent.Create(
                new DockerNetworkCreateRequest(
                    name,
                    "overlay",
                    "swarm",
                    new()
                    {
                        [labelKey] = labelValue,
                        ["unhost.registry.swarm"] = swarmId
                    },
                    Attachable: true),
                Json.DockerNetworkCreateRequest)
        };
        var created = await SendAsync(message, Json.DockerNetworkCreateResponse, cancellationToken);
        return !string.IsNullOrWhiteSpace(created.Id)
            ? created.Id
            : throw new JsonException($"Docker created network '{name}' without returning its ID.");
    }

    public async Task ConnectContainerToNetworkAsync(
        string networkIdOrName, string containerId, string[]? aliases = null, CancellationToken cancellationToken = default)
    {
        var prefix = await GetApiPrefixAsync(cancellationToken);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{prefix}/networks/{Uri.EscapeDataString(networkIdOrName)}/connect")
        {
            Content = JsonContent.Create(
                new DockerNetworkConnectRequest(
                    containerId,
                    aliases is { Length: > 0 } ? new DockerEndpointSettings(aliases) : null),
                Json.DockerNetworkConnectRequest)
        };
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Conflict)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (body.Contains("already exists", StringComparison.OrdinalIgnoreCase) ||
                    body.Contains("already connected", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
            await EnsureSuccessAsync(response, cancellationToken);
        }
        catch (HttpRequestException error)
        {
            ResetPrefixIfTransportOrServerFailure(error);
            throw;
        }
    }

    public async Task DisconnectContainerFromNetworkAsync(
        string networkIdOrName, string containerId, bool force = false, CancellationToken cancellationToken = default)
    {
        var prefix = await GetApiPrefixAsync(cancellationToken);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{prefix}/networks/{Uri.EscapeDataString(networkIdOrName)}/disconnect")
        {
            Content = JsonContent.Create(
                new DockerNetworkDisconnectRequest(containerId, force),
                Json.DockerNetworkDisconnectRequest)
        };
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return;
            await EnsureSuccessAsync(response, cancellationToken);
        }
        catch (HttpRequestException error)
        {
            ResetPrefixIfTransportOrServerFailure(error);
            throw;
        }
    }

    private static (string FromImage, string? Tag) SplitImageAndTag(string image)
    {
        var trimmed = image.Trim();
        var atIndex = trimmed.IndexOf('@');
        if (atIndex >= 0)
            return (trimmed, null);

        var lastSlash = trimmed.LastIndexOf('/');
        var lastColon = trimmed.LastIndexOf(':');
        if (lastColon > lastSlash)
            return (trimmed[..lastColon], trimmed[(lastColon + 1)..]);

        return (trimmed, "latest");
    }

    private void ResetPrefixIfTransportOrServerFailure(HttpRequestException error)
    {
        // Reset the negotiated Engine API prefix on transport errors, 5xx failures, or HTTP 400
        // (which Docker returns when a replaced/downgraded daemon rejects the cached API version).
        // Preserve the prefix across routine 404/409 responses so missing resources don't force /version.
        if (error.StatusCode is null or HttpStatusCode.BadRequest || (int)error.StatusCode >= 500)
        {
            _apiPrefix = null;
        }
    }

    private async Task<T> GetAsync<T>(
        string path, JsonTypeInfo<T> type, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        return await SendAsync(request, type, cancellationToken);
    }

    private async Task<T> SendAsync<T>(
        HttpRequestMessage request, JsonTypeInfo<T> type, CancellationToken cancellationToken, HttpClient? client = null)
    {
        var http = client ?? _http;
        var prefix = await GetApiPrefixAsync(cancellationToken);
        request.RequestUri = new Uri(prefix + request.RequestUri, UriKind.Relative);

        // ResponseHeadersRead ends HttpClient.Timeout at response headers, so apply a linked
        // deadline across both SendAsync and streaming body deserialization.
        using var timeoutCts = http.Timeout != Timeout.InfiniteTimeSpan
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        timeoutCts?.CancelAfter(http.Timeout);
        var effectiveToken = timeoutCts?.Token ?? cancellationToken;

        try
        {
            using var response = await http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, effectiveToken);
            return await ReadAsync(response, type, effectiveToken);
        }
        catch (HttpRequestException error)
        {
            ResetPrefixIfTransportOrServerFailure(error);
            throw;
        }
        catch (OperationCanceledException)
        {
            _apiPrefix = null;
            throw;
        }
    }

    private async Task<string> GetApiPrefixAsync(CancellationToken cancellationToken)
    {
        if (_apiPrefix is { } prefix)
        {
            return prefix;
        }

        var daemon = await GetVersionAsync(cancellationToken);
        if (!Version.TryParse(daemon.ApiVersion, out var daemonMax) ||
            !Version.TryParse(daemon.MinApiVersion, out var daemonMin))
        {
            throw new JsonException("Docker returned an invalid Engine API version range.");
        }

        var selected = daemonMax < MaximumApiVersion ? daemonMax : MaximumApiVersion;
        if (selected < MinimumApiVersion || selected < daemonMin)
        {
            throw new NotSupportedException(
                $"Docker Engine API {daemonMin} to {daemonMax} is incompatible with {MinimumApiVersion} to {MaximumApiVersion}.");
        }

        return _apiPrefix = $"/v{selected}";
    }

    private static async Task<T> ReadAsync<T>(
        HttpResponseMessage response, JsonTypeInfo<T> type, CancellationToken cancellationToken)
    {
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync(type, cancellationToken)
            ?? throw new JsonException("Docker returned a null response.");
    }
}
