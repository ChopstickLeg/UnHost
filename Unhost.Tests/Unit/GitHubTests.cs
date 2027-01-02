using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Unhost.GitHub;
using Unhost.GitHub.Models;

namespace Unhost.Tests.Unit;

public sealed class GitHubTests
{
    private static string CreateTestRsaPrivateKeyPem()
    {
        using var rsa = RSA.Create(2048);
        return rsa.ExportPkcs8PrivateKeyPem();
    }

    [Fact]
    public void JwtGenerator_CreatesValidRs256JwtVerifiableWithPublicKey()
    {
        using var rsa = RSA.Create(2048);
        var pem = rsa.ExportPkcs8PrivateKeyPem();
        var now = new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);

        var jwt = GitHubAppJwtGenerator.CreateJwt(424242, pem, now);
        var parts = jwt.Split('.');
        Assert.Equal(3, parts.Length);

        var signingInput = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
        var signature = Base64UrlDecode(parts[2]);
        Assert.True(rsa.VerifyData(signingInput, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

        var payloadJson = Encoding.UTF8.GetString(Base64UrlDecode(parts[1]));
        var payload = JsonSerializer.Deserialize(payloadJson, GitHubJsonSerializerContext.Default.GitHubJwtPayload);
        Assert.NotNull(payload);
        Assert.Equal("424242", payload.Issuer);
        Assert.Equal(now.AddSeconds(-60).ToUnixTimeSeconds(), payload.IssuedAt);
        Assert.Equal(now.AddMinutes(9).ToUnixTimeSeconds(), payload.ExpiresAt);
    }

    [Fact]
    public void JwtGenerator_RejectsInvalidKeyOrAppId()
    {
        Assert.Throws<GitHubOperationException>(() => GitHubAppJwtGenerator.CreateJwt(0, CreateTestRsaPrivateKeyPem()));
        Assert.Throws<GitHubOperationException>(() => GitHubAppJwtGenerator.CreateJwt(123, "not-a-pem"));
    }

    [Fact]
    public void WebhookVerifier_VerifiesHmacSha256Signature()
    {
        var payload = Encoding.UTF8.GetBytes("""{"ref":"refs/heads/main","after":"0123456789abcdef0123456789abcdef01234567"}""");
        const string secret = "super-webhook-secret-value";
        var signature = GitHubWebhookVerifier.ComputeSignature(payload, secret);

        Assert.True(GitHubWebhookVerifier.VerifySignature(payload, secret, signature));
        Assert.True(GitHubWebhookVerifier.VerifySignature(payload, secret, signature.ToUpperInvariant()));
        Assert.False(GitHubWebhookVerifier.VerifySignature(payload, "wrong-secret", signature));
        Assert.False(GitHubWebhookVerifier.VerifySignature(payload, secret, "sha256=deadbeef"));
        Assert.False(GitHubWebhookVerifier.VerifySignature(payload, secret, "sha1=" + signature[7..]));
        Assert.False(GitHubWebhookVerifier.VerifySignature(payload, secret, null));
    }

    [Fact]
    public void WebhookVerifier_ParsesPushPayloadAndExtractsBranch()
    {
        var json = Encoding.UTF8.GetBytes("""
            {
              "ref": "refs/heads/release/v2",
              "after": "ABCDEF0123456789ABCDEF0123456789ABCDEF01",
              "deleted": false,
              "head_commit": { "id": "abcdef0123456789abcdef0123456789abcdef01", "message": "Ship feature\n\nDetails" },
              "pusher": { "name": "alice" },
              "sender": { "id": 7, "login": "alice-gh" },
              "repository": {
                "id": 98765,
                "name": "demo",
                "full_name": "acme/demo",
                "private": true,
                "clone_url": "https://github.com/acme/demo.git",
                "default_branch": "main"
              },
              "installation": { "id": 555 }
            }
            """);

        var parsed = GitHubWebhookVerifier.ParsePushPayload("delivery-1", json);
        Assert.Equal("delivery-1", parsed.DeliveryId);
        Assert.Equal(98765, parsed.RepositoryId);
        Assert.Equal("acme/demo", parsed.RepositoryFullName);
        Assert.Equal("release/v2", parsed.BranchName);
        Assert.Equal("abcdef0123456789abcdef0123456789abcdef01", parsed.CommitSha);
        Assert.False(parsed.IsDeleted);
        Assert.Equal("alice-gh", parsed.PusherName);
        Assert.Equal("Ship feature", parsed.CommitMessage);
        Assert.Equal(555, parsed.InstallationId);
    }

    [Fact]
    public void WebhookVerifier_IdentifiesDeletedBranchesAndTagPushes()
    {
        var deletedJson = Encoding.UTF8.GetBytes("""
            {
              "ref": "refs/heads/old-branch",
              "after": "0000000000000000000000000000000000000000",
              "deleted": true,
              "repository": { "id": 1, "name": "demo", "full_name": "acme/demo", "private": false }
            }
            """);
        var deleted = GitHubWebhookVerifier.ParsePushPayload("del-1", deletedJson);
        Assert.True(deleted.IsDeleted);

        var tagJson = Encoding.UTF8.GetBytes("""
            {
              "ref": "refs/tags/v1.0.0",
              "after": "abcdef0123456789abcdef0123456789abcdef01",
              "deleted": false,
              "repository": { "id": 1, "name": "demo", "full_name": "acme/demo", "private": false }
            }
            """);
        var tag = GitHubWebhookVerifier.ParsePushPayload("tag-1", tagJson);
        Assert.Null(tag.BranchName);
    }

    [Fact]
    public void Validation_ValidatesUrlsNamesAndBuildsManifest()
    {
        Assert.Equal("https://unhost.example.com", GitHubValidation.ValidatePublicBaseUrl("https://UnHost.Example.com/"));
        Assert.Equal("http://localhost:8080", GitHubValidation.ValidatePublicBaseUrl("http://localhost:8080"));
        Assert.Throws<GitHubOperationException>(() => GitHubValidation.ValidatePublicBaseUrl("http://unhost.example.com"));
        Assert.Throws<GitHubOperationException>(() => GitHubValidation.ValidatePublicBaseUrl("https://unhost.example.com/subpath"));
        Assert.Throws<GitHubOperationException>(() => GitHubValidation.ValidatePublicBaseUrl("https://user:pass@unhost.example.com"));

        var manifest = GitHubValidation.BuildAppManifest("UnHost Deploy", "https://unhost.example.com", "route-123");
        Assert.Equal("https://unhost.example.com/api/webhooks/github/route-123", manifest.HookAttributes.Url);
        Assert.Equal("https://unhost.example.com/api/github/apps/callback", manifest.RedirectUrl);
        Assert.Equal("https://unhost.example.com/api/github/apps/route-123/setup", manifest.SetupUrl);
        Assert.False(manifest.Public);
        Assert.Equal("read", manifest.DefaultPermissions["contents"]);
        Assert.Equal("read", manifest.DefaultPermissions["metadata"]);
        Assert.Equal(["push"], manifest.DefaultEvents);

        Assert.Equal("https://github.com/settings/apps/new?state=abc",
            GitHubValidation.BuildManifestSubmissionUrl("https://github.com", null, "abc"));
        Assert.Equal("https://github.com/organizations/my-org/settings/apps/new?state=abc",
            GitHubValidation.BuildManifestSubmissionUrl("https://github.com", "my-org", "abc"));
    }

    [Fact]
    public async Task GitHubClient_ConvertsManifestAndListsInstallationsReposAndBranches()
    {
        var pem = CreateTestRsaPrivateKeyPem();
        var handler = new FakeHttpHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/app-manifests/temp-code/conversions")
            {
                return JsonResponse(HttpStatusCode.Created, $$"""
                    {
                      "id": 77,
                      "slug": "unhost-test",
                      "name": "UnHost Test",
                      "html_url": "https://github.com/apps/unhost-test",
                      "client_id": "Iv1.abc",
                      "client_secret": "cs_123",
                      "webhook_secret": "whsec_456",
                      "pem": {{JsonSerializer.Serialize(pem)}},
                      "owner": { "id": 1, "login": "octocat", "type": "User" }
                    }
                    """);
            }

            if (request.Method == HttpMethod.Get && path == "/app/installations")
            {
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                return JsonResponse(HttpStatusCode.OK, """
                    [
                      {
                        "id": 9001,
                        "app_id": 77,
                        "repository_selection": "selected",
                        "account": { "id": 1, "login": "octocat", "type": "User" }
                      }
                    ]
                    """);
            }

            if (request.Method == HttpMethod.Post && path == "/app/installations/9001/access_tokens")
            {
                return JsonResponse(HttpStatusCode.Created, """
                    { "token": "ghs_test_token", "expires_at": "2027-01-02T13:00:00Z" }
                    """);
            }

            if (request.Method == HttpMethod.Get && path == "/installation/repositories")
            {
                Assert.Equal("ghs_test_token", request.Headers.Authorization?.Parameter);
                return JsonResponse(HttpStatusCode.OK, """
                    {
                      "total_count": 1,
                      "repositories": [
                        {
                          "id": 500,
                          "name": "web",
                          "full_name": "octocat/web",
                          "private": true,
                          "html_url": "https://github.com/octocat/web",
                          "clone_url": "https://github.com/octocat/web.git",
                          "default_branch": "main"
                        }
                      ]
                    }
                    """);
            }

            if (request.Method == HttpMethod.Get && path == "/repos/octocat/web/branches")
            {
                return JsonResponse(HttpStatusCode.OK, """
                    [
                      { "name": "main", "commit": { "sha": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" }, "protected": true }
                    ]
                    """);
            }

            if (request.Method == HttpMethod.Get && path == "/repos/octocat/web/git/trees/main")
            {
                return JsonResponse(HttpStatusCode.OK, """
                    {
                      "sha": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                      "truncated": false,
                      "tree": [
                        { "path": "README.md", "type": "blob" },
                        { "path": "services/api/Dockerfile", "type": "blob" },
                        { "path": "services/api/Dockerfile.prod", "type": "blob" },
                        { "path": "web.Dockerfile", "type": "blob" },
                        { "path": "Dockerfile", "type": "blob" },
                        { "path": "docs/Dockerfile", "type": "tree" },
                        { "path": "../escape/Dockerfile", "type": "blob" }
                      ]
                    }
                    """);
            }

            if (request.Method == HttpMethod.Get && path == "/repos/octocat/web/git/trees/overflow")
            {
                var entries = string.Join(",", Enumerable.Range(1, 105).Select(i => $$"""{ "path": "svc-{{i}}/Dockerfile", "type": "blob" }"""));
                return JsonResponse(HttpStatusCode.OK, $$"""{ "sha": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "truncated": false, "tree": [{{entries}}] }""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var client = new GitHubClient(http, new GitHubClientOptions
        {
            ApiBaseUrl = "https://api.github.test",
            WebBaseUrl = "https://github.test"
        });

        var converted = await client.ConvertAppManifestAsync("temp-code", CancellationToken.None);
        Assert.Equal(77, converted.Id);
        Assert.Equal("octocat", converted.Owner?.Login);

        var installations = await client.ListAppInstallationsAsync(77, pem, CancellationToken.None);
        var inst = Assert.Single(installations);
        Assert.Equal(9001, inst.Id);

        var token = await client.CreateInstallationAccessTokenAsync(77, pem, 9001, [500], CancellationToken.None);
        Assert.Equal("ghs_test_token", token.Token);

        var repos = await client.ListInstallationRepositoriesAsync(token.Token, CancellationToken.None);
        Assert.Equal("octocat/web", Assert.Single(repos).FullName);

        var branches = await client.ListRepositoryBranchesAsync(token.Token, "octocat", "web", CancellationToken.None);
        Assert.Equal("main", Assert.Single(branches).Name);

        var dockerfiles = await client.ListRepositoryDockerfilesAsync(token.Token, "octocat", "web", "main", CancellationToken.None);
        Assert.False(dockerfiles.Truncated);
        Assert.Equal(4, dockerfiles.Dockerfiles.Length);
        Assert.Equal("Dockerfile", dockerfiles.Dockerfiles[0].Path);
        Assert.Equal(".", dockerfiles.Dockerfiles[0].SuggestedBuildContext);
        Assert.Equal("web.Dockerfile", dockerfiles.Dockerfiles[1].Path);
        Assert.Equal(".", dockerfiles.Dockerfiles[1].SuggestedBuildContext);
        Assert.Equal("services/api/Dockerfile", dockerfiles.Dockerfiles[2].Path);
        Assert.Equal("services/api", dockerfiles.Dockerfiles[2].SuggestedBuildContext);
        Assert.Equal("services/api/Dockerfile.prod", dockerfiles.Dockerfiles[3].Path);
        Assert.Equal("services/api", dockerfiles.Dockerfiles[3].SuggestedBuildContext);

        var overflow = await client.ListRepositoryDockerfilesAsync(token.Token, "octocat", "web", "overflow", CancellationToken.None);
        Assert.True(overflow.Truncated);
        Assert.Equal(100, overflow.Dockerfiles.Length);
    }

    private static byte[] Base64UrlDecode(string input)
    {
        var padded = input.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch
        {
            2 => "==",
            3 => "=",
            _ => string.Empty
        };
        return Convert.FromBase64String(padded);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
