using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Unhost.Application;
using Unhost.Application.Models.DTO.Request;
using Unhost.Docker.Models;
using Unhost.Registry;

namespace Unhost.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class RegistryTests
{
    [Theory]
    [InlineData("ghcr.io", "ghcr.io")]
    [InlineData("https://GHCR.IO/", "ghcr.io")]
    [InlineData("https://ghcr.io/v2/", "ghcr.io")]
    [InlineData("ghcr.io:443", "ghcr.io")]
    [InlineData("docker.io", "docker.io")]
    [InlineData("https://index.docker.io/v1/", "docker.io")]
    [InlineData("registry-1.docker.io", "docker.io")]
    [InlineData("localhost:5000", "localhost:5000")]
    [InlineData("http://localhost:5000/", "http://localhost:5000")]
    [InlineData("http://127.0.0.1:5000", "http://127.0.0.1:5000")]
    [InlineData("registry.example.com:5000", "registry.example.com:5000")]
    public void NormalizeServerAddress_NormalizesValidAddresses(string input, string expected)
    {
        Assert.Equal(expected, RegistryAddress.NormalizeServerAddress(input));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ftp://ghcr.io")]
    [InlineData("http://ghcr.io")]
    [InlineData("http://registry.example.com:5000")]
    [InlineData("ghcr.io:0")]
    [InlineData("ghcr.io/org/repo")]
    [InlineData("user:pass@ghcr.io")]
    [InlineData("ghcr.io?foo=bar")]
    public void NormalizeServerAddress_RejectsInvalidAddresses(string input)
    {
        Assert.Null(RegistryAddress.NormalizeServerAddress(input));
    }

    [Theory]
    [InlineData("docker.io", "nginx:stable", true)]
    [InlineData("docker.io", "library/nginx:stable", true)]
    [InlineData("docker.io", "myorg/myapp:1.0", true)]
    [InlineData("docker.io", "docker.io/myorg/myapp:1.0", true)]
    [InlineData("docker.io", "Registry/team/app:1", false)]
    [InlineData("ghcr.io", "ghcr.io/myorg/myapp:v2", true)]
    [InlineData("ghcr.io", "ghcr.io:443/myorg/myapp:v2", true)]
    [InlineData("ghcr.io", "GHCR.IO/myorg/myapp@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", true)]
    [InlineData("localhost:5000", "localhost:5000/team/app:latest", true)]
    [InlineData("http://localhost:5000", "localhost:5000/team/app:latest", true)]
    [InlineData("ghcr.io", "nginx:stable", false)]
    [InlineData("ghcr.io", "registry.example.com/org/app:1.0", false)]
    public void MatchesImage_MatchesCanonicalRegistryHost(string serverAddress, string image, bool expected)
    {
        Assert.Equal(expected, RegistryAddress.MatchesImage(serverAddress, image));
    }

    [Fact]
    public void DockerRegistryAuthConfig_EncodesBase64UrlWithPadding()
    {
        const string secret = "p~a?s>s+/é_token";
        var config = new DockerRegistryAuthConfig("alice", secret, "https://index.docker.io/v1/");
        var encoded = config.EncodeHeader();

        Assert.DoesNotContain('+', encoded);
        Assert.DoesNotContain('/', encoded);
        Assert.Equal(0, encoded.Length % 4);

        var standard = encoded.Replace('-', '+').Replace('_', '/');
        var json = Encoding.UTF8.GetString(Convert.FromBase64String(standard));
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("alice", doc.RootElement.GetProperty("username").GetString());
        Assert.Equal(secret, doc.RootElement.GetProperty("password").GetString());
        Assert.Equal("https://index.docker.io/v1/", doc.RootElement.GetProperty("serveraddress").GetString());

        Assert.Equal("{}", Encoding.UTF8.GetString(Convert.FromBase64String(
            DockerRegistryAuthConfig.EmptyHeader.Replace('-', '+').Replace('_', '/'))));
    }

    [Fact]
    public void SecretBearingDtos_DoNotLeakSecretsInToString()
    {
        const string secret = "super-secret-pat-value";
        var create = new CreateRegistryCredentialRequest("GHCR", "ghcr.io", "alice", secret);
        var update = new UpdateRegistryCredentialRequest("GHCR", "ghcr.io", "alice", secret);
        var dockerAuth = new DockerRegistryAuthConfig("alice", secret, "ghcr.io");

        Assert.DoesNotContain(secret, create.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, update.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, dockerAuth.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RegistryValidator_CompletesBearerChallengeFlowAndPrefersBearerOverUnsupportedSchemes()
    {
        string? seenTokenAuth = null;
        string? seenBearerHeader = null;
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsoluteUri == "https://ghcr.io/v2/")
            {
                if (request.Headers.Authorization is null)
                {
                    var challenge = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                    challenge.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Negotiate"));
                    challenge.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue(
                        "Bearer",
                        "realm=\"https://ghcr.io/token\",service=\"ghcr.io\",scope=\"repository:user/app:pull\""));
                    return challenge;
                }

                seenBearerHeader = request.Headers.Authorization.ToString();
                var ok = new HttpResponseMessage(HttpStatusCode.OK);
                ok.Headers.TryAddWithoutValidation("Docker-Distribution-API-Version", "registry/2.0");
                return ok;
            }

            if (request.RequestUri.AbsoluteUri.StartsWith("https://ghcr.io/token?", StringComparison.Ordinal))
            {
                seenTokenAuth = request.Headers.Authorization?.ToString();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"token":"issued-jwt"}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var validator = new RegistryValidator(new HttpClient(handler));
        var outcome = await validator.ValidateAsync("ghcr.io", "alice", "secret-token", CancellationToken.None);

        Assert.True(outcome.Verified);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("alice:secret-token")), seenTokenAuth);
        Assert.Equal("Bearer issued-jwt", seenBearerHeader);
    }

    [Fact]
    public async Task RegistryValidator_ReturnsActionable422OnExpiredOrInvalidCredentials()
    {
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsoluteUri == "https://ghcr.io/v2/")
            {
                var challenge = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                challenge.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Basic", "realm=\"Registry\""));
                return challenge;
            }

            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });

        var validator = new RegistryValidator(new HttpClient(handler));
        var error = await Assert.ThrowsAsync<RegistryOperationException>(() =>
            validator.ValidateAsync("ghcr.io", "alice", "expired-token", CancellationToken.None));

        Assert.Equal(422, error.StatusCode);
        Assert.Contains("expired", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("expired-token", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RegistryValidator_RejectsUntrustedThirdPartyBearerRealm()
    {
        var handler = new StubHandler(_ =>
        {
            var challenge = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            challenge.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue(
                "Bearer",
                "realm=\"https://evil.example.com/token\",service=\"ghcr.io\""));
            return challenge;
        });

        var validator = new RegistryValidator(new HttpClient(handler));
        var error = await Assert.ThrowsAsync<RegistryOperationException>(() =>
            validator.ValidateAsync("ghcr.io", "alice", "secret", CancellationToken.None));

        Assert.Equal(502, error.StatusCode);
        Assert.Contains("untrusted", error.Message, StringComparison.OrdinalIgnoreCase);

        // Shared multi-part public suffix (co.uk) and multi-level descendant subdomains must NOT be trusted.
        Assert.False(RegistryAddress.IsTrustedTokenRealm(
            "registry.company.co.uk",
            new Uri("https://registry.company.co.uk/v2/"),
            new Uri("https://attacker.co.uk/token")));
        Assert.False(RegistryAddress.IsTrustedTokenRealm(
            "registry.example.com",
            new Uri("https://registry.example.com/v2/"),
            new Uri("https://auth.tenant.registry.example.com/token")));
        Assert.True(RegistryAddress.IsTrustedTokenRealm(
            "registry.example.com",
            new Uri("https://registry.example.com/v2/"),
            new Uri("https://auth.registry.example.com/token")));
        Assert.True(RegistryAddress.IsTrustedTokenRealm(
            "docker.io",
            new Uri("https://registry-1.docker.io/v2/"),
            new Uri("https://auth.docker.io/token")));
    }

    [Fact]
    public async Task RegistryValidator_DistinguishesAnonymousV2AndRejectsNonRegistry200()
    {
        var nonRegistry = new RegistryValidator(new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))));
        var error = await Assert.ThrowsAsync<RegistryOperationException>(() =>
            nonRegistry.ValidateAsync("ghcr.io", "alice", "secret", CancellationToken.None));
        Assert.Equal(422, error.StatusCode);

        var anonRegistry = new RegistryValidator(new HttpClient(new StubHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK);
            resp.Headers.TryAddWithoutValidation("Docker-Distribution-API-Version", "registry/2.0");
            return resp;
        })));
        var outcome = await anonRegistry.ValidateAsync("ghcr.io", "alice", "secret", CancellationToken.None);
        Assert.False(outcome.Verified);
        Assert.Contains("did not require authentication", outcome.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RegistryAddress_MatchesExplicitHttpDefaultPort()
    {
        Assert.Equal("http://localhost", RegistryAddress.NormalizeServerAddress("http://localhost:80"));
        Assert.True(RegistryAddress.MatchesImage("http://localhost:80", "localhost:80/team/app:1"));
        Assert.True(RegistryAddress.MatchesImage("http://localhost", "localhost:80/team/app:1"));
        Assert.False(RegistryAddress.MatchesImage("https://localhost", "localhost:80/team/app:1"));
        Assert.False(RegistryAddress.MatchesImage("http://localhost", "localhost:443/team/app:1"));
        Assert.True(RegistryAddress.MatchesImage("http://localhost:443", "localhost:443/team/app:1"));
        Assert.True(RegistryAddress.MatchesImage("https://localhost", "localhost:443/team/app:1"));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
