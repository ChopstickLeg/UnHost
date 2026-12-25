using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Unhost.Registry;

public sealed partial class RegistryValidator(HttpClient http) : IRegistryValidator
{
    private const int MaxTokenResponseBytes = 64 * 1024;
    private static readonly TimeSpan OverallTimeout = TimeSpan.FromSeconds(15);

    public async Task<RegistryValidationOutcome> ValidateAsync(
        string serverAddress,
        string username,
        string secret,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(OverallTimeout);
        var ct = deadline.Token;

        var endpoint = RegistryAddress.BuildV2Endpoint(serverAddress);
        using var initial = await SendOrThrowReachabilityAsync(
            () => ProbeV2Async(endpoint, null, ct),
            serverAddress,
            cancellationToken);

        if (initial.StatusCode == HttpStatusCode.OK)
        {
            EnsureDistributionApiHeader(initial, serverAddress);
            // Registry allows anonymous /v2/. Send Basic auth to confirm it does not reject the credentials,
            // while accurately reporting that anonymous /v2/ could not prove authentication.
            using var authed = await SendOrThrowReachabilityAsync(
                () => ProbeV2Async(endpoint, CreateBasicHeader(username, secret), ct),
                serverAddress,
                cancellationToken);
            EnsureRegistryStatus(authed.StatusCode, serverAddress);
            return new RegistryValidationOutcome(
                false,
                $"Registry '{serverAddress}' is reachable, but it did not require authentication on /v2/ so credentials could not be fully verified.");
        }

        if (initial.StatusCode != HttpStatusCode.Unauthorized)
        {
            EnsureRegistryStatus(initial.StatusCode, serverAddress);
            throw new InvalidOperationException($"Unexpected registry status {(int)initial.StatusCode}.");
        }

        var bearer = initial.Headers.WwwAuthenticate
            .FirstOrDefault(h => h.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase));
        var basic = initial.Headers.WwwAuthenticate
            .FirstOrDefault(h => h.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase));

        if (bearer is not null)
        {
            var token = await ExchangeBearerTokenAsync(
                bearer.Parameter, endpoint, serverAddress, username, secret, ct, cancellationToken);
            using var bearerResponse = await SendOrThrowReachabilityAsync(
                () => ProbeV2Async(endpoint, new AuthenticationHeaderValue("Bearer", token), ct),
                serverAddress,
                cancellationToken);
            EnsureRegistryStatus(bearerResponse.StatusCode, serverAddress);
            return new RegistryValidationOutcome(true, $"Verified credentials for '{serverAddress}'.");
        }

        if (basic is not null)
        {
            using var basicResponse = await SendOrThrowReachabilityAsync(
                () => ProbeV2Async(endpoint, CreateBasicHeader(username, secret), ct),
                serverAddress,
                cancellationToken);
            EnsureRegistryStatus(basicResponse.StatusCode, serverAddress);
            return new RegistryValidationOutcome(true, $"Verified credentials for '{serverAddress}'.");
        }

        var firstScheme = initial.Headers.WwwAuthenticate.FirstOrDefault()?.Scheme;
        if (!string.IsNullOrWhiteSpace(firstScheme))
        {
            throw new RegistryOperationException(422,
                $"Registry '{serverAddress}' uses unsupported authentication scheme '{firstScheme}'.");
        }

        throw new RegistryOperationException(422,
            $"Authentication failed for registry '{serverAddress}'. Verify the username and password or access token, and check whether the credential has expired.");
    }

    private async Task<string> ExchangeBearerTokenAsync(
        string? challengeParameters,
        Uri registryEndpoint,
        string serverAddress,
        string username,
        string secret,
        CancellationToken deadlineToken,
        CancellationToken callerToken)
    {
        var parameters = ParseChallengeParameters(challengeParameters);
        if (!parameters.TryGetValue("realm", out var realmValue) ||
            !Uri.TryCreate(realmValue, UriKind.Absolute, out var realmUri))
        {
            throw new RegistryOperationException(502,
                $"Registry '{serverAddress}' returned an invalid authentication challenge.");
        }

        if (!RegistryAddress.IsTrustedTokenRealm(serverAddress, registryEndpoint, realmUri))
        {
            throw new RegistryOperationException(502,
                $"Registry '{serverAddress}' advertised an untrusted or insecure authentication endpoint.");
        }

        var queryParts = new List<string>();
        if (parameters.TryGetValue("service", out var service) && !string.IsNullOrEmpty(service))
            queryParts.Add($"service={Uri.EscapeDataString(service)}");
        if (parameters.TryGetValue("scope", out var scope) && !string.IsNullOrEmpty(scope))
            queryParts.Add($"scope={Uri.EscapeDataString(scope)}");

        var tokenUrl = realmUri.ToString();
        if (queryParts.Count > 0)
        {
            tokenUrl += (tokenUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?") + string.Join("&", queryParts);
        }

        using var tokenResponse = await SendOrThrowReachabilityAsync(async () =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, tokenUrl);
            request.Headers.Authorization = CreateBasicHeader(username, secret);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadlineToken);
        }, serverAddress, callerToken);

        if (tokenResponse.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new RegistryOperationException(422,
                $"Authentication failed for registry '{serverAddress}'. Verify the username and password or access token, and check whether the credential has expired.");
        }

        if (tokenResponse.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new RegistryOperationException(422,
                $"Registry '{serverAddress}' denied access for these credentials. Verify that the account or token has registry access.");
        }

        if (!tokenResponse.IsSuccessStatusCode)
        {
            throw new RegistryOperationException(502,
                $"Registry '{serverAddress}' token service returned HTTP {(int)tokenResponse.StatusCode}.");
        }

        byte[] body;
        try
        {
            body = await ReadBoundedBytesAsync(tokenResponse.Content, MaxTokenResponseBytes, deadlineToken);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException or IOException)
        {
            throw new RegistryOperationException(502,
                $"Could not read the authentication token from registry '{serverAddress}'.");
        }

        RegistryTokenResponse? payload;
        try
        {
            payload = JsonSerializer.Deserialize(body, RegistryJsonContext.Default.RegistryTokenResponse);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            throw new RegistryOperationException(502,
                $"Registry '{serverAddress}' returned an unreadable authentication token response.");
        }

        var token = !string.IsNullOrWhiteSpace(payload?.Token) ? payload.Token : payload?.AccessToken;
        if (string.IsNullOrWhiteSpace(token) ||
            token.Any(c => c <= 0x20 || c >= 0x7F))
        {
            throw new RegistryOperationException(502,
                $"Registry '{serverAddress}' did not return a valid authentication token.");
        }

        return token;
    }

    private async Task<HttpResponseMessage> ProbeV2Async(
        Uri endpoint,
        AuthenticationHeaderValue? authorization,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        if (authorization is not null)
            request.Headers.Authorization = authorization;
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    private static async Task<HttpResponseMessage> SendOrThrowReachabilityAsync(
        Func<Task<HttpResponseMessage>> action,
        string serverAddress,
        CancellationToken callerToken)
    {
        try
        {
            return await action();
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            throw new RegistryOperationException(502,
                $"Could not reach registry '{serverAddress}'. Verify the server address and network connectivity.");
        }
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is { } contentLength && contentLength > maxBytes)
        {
            throw new RegistryOperationException(502, "Registry authentication token response exceeded the maximum allowed size.");
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var memory = new MemoryStream();
        var buffer = new byte[4096];
        var total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
                return memory.ToArray();

            total += read;
            if (total > maxBytes)
            {
                throw new RegistryOperationException(502, "Registry authentication token response exceeded the maximum allowed size.");
            }

            memory.Write(buffer, 0, read);
        }
    }

    private static void EnsureDistributionApiHeader(HttpResponseMessage response, string serverAddress)
    {
        if (!response.Headers.TryGetValues("Docker-Distribution-API-Version", out var values) ||
            !values.Any(v => v.StartsWith("registry/2.0", StringComparison.OrdinalIgnoreCase)))
        {
            throw new RegistryOperationException(422,
                $"'{serverAddress}' did not respond as an OCI/Docker v2 registry. Verify the registry server address.");
        }
    }

    private static void EnsureRegistryStatus(HttpStatusCode statusCode, string serverAddress)
    {
        if (statusCode == HttpStatusCode.OK)
            return;

        if (statusCode == HttpStatusCode.Unauthorized)
        {
            throw new RegistryOperationException(422,
                $"Authentication failed for registry '{serverAddress}'. Verify the username and password or access token, and check whether the credential has expired.");
        }

        if (statusCode == HttpStatusCode.Forbidden)
        {
            throw new RegistryOperationException(422,
                $"Registry '{serverAddress}' denied access for these credentials. Verify that the account or token has registry pull permissions.");
        }

        if (statusCode == HttpStatusCode.NotFound)
        {
            throw new RegistryOperationException(422,
                $"'{serverAddress}' did not respond as an OCI/Docker v2 registry. Verify the registry server address.");
        }

        throw new RegistryOperationException(502,
            $"Registry '{serverAddress}' returned HTTP {(int)statusCode} while validating credentials.");
    }

    private static AuthenticationHeaderValue CreateBasicHeader(string username, string secret)
    {
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{secret}"));
        return new AuthenticationHeaderValue("Basic", encoded);
    }

    private static Dictionary<string, string> ParseChallengeParameters(string? parameter)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(parameter))
            return result;

        foreach (Match match in ChallengeParamRegex().Matches(parameter))
        {
            var key = match.Groups["key"].Value;
            var value = match.Groups["quoted"].Success
                ? match.Groups["quoted"].Value
                : match.Groups["unquoted"].Value;
            result[key] = value;
        }

        return result;
    }

    [GeneratedRegex(@"(?<key>[A-Za-z0-9_-]+)=(?:""(?<quoted>[^""]*)""|(?<unquoted>[^,\s]+))", RegexOptions.CultureInvariant)]
    private static partial Regex ChallengeParamRegex();
}

internal sealed record RegistryTokenResponse(
    [property: JsonPropertyName("token")] string? Token,
    [property: JsonPropertyName("access_token")] string? AccessToken)
{
    public override string ToString() => nameof(RegistryTokenResponse);
}

[JsonSerializable(typeof(RegistryTokenResponse))]
internal sealed partial class RegistryJsonContext : JsonSerializerContext;
