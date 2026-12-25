using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Unhost.Application;
using Unhost.Application.Models.DTO.Response;
using Unhost.Docker.Models;
using Unhost.Registry;

namespace Unhost.Tests.Integration;

[Trait("Category", "Integration")]
public sealed class RegistryApiTests
{
    private const string SwarmId = "swarm-registry-test";
    private const string DigestV1 = "sha256:1111111111111111111111111111111111111111111111111111111111111111";
    private const string DigestV2 = "sha256:2222222222222222222222222222222222222222222222222222222222222222";

    [Fact]
    public async Task Registries_CrudValidateEncryptsSecretAndNeverReturnsIt()
    {
        var validator = new FakeRegistryValidator();
        using var factory = new ApiFactory { RegistryValidator = validator };
        using var client = factory.NewClient();

        using var unauth = await client.GetAsync("/api/registries");
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        await SignInAsync(client);

        const string secretV1 = "ghp_p~a?s>s+/é_token_12345";
        using var create = await client.PostAsJsonAsync("/api/registries", new
        {
            name = "GHCR Prod",
            serverAddress = "https://GHCR.IO/v2/",
            username = "deploy-bot",
            secret = secretV1
        });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        Assert.Equal("no-store", create.Headers.CacheControl?.ToString());

        var createJson = await create.Content.ReadAsStringAsync();
        Assert.DoesNotContain(secretV1, createJson, StringComparison.Ordinal);
        Assert.DoesNotContain("encryptedSecret", createJson, StringComparison.OrdinalIgnoreCase);

        var created = JsonSerializer.Deserialize<RegistryCredentialResponse>(createJson, JsonOptions)!;
        Assert.Equal("GHCR Prod", created.Name);
        Assert.Equal("ghcr.io", created.ServerAddress);
        Assert.Equal("deploy-bot", created.Username);
        Assert.Equal(("ghcr.io", "deploy-bot", secretV1), validator.LastCall);

        // Verify stored secret in SQLite is encrypted and not plaintext.
        var dbPath = Path.Combine(factory.DataDirectory, "unhost.db");
        string storedCiphertext;
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT EncryptedSecret FROM RegistryCredentials WHERE Id = $id";
            cmd.Parameters.AddWithValue("$id", created.Id);
            storedCiphertext = (string)(await cmd.ExecuteScalarAsync())!;
        }
        Assert.NotEqual(secretV1, storedCiphertext);
        Assert.DoesNotContain(secretV1, storedCiphertext, StringComparison.Ordinal);

        // List must not leak secret.
        using var list = await client.GetAsync("/api/registries");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var listJson = await list.Content.ReadAsStringAsync();
        Assert.DoesNotContain(secretV1, listJson, StringComparison.Ordinal);
        Assert.DoesNotContain(storedCiphertext, listJson, StringComparison.Ordinal);

        // Duplicate name returns 409.
        using var duplicate = await client.PostAsJsonAsync("/api/registries", new
        {
            name = "GHCR Prod",
            serverAddress = "ghcr.io",
            username = "other",
            secret = "other-secret"
        });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        // Changing serverAddress or username without re-entering secret MUST fail with 400 before calling validator.
        var callsBeforeRejectedEdit = validator.CallCount;
        using var hostChangeNoSecret = await client.PutAsJsonAsync($"/api/registries/{created.Id}", new
        {
            name = "GHCR Prod",
            serverAddress = "attacker.example.com",
            username = "deploy-bot"
        });
        Assert.Equal(HttpStatusCode.BadRequest, hostChangeNoSecret.StatusCode);
        Assert.Equal(callsBeforeRejectedEdit, validator.CallCount);

        using var userChangeNoSecret = await client.PutAsJsonAsync($"/api/registries/{created.Id}", new
        {
            name = "GHCR Prod",
            serverAddress = "ghcr.io",
            username = "deploy-bot-2"
        });
        Assert.Equal(HttpStatusCode.BadRequest, userChangeNoSecret.StatusCode);
        Assert.Equal(callsBeforeRejectedEdit, validator.CallCount);

        // Updating name only without secret skips live validation and does not decrypt or return Verified.
        using var updateNameOnly = await client.PutAsJsonAsync($"/api/registries/{created.Id}", new
        {
            name = "GHCR Main",
            serverAddress = "ghcr.io",
            username = "deploy-bot"
        });
        Assert.Equal(HttpStatusCode.OK, updateNameOnly.StatusCode);
        Assert.Equal(callsBeforeRejectedEdit, validator.CallCount);
        var renamed = await updateNameOnly.Content.ReadFromJsonAsync<RegistryCredentialResponse>(JsonOptions);
        Assert.Null(renamed!.Verified);

        // Validate endpoint succeeds when valid, returns 422 when expired.
        using var validCheck = await client.PostAsync($"/api/registries/{created.Id}/validate", null);
        Assert.Equal(HttpStatusCode.OK, validCheck.StatusCode);

        validator.Failure = new ApplicationProblem(422, "Authentication failed for registry 'ghcr.io'. Token expired.");
        using var expiredCheck = await client.PostAsync($"/api/registries/{created.Id}/validate", null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, expiredCheck.StatusCode);
        var expiredBody = await expiredCheck.Content.ReadAsStringAsync();
        Assert.Contains("expired", expiredBody, StringComparison.OrdinalIgnoreCase);

        // Corrupted ciphertext returns 422 instead of 500.
        validator.Failure = null;
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE RegistryCredentials SET EncryptedSecret = 'not-valid-ciphertext' WHERE Id = $id";
            cmd.Parameters.AddWithValue("$id", created.Id);
            await cmd.ExecuteNonQueryAsync();
        }
        using var decryptFail = await client.PostAsync($"/api/registries/{created.Id}/validate", null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, decryptFail.StatusCode);
        Assert.Contains("decrypted", await decryptFail.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

        // Delete removes credential.
        using var delete = await client.DeleteAsync($"/api/registries/{created.Id}");
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);

        using var listAfter = await client.GetAsync("/api/registries");
        var remaining = await listAfter.Content.ReadFromJsonAsync<RegistryCredentialResponse[]>(JsonOptions);
        Assert.Empty(remaining!);
    }

    [Fact]
    public async Task DeployUpdateScaleAndDelete_WithPrivateRegistryHandlesAuthLifecycleCleanly()
    {
        await using var engine = await MockDockerEngine.StartAsync();
        var validator = new FakeRegistryValidator();
        using var factory = new ApiFactory
        {
            DockerSocketPath = engine.SocketPath,
            CaddyAdminSocketPath = engine.SocketPath,
            RegistryValidator = validator
        };
        using var client = factory.NewClient();
        await SignInAsync(client);

        using var import = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);

        const string secretV1 = "ghp_p~a?s>s+/é_pull_v1";
        const string secretV2 = "ghp_rotated_pull_v2";
        using var createReg = await client.PostAsJsonAsync("/api/registries", new
        {
            name = "GHCR",
            serverAddress = "ghcr.io",
            username = "puller",
            secret = secretV1
        });
        Assert.Equal(HttpStatusCode.Created, createReg.StatusCode);
        var reg = (await createReg.Content.ReadFromJsonAsync<RegistryCredentialResponse>(JsonOptions))!;

        // Mismatched registry host fails before contacting Docker distribution or create.
        using var mismatch = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "private-app",
            image = "registry.example.com/team/app:1.0",
            registryCredentialId = reg.Id
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, mismatch.StatusCode);
        Assert.Equal(0, engine.DistributionCalls);
        Assert.Equal(0, engine.CreateCalls);

        // Deploy private image resolves digest and forwards Base64URL X-Registry-Auth to /distribution and /services/create.
        engine.NextDigest = DigestV1;
        using var deploy = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "private-app",
            image = "ghcr.io/team/app:1.0",
            registryCredentialId = reg.Id
        });
        Assert.Equal(HttpStatusCode.OK, deploy.StatusCode);
        Assert.Equal(1, engine.DistributionCalls);
        Assert.Equal(1, engine.CreateCalls);
        AssertAuthHeader(engine.LastDistributionAuth, "puller", secretV1, "ghcr.io");
        AssertAuthHeader(engine.LastCreateAuth, "puller", secretV1, "ghcr.io");
        Assert.Equal($"ghcr.io/team/app@{DigestV1}", engine.ServiceImage);

        // List registries reports applicationCount == 1, and changing ServerAddress while in use returns 409 without calling validator.
        var regsWithApp = await client.GetFromJsonAsync<RegistryCredentialResponse[]>("/api/registries", JsonOptions);
        Assert.Equal(1, Assert.Single(regsWithApp!).ApplicationCount);

        var validatorCallsBeforeServerChange = validator.CallCount;
        using var serverChangeInUse = await client.PutAsJsonAsync($"/api/registries/{reg.Id}", new
        {
            name = "GHCR",
            serverAddress = "registry.example.com",
            username = "puller",
            secret = secretV2
        });
        Assert.Equal(HttpStatusCode.Conflict, serverChangeInUse.StatusCode);
        Assert.Equal(validatorCallsBeforeServerChange, validator.CallCount);

        // registryAuthFrom=previous-spec is rejected on non-rollback managed updates.
        using var prevSpecUpdate = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/update?swarmId={SwarmId}&version=1&registryAuthFrom=previous-spec",
            new { taskTemplate = new { containerSpec = new { image = "nginx:stable" } } });
        Assert.Equal(HttpStatusCode.BadRequest, prevSpecUpdate.StatusCode);

        // Failed digest-pinned replacement image (expired credential -> 401 from Docker distribution)
        // must still be verified and preserve the existing deployment without calling /update.
        engine.DistributionStatus = HttpStatusCode.Unauthorized;
        engine.DistributionError = "unauthorized: authentication required";
        using var failedUpdate = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/update?swarmId={SwarmId}&version=1&registryCredentialId={reg.Id}",
            new { taskTemplate = new { containerSpec = new { image = $"ghcr.io/team/app@{DigestV2}" } } });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failedUpdate.StatusCode);
        var failedBody = await failedUpdate.Content.ReadAsStringAsync();
        Assert.Contains("GHCR", failedBody, StringComparison.Ordinal);
        Assert.Contains("expired", failedBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretV1, failedBody, StringComparison.Ordinal);
        Assert.Equal(0, engine.UpdateCalls);
        Assert.Equal($"ghcr.io/team/app@{DigestV1}", engine.ServiceImage);

        // Docker 500 wrapping unauthorized or manifest unknown returns actionable 422 and preserves existing service.
        engine.DistributionStatus = HttpStatusCode.InternalServerError;
        engine.DistributionError = "unauthorized: incorrect username or password";
        using var wrappedAuthFail = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/update?swarmId={SwarmId}&version=1&registryCredentialId={reg.Id}",
            new { taskTemplate = new { containerSpec = new { image = "ghcr.io/team/app:2.0" } } });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrappedAuthFail.StatusCode);
        Assert.Equal(0, engine.UpdateCalls);

        engine.DistributionError = "manifest unknown: tag does not exist";
        using var wrappedNotFound = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/update?swarmId={SwarmId}&version=1&registryCredentialId={reg.Id}",
            new { taskTemplate = new { containerSpec = new { image = "ghcr.io/team/app:missing" } } });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrappedNotFound.StatusCode);
        Assert.Equal(0, engine.UpdateCalls);

        // Pinned digest mismatch returns 502 and preserves existing service.
        engine.DistributionStatus = HttpStatusCode.OK;
        engine.NextDigest = DigestV1;
        using var digestMismatch = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/update?swarmId={SwarmId}&version=1&registryCredentialId={reg.Id}",
            new { taskTemplate = new { containerSpec = new { image = $"ghcr.io/team/app@{DigestV2}" } } });
        Assert.Equal(HttpStatusCode.BadGateway, digestMismatch.StatusCode);
        Assert.Equal(0, engine.UpdateCalls);

        // Rotate the credential secret, then scale the service: scale must send the fresh rotated auth.
        using var rotate = await client.PutAsJsonAsync($"/api/registries/{reg.Id}", new
        {
            name = "GHCR",
            serverAddress = "ghcr.io",
            username = "puller",
            secret = secretV2
        });
        Assert.Equal(HttpStatusCode.OK, rotate.StatusCode);

        using var scale = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/scale?swarmId={SwarmId}",
            new { replicas = 2 });
        Assert.Equal(HttpStatusCode.NoContent, scale.StatusCode);
        Assert.Equal(1, engine.UpdateCalls);
        AssertAuthHeader(engine.LastUpdateAuth, "puller", secretV2, "ghcr.io");

        // Successful replacement image update resolves v2 digest and sends rotated X-Registry-Auth to /update.
        engine.DistributionStatus = HttpStatusCode.OK;
        engine.NextDigest = DigestV2;
        using var okUpdate = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/update?swarmId={SwarmId}&version=2&registryCredentialId={reg.Id}",
            new { taskTemplate = new { containerSpec = new { image = "ghcr.io/team/app:2.0" } } });
        Assert.Equal(HttpStatusCode.OK, okUpdate.StatusCode);
        Assert.Equal(2, engine.UpdateCalls);
        AssertAuthHeader(engine.LastUpdateAuth, "puller", secretV2, "ghcr.io");
        Assert.Equal($"ghcr.io/team/app@{DigestV2}", engine.ServiceImage);

        // Explicitly clearing credential (switching to Public) sends DockerRegistryAuthConfig.EmptyHeader.
        using var clearAuth = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/update?swarmId={SwarmId}&version=3&registryCredentialId=",
            new { taskTemplate = new { containerSpec = new { image = "nginx:stable" } } });
        Assert.Equal(HttpStatusCode.OK, clearAuth.StatusCode);
        Assert.Equal(DockerRegistryAuthConfig.EmptyHeader, engine.LastUpdateAuth);

        // Re-associate credential, then deleting while in use must return 409 Conflict.
        using var reattach = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/update?swarmId={SwarmId}&version=4&registryCredentialId={reg.Id}",
            new { taskTemplate = new { containerSpec = new { image = "ghcr.io/team/app:2.0" } } });
        Assert.Equal(HttpStatusCode.OK, reattach.StatusCode);

        using var deleteInUse = await client.DeleteAsync($"/api/registries/{reg.Id}");
        Assert.Equal(HttpStatusCode.Conflict, deleteInUse.StatusCode);
        Assert.Contains("currently used by 1 application", await deleteInUse.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

        // Raw X-Registry-Auth override without registryCredentialId clears saved credential association;
        // previous credential stays protected while rollout is unsettled, then becomes removable once settled.
        using var rawOverrideRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/docker/service/svc-1/update?swarmId={SwarmId}&version=5")
        {
            Content = JsonContent.Create(new { taskTemplate = new { containerSpec = new { image = "nginx:stable" } } })
        };
        rawOverrideRequest.Headers.TryAddWithoutValidation("X-Registry-Auth", DockerRegistryAuthConfig.EmptyHeader);
        using var rawOverride = await client.SendAsync(rawOverrideRequest);
        Assert.Equal(HttpStatusCode.OK, rawOverride.StatusCode);

        // Before rollout settlement is observed (including SwarmKit's initial null UpdateStatus and "updating"),
        // previous credential stays protected against deletion.
        engine.UpdateState = null;
        using var initialList = await client.GetAsync($"/api/docker/services?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.OK, initialList.StatusCode);
        using var deleteWhileNullStatus = await client.DeleteAsync($"/api/registries/{reg.Id}");
        Assert.Equal(HttpStatusCode.Conflict, deleteWhileNullStatus.StatusCode);

        engine.UpdateState = "updating";
        engine.UpdateStartedAt = DateTimeOffset.UtcNow;
        using var updatingList = await client.GetAsync($"/api/docker/services?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.OK, updatingList.StatusCode);
        using var deleteWhileUpdating = await client.DeleteAsync($"/api/registries/{reg.Id}");
        Assert.Equal(HttpStatusCode.Conflict, deleteWhileUpdating.StatusCode);

        // Once Swarm reports UpdateStatus.State == "completed" with a newer StartedAt, inspecting settles PreviousRegistryCredentialId so deletion succeeds.
        engine.UpdateState = "completed";
        using var settledList = await client.GetAsync($"/api/docker/services?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.OK, settledList.StatusCode);

        // Re-attach credential on the SAME pinned image (credential-only switch) and then clear to public with unchanged image & null UpdateStatus:
        // credential-only switch does not start a rollout, so credential becomes immediately removable.
        engine.UpdateState = null;
        engine.UpdateStartedAt = null;
        using var reattachSameImage = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/update?swarmId={SwarmId}&version=6&registryCredentialId={reg.Id}",
            new { taskTemplate = new { containerSpec = new { image = $"ghcr.io/team/app@{DigestV2}" } } });
        Assert.Equal(HttpStatusCode.OK, reattachSameImage.StatusCode);

        using var credOnlyClear = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/update?swarmId={SwarmId}&version=7&registryCredentialId=",
            new { taskTemplate = new { containerSpec = new { image = $"ghcr.io/team/app@{DigestV2}" } } });
        Assert.Equal(HttpStatusCode.OK, credOnlyClear.StatusCode);

        using var deleteReg = await client.DeleteAsync($"/api/registries/{reg.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleteReg.StatusCode);
    }

    private static void AssertAuthHeader(string? encoded, string expectedUser, string expectedPassword, string expectedServer)
    {
        Assert.False(string.IsNullOrWhiteSpace(encoded));
        Assert.DoesNotContain('+', encoded!);
        Assert.DoesNotContain('/', encoded!);
        Assert.Equal(0, encoded!.Length % 4);

        var standard = encoded.Replace('-', '+').Replace('_', '/');
        var json = Encoding.UTF8.GetString(Convert.FromBase64String(standard));
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(expectedUser, doc.RootElement.GetProperty("username").GetString());
        Assert.Equal(expectedPassword, doc.RootElement.GetProperty("password").GetString());
        Assert.Equal(expectedServer, doc.RootElement.GetProperty("serveraddress").GetString());
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static async Task SignInAsync(HttpClient client)
    {
        using var setup = await client.PostAsJsonAsync("/api/auth/setup", new
        {
            email = "operator@example.com",
            password = "CorrectHorseBatteryStaple1!",
            bootstrapSecret = ApiFactory.BootstrapSecret
        });
        Assert.Equal(HttpStatusCode.Created, setup.StatusCode);

        using var login = await client.PostAsJsonAsync("/api/auth/login", new
        {
            email = "operator@example.com",
            password = "CorrectHorseBatteryStaple1!"
        });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    private sealed class FakeRegistryValidator : IRegistryValidator
    {
        public int CallCount { get; private set; }
        public (string Server, string User, string Secret)? LastCall { get; private set; }
        public ApplicationProblem? Failure { get; set; }

        public Task<RegistryValidationOutcome> ValidateAsync(
            string serverAddress, string username, string secret, CancellationToken cancellationToken)
        {
            CallCount++;
            LastCall = (serverAddress, username, secret);
            if (Failure is not null)
                throw Failure;
            return Task.FromResult(new RegistryValidationOutcome(true, $"Verified credentials for '{serverAddress}'."));
        }
    }

    [Fact]
    public async Task RollbackToDeletedCredential_IsRejectedWithoutMutatingService()
    {
        await using var docker = await MockDockerEngine.StartAsync();
        using var factory = new ApiFactory
        {
            DockerSocketPath = docker.SocketPath,
            CaddyAdminSocketPath = docker.SocketPath,
            RegistryValidator = new FakeRegistryValidator()
        };
        using var client = factory.NewClient();
        await SignInAsync(client);

        using var import = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);

        using var regResp = await client.PostAsJsonAsync("/api/registries", new
        {
            name = "GHCR",
            serverAddress = "ghcr.io",
            username = "octocat",
            secret = "ghp_secret"
        });
        Assert.Equal(HttpStatusCode.Created, regResp.StatusCode);
        var cred = (await regResp.Content.ReadFromJsonAsync<RegistryCredentialResponse>(JsonOptions))!;

        // Deploy private app using cred
        var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "private-app",
            image = "ghcr.io/org/private:v1",
            registryCredentialId = cred.Id
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        // Switch to public image and settle rollout
        docker.NextDigest = DigestV2;
        var toPublic = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/update?swarmId={SwarmId}&version=1&registryCredentialId=",
            new { taskTemplate = new { containerSpec = new { image = "nginx:alpine" } } });
        Assert.Equal(HttpStatusCode.OK, toPublic.StatusCode);

        docker.UpdateState = "completed";
        docker.UpdateStartedAt = DateTimeOffset.UtcNow;
        var inspect = await client.GetAsync($"/api/docker/service/svc-1?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.OK, inspect.StatusCode);

        // Delete the old credential now that rollout settled
        var delete = await client.DeleteAsync($"/api/registries/{cred.Id}");
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);

        // Manual rollback to previous spec carrying the deleted credential must be rejected (422)
        var updatesBefore = docker.UpdateCalls;
        var rollback = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/update?swarmId={SwarmId}&version=2&rollback=previous",
            new { });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rollback.StatusCode);
        Assert.Equal(updatesBefore, docker.UpdateCalls);
    }

    [Fact]
    public async Task RollbackToRotatedCredential_AppliesRefreshedAuthAndAmbiguousUpdateProtectsCredential()
    {
        await using var docker = await MockDockerEngine.StartAsync();
        using var factory = new ApiFactory
        {
            DockerSocketPath = docker.SocketPath,
            CaddyAdminSocketPath = docker.SocketPath,
            RegistryValidator = new FakeRegistryValidator()
        };
        using var client = factory.NewClient();
        await SignInAsync(client);

        using var import = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);

        using var regResp = await client.PostAsJsonAsync("/api/registries", new
        {
            name = "GHCR",
            serverAddress = "ghcr.io",
            username = "octocat",
            secret = "ghp_v1"
        });
        Assert.Equal(HttpStatusCode.Created, regResp.StatusCode);
        var cred = (await regResp.Content.ReadFromJsonAsync<RegistryCredentialResponse>(JsonOptions))!;

        // Deploy private app with v1 secret
        var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "private-app",
            image = "ghcr.io/org/private:v1",
            registryCredentialId = cred.Id
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        // Rotate credential secret to v2
        using var rotate = await client.PutAsJsonAsync($"/api/registries/{cred.Id}", new
        {
            name = "GHCR",
            serverAddress = "ghcr.io",
            username = "octocat",
            secret = "ghp_v2"
        });
        Assert.Equal(HttpStatusCode.OK, rotate.StatusCode);

        // Switch to public image
        docker.NextDigest = DigestV2;
        var toPublic = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/update?swarmId={SwarmId}&version=1&registryCredentialId=",
            new { taskTemplate = new { containerSpec = new { image = "nginx:alpine" } } });
        Assert.Equal(HttpStatusCode.OK, toPublic.StatusCode);
        Assert.Equal(DockerRegistryAuthConfig.EmptyHeader, docker.LastUpdateAuth);

        // Rollback to previous private revision: must apply refreshed v2 secret via normal versioned update
        docker.NextDigest = DigestV1;
        var rollback = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/update?swarmId={SwarmId}&version=2&rollback=previous",
            new { });
        Assert.Equal(HttpStatusCode.OK, rollback.StatusCode);
        Assert.Null(docker.LastUpdateRollbackQuery);
        AssertAuthHeader(docker.LastUpdateAuth, "octocat", "ghp_v2", "ghcr.io");

        // Settle rollout and switch to public, then simulate an ambiguous 500 attaching cred
        docker.UpdateState = "completed";
        docker.UpdateStartedAt = DateTimeOffset.UtcNow;
        var toPublic2 = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/update?swarmId={SwarmId}&version=3&registryCredentialId=",
            new { taskTemplate = new { containerSpec = new { image = "nginx:alpine" } } });
        Assert.Equal(HttpStatusCode.OK, toPublic2.StatusCode);
        docker.UpdateState = "completed";
        docker.UpdateStartedAt = DateTimeOffset.UtcNow.AddSeconds(1);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/docker/service/svc-1?swarmId={SwarmId}")).StatusCode);

        docker.NextUpdateStatus = HttpStatusCode.InternalServerError;
        docker.NextDigest = DigestV1;
        var ambiguous = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/update?swarmId={SwarmId}&version=4&registryCredentialId={cred.Id}",
            new { taskTemplate = new { containerSpec = new { image = "ghcr.io/org/private:v1" } } });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ambiguous.StatusCode);

        // Incoming credential must remain protected (409) while pending version is still 4
        var blockedDelete = await client.DeleteAsync($"/api/registries/{cred.Id}");
        Assert.Equal(HttpStatusCode.Conflict, blockedDelete.StatusCode);

        // An unrelated version bump without attaching cred supersedes the dead pending update so deletion succeeds
        docker.BumpVersionWithoutSpecChange();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/docker/service/svc-1?swarmId={SwarmId}")).StatusCode);
        var unblockedDelete = await client.DeleteAsync($"/api/registries/{cred.Id}");
        Assert.Equal(HttpStatusCode.NoContent, unblockedDelete.StatusCode);
    }

    private sealed class MockDockerEngine : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly string _dir;
        public string SocketPath { get; }
        public string NextDigest { get; set; } = DigestV1;
        public HttpStatusCode DistributionStatus { get; set; } = HttpStatusCode.OK;
        public string DistributionError { get; set; } = "unauthorized";
        public int DistributionCalls { get; private set; }
        public int CreateCalls { get; private set; }
        public int UpdateCalls { get; private set; }
        public string? LastDistributionAuth { get; private set; }
        public string? LastCreateAuth { get; private set; }
        public string? LastUpdateAuth { get; private set; }
        public string? LastUpdateRollbackQuery { get; private set; }
        public HttpStatusCode NextUpdateStatus { get; set; } = HttpStatusCode.OK;
        public string? ServiceImage { get; private set; }
        public string? UpdateState { get; set; }
        public DateTimeOffset? UpdateStartedAt { get; set; }
        private JsonElement? _serviceSpec;
        private JsonElement? _previousSpec;
        private ulong _serviceVersion = 1;
        private bool _ingressCreated;

        public void BumpVersionWithoutSpecChange() => _serviceVersion++;

        private MockDockerEngine(WebApplication app, string dir, string socketPath)
        {
            _app = app;
            _dir = dir;
            SocketPath = socketPath;
        }

        public static async Task<MockDockerEngine> StartAsync()
        {
            var dir = Path.Combine(Path.GetTempPath(), "unhost-reg-test", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var socketPath = Path.Combine(dir, "docker.sock");

            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(k => k.ListenUnixSocket(socketPath));
            builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.PropertyNamingPolicy = null);
            var app = builder.Build();
            var engine = new MockDockerEngine(app, dir, socketPath);

            app.MapGet("/version", () => Results.Json(new { ApiVersion = "1.47", MinAPIVersion = "1.42" }));
            app.MapGet("/v1.47/info", () => Results.Json(new
            {
                ServerVersion = "28.5.0",
                Swarm = new { LocalNodeState = "active", ControlAvailable = true, NodeID = "node-1" }
            }));
            app.MapGet("/v1.47/swarm", () => Results.Json(new { ID = SwarmId }));
            app.MapGet("/v1.47/nodes", () => Results.Json(new[]
            {
                new
                {
                    ID = "node-1",
                    Description = new { Hostname = "mgr-1" },
                    Spec = new { Role = "manager", Availability = "active" },
                    Status = new { State = "ready" },
                    ManagerStatus = new { Addr = "127.0.0.1:2377" }
                }
            }));
            app.MapGet("/v1.47/networks/unhost-ingress", () => Results.Json(new
            {
                Id = "net-1",
                Name = "unhost-ingress",
                Driver = "overlay",
                Scope = "swarm",
                Labels = new Dictionary<string, string> { ["unhost.ingress.swarm"] = SwarmId }
            }));
            app.MapGet("/v1.47/volumes/{name}", (string name) =>
            {
                var labels = name == "unhost-caddy-admin"
                    ? new Dictionary<string, string> { ["unhost.ingress.admin"] = "true" }
                    : new Dictionary<string, string> { ["unhost.ingress.swarm"] = SwarmId };
                return Results.Json(new { Name = name, Driver = "local", Labels = labels });
            });
            app.MapGet("/v1.47/distribution/{**rest}", (HttpContext ctx) =>
            {
                engine.DistributionCalls++;
                engine.LastDistributionAuth = ctx.Request.Headers["X-Registry-Auth"].FirstOrDefault();
                if (engine.DistributionStatus != HttpStatusCode.OK)
                {
                    return Results.Json(new { message = engine.DistributionError }, statusCode: (int)engine.DistributionStatus);
                }

                return Results.Json(new
                {
                    Descriptor = new
                    {
                        digest = engine.NextDigest,
                        mediaType = "application/vnd.oci.image.index.v1+json",
                        size = 1024
                    }
                });
            });
            app.MapGet("/v1.47/secrets", () => Results.Json(Array.Empty<object>()));
            app.MapGet("/v1.47/services", (HttpContext ctx) =>
            {
                var items = new List<object>();
                if (engine._ingressCreated)
                {
                    items.Add(engine.IngressServiceObject());
                }
                if (engine._serviceSpec.HasValue)
                {
                    items.Add(engine.AppServiceObject());
                }
                var filters = ctx.Request.Query["filters"].FirstOrDefault();
                if (!string.IsNullOrEmpty(filters) && filters.Contains("unhost-caddy", StringComparison.Ordinal))
                {
                    return Results.Json(engine._ingressCreated ? new[] { engine.IngressServiceObject() } : Array.Empty<object>());
                }
                if (!string.IsNullOrEmpty(filters) && filters.Contains("private-app", StringComparison.Ordinal))
                {
                    return Results.Json(engine._serviceSpec.HasValue ? new[] { engine.AppServiceObject() } : Array.Empty<object>());
                }
                return Results.Json(items);
            });
            app.MapGet("/v1.47/services/{id}", (string id) =>
            {
                if (id is "unhost-caddy" or "ingress-svc" && engine._ingressCreated)
                    return Results.Json(engine.IngressServiceObject());
                if (id == "svc-1" && engine._serviceSpec.HasValue)
                    return Results.Json(engine.AppServiceObject());
                return Results.NotFound(new { message = "no such service" });
            });
            app.MapPost("/v1.47/services/create", async (HttpContext ctx) =>
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                var name = doc.RootElement.GetProperty("Name").GetString();
                if (name == "unhost-caddy")
                {
                    engine._ingressCreated = true;
                    return Results.Json(new { ID = "ingress-svc" });
                }

                engine.CreateCalls++;
                engine.LastCreateAuth = ctx.Request.Headers["X-Registry-Auth"].FirstOrDefault();
                engine._serviceSpec = doc.RootElement.Clone();
                engine.ServiceImage = doc.RootElement.GetProperty("TaskTemplate").GetProperty("ContainerSpec").GetProperty("Image").GetString();
                return Results.Json(new { ID = "svc-1" });
            });
            app.MapPost("/v1.47/services/{id}/update", async (string id, HttpContext ctx) =>
            {
                engine.UpdateCalls++;
                engine.LastUpdateAuth = ctx.Request.Headers["X-Registry-Auth"].FirstOrDefault();
                engine.LastUpdateRollbackQuery = ctx.Request.Query["rollback"].FirstOrDefault();
                if (engine.NextUpdateStatus != HttpStatusCode.OK)
                {
                    var status = engine.NextUpdateStatus;
                    engine.NextUpdateStatus = HttpStatusCode.OK;
                    return Results.Json(new { message = "simulated update failure" }, statusCode: (int)status);
                }

                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                engine._previousSpec = engine._serviceSpec;
                engine._serviceSpec = doc.RootElement.Clone();
                engine._serviceVersion++;
                engine.ServiceImage = doc.RootElement.GetProperty("TaskTemplate").GetProperty("ContainerSpec").GetProperty("Image").GetString();
                return Results.Json(new { Warnings = (string[]?)null });
            });
            app.MapGet("/v1.47/tasks", () => Results.Json(new[]
            {
                new
                {
                    ID = "task-ingress",
                    ServiceID = "ingress-svc",
                    DesiredState = "running",
                    Status = new { State = "running" }
                }
            }));
            app.MapGet("/config", (HttpResponse response) =>
            {
                response.Headers.ETag = "\"/config/ test\"";
                return Results.Json(new
                {
                    apps = new { http = new { servers = new { unhost = new { listen = new[] { ":443" }, routes = Array.Empty<object>() } } } }
                });
            });

            await app.StartAsync();
            return engine;
        }

        private object IngressServiceObject() => new
        {
            ID = "ingress-svc",
            Version = new { Index = 1UL },
            Spec = new
            {
                Name = "unhost-caddy",
                Labels = new Dictionary<string, string> { ["unhost.ingress.swarm"] = SwarmId }
            },
            ServiceStatus = new { DesiredTasks = 1UL, RunningTasks = 1UL }
        };

        private object AppServiceObject() => new
        {
            ID = "svc-1",
            Version = new { Index = _serviceVersion },
            Spec = _serviceSpec!.Value,
            PreviousSpec = _previousSpec,
            ServiceStatus = new { DesiredTasks = 1UL, RunningTasks = 1UL },
            UpdateStatus = UpdateState is null ? null : new { State = UpdateState, StartedAt = UpdateStartedAt }
        };

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            if (Directory.Exists(_dir))
                Directory.Delete(_dir, recursive: true);
        }
    }
}
