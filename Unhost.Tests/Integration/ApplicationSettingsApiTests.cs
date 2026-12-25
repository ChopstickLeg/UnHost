using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Unhost.Application;
using Unhost.Application.Models.DTO.Response;
using Unhost.Docker.Models;
using Unhost.Registry;

namespace Unhost.Tests.Integration;

[Trait("Category", "Integration")]
public sealed class ApplicationSettingsApiTests
{
    internal const string SwarmId = "swarm-settings-test";
    internal const string Digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    internal const string ImageRepo = "ghcr.io/team/app";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task DeployWithInitialEnvAndSecrets_RotateRemoveAndNeverLeakValues()
    {
        const string initialSecret = "init-secret-value-!@#987";
        const string rotatedSecret = "rotated-secret-value-$%^654";
        const string extraSecret = "second-secret-value-xyz";
        var initialSecretB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(initialSecret));
        var rotatedSecretB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(rotatedSecret));
        var extraSecretB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(extraSecret));

        var logCollector = new CapturingLoggerProvider();
        await using var engine = await SettingsMockDockerEngine.StartAsync();
        using var baseFactory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(logCollector)));
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        await DockerApiTests.SignInAsync(client);
        await ImportSwarmAsync(client);

        // External unmanaged service must not expose Env values.
        using var externalInspect = await client.GetAsync($"/api/docker/service/external-svc?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.OK, externalInspect.StatusCode);
        var externalBody = await externalInspect.Content.ReadAsStringAsync();
        Assert.DoesNotContain("EXTERNAL_SECRET", externalBody, StringComparison.Ordinal);
        var externalModel = JsonSerializer.Deserialize<ServiceListItemResponse>(externalBody, JsonOptions)!;
        Assert.Null(externalModel.Settings);

        // Reject raw ContainerSpec.Secrets on POST /service.
        using var rawSecretCreate = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "bad-raw",
            image = $"{ImageRepo}@{Digest}",
            taskTemplate = new
            {
                containerSpec = new
                {
                    secrets = new[] { new { secretID = "sec-x", secretName = "raw" } }
                }
            }
        });
        Assert.Equal(HttpStatusCode.BadRequest, rawSecretCreate.StatusCode);

        // Deploy app with initial env vars + initial write-only secret.
        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "billing",
            kind = "web",
            image = $"{ImageRepo}@{Digest}",
            mode = new { replicated = new { replicas = 1 } },
            environmentVariables = new[]
            {
                new { name = "LOG_LEVEL", value = "info" },
                new { name = "DB_PASSWORD_FILE", value = "/run/secrets/db_password" }
            },
            secrets = new[]
            {
                new { name = "db_password", value = initialSecret }
            }
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        Assert.Equal("no-store", create.Headers.CacheControl?.ToString());
        var createJson = await create.Content.ReadAsStringAsync();
        Assert.DoesNotContain(initialSecret, createJson, StringComparison.Ordinal);
        Assert.DoesNotContain(initialSecretB64, createJson, StringComparison.Ordinal);

        // Verify Docker received secret with mode 0444 (292) and matching base64 payload.
        var createdSecret = Assert.Single(engine.Secrets.Values);
        Assert.Equal(initialSecretB64, createdSecret.Data);
        Assert.Equal("db_password", createdSecret.Labels[ApplicationSettings.SecretNameLabel]);
        Assert.Equal("db_password", createdSecret.Labels[ApplicationSettings.SecretTargetLabel]);
        Assert.Equal("1", createdSecret.Labels[ApplicationSettings.SecretVersionLabel]);

        var mountedSecret = engine.CurrentServiceSpec!.Value
            .GetProperty("TaskTemplate").GetProperty("ContainerSpec").GetProperty("Secrets")[0];
        Assert.Equal(createdSecret.Id, mountedSecret.GetProperty("SecretID").GetString());
        Assert.Equal("db_password", mountedSecret.GetProperty("File").GetProperty("Name").GetString());
        Assert.Equal(292u, mountedSecret.GetProperty("File").GetProperty("Mode").GetUInt32());

        // Inspect shows active env vars and secret metadata, never secret values.
        using var inspect1 = await client.GetAsync($"/api/docker/service/svc-1?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.OK, inspect1.StatusCode);
        Assert.Equal("no-store", inspect1.Headers.CacheControl?.ToString());
        var inspect1Json = await inspect1.Content.ReadAsStringAsync();
        Assert.DoesNotContain(initialSecret, inspect1Json, StringComparison.Ordinal);
        Assert.DoesNotContain(initialSecretB64, inspect1Json, StringComparison.Ordinal);

        var inspected1 = JsonSerializer.Deserialize<ServiceListItemResponse>(inspect1Json, JsonOptions)!;
        Assert.NotNull(inspected1.Settings);
        Assert.True(inspected1.Settings.InSync);
        Assert.Equal(1, inspected1.Settings.RunningTaskCount);
        Assert.Equal(2, inspected1.Settings.EnvironmentVariables.Length);
        Assert.Equal("info", inspected1.Settings.EnvironmentVariables[0].Value);
        var secretMeta1 = Assert.Single(inspected1.Settings.Secrets);
        Assert.Equal("db_password", secretMeta1.Name);
        Assert.Equal("/run/secrets/db_password", secretMeta1.MountPath);
        Assert.Equal(1, secretMeta1.Version);
        Assert.True(secretMeta1.ActiveOnRunningTasks);
        Assert.Equal(1, secretMeta1.ActiveVersion);

        // Omitted or null variables payload must return 400 and preserve existing variables.
        using var missingEnvBody = await client.PutAsJsonAsync(
            $"/api/docker/service/svc-1/env?swarmId={SwarmId}&version={inspected1.Version}",
            new { });
        Assert.Equal(HttpStatusCode.BadRequest, missingEnvBody.StatusCode);

        using var nullEnvBody = await client.PutAsJsonAsync(
            $"/api/docker/service/svc-1/env?swarmId={SwarmId}&version={inspected1.Version}",
            new { variables = (object?)null });
        Assert.Equal(HttpStatusCode.BadRequest, nullEnvBody.StatusCode);

        // Stale version rejected with 409 on env update.
        using var staleEnv = await client.PutAsJsonAsync($"/api/docker/service/svc-1/env?swarmId={SwarmId}&version=999", new
        {
            variables = new[] { new { name = "LOG_LEVEL", value = "debug" } }
        });
        Assert.Equal(HttpStatusCode.Conflict, staleEnv.StatusCode);

        // Update env vars while keeping running task on old spec to simulate mid-rollout + failed new task.
        engine.KeepOldRunningTaskOnNextUpdate = true;
        engine.AddFailedReplacementTaskOnNextUpdate = true;
        using var updateEnv = await client.PutAsJsonAsync(
            $"/api/docker/service/svc-1/env?swarmId={SwarmId}&version={inspected1.Version}",
            new
            {
                variables = new[]
                {
                    new { name = "LOG_LEVEL", value = "debug" },
                    new { name = "FEATURE_X", value = "true" }
                }
            });
        Assert.Equal(HttpStatusCode.OK, updateEnv.StatusCode);

        using var inspectRollout = await client.GetAsync($"/api/docker/service/svc-1?swarmId={SwarmId}");
        var rolled = await inspectRollout.Content.ReadFromJsonAsync<ServiceListItemResponse>(JsonOptions);
        Assert.NotNull(rolled!.Settings);
        Assert.False(rolled.Settings.InSync);
        Assert.Equal("debug", rolled.Settings.EnvironmentVariables.Single(v => v.Name == "LOG_LEVEL").Value);
        Assert.Equal("info", rolled.Settings.ActiveEnvironmentVariables!.Single(v => v.Name == "LOG_LEVEL").Value);
        Assert.Equal("paused", rolled.RolloutStatus);
        var taskErr = Assert.Single(rolled.TaskErrors!);
        Assert.Equal("task-failed-update", taskErr.TaskId);
        Assert.Equal("Config error on boot", taskErr.Error);

        // Converge running tasks, then test secret creation (and duplicate/target conflict) + orphan cleanup on failure.
        engine.ConvergeTasksToCurrentSpec();

        using var dupSecret = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets?swarmId={SwarmId}&version={rolled.Version}",
            new { name = "db_password", value = extraSecret });
        Assert.Equal(HttpStatusCode.Conflict, dupSecret.StatusCode);

        // Simulate Docker definitively rejecting UpdateService on add-secret -> newly created Swarm secret must be cleaned up immediately.
        var secretCountBeforeFail = engine.Secrets.Count;
        engine.FailNextUpdateStatus = HttpStatusCode.BadRequest;
        using var failedAddSecret = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets?swarmId={SwarmId}&version={rolled.Version}",
            new { name = "api_key", value = extraSecret, target = "api.key" });
        Assert.Equal(HttpStatusCode.BadRequest, failedAddSecret.StatusCode);
        Assert.Equal(secretCountBeforeFail, engine.Secrets.Count);

        // Add second secret with custom mount target.
        using var addSecret = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets?swarmId={SwarmId}&version={rolled.Version}",
            new { name = "api_key", value = extraSecret, target = "api.key" });
        Assert.Equal(HttpStatusCode.Created, addSecret.StatusCode);
        Assert.Equal("no-store", addSecret.Headers.CacheControl?.ToString());
        Assert.Equal($"/api/docker/service/svc-1?swarmId={SwarmId}", addSecret.Headers.Location?.ToString());
        using var followLocation = await client.GetAsync(addSecret.Headers.Location!);
        Assert.Equal(HttpStatusCode.OK, followLocation.StatusCode);
        var addSecretJson = await addSecret.Content.ReadAsStringAsync();
        Assert.DoesNotContain(extraSecret, addSecretJson, StringComparison.Ordinal);
        Assert.DoesNotContain(extraSecretB64, addSecretJson, StringComparison.Ordinal);
        var addedMeta = JsonSerializer.Deserialize<ApplicationSecretMutationResponse>(addSecretJson, JsonOptions)!;
        Assert.Equal("api_key", addedMeta.Secret.Name);
        Assert.Equal("/run/secrets/api.key", addedMeta.Secret.MountPath);
        Assert.Equal(1, addedMeta.Secret.Version);

        // Definitive rotate rejection must clean up newly created Swarm secret immediately.
        var secretsBeforeFailedRotate = engine.Secrets.Count;
        engine.FailNextUpdateStatus = HttpStatusCode.BadRequest;
        using var failedRotate = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets/db_password/rotate?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { value = "orphan-rotate-secret" });
        Assert.Equal(HttpStatusCode.BadRequest, failedRotate.StatusCode);
        Assert.Equal(secretsBeforeFailedRotate, engine.Secrets.Count);

        // Rotate db_password -> v2 keeps /run/secrets/db_password while keeping v1 in PreviousSpec.
        var versionBeforeRotate = engine.ServiceVersion;
        engine.KeepOldRunningTaskOnNextUpdate = true;
        using var rotateResp = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets/db_password/rotate?swarmId={SwarmId}&version={versionBeforeRotate}",
            new { value = rotatedSecret });
        Assert.Equal(HttpStatusCode.OK, rotateResp.StatusCode);
        Assert.Equal("no-store", rotateResp.Headers.CacheControl?.ToString());
        var rotateJson = await rotateResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(rotatedSecret, rotateJson, StringComparison.Ordinal);
        Assert.DoesNotContain(rotatedSecretB64, rotateJson, StringComparison.Ordinal);
        var rotatedMeta = JsonSerializer.Deserialize<ApplicationSecretMutationResponse>(rotateJson, JsonOptions)!;
        Assert.Equal(2, rotatedMeta.Secret.Version);
        Assert.Equal("/run/secrets/db_password", rotatedMeta.Secret.MountPath);

        // While running task is still on v1, inspect reports v1 active and v2 desired.
        using var inspectRotating = await client.GetAsync($"/api/docker/service/svc-1?swarmId={SwarmId}");
        var rotatingState = await inspectRotating.Content.ReadFromJsonAsync<ServiceListItemResponse>(JsonOptions);
        var dbSec = rotatingState!.Settings!.Secrets.Single(s => s.Name == "db_password");
        Assert.Equal(2, dbSec.Version);
        Assert.Equal(1, dbSec.ActiveVersion);
        Assert.False(dbSec.ActiveOnRunningTasks);
        // v1 must still exist in Swarm because PreviousSpec and running task reference it.
        Assert.True(engine.Secrets.ContainsKey(createdSecret.Id));

        // Converge to v2, then rotate again to v3 -> v1 is now unreferenced and pruned!
        engine.ConvergeTasksToCurrentSpec();
        using var rotateV3 = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets/db_password/rotate?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { value = "v3-secret-value" });
        Assert.Equal(HttpStatusCode.OK, rotateV3.StatusCode);
        Assert.False(engine.Secrets.ContainsKey(createdSecret.Id));

        // Remove api_key secret.
        using var removeApiKey = await client.DeleteAsync(
            $"/api/docker/service/svc-1/secrets/api_key?swarmId={SwarmId}&version={engine.ServiceVersion}");
        Assert.Equal(HttpStatusCode.OK, removeApiKey.StatusCode);
        Assert.Equal("no-store", removeApiKey.Headers.CacheControl?.ToString());

        // Reject raw secrets through generic /update endpoint.
        using var rawSecretUpdate = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/update?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new
            {
                taskTemplate = new
                {
                    containerSpec = new
                    {
                        secrets = new[] { new { secretID = "sec-x", secretName = "raw" } }
                    }
                }
            });
        Assert.Equal(HttpStatusCode.BadRequest, rawSecretUpdate.StatusCode);

        // Verify SQLite database NEVER contains any secret plaintext or base64!
        var dbTextBuilder = new StringBuilder();
        var dbBasePath = Path.Combine(baseFactory.DataDirectory, "unhost.db");
        foreach (var candidate in new[] { dbBasePath, dbBasePath + "-wal", dbBasePath + "-shm" })
        {
            if (!File.Exists(candidate)) continue;
            await using var stream = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            dbTextBuilder.Append(Encoding.UTF8.GetString(ms.ToArray()));
        }
        var dbText = dbTextBuilder.ToString();
        foreach (var forbidden in new[] { initialSecret, initialSecretB64, rotatedSecret, rotatedSecretB64, extraSecret, extraSecretB64, "v3-secret-value" })
        {
            Assert.DoesNotContain(forbidden, dbText, StringComparison.Ordinal);
        }

        // Verify captured platform logs NEVER contain any secret plaintext or base64!
        var allLogs = string.Join('\n', logCollector.Messages);
        foreach (var forbidden in new[] { initialSecret, initialSecretB64, rotatedSecret, rotatedSecretB64, extraSecret, extraSecretB64, "v3-secret-value" })
        {
            Assert.DoesNotContain(forbidden, allLogs, StringComparison.Ordinal);
        }

        // Generic image update preserves attached secrets; rollback restores previous secrets.
        using var imgUpdate = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/update?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { taskTemplate = new { containerSpec = new { image = $"{ImageRepo}@{Digest}" } } });
        Assert.Equal(HttpStatusCode.OK, imgUpdate.StatusCode);
        using var inspectAfterImgUpdate = await client.GetAsync($"/api/docker/service/svc-1?swarmId={SwarmId}");
        var afterImg = await inspectAfterImgUpdate.Content.ReadFromJsonAsync<ServiceListItemResponse>(JsonOptions);
        Assert.Single(afterImg!.Settings!.Secrets);

        // Externally owned secret attached to the service must survive application removal.
        engine.AttachExternalSecretToCurrentService("ext-sec-1", "external_shared_secret");

        // Transient secret deletion failure must preserve Removing state and fail with 503 so retry/reconcile cleans up.
        engine.FailNextSecretDeleteCount = 3;
        using var failedRemove = await client.DeleteAsync($"/api/docker/service/svc-1?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failedRemove.StatusCode);
        Assert.Contains(engine.Secrets.Values, s => s.Labels.ContainsKey(ApplicationSettings.SecretNameLabel));

        // Retry removal completes once Swarm secret deletion succeeds, while preserving the externally owned secret.
        using var removeApp = await client.DeleteAsync($"/api/docker/service/svc-1?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.NoContent, removeApp.StatusCode);
        var surviving = Assert.Single(engine.Secrets.Values);
        Assert.Equal("ext-sec-1", surviving.Id);
    }

    [Fact]
    public async Task FailedDeploymentRecovery_CleansUpInitialSecretsOnDefinitiveRejection()
    {
        await using var engine = await SettingsMockDockerEngine.StartAsync();
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var client = factory.NewClient();

        await DockerApiTests.SignInAsync(client);
        await ImportSwarmAsync(client);

        var deployPayload = new
        {
            name = "transient-app",
            kind = "worker",
            image = $"{ImageRepo}@{Digest}",
            secrets = new[] { new { name = "boot_key", value = "boot-secret-value" } }
        };

        // First deploy hits transient 500 -> record remains pending and initial secret is kept for retry.
        engine.NextCreateStatus = HttpStatusCode.InternalServerError;
        using var transientFail = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", deployPayload);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, transientFail.StatusCode);
        Assert.Single(engine.Secrets);

        // Second attempt hits definitive 400 -> DeployAsync cleans up initial secret and deletes the pending record.
        engine.NextCreateStatus = HttpStatusCode.BadRequest;
        using var rejected = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", deployPayload);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Empty(engine.Secrets);

        // Because the pending record was removed, a corrected deploy with the same name succeeds cleanly.
        using var corrected = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", deployPayload);
        Assert.Equal(HttpStatusCode.OK, corrected.StatusCode);
        Assert.Single(engine.Secrets);
    }

    [Fact]
    public async Task InterruptedInitialSecretCreation_HoldsOwnershipRecordAcrossLateCommitAndCleansUp()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.Zero));
        await using var engine = await SettingsMockDockerEngine.StartAsync();
        using var baseFactory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.AddScoped(sp => new SwarmApplications(
                    sp.GetRequiredService<Unhost.Docker.DockerService>(),
                    sp.GetRequiredService<ILocalSwarmStore>(),
                    sp.GetRequiredService<ISwarmApplicationStore>(),
                    sp.GetRequiredService<ApplicationMutationGate>(),
                    sp.GetRequiredService<Unhost.Caddy.CaddyService>(),
                    isRemote: false,
                    registries: sp.GetRequiredService<RegistryCredentials>(),
                    ambiguousSecretHoldDuration: TimeSpan.FromSeconds(65),
                    timeProvider: clock));
            }));
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        await DockerApiTests.SignInAsync(client);
        await ImportSwarmAsync(client);

        // Simulate a transport failure/timeout on secret #1 where Docker commits the secret late (gated by TCS).
        var commitGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commitFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.LateCommitAfterFailure = (commitGate, commitFinished);

        using var failedCreate = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "interrupted-secrets",
            kind = "worker",
            image = $"{ImageRepo}@{Digest}",
            secrets = new[]
            {
                new { name = "first_key", value = "val-1" }
            }
        });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failedCreate.StatusCode);
        Assert.Empty(engine.Secrets);

        // Immediate sweep / reconciliation BEFORE the late commit sees 0 secrets, but MUST retain Removing record during hold window.
        using (var scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<SwarmApplications>()
                .ReconcileAsync(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
        }

        var listedDuringHold = await client.GetFromJsonAsync<ServiceListItemResponse[]>($"/api/docker/services?swarmId={SwarmId}", JsonOptions);
        var removingRecord = Assert.Single(listedDuringHold!, item => item.Name == "interrupted-secrets");
        Assert.Equal("removing", removingRecord.RolloutStatus);

        // Explicit delete during hold window returns 409 so the ownership record cannot be dropped prematurely.
        using var earlyDelete = await client.DeleteAsync($"/api/docker/service/{removingRecord.Id}?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.Conflict, earlyDelete.StatusCode);

        // Release the late Docker commit deterministically and advance clock past the hold deadline.
        commitGate.TrySetResult();
        await commitFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(engine.Secrets);
        clock.Advance(TimeSpan.FromSeconds(70));

        // Transient delete error keeps Removing record; subsequent sweep deletes the late-committed secret and removes the record.
        engine.FailNextSecretDeleteCount = 3;
        using var transientRemove = await client.DeleteAsync($"/api/docker/service/{removingRecord.Id}?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, transientRemove.StatusCode);
        Assert.Single(engine.Secrets);

        using var finishRemove = await client.DeleteAsync($"/api/docker/service/{removingRecord.Id}?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.NoContent, finishRemove.StatusCode);
        Assert.Empty(engine.Secrets);
        var listedAfter = await client.GetFromJsonAsync<ServiceListItemResponse[]>($"/api/docker/services?swarmId={SwarmId}", JsonOptions);
        Assert.DoesNotContain(listedAfter!, item => item.Name == "interrupted-secrets");
    }

    [Fact]
    public async Task AddAndRotateSecret_LateCommitAfterAmbiguousFailure_HeldAndPrunedByReconciler()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.Zero));
        await using var engine = await SettingsMockDockerEngine.StartAsync();
        using var baseFactory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.AddScoped(sp => new SwarmApplications(
                    sp.GetRequiredService<Unhost.Docker.DockerService>(),
                    sp.GetRequiredService<ILocalSwarmStore>(),
                    sp.GetRequiredService<ISwarmApplicationStore>(),
                    sp.GetRequiredService<ApplicationMutationGate>(),
                    sp.GetRequiredService<Unhost.Caddy.CaddyService>(),
                    isRemote: false,
                    registries: sp.GetRequiredService<RegistryCredentials>(),
                    ambiguousSecretHoldDuration: TimeSpan.FromSeconds(65),
                    timeProvider: clock));
            }));
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        await DockerApiTests.SignInAsync(client);
        await ImportSwarmAsync(client);

        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "live-app",
            kind = "worker",
            image = $"{ImageRepo}@{Digest}",
            secrets = new[] { new { name = "base_key", value = "base-v1" } }
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        Assert.Single(engine.Secrets);

        // Trigger ambiguous failure on RotateSecret where Docker commits late.
        var commitGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commitFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.LateCommitAfterFailure = (commitGate, commitFinished);

        using var failedRotate = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets/base_key/rotate?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { value = "late-rotated-v2" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failedRotate.StatusCode);

        // Reconcile before expiry must NOT clear the hold window before the late commit lands.
        using (var scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<SwarmApplications>()
                .ReconcileAsync(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
        }

        // Release the late commit (now 2 secrets exist: attached base-v1 + unreferenced late-rotated-v2).
        commitGate.TrySetResult();
        await commitFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, engine.Secrets.Count);

        // A routine image update with registryCredentialId="" must NOT erase the independent SecretHoldExpiresAt!
        using var imageUpdate = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/update?swarmId={SwarmId}&version={engine.ServiceVersion}&registryCredentialId=",
            new { taskTemplate = new { containerSpec = new { image = $"{ImageRepo}@{Digest}" } } });
        Assert.Equal(HttpStatusCode.OK, imageUpdate.StatusCode);

        // Advance clock past hold deadline, then trigger a post-hold-write 400 from Docker on a new secret add:
        // the newly created secret is cleaned up and the expired-but-unpruned prior SecretHoldExpiresAt is restored verbatim.
        clock.Advance(TimeSpan.FromSeconds(70));
        engine.FailNextUpdateStatus = HttpStatusCode.BadRequest;
        using var failedAddAfterExpiry = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { name = "another_key", value = "val" });
        Assert.Equal(HttpStatusCode.BadRequest, failedAddAfterExpiry.StatusCode);

        // Reconcile now sees the preserved expired hold, prunes late-rotated-v2, and keeps attached base-v1.
        using (var scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<SwarmApplications>()
                .ReconcileAsync(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
        }
        Assert.Single(engine.Secrets);

        // Verify an ambiguous rotation followed by a routine image update still holds early deletion with 409.
        var commitGate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commitFinished2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.LateCommitAfterFailure = (commitGate2, commitFinished2);
        using var failedRotate2 = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets/base_key/rotate?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { value = "late-rotated-v3" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failedRotate2.StatusCode);

        using var imageUpdate2 = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/update?swarmId={SwarmId}&version={engine.ServiceVersion}&registryCredentialId=",
            new { taskTemplate = new { containerSpec = new { image = $"{ImageRepo}@{Digest}" } } });
        Assert.Equal(HttpStatusCode.OK, imageUpdate2.StatusCode);

        using var earlyDelete = await client.DeleteAsync($"/api/docker/service/svc-1?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.Conflict, earlyDelete.StatusCode);

        commitGate2.TrySetResult();
        await commitFinished2.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(70));
        using var finalDelete = await client.DeleteAsync($"/api/docker/service/svc-1?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.NoContent, finalDelete.StatusCode);
        Assert.Empty(engine.Secrets);
    }

    [Fact]
    public async Task SwarmSwitchAfterSecretCreateOrBeforeDeployReject_RetainsHoldAndOwnershipRecord()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.Zero));
        await using var engine = await SettingsMockDockerEngine.StartAsync();
        using var baseFactory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.AddScoped(sp => new SwarmApplications(
                    sp.GetRequiredService<Unhost.Docker.DockerService>(),
                    sp.GetRequiredService<ILocalSwarmStore>(),
                    sp.GetRequiredService<ISwarmApplicationStore>(),
                    sp.GetRequiredService<ApplicationMutationGate>(),
                    sp.GetRequiredService<Unhost.Caddy.CaddyService>(),
                    isRemote: false,
                    registries: sp.GetRequiredService<RegistryCredentials>(),
                    ambiguousSecretHoldDuration: TimeSpan.FromSeconds(65),
                    timeProvider: clock));
            }));
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        await DockerApiTests.SignInAsync(client);
        await ImportSwarmAsync(client);

        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "live-switch-app",
            kind = "worker",
            image = $"{ImageRepo}@{Digest}",
            secrets = new[] { new { name = "base_key", value = "base-v1" } }
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        Assert.Single(engine.Secrets);

        // Switch Swarm immediately after RotateSecret creates the new secret, before UpdateService runs.
        // Cleanup must verify cluster identity (not accept 404 from another Swarm) and retain SecretHoldExpiresAt.
        engine.SwitchSwarmIdAfterSecretCreateCall = (2, "replacement-swarm");
        using var switchedRotate = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets/base_key/rotate?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { value = "orphaned-on-original-swarm" });
        Assert.Equal(HttpStatusCode.Conflict, switchedRotate.StatusCode);
        Assert.Equal(2, engine.Secrets.Count);

        // Reconnect original Swarm and advance clock past hold -> ReconcileAsync prunes the orphan secret.
        engine.CurrentSwarmId = SwarmId;
        clock.Advance(TimeSpan.FromSeconds(70));
        using (var scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<SwarmApplications>()
                .ReconcileAsync(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
        }
        Assert.Single(engine.Secrets);

        // Switch Swarm right when DeployAsync receives a definitive 400 rejection: ownership record must stay Removing, not be deleted.
        engine.NextCreateStatus = HttpStatusCode.BadRequest;
        engine.SwitchSwarmIdOnNextServiceCreateFailure = "replacement-swarm-2";
        using var deployRejectedOnSwitch = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "deploy-switch-app",
            kind = "worker",
            image = $"{ImageRepo}@{Digest}",
            secrets = new[] { new { name = "boot_key", value = "boot-val" } }
        });
        Assert.Equal(HttpStatusCode.BadRequest, deployRejectedOnSwitch.StatusCode);

        engine.CurrentSwarmId = SwarmId;
        var listed = await client.GetFromJsonAsync<ServiceListItemResponse[]>($"/api/docker/services?swarmId={SwarmId}", JsonOptions);
        var preserved = Assert.Single(listed!, item => item.Name == "deploy-switch-app");
        Assert.Equal("removing", preserved.RolloutStatus);
    }

    [Fact]
    public async Task PostDeploySecretRemovalRetry_DoesNotDiscardOwnershipOnSecretList404()
    {
        await using var engine = await SettingsMockDockerEngine.StartAsync();
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var client = factory.NewClient();

        await DockerApiTests.SignInAsync(client);
        await ImportSwarmAsync(client);

        // Deploy WITHOUT initial secrets so PinnedSpec has no Secrets.
        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "post-secret-app",
            kind = "worker",
            image = $"{ImageRepo}@{Digest}"
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        // Add a secret after deploy (clears hold on success).
        using var addSecret = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { name = "runtime_token", value = "post-deploy-secret" });
        Assert.Equal(HttpStatusCode.Created, addSecret.StatusCode);
        Assert.Single(engine.Secrets);

        // First removal deletes the live service, then secret delete fails transiently -> record stays Removing with cleanup marker.
        engine.FailNextSecretDeleteCount = 3;
        using var firstRemove = await client.DeleteAsync($"/api/docker/service/svc-1?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, firstRemove.StatusCode);
        Assert.Single(engine.Secrets);

        // Second removal retry encounters a 404 on GET /secrets after the live service is already gone:
        // must NOT treat 404 as "no secrets" or delete the ownership record.
        engine.NextSecretListStatus = HttpStatusCode.NotFound;
        using var retryWithList404 = await client.DeleteAsync($"/api/docker/service/svc-1?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.BadGateway, retryWithList404.StatusCode);
        Assert.Single(engine.Secrets);
        var listedStillRemoving = await client.GetFromJsonAsync<ServiceListItemResponse[]>($"/api/docker/services?swarmId={SwarmId}", JsonOptions);
        Assert.Contains(listedStillRemoving!, item => item.Name == "post-secret-app" && item.RolloutStatus == "removing");

        // Once GET /secrets succeeds again, retry deletes the secret and clears the ownership record.
        using var finalRemove = await client.DeleteAsync($"/api/docker/service/svc-1?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.NoContent, finalRemove.StatusCode);
        Assert.Empty(engine.Secrets);
        var listedAfter = await client.GetFromJsonAsync<ServiceListItemResponse[]>($"/api/docker/services?swarmId={SwarmId}", JsonOptions);
        Assert.DoesNotContain(listedAfter!, item => item.Name == "post-secret-app");
    }

    [Fact]
    public async Task DetachedSecretPushedOutOfPreviousSpec_RemovalWithList404DoesNotOrphanSecret_AndInspectFailsOnList404()
    {
        await using var engine = await SettingsMockDockerEngine.StartAsync();
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var client = factory.NewClient();

        await DockerApiTests.SignInAsync(client);
        await ImportSwarmAsync(client);

        // Deploy WITHOUT initial secrets so PinnedSpec has no Secrets.
        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "detached-secret-app",
            kind = "worker",
            image = $"{ImageRepo}@{Digest}"
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        // Add a secret after deploy, then verify GET /service returns 502 (never fabricated v1/external metadata)
        // when Docker returns 404 on GET /secrets.
        using var addSecret = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { name = "temp_key", value = "secret-v1" });
        Assert.Equal(HttpStatusCode.Created, addSecret.StatusCode);
        Assert.Single(engine.Secrets);

        engine.NextSecretListStatus = HttpStatusCode.NotFound;
        using var inspectWithList404 = await client.GetAsync($"/api/docker/service/svc-1?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.BadGateway, inspectWithList404.StatusCode);

        // Detach the secret (retained in Swarm for rollback because PreviousSpec still references it),
        // then update an environment variable while secret deletion transiently fails so the detached secret
        // survives past PreviousSpec eviction.
        using var detachSecret = await client.DeleteAsync(
            $"/api/docker/service/svc-1/secrets/temp_key?swarmId={SwarmId}&version={engine.ServiceVersion}");
        Assert.Equal(HttpStatusCode.OK, detachSecret.StatusCode);
        Assert.Single(engine.Secrets);

        engine.FailNextSecretDeleteCount = 1;
        using var envUpdate = await client.PutAsJsonAsync(
            $"/api/docker/service/svc-1/env?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { variables = new[] { new { name = "PHASE", value = "after-detach" } } });
        Assert.Equal(HttpStatusCode.OK, envUpdate.StatusCode);
        Assert.Single(engine.Secrets);

        // Now PinnedSpec, Spec, and PreviousSpec all lack secrets.
        // Removing the app when GET /secrets returns 404 must fail with 502 and keep the Removing record.
        engine.NextSecretListStatus = HttpStatusCode.NotFound;
        using var removeWithList404 = await client.DeleteAsync($"/api/docker/service/svc-1?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.BadGateway, removeWithList404.StatusCode);
        Assert.Single(engine.Secrets);
        var listedStillRemoving = await client.GetFromJsonAsync<ServiceListItemResponse[]>($"/api/docker/services?swarmId={SwarmId}", JsonOptions);
        Assert.Contains(listedStillRemoving!, item => item.Name == "detached-secret-app" && item.RolloutStatus == "removing");

        // Once GET /secrets succeeds again, removal deletes the detached secret and removes the ownership record.
        using var finalRemove = await client.DeleteAsync($"/api/docker/service/svc-1?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.NoContent, finalRemove.StatusCode);
        Assert.Empty(engine.Secrets);
        var listedAfter = await client.GetFromJsonAsync<ServiceListItemResponse[]>($"/api/docker/services?swarmId={SwarmId}", JsonOptions);
        Assert.DoesNotContain(listedAfter!, item => item.Name == "detached-secret-app");
    }

    [Fact]
    public async Task PruneUnreferencedSecrets_SkipsIncompleteTaskSpecsAndRetainsReconcileHoldUntilSettled()
    {
        await using var engine = await SettingsMockDockerEngine.StartAsync();
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var client = factory.NewClient();

        await DockerApiTests.SignInAsync(client);
        await ImportSwarmAsync(client);

        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "prune-guard-app",
            kind = "worker",
            image = $"{ImageRepo}@{Digest}",
            secrets = new[] { new { name = "db_password", value = "secret-v1" } }
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var v1Id = Assert.Single(engine.Secrets.Keys);

        // Rotate v1 -> v2 (v1 stays in PreviousSpec).
        using var rotateV2 = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets/db_password/rotate?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { value = "secret-v2" });
        Assert.Equal(HttpStatusCode.OK, rotateV2.StatusCode);
        Assert.Equal(2, engine.Secrets.Count);

        // Rotate v2 -> v3 while an active task reports an incomplete Spec (null).
        // Pruning must NOT delete v1 because the incomplete task could still mount it, and must retain a reconcile marker.
        engine.OmitRunningTaskSpec = true;
        using var rotateV3 = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets/db_password/rotate?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { value = "secret-v3" });
        Assert.Equal(HttpStatusCode.OK, rotateV3.StatusCode);
        Assert.True(engine.Secrets.ContainsKey(v1Id));
        Assert.Equal(3, engine.Secrets.Count);

        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
            Assert.True(await store.HasPendingAsync(CancellationToken.None));
            await scope.ServiceProvider.GetRequiredService<SwarmApplications>()
                .ReconcileAsync(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
            // Still incomplete -> v1 stays protected and reconcile marker stays set.
            Assert.True(engine.Secrets.ContainsKey(v1Id));
            Assert.True(await store.HasPendingAsync(CancellationToken.None));
        }

        // Once the active task reports its full spec on v3, ReconcileAsync prunes v1 and clears pending state.
        engine.OmitRunningTaskSpec = false;
        using (var scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<SwarmApplications>()
                .ReconcileAsync(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
            var store = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
            Assert.False(engine.Secrets.ContainsKey(v1Id));
            Assert.Equal(2, engine.Secrets.Count);
            Assert.False(await store.HasPendingAsync(CancellationToken.None));
        }

        // Rapid v3 -> v4 -> v5 rotation while a fully specified running task STILL mounts v3:
        // v3 must NOT be pruned while mounted by the active task, AND HasPendingAsync must stay true
        // until the task converges so ReconcileAsync revisits and prunes v3.
        var v3Id = engine.CurrentServiceSpec!.Value
            .GetProperty("TaskTemplate").GetProperty("ContainerSpec").GetProperty("Secrets")[0]
            .GetProperty("SecretID").GetString()!;
        engine.KeepOldRunningTaskOnNextUpdate = true;
        using var rotateV4 = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets/db_password/rotate?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { value = "secret-v4" });
        Assert.Equal(HttpStatusCode.OK, rotateV4.StatusCode);

        engine.KeepOldRunningTaskOnNextUpdate = true;
        using var rotateV5 = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets/db_password/rotate?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { value = "secret-v5" });
        Assert.Equal(HttpStatusCode.OK, rotateV5.StatusCode);
        Assert.True(engine.Secrets.ContainsKey(v3Id));

        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
            Assert.True(await store.HasPendingAsync(CancellationToken.None));
            await scope.ServiceProvider.GetRequiredService<SwarmApplications>()
                .ReconcileAsync(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
            // Active task still mounts v3 -> keep v3 and keep pending marker.
            Assert.True(engine.Secrets.ContainsKey(v3Id));
            Assert.True(await store.HasPendingAsync(CancellationToken.None));
        }

        // Once the active task converges to v5, ReconcileAsync prunes v3 and clears pending state.
        engine.ConvergeTasksToCurrentSpec();
        using (var scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<SwarmApplications>()
                .ReconcileAsync(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
            var store = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
            Assert.False(engine.Secrets.ContainsKey(v3Id));
            Assert.Equal(2, engine.Secrets.Count);
            Assert.False(await store.HasPendingAsync(CancellationToken.None));
        }
    }

    [Fact]
    public async Task NonSecretUpdates_PruneEvictedSecretsAndDeferWhileActiveTasksStillMountThem()
    {
        await using var engine = await SettingsMockDockerEngine.StartAsync();
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var client = factory.NewClient();

        await DockerApiTests.SignInAsync(client);
        await ImportSwarmAsync(client);

        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "non-secret-prune-app",
            kind = "worker",
            image = $"{ImageRepo}@{Digest}",
            secrets = new[] { new { name = "env_key", value = "v1-env" } }
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        Assert.Single(engine.Secrets);

        // 1. Detach secret, then update environment variables -> PreviousSpec evicts env_key and pruning removes it immediately.
        using var detach1 = await client.DeleteAsync(
            $"/api/docker/service/svc-1/secrets/env_key?swarmId={SwarmId}&version={engine.ServiceVersion}");
        Assert.Equal(HttpStatusCode.OK, detach1.StatusCode);
        Assert.Single(engine.Secrets);

        using var envUpdate = await client.PutAsJsonAsync(
            $"/api/docker/service/svc-1/env?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { variables = new[] { new { name = "MODE", value = "updated" } } });
        Assert.Equal(HttpStatusCode.OK, envUpdate.StatusCode);
        Assert.Empty(engine.Secrets);

        // 2. Add & rotate secret, then trigger an image update while an active task still mounts v1:
        // v1 must stay protected until the task converges, then ReconcileAsync prunes it and clears pending state.
        using var addImgSecret = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { name = "img_key", value = "v1-img" });
        Assert.Equal(HttpStatusCode.Created, addImgSecret.StatusCode);
        var imgV1Id = Assert.Single(engine.Secrets.Keys);

        engine.KeepOldRunningTaskOnNextUpdate = true;
        using var rotateImgSecret = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets/img_key/rotate?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { value = "v2-img" });
        Assert.Equal(HttpStatusCode.OK, rotateImgSecret.StatusCode);
        Assert.Equal(2, engine.Secrets.Count);

        engine.KeepOldRunningTaskOnNextUpdate = true;
        using var imageUpdate = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/update?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { taskTemplate = new { containerSpec = new { image = $"{ImageRepo}@{Digest}" } } });
        Assert.Equal(HttpStatusCode.OK, imageUpdate.StatusCode);
        Assert.True(engine.Secrets.ContainsKey(imgV1Id));

        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
            Assert.True(await store.HasPendingAsync(CancellationToken.None));
        }

        engine.ConvergeTasksToCurrentSpec();
        using (var scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<SwarmApplications>()
                .ReconcileAsync(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
            var store = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
            Assert.False(engine.Secrets.ContainsKey(imgV1Id));
            Assert.Single(engine.Secrets);
            Assert.False(await store.HasPendingAsync(CancellationToken.None));
        }

        // 3. Detach img_key, then scale -> PreviousSpec evicts img_key and pruning removes it immediately.
        using var detachForScale = await client.DeleteAsync(
            $"/api/docker/service/svc-1/secrets/img_key?swarmId={SwarmId}&version={engine.ServiceVersion}");
        Assert.Equal(HttpStatusCode.OK, detachForScale.StatusCode);
        Assert.Single(engine.Secrets);

        using var scaleUpdate = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/scale?swarmId={SwarmId}",
            new { replicas = 2 });
        Assert.Equal(HttpStatusCode.NoContent, scaleUpdate.StatusCode);
        Assert.Empty(engine.Secrets);

        // 4. Add & detach another secret, then restart -> PreviousSpec evicts it and pruning removes it immediately.
        using var addRestartSecret = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { name = "restart_key", value = "v1-restart" });
        Assert.Equal(HttpStatusCode.Created, addRestartSecret.StatusCode);
        Assert.Single(engine.Secrets);

        using var detachForRestart = await client.DeleteAsync(
            $"/api/docker/service/svc-1/secrets/restart_key?swarmId={SwarmId}&version={engine.ServiceVersion}");
        Assert.Equal(HttpStatusCode.OK, detachForRestart.StatusCode);
        Assert.Single(engine.Secrets);

        using var restartReq = new HttpRequestMessage(HttpMethod.Post, $"/api/docker/service/svc-1/restart?swarmId={SwarmId}");
        restartReq.Headers.Add("Idempotency-Key", "restart-prune-1");
        using var restartUpdate = await client.SendAsync(restartReq);
        Assert.Equal(HttpStatusCode.NoContent, restartUpdate.StatusCode);
        Assert.Empty(engine.Secrets);
    }

    [Fact]
    public async Task IngressRoutePublishAndRemove_PruneEvictedSecrets()
    {
        await using var engine = await SettingsMockDockerEngine.StartAsync();
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var client = factory.NewClient();

        await DockerApiTests.SignInAsync(client);
        await ImportSwarmAsync(client);

        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "web-ingress-prune",
            kind = "web",
            image = $"{ImageRepo}@{Digest}",
            secrets = new[] { new { name = "route_key_1", value = "v1-route-1" } }
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        Assert.Single(engine.Secrets);

        // Detach secret (still referenced in PreviousSpec), then publish public ingress route -> PreviousSpec evicts secret -> pruned!
        using var detach1 = await client.DeleteAsync(
            $"/api/docker/service/svc-1/secrets/route_key_1?swarmId={SwarmId}&version={engine.ServiceVersion}");
        Assert.Equal(HttpStatusCode.OK, detach1.StatusCode);
        Assert.Single(engine.Secrets);

        using var publishRoute = await client.PostAsJsonAsync($"/api/caddy?swarmId={SwarmId}", new
        {
            name = "web-ingress-prune",
            hostname = "app.example.test",
            port = 8080
        });
        Assert.Equal(HttpStatusCode.NoContent, publishRoute.StatusCode);
        Assert.Empty(engine.Secrets);

        // Add and detach another secret, then remove the public ingress route -> PreviousSpec evicts secret -> pruned!
        using var add2 = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { name = "route_key_2", value = "v1-route-2" });
        Assert.Equal(HttpStatusCode.Created, add2.StatusCode);
        Assert.Single(engine.Secrets);

        using var detach2 = await client.DeleteAsync(
            $"/api/docker/service/svc-1/secrets/route_key_2?swarmId={SwarmId}&version={engine.ServiceVersion}");
        Assert.Equal(HttpStatusCode.OK, detach2.StatusCode);
        Assert.Single(engine.Secrets);

        using var removeRoute = await client.DeleteAsync($"/api/caddy/web-ingress-prune?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.NoContent, removeRoute.StatusCode);
        Assert.Empty(engine.Secrets);
    }

    [Fact]
    public async Task AmbiguousEvictingUpdate_PreservesHoldBeforeDelayedCommitAndPrunesAfterDeadline()
    {
        await using var engine = await SettingsMockDockerEngine.StartAsync();
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-12-24T12:00:00Z"));
        using var baseFactory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.AddScoped(sp => new SwarmApplications(
                    sp.GetRequiredService<Unhost.Docker.DockerService>(),
                    sp.GetRequiredService<ILocalSwarmStore>(),
                    sp.GetRequiredService<ISwarmApplicationStore>(),
                    sp.GetRequiredService<ApplicationMutationGate>(),
                    sp.GetRequiredService<Unhost.Caddy.CaddyService>(),
                    registries: sp.GetRequiredService<RegistryCredentials>(),
                    ambiguousSecretHoldDuration: TimeSpan.FromSeconds(30),
                    timeProvider: clock));
            }));
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        await DockerApiTests.SignInAsync(client);
        await ImportSwarmAsync(client);

        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "delayed-evict-app",
            kind = "worker",
            image = $"{ImageRepo}@{Digest}",
            secrets = new[] { new { name = "delayed_key", value = "delayed-val" } }
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var secretId = Assert.Single(engine.Secrets.Keys);

        using var detach = await client.DeleteAsync(
            $"/api/docker/service/svc-1/secrets/delayed_key?swarmId={SwarmId}&version={engine.ServiceVersion}");
        Assert.Equal(HttpStatusCode.OK, detach.StatusCode);
        Assert.Single(engine.Secrets);

        // Next env update hits an ambiguous 500, while Docker commits the update late behind the scenes.
        var commitGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commitFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.DelayedServiceUpdateCommit = (commitGate, commitFinished);

        using var ambiguousEnv = await client.PutAsJsonAsync(
            $"/api/docker/service/svc-1/env?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { variables = new[] { new { name = "PHASE", value = "delayed" } } });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ambiguousEnv.StatusCode);

        // Reconcile with a slow inspect that starts BEFORE hold expires and finishes AFTER hold expires:
        // must NOT clear SecretHoldExpiresAt using the stale pre-commit inspection!
        engine.ServiceInspectHook = () =>
        {
            clock.Advance(TimeSpan.FromSeconds(31));
            return Task.CompletedTask;
        };
        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
            Assert.True(await store.HasPendingAsync(CancellationToken.None));
            await scope.ServiceProvider.GetRequiredService<SwarmApplications>()
                .ReconcileAsync(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
            Assert.True(await store.HasPendingAsync(CancellationToken.None));
            Assert.True(engine.Secrets.ContainsKey(secretId));
        }
        engine.ServiceInspectHook = null;

        // Now Docker finishes the late commit and a fresh post-deadline reconcile prunes the evicted secret and clears hold!
        commitGate.TrySetResult();
        await commitFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
            await scope.ServiceProvider.GetRequiredService<SwarmApplications>()
                .ReconcileAsync(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
            Assert.False(engine.Secrets.ContainsKey(secretId));
            Assert.Empty(engine.Secrets);
            Assert.False(await store.HasPendingAsync(CancellationToken.None));
        }
    }

    [Fact]
    public async Task AutomaticRollbackAfterRotation_PrunesRolledBackSecret_AndReadinessRequiresMatchingSettings()
    {
        await using var engine = await SettingsMockDockerEngine.StartAsync();
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var client = factory.NewClient();

        await DockerApiTests.SignInAsync(client);
        await ImportSwarmAsync(client);

        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "rollback-secret-app",
            kind = "worker",
            image = $"{ImageRepo}@{Digest}",
            environmentVariables = new[] { new { name = "MODE", value = "v1" } },
            secrets = new[] { new { name = "db_password", value = "secret-v1" } }
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var v1Id = Assert.Single(engine.Secrets.Keys);

        // Rotate v1 -> v2 while old task still runs v1 and SwarmKit resets UpdateStatus to null.
        engine.KeepOldRunningTaskOnNextUpdate = true;
        engine.ClearUpdateStatusOnNextUpdate = true;
        using var rotate = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets/db_password/rotate?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { value = "secret-v2" });
        Assert.Equal(HttpStatusCode.OK, rotate.StatusCode);
        Assert.Equal(2, engine.Secrets.Count);
        var v2Id = engine.Secrets.Keys.Single(k => k != v1Id);

        // Neither inspect nor list may report "ready" while running task still mounts v1 (even with UpdateStatus == null).
        var inspectedMid = await client.GetFromJsonAsync<ServiceListItemResponse>($"/api/docker/service/svc-1?swarmId={SwarmId}", JsonOptions);
        Assert.Equal("deploying", inspectedMid!.RolloutStatus);
        var listedMid = await client.GetFromJsonAsync<ServiceListItemResponse[]>($"/api/docker/services?swarmId={SwarmId}", JsonOptions);
        Assert.Equal("deploying", Assert.Single(listedMid!, item => item.Id == "svc-1").RolloutStatus);

        // Reconciliation marker must stay pending while rollout has not settled.
        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
            Assert.True(await store.HasPendingAsync(CancellationToken.None));
            await scope.ServiceProvider.GetRequiredService<SwarmApplications>()
                .ReconcileAsync(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
            Assert.True(await store.HasPendingAsync(CancellationToken.None));
            Assert.True(engine.Secrets.ContainsKey(v2Id));
        }

        // Simulate SwarmKit automatic rollback: restores old spec (v1), clears PreviousSpec, sets rollback_completed.
        engine.SimulateAutomaticRollbackToPreviousSpec();
        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
            await scope.ServiceProvider.GetRequiredService<SwarmApplications>()
                .ReconcileAsync(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
            Assert.False(engine.Secrets.ContainsKey(v2Id));
            Assert.Equal(v1Id, Assert.Single(engine.Secrets.Keys));
            Assert.False(await store.HasPendingAsync(CancellationToken.None));
        }

        // Update env var with UpdateStatus cleared while old task still runs MODE=v1 -> must report deploying, then ready once converged.
        engine.KeepOldRunningTaskOnNextUpdate = true;
        engine.ClearUpdateStatusOnNextUpdate = true;
        using var envUpdate = await client.PutAsJsonAsync(
            $"/api/docker/service/svc-1/env?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { variables = new[] { new { name = "MODE", value = "v2" } } });
        Assert.Equal(HttpStatusCode.OK, envUpdate.StatusCode);

        var envInspectMid = await client.GetFromJsonAsync<ServiceListItemResponse>($"/api/docker/service/svc-1?swarmId={SwarmId}", JsonOptions);
        Assert.Equal("deploying", envInspectMid!.RolloutStatus);
        var envListMid = await client.GetFromJsonAsync<ServiceListItemResponse[]>($"/api/docker/services?swarmId={SwarmId}", JsonOptions);
        Assert.Equal("deploying", Assert.Single(envListMid!, item => item.Id == "svc-1").RolloutStatus);

        engine.ConvergeTasksToCurrentSpec();
        var envInspectReady = await client.GetFromJsonAsync<ServiceListItemResponse>($"/api/docker/service/svc-1?swarmId={SwarmId}", JsonOptions);
        Assert.Equal("completed", envInspectReady!.RolloutStatus);

        // Rotate v1 -> v2 (converged, no pending hold), then trigger manual rollback=previous (submitting v1),
        // let that manual restoration fail and automatically roll back to v2: v1 must be pruned by ReconcileAsync.
        using var rotateToV2 = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets/db_password/rotate?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { value = "secret-v2-converged" });
        Assert.Equal(HttpStatusCode.OK, rotateToV2.StatusCode);
        var v2ConvergedId = engine.Secrets.Keys.Single(k => k != v1Id);
        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
            Assert.False(await store.HasPendingAsync(CancellationToken.None));
        }

        engine.KeepOldRunningTaskOnNextUpdate = true;
        using var manualRollback = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/update?swarmId={SwarmId}&version={engine.ServiceVersion}&rollback=previous",
            new { });
        Assert.Equal(HttpStatusCode.OK, manualRollback.StatusCode);
        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
            Assert.True(await store.HasPendingAsync(CancellationToken.None));
        }

        engine.SimulateAutomaticRollbackToPreviousSpec();
        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
            await scope.ServiceProvider.GetRequiredService<SwarmApplications>()
                .ReconcileAsync(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
            Assert.False(engine.Secrets.ContainsKey(v1Id));
            Assert.Equal(v2ConvergedId, Assert.Single(engine.Secrets.Keys));
            Assert.False(await store.HasPendingAsync(CancellationToken.None));
        }

        // Clear the final env var and final secret while OmitRunningTaskSpec = true and UpdateStatus == null:
        // inspect and list must BOTH agree on "deploying" (never "ready" on list vs "deploying" on inspect).
        using var removeLastSecret = await client.DeleteAsync(
            $"/api/docker/service/svc-1/secrets/db_password?swarmId={SwarmId}&version={engine.ServiceVersion}");
        Assert.Equal(HttpStatusCode.OK, removeLastSecret.StatusCode);

        engine.OmitRunningTaskSpec = true;
        engine.KeepOldRunningTaskOnNextUpdate = true;
        engine.ClearUpdateStatusOnNextUpdate = true;
        using var clearLastEnv = await client.PutAsJsonAsync(
            $"/api/docker/service/svc-1/env?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { variables = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.OK, clearLastEnv.StatusCode);

        var clearedInspect = await client.GetFromJsonAsync<ServiceListItemResponse>($"/api/docker/service/svc-1?swarmId={SwarmId}", JsonOptions);
        Assert.Equal("deploying", clearedInspect!.RolloutStatus);
        var clearedList = await client.GetFromJsonAsync<ServiceListItemResponse[]>($"/api/docker/services?swarmId={SwarmId}", JsonOptions);
        Assert.Equal("deploying", Assert.Single(clearedList!, item => item.Id == "svc-1").RolloutStatus);

        // Reset state, re-attach a secret, and test the two remaining edge cases:
        // 1. Automatic rollback occurring BETWEEN ListTasksAsync and post-update InspectIfPresentAsync during RotateSecretAsync:
        //    IsSecretRolloutSettled must see liveService.Spec != submitted spec, retain hold, and ReconcileAsync prunes the rolled-back secret.
        engine.OmitRunningTaskSpec = false;
        engine.ConvergeTasksToCurrentSpec();
        using var reattach = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { name = "race_key", value = "race-v1" });
        Assert.Equal(HttpStatusCode.Created, reattach.StatusCode);
        var raceV1Id = Assert.Single(engine.Secrets.Keys);

        var inspectCount = 0;
        engine.ServiceInspectHook = () =>
        {
            // First inspect is GetManagedAsync before update; second inspect is inside IsSecretRolloutSettled after ListTasksAsync.
            if (Interlocked.Increment(ref inspectCount) == 2)
                engine.SimulateAutomaticRollbackToPreviousSpec();
            return Task.CompletedTask;
        };
        using var raceRotate = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets/race_key/rotate?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { value = "race-v2" });
        engine.ServiceInspectHook = null;
        Assert.Equal(HttpStatusCode.OK, raceRotate.StatusCode);
        var raceV2Id = engine.Secrets.Keys.Single(k => k != raceV1Id);

        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
            Assert.True(await store.HasPendingAsync(CancellationToken.None));
            await scope.ServiceProvider.GetRequiredService<SwarmApplications>()
                .ReconcileAsync(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
            Assert.False(engine.Secrets.ContainsKey(raceV2Id));
            Assert.Equal(raceV1Id, Assert.Single(engine.Secrets.Keys));
            Assert.False(await store.HasPendingAsync(CancellationToken.None));
        }

        // 2. Start-first rollout: UpdateStatus == "completed" and running == desired (old task running),
        //    while replacement task failed with DesiredState == "shutdown": TaskErrors must remain visible and status must be "degraded".
        engine.KeepOldRunningTaskOnNextUpdate = true;
        engine.AddFailedReplacementTaskOnNextUpdate = true;
        engine.ForceCompletedStartFirstOnNextUpdate = true;
        using var startFirstEnv = await client.PutAsJsonAsync(
            $"/api/docker/service/svc-1/env?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { variables = new[] { new { name = "START_FIRST", value = "bad" } } });
        Assert.Equal(HttpStatusCode.OK, startFirstEnv.StatusCode);

        var sfInspect = await client.GetFromJsonAsync<ServiceListItemResponse>($"/api/docker/service/svc-1?swarmId={SwarmId}", JsonOptions);
        Assert.Equal("degraded", sfInspect!.RolloutStatus);
        Assert.Contains(sfInspect.TaskErrors!, err => err.Error == "Config error on boot");
        var sfList = await client.GetFromJsonAsync<ServiceListItemResponse[]>($"/api/docker/services?swarmId={SwarmId}", JsonOptions);
        var sfListApp = Assert.Single(sfList!, item => item.Id == "svc-1");
        Assert.Equal("degraded", sfListApp.RolloutStatus);
        Assert.Contains(sfListApp.TaskErrors!, err => err.Error == "Config error on boot");
    }

    [Fact]
    public async Task AmbiguousSecretUpdateWithAutoRollbackAndRunningReplacementTask_DefersDeletionToReconciler()
    {
        await using var engine = await SettingsMockDockerEngine.StartAsync();
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-12-24T12:00:00Z"));
        using var baseFactory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.AddScoped(sp => new SwarmApplications(
                    sp.GetRequiredService<Unhost.Docker.DockerService>(),
                    sp.GetRequiredService<ILocalSwarmStore>(),
                    sp.GetRequiredService<ISwarmApplicationStore>(),
                    sp.GetRequiredService<ApplicationMutationGate>(),
                    sp.GetRequiredService<Unhost.Caddy.CaddyService>(),
                    registries: sp.GetRequiredService<RegistryCredentials>(),
                    ambiguousSecretHoldDuration: TimeSpan.FromSeconds(30),
                    timeProvider: clock));
            }));
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        await DockerApiTests.SignInAsync(client);
        await ImportSwarmAsync(client);

        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "ambiguous-rollback-task-app",
            kind = "worker",
            image = $"{ImageRepo}@{Digest}",
            secrets = new[] { new { name = "db_password", value = "secret-v1" } }
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var v1Id = Assert.Single(engine.Secrets.Keys);

        // Simulate SwarmKit committing the v2 update, starting a running replacement task on v2,
        // automatically rolling back the service spec to v1 (clearing PreviousSpec) while the v2 task is STILL running,
        // and returning an ambiguous 500 to the control plane.
        // Because SwarmKit's DELETE /secrets/{id} guard only checks current service Spec, immediate deletion
        // would prematurely delete v2 while the replacement task still mounts it!
        engine.CommitAutoRollbackKeepingReplacementTaskOnNextUpdateFailure = true;
        using var rotate = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets/db_password/rotate?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { value = "secret-v2" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, rotate.StatusCode);

        // v2 MUST NOT have been deleted immediately while the replacement task still runs with v2.
        Assert.Equal(2, engine.Secrets.Count);
        var v2Id = engine.Secrets.Keys.Single(k => k != v1Id);

        // Advance past the hold deadline while the v2 replacement task is still running:
        // ReconcileAsync must STILL preserve v2 and keep pending state because active task mounts v2.
        clock.Advance(TimeSpan.FromSeconds(31));
        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
            await scope.ServiceProvider.GetRequiredService<SwarmApplications>()
                .ReconcileAsync(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
            Assert.True(engine.Secrets.ContainsKey(v2Id));
            Assert.True(await store.HasPendingAsync(CancellationToken.None));
        }

        // Once the v2 replacement task stops and tasks converge to v1, ReconcileAsync prunes v2 and clears pending state.
        engine.ConvergeTasksToCurrentSpec();
        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
            await scope.ServiceProvider.GetRequiredService<SwarmApplications>()
                .ReconcileAsync(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
            Assert.False(engine.Secrets.ContainsKey(v2Id));
            Assert.Equal(v1Id, Assert.Single(engine.Secrets.Keys));
            Assert.False(await store.HasPendingAsync(CancellationToken.None));
        }
    }

    [Fact]
    public async Task SecretCreationErrorSanitization_AndEmptyFileNameTaskErrorVisibility()
    {
        await using var engine = await SettingsMockDockerEngine.StartAsync();
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var client = factory.NewClient();

        await DockerApiTests.SignInAsync(client);
        await ImportSwarmAsync(client);

        const string secretVal = "ultra-sensitive-echo-test-value";
        var secretBase64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(secretVal));

        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "sanitize-and-diag-app",
            kind = "worker",
            image = $"{ImageRepo}@{Digest}"
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        // Upstream Docker error echoing submitted base64 payload must never leak into HTTP ProblemDetails.
        engine.EchoPayloadInNextSecretCreateError = HttpStatusCode.BadRequest;
        using var failedSecret = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { name = "echo_test", value = secretVal });
        Assert.Equal(HttpStatusCode.BadRequest, failedSecret.StatusCode);
        var errorBody = await failedSecret.Content.ReadAsStringAsync();
        Assert.DoesNotContain(secretVal, errorBody, StringComparison.Ordinal);
        Assert.DoesNotContain(secretBase64, errorBody, StringComparison.Ordinal);
        Assert.Contains("Docker Swarm rejected the secret creation request.", errorBody, StringComparison.Ordinal);

        // Failed replacement task with empty File.Name must remain visible in TaskErrors on both inspect and list.
        engine.KeepOldRunningTaskOnNextUpdate = true;
        engine.AddFailedReplacementTaskOnNextUpdate = true;
        engine.OmitFailedReplacementSecretFileName = true;
        using var addSecret = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { name = "diag_key", value = "diag-secret-val" });
        Assert.Equal(HttpStatusCode.Created, addSecret.StatusCode);

        var inspected = await client.GetFromJsonAsync<ServiceListItemResponse>($"/api/docker/service/svc-1?swarmId={SwarmId}", JsonOptions);
        Assert.NotNull(inspected);
        Assert.NotNull(inspected!.TaskErrors);
        Assert.Contains(inspected.TaskErrors!, err => err.Error == "Config error on boot");

        var listed = await client.GetFromJsonAsync<ServiceListItemResponse[]>($"/api/docker/services?swarmId={SwarmId}", JsonOptions);
        var listedApp = Assert.Single(listed!, item => item.Id == "svc-1");
        Assert.NotNull(listedApp.TaskErrors);
        Assert.Contains(listedApp.TaskErrors!, err => err.Error == "Config error on boot");
    }

    [Fact]
    public async Task InitialSecretBatch_SwarmSwitchMidBatch_BlocksSecondSecretAndPreservesRemovalRecord()
    {
        await using var engine = await SettingsMockDockerEngine.StartAsync();
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var client = factory.NewClient();

        await DockerApiTests.SignInAsync(client);
        await ImportSwarmAsync(client);

        // Switch the connected Docker engine to a different Swarm ID immediately after secret #1 is created.
        engine.SwitchSwarmIdAfterSecretCreateCall = (1, "other-swarm-id");
        using var failedCreate = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "switched-app",
            kind = "worker",
            image = $"{ImageRepo}@{Digest}",
            secrets = new[]
            {
                new { name = "first_key", value = "val-1" },
                new { name = "second_key", value = "val-2" }
            }
        });
        Assert.Equal(HttpStatusCode.Conflict, failedCreate.StatusCode);
        // Secret #2 must never have been created on the switched Swarm, and secret #1 remains on the original Swarm.
        var onlySecret = Assert.Single(engine.Secrets.Values);
        Assert.Equal("first_key", onlySecret.Labels[ApplicationSettings.SecretNameLabel]);

        // Reconnecting the original Swarm still sees the Removing record so cleanup can finish against the original Swarm.
        engine.CurrentSwarmId = SwarmId;
        var listed = await client.GetFromJsonAsync<ServiceListItemResponse[]>($"/api/docker/services?swarmId={SwarmId}", JsonOptions);
        var record = Assert.Single(listed!, item => item.Name == "switched-app");
        Assert.Equal("removing", record.RolloutStatus);
    }

    [Fact]
    public async Task CancelledInitialSecretCreation_AwaitsDispatchedCreateAndLeavesNoOrphan()
    {
        await using var engine = await SettingsMockDockerEngine.StartAsync();
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var client = factory.NewClient();

        await DockerApiTests.SignInAsync(client);
        await ImportSwarmAsync(client);

        var createEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCreate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.SecretCreateHook = async () =>
        {
            createEntered.TrySetResult();
            await releaseCreate.Task;
        };

        using var callerCts = new CancellationTokenSource();
        var requestTask = client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "cancelled-app",
            kind = "worker",
            image = $"{ImageRepo}@{Digest}",
            secrets = new[] { new { name = "boot_key", value = "val-1" } }
        }, callerCts.Token);

        await createEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Cancel the HTTP caller while Docker secret creation is still in flight, then allow the remote
        // Docker secret creation to finish so the server awaits the dispatched call and cleans up.
        callerCts.Cancel();
        await Task.Delay(50);
        releaseCreate.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => requestTask);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        ServiceListItemResponse[]? listed = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            listed = await client.GetFromJsonAsync<ServiceListItemResponse[]>($"/api/docker/services?swarmId={SwarmId}", JsonOptions);
            if (engine.Secrets.IsEmpty && !listed!.Any(item => item.Name == "cancelled-app"))
                break;
            await Task.Delay(25);
        }

        Assert.Empty(engine.Secrets);
        Assert.DoesNotContain(listed!, item => item.Name == "cancelled-app");
    }

    [Fact]
    public async Task ExternalSecretSharingName_IsReadOnlyAndNeverMutatedByRotateOrRemove()
    {
        await using var engine = await SettingsMockDockerEngine.StartAsync();
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var client = factory.NewClient();

        await DockerApiTests.SignInAsync(client);
        await ImportSwarmAsync(client);

        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "ambiguous-app",
            kind = "web",
            image = $"{ImageRepo}@{Digest}",
            secrets = new[] { new { name = "db_password", target = "db.key", value = "owned-v1" } }
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        // Prepend an externally owned secret whose target/name is also "db_password" ahead of the owned secret.
        engine.PrependExternalSecretToCurrentService("ext-db-1", "db_password");
        engine.AttachExternalSecretToCurrentService("ext-only-1", "external_only");
        engine.ConvergeTasksToCurrentSpec();

        var inspected = await client.GetFromJsonAsync<ServiceListItemResponse>($"/api/docker/service/svc-1?swarmId={SwarmId}", JsonOptions);
        Assert.Contains(inspected!.Settings!.Secrets, s => s.SecretId == "ext-db-1" && !s.Managed);
        Assert.Contains(inspected.Settings.Secrets, s => s.Name == "db_password" && s.Target == "db.key" && s.Managed);

        // Rotating "db_password" must rotate ONLY the owned secret (target db.key) and leave ext-db-1 untouched.
        using var rotate = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets/db_password/rotate?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { value = "owned-v2" });
        Assert.Equal(HttpStatusCode.OK, rotate.StatusCode);
        var rotated = await rotate.Content.ReadFromJsonAsync<ApplicationSecretMutationResponse>(JsonOptions);
        Assert.Equal("/run/secrets/db.key", rotated!.Secret.MountPath);
        Assert.Equal(2, rotated.Secret.Version);

        var afterRotate = await client.GetFromJsonAsync<ServiceListItemResponse>($"/api/docker/service/svc-1?swarmId={SwarmId}", JsonOptions);
        Assert.Contains(afterRotate!.Settings!.Secrets, s => s.SecretId == "ext-db-1" && !s.Managed);

        // Removing "db_password" must detach ONLY the owned secret and keep ext-db-1 mounted.
        using var removeOwned = await client.DeleteAsync(
            $"/api/docker/service/svc-1/secrets/db_password?swarmId={SwarmId}&version={engine.ServiceVersion}");
        Assert.Equal(HttpStatusCode.OK, removeOwned.StatusCode);
        var afterRemove = await client.GetFromJsonAsync<ServiceListItemResponse>($"/api/docker/service/svc-1?swarmId={SwarmId}", JsonOptions);
        Assert.Contains(afterRemove!.Settings!.Secrets, s => s.SecretId == "ext-db-1" && !s.Managed);
        Assert.DoesNotContain(afterRemove.Settings.Secrets, s => s.Managed);

        // Rotating or removing an external-only secret must fail with 403 Forbidden.
        using var rotateExternal = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets/external_only/rotate?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { value = "should-not-overwrite" });
        Assert.Equal(HttpStatusCode.Forbidden, rotateExternal.StatusCode);

        using var removeExternal = await client.DeleteAsync(
            $"/api/docker/service/svc-1/secrets/external_only?swarmId={SwarmId}&version={engine.ServiceVersion}");
        Assert.Equal(HttpStatusCode.Forbidden, removeExternal.StatusCode);

        // External secret targeting an absolute path under /run/secrets/ must collide with a managed secret of the same filename
        // before creating any Swarm secret.
        engine.AttachExternalSecretToCurrentService("ext-abs-collide", "/run/secrets/collide_key");
        var secretCountBeforeCollision = engine.Secrets.Count;
        using var collideAdd = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { name = "new_secret", target = "collide_key", value = "should-not-be-created" });
        Assert.Equal(HttpStatusCode.Conflict, collideAdd.StatusCode);
        Assert.Equal(secretCountBeforeCollision, engine.Secrets.Count);
    }

    [Fact]
    public async Task SettingsUpdates_PreserveSavedRegistryPullCredentials()
    {
        await using var engine = await SettingsMockDockerEngine.StartAsync();
        var validator = new FakeRegistryValidator();
        using var factory = new ApiFactory
        {
            DockerSocketPath = engine.SocketPath,
            CaddyAdminSocketPath = engine.SocketPath,
            RegistryValidator = validator
        };
        using var client = factory.NewClient();

        await DockerApiTests.SignInAsync(client);
        await ImportSwarmAsync(client);

        using var regResp = await client.PostAsJsonAsync("/api/registries", new
        {
            name = "GHCR",
            serverAddress = "ghcr.io",
            username = "bot",
            secret = "ghp_pull_secret_token"
        });
        Assert.Equal(HttpStatusCode.Created, regResp.StatusCode);
        var reg = await regResp.Content.ReadFromJsonAsync<RegistryCredentialResponse>(JsonOptions);

        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "private-app",
            kind = "worker",
            image = $"{ImageRepo}@{Digest}",
            registryCredentialId = reg!.Id
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        Assert.False(string.IsNullOrEmpty(engine.LastCreateAuth));

        using var envUpdate = await client.PutAsJsonAsync(
            $"/api/docker/service/svc-1/env?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { variables = new[] { new { name = "MODE", value = "prod" } } });
        Assert.Equal(HttpStatusCode.OK, envUpdate.StatusCode);
        Assert.Equal(engine.LastCreateAuth, engine.LastUpdateAuth);

        engine.LastUpdateAuth = null;
        using var addSecret = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { name = "app_secret", value = "top-secret-val" });
        Assert.Equal(HttpStatusCode.Created, addSecret.StatusCode);
        Assert.Equal(engine.LastCreateAuth, engine.LastUpdateAuth);

        engine.LastUpdateAuth = null;
        using var rotate = await client.PostAsJsonAsync(
            $"/api/docker/service/svc-1/secrets/app_secret/rotate?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { value = "top-secret-val-2" });
        Assert.Equal(HttpStatusCode.OK, rotate.StatusCode);
        Assert.Equal(engine.LastCreateAuth, engine.LastUpdateAuth);

        engine.LastUpdateAuth = null;
        using var removeSecret = await client.DeleteAsync(
            $"/api/docker/service/svc-1/secrets/app_secret?swarmId={SwarmId}&version={engine.ServiceVersion}");
        Assert.Equal(HttpStatusCode.OK, removeSecret.StatusCode);
        Assert.Equal(engine.LastCreateAuth, engine.LastUpdateAuth);
    }

    private static async Task ImportSwarmAsync(HttpClient client)
    {
        using var import = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);
    }

    private sealed class FakeRegistryValidator : IRegistryValidator
    {
        public Task<RegistryValidationOutcome> ValidateAsync(string serverAddress, string username, string secret, CancellationToken cancellationToken) =>
            Task.FromResult(new RegistryValidationOutcome(true, "Verified."));
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(Messages);
        public void Dispose() { }

        private sealed class CapturingLogger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                messages.Enqueue(formatter(state, exception));
                if (exception is not null)
                    messages.Enqueue(exception.ToString());
            }
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _utcNow = start;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    internal sealed record StoredSecret(
        string Id,
        string Name,
        string Data,
        Dictionary<string, string> Labels,
        DateTimeOffset CreatedAt);

    internal sealed class SettingsMockDockerEngine(WebApplication app, string dir, string socketPath) : IAsyncDisposable
    {
        private JsonElement? _currentSpec;
        private JsonElement? _previousSpec;
        private JsonElement? _runningTaskSpec;
        private bool _ingressCreated;
        private int _secretCounter;
        private ulong _serviceVersion = 1;
        private bool _failedReplacement;
        private string? _updateState;
        private DateTimeOffset? _updateStartedAt;

        public string SocketPath { get; } = socketPath;
        public string CurrentSwarmId { get; set; } = SwarmId;
        public ulong ServiceVersion => _serviceVersion;
        public JsonElement? CurrentServiceSpec => _currentSpec;
        public string? LastCreateAuth { get; private set; }
        public string? LastUpdateAuth { get; set; }
        public ConcurrentDictionary<string, StoredSecret> Secrets { get; } = new(StringComparer.Ordinal);
        public bool KeepOldRunningTaskOnNextUpdate { get; set; }
        public bool ClearUpdateStatusOnNextUpdate { get; set; }
        public bool ForceCompletedStartFirstOnNextUpdate { get; set; }
        public bool CommitAutoRollbackKeepingReplacementTaskOnNextUpdateFailure { get; set; }
        public bool AddFailedReplacementTaskOnNextUpdate { get; set; }
        private bool _keepRunningReplicaCountOnFailure;
        public bool OmitFailedReplacementSecretFileName { get; set; }
        public bool OmitRunningTaskSpec { get; set; }
        public HttpStatusCode FailNextUpdateStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode NextCreateStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode NextSecretListStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode? EchoPayloadInNextSecretCreateError { get; set; }
        public int FailNextSecretDeleteCount { get; set; }
        public int? FailSecretCreateOnCallNumber { get; set; }
        public (TaskCompletionSource Gate, TaskCompletionSource Finished)? LateCommitAfterFailure { get; set; }
        public (TaskCompletionSource Gate, TaskCompletionSource Finished)? DelayedServiceUpdateCommit { get; set; }
        public (int CallNumber, string NextSwarmId)? SwitchSwarmIdAfterSecretCreateCall { get; set; }
        public string? SwitchSwarmIdOnNextServiceCreateFailure { get; set; }
        public Func<Task>? SecretCreateHook { get; set; }
        public Func<Task>? ServiceInspectHook { get; set; }
        private int _secretCreateCalls;

        public void AttachExternalSecretToCurrentService(string id, string name) =>
            AddExternalSecretToCurrentService(id, name, prepend: false);

        public void PrependExternalSecretToCurrentService(string id, string name) =>
            AddExternalSecretToCurrentService(id, name, prepend: true);

        private void AddExternalSecretToCurrentService(string id, string name, bool prepend)
        {
            Secrets[id] = new StoredSecret(id, name, Convert.ToBase64String("ext"u8.ToArray()),
                new Dictionary<string, string> { ["external.owner"] = "ops" }, DateTimeOffset.UtcNow);
            if (_currentSpec is null) return;

            var spec = JsonSerializer.Deserialize<DockerServiceSpec>(_currentSpec.Value.GetRawText())!;
            var existing = spec.TaskTemplate?.ContainerSpec?.Secrets ?? [];
            var added = ApplicationSettings.BuildSecretReference(id, name, name);
            var combined = prepend ? new[] { added }.Concat(existing).ToArray() : [.. existing, added];
            var updated = spec with
            {
                TaskTemplate = (spec.TaskTemplate ?? new()) with
                {
                    ContainerSpec = (spec.TaskTemplate?.ContainerSpec ?? new()) with
                    {
                        Secrets = combined
                    }
                }
            };
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(updated));
            _currentSpec = doc.RootElement.Clone();
        }

        public void ConvergeTasksToCurrentSpec()
        {
            _runningTaskSpec = _currentSpec;
            _failedReplacement = false;
            _updateState = "completed";
        }

        public void SimulateAutomaticRollbackToPreviousSpec()
        {
            _currentSpec = _previousSpec;
            _previousSpec = null;
            _runningTaskSpec = _currentSpec;
            _failedReplacement = false;
            _updateState = "rollback_completed";
            _serviceVersion++;
        }

        public static async Task<SettingsMockDockerEngine> StartAsync()
        {
            var dir = Path.Combine(Path.GetTempPath(), "unhost-settings-test", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var socketPath = Path.Combine(dir, "docker.sock");

            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(k => k.ListenUnixSocket(socketPath));
            builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = null);
            var app = builder.Build();
            var engine = new SettingsMockDockerEngine(app, dir, socketPath);

            app.MapGet("/version", () => Results.Json(new { ApiVersion = "1.47", MinAPIVersion = "1.42" }));
            app.MapGet("/v1.47/info", () => Results.Json(new
            {
                ServerVersion = "28.5.0",
                Swarm = new { LocalNodeState = "active", ControlAvailable = true, NodeID = "node-1" }
            }));
            app.MapGet("/v1.47/swarm", () => Results.Json(new { ID = engine.CurrentSwarmId }));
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
                Id = "net-1", Name = "unhost-ingress", Driver = "overlay", Scope = "swarm",
                Labels = new Dictionary<string, string> { ["unhost.ingress.swarm"] = SwarmId }
            }));
            app.MapGet("/v1.47/volumes/{name}", (string name) =>
            {
                var labels = name == "unhost-caddy-admin"
                    ? new Dictionary<string, string> { ["unhost.ingress.admin"] = "true" }
                    : new Dictionary<string, string> { ["unhost.ingress.swarm"] = SwarmId };
                return Results.Json(new { Name = name, Driver = "local", Labels = labels });
            });
            app.MapGet("/config", (HttpResponse response) =>
            {
                response.Headers.ETag = "\"/config/ test\"";
                return Results.Json(new
                {
                    apps = new { http = new { servers = new { unhost = new { listen = new[] { ":443" }, routes = Array.Empty<object>() } } } }
                });
            });
            app.MapGet("/config/apps/http/servers/unhost", () => Results.Json(new
            {
                listen = new[] { ":443" },
                routes = Array.Empty<object>()
            }));
            app.MapGet("/config/apps/http/servers/unhost/routes", () => Results.Json(Array.Empty<object>()));
            app.MapPost("/config/apps/http/servers/unhost/routes", () => Results.Ok());
            app.MapPut("/id/{id}", () => Results.Ok());
            app.MapDelete("/id/{id}", () => Results.Ok());
            app.MapGet("/v1.47/distribution/{**rest}", () => Results.Json(new
            {
                Descriptor = new { digest = Digest, mediaType = "application/vnd.oci.image.index.v1+json", size = 1024 }
            }));

            // Swarm Secrets API
            app.MapPost("/v1.47/secrets/create", async (HttpRequest request) =>
            {
                if (engine.SecretCreateHook is { } hook)
                    await hook();

                var callNum = Interlocked.Increment(ref engine._secretCreateCalls);
                if (engine.FailSecretCreateOnCallNumber == callNum)
                {
                    engine.FailSecretCreateOnCallNumber = null;
                    return Results.Json(new { message = "simulated secret create failure" }, statusCode: 500);
                }

                using var doc = await JsonDocument.ParseAsync(request.Body);
                var name = doc.RootElement.GetProperty("Name").GetString()!;
                var data = doc.RootElement.GetProperty("Data").GetString()!;
                if (engine.EchoPayloadInNextSecretCreateError is { } echoStatus)
                {
                    engine.EchoPayloadInNextSecretCreateError = null;
                    return Results.Json(new { message = $"upstream echoed payload: {data}" }, statusCode: (int)echoStatus);
                }
                var labels = doc.RootElement.TryGetProperty("Labels", out var l)
                    ? l.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "")
                    : new Dictionary<string, string>();
                if (engine.LateCommitAfterFailure is { } lateCommit)
                {
                    engine.LateCommitAfterFailure = null;
                    _ = Task.Run(async () =>
                    {
                        await lateCommit.Gate.Task;
                        var lateId = $"sec-{Interlocked.Increment(ref engine._secretCounter)}";
                        engine.Secrets[lateId] = new StoredSecret(lateId, name, data, labels, DateTimeOffset.UtcNow);
                        lateCommit.Finished.TrySetResult();
                    });
                    return Results.Json(new { message = "simulated transport timeout before late commit" }, statusCode: 500);
                }
                if (engine.Secrets.Values.Any(s => s.Name == name))
                    return Results.Conflict(new { message = "secret name already exists" });

                var id = $"sec-{Interlocked.Increment(ref engine._secretCounter)}";
                engine.Secrets[id] = new StoredSecret(id, name, data, labels, DateTimeOffset.UtcNow);
                if (engine.SwitchSwarmIdAfterSecretCreateCall is { } sw && sw.CallNumber == callNum)
                {
                    engine.SwitchSwarmIdAfterSecretCreateCall = null;
                    engine.CurrentSwarmId = sw.NextSwarmId;
                }
                return Results.Json(new { ID = id }, statusCode: 201);
            });
            app.MapGet("/v1.47/secrets", (HttpRequest request) =>
            {
                if (engine.NextSecretListStatus != HttpStatusCode.OK)
                {
                    var status = engine.NextSecretListStatus;
                    engine.NextSecretListStatus = HttpStatusCode.OK;
                    return Results.Json(new { message = "simulated secret list failure" }, statusCode: (int)status);
                }

                var filtersRaw = request.Query["filters"].FirstOrDefault();
                var labelFilters = new List<(string Key, string Value)>();
                if (!string.IsNullOrEmpty(filtersRaw))
                {
                    using var doc = JsonDocument.Parse(filtersRaw);
                    if (doc.RootElement.TryGetProperty("label", out var labelsProp))
                    {
                        foreach (var entry in labelsProp.EnumerateArray())
                        {
                            var text = entry.GetString() ?? "";
                            var eq = text.IndexOf('=');
                            if (eq > 0)
                                labelFilters.Add((text[..eq], text[(eq + 1)..]));
                        }
                    }
                }

                var items = engine.Secrets.Values
                    .Where(secret => labelFilters.All(f => secret.Labels.GetValueOrDefault(f.Key) == f.Value))
                    .Select(secret => new
                    {
                        ID = secret.Id,
                        Version = new { Index = 1UL },
                        CreatedAt = secret.CreatedAt,
                        UpdatedAt = secret.CreatedAt,
                        Spec = new { Name = secret.Name, Labels = secret.Labels }
                    })
                    .ToArray();
                return Results.Json(items);
            });
            app.MapDelete("/v1.47/secrets/{id}", (string id) =>
            {
                if (engine.FailNextSecretDeleteCount > 0)
                {
                    engine.FailNextSecretDeleteCount--;
                    return Results.Json(new { message = "transient secret delete error" }, statusCode: 500);
                }

                if (!engine.Secrets.ContainsKey(id))
                    return Results.NotFound(new { message = "secret not found" });

                if (engine.IsSecretReferenced(id))
                    return Results.Json(new { message = "secret is in use" }, statusCode: 400);

                engine.Secrets.TryRemove(id, out _);
                return Results.NoContent();
            });

            // Swarm Services & Tasks API
            app.MapPost("/v1.47/services/create", async (HttpRequest request) =>
            {
                using var doc = await JsonDocument.ParseAsync(request.Body);
                var name = doc.RootElement.GetProperty("Name").GetString();
                if (name == "unhost-caddy")
                {
                    engine._ingressCreated = true;
                    return Results.Json(new { ID = "ingress-svc" }, statusCode: 201);
                }

                if (engine.NextCreateStatus != HttpStatusCode.OK)
                {
                    var status = engine.NextCreateStatus;
                    engine.NextCreateStatus = HttpStatusCode.OK;
                    if (engine.SwitchSwarmIdOnNextServiceCreateFailure is { } nextSwarm)
                    {
                        engine.SwitchSwarmIdOnNextServiceCreateFailure = null;
                        engine.CurrentSwarmId = nextSwarm;
                    }
                    return Results.Json(new { message = "simulated create failure" }, statusCode: (int)status);
                }

                engine.LastCreateAuth = request.Headers["X-Registry-Auth"].FirstOrDefault();
                engine._currentSpec = doc.RootElement.Clone();
                engine._previousSpec = null;
                engine._runningTaskSpec = engine._currentSpec;
                engine._serviceVersion = 1;
                return Results.Json(new { ID = "svc-1" }, statusCode: 201);
            });
            app.MapPost("/v1.47/services/{id}/update", async (string id, HttpRequest request) =>
            {
                if (request.Query["version"] != engine._serviceVersion.ToString())
                    return Results.Conflict(new { message = "update out of sequence" });

                if (engine.FailNextUpdateStatus != HttpStatusCode.OK)
                {
                    var code = engine.FailNextUpdateStatus;
                    engine.FailNextUpdateStatus = HttpStatusCode.OK;
                    return Results.Json(new { message = "simulated docker update failure" }, statusCode: (int)code);
                }

                engine.LastUpdateAuth = request.Headers["X-Registry-Auth"].FirstOrDefault();
                using var doc = await JsonDocument.ParseAsync(request.Body);
                var nextSpec = doc.RootElement.Clone();
                if (engine.CommitAutoRollbackKeepingReplacementTaskOnNextUpdateFailure)
                {
                    engine.CommitAutoRollbackKeepingReplacementTaskOnNextUpdateFailure = false;
                    // Model SwarmKit committing nextSpec (v2), starting a running task on nextSpec,
                    // then automatically rolling back service Spec to the prior spec (v1) and clearing PreviousSpec
                    // while the replacement task still mounts nextSpec, and returning an ambiguous 500.
                    engine._previousSpec = null;
                    engine._runningTaskSpec = nextSpec;
                    engine._serviceVersion += 2;
                    engine._updateStartedAt = DateTimeOffset.UtcNow;
                    engine._updateState = "rollback_completed";
                    return Results.Json(new { message = "simulated ambiguous error after commit and auto-rollback" }, statusCode: 500);
                }
                if (engine.DelayedServiceUpdateCommit is { } delayedCommit)
                {
                    engine.DelayedServiceUpdateCommit = null;
                    _ = Task.Run(async () =>
                    {
                        await delayedCommit.Gate.Task;
                        engine._previousSpec = engine._currentSpec;
                        engine._currentSpec = nextSpec;
                        engine._runningTaskSpec = nextSpec;
                        engine._serviceVersion++;
                        engine._updateStartedAt = DateTimeOffset.UtcNow;
                        engine._updateState = "completed";
                        delayedCommit.Finished.TrySetResult();
                    });
                    return Results.Json(new { message = "simulated transport error before late service update commit" }, statusCode: 500);
                }
                engine._previousSpec = engine._currentSpec;
                engine._currentSpec = nextSpec;
                engine._serviceVersion++;
                engine._updateStartedAt = DateTimeOffset.UtcNow;

                if (engine.KeepOldRunningTaskOnNextUpdate)
                {
                    engine.KeepOldRunningTaskOnNextUpdate = false;
                    engine._keepRunningReplicaCountOnFailure = engine.ForceCompletedStartFirstOnNextUpdate;
                    engine._updateState = engine.ForceCompletedStartFirstOnNextUpdate
                        ? "completed"
                        : engine.ClearUpdateStatusOnNextUpdate
                            ? null
                            : (engine.AddFailedReplacementTaskOnNextUpdate ? "paused" : "updating");
                    engine.ForceCompletedStartFirstOnNextUpdate = false;
                    engine.ClearUpdateStatusOnNextUpdate = false;
                    engine._failedReplacement = engine.AddFailedReplacementTaskOnNextUpdate;
                    engine.AddFailedReplacementTaskOnNextUpdate = false;
                }
                else
                {
                    engine._runningTaskSpec = nextSpec;
                    engine._failedReplacement = false;
                    engine._keepRunningReplicaCountOnFailure = false;
                    engine._updateState = "completed";
                }

                return Results.Json(new { Warnings = (string[]?)null });
            });
            app.MapDelete("/v1.47/services/{id}", (string id) =>
            {
                if (id != "svc-1" || !engine._currentSpec.HasValue)
                    return Results.NotFound();
                engine._currentSpec = null;
                engine._previousSpec = null;
                engine._runningTaskSpec = null;
                return Results.NoContent();
            });
            app.MapGet("/v1.47/services", (HttpRequest request) =>
            {
                var filters = request.Query["filters"].FirstOrDefault();
                var list = new List<object> { engine.ExternalServiceObject() };
                if (engine._ingressCreated) list.Add(engine.IngressServiceObject());
                if (engine._currentSpec.HasValue) list.Add(engine.AppServiceObject());

                if (!string.IsNullOrEmpty(filters))
                {
                    if (filters.Contains("unhost-caddy", StringComparison.Ordinal))
                        return Results.Json(engine._ingressCreated ? new[] { engine.IngressServiceObject() } : Array.Empty<object>());
                    if (engine._currentSpec is { } spec && filters.Contains(spec.GetProperty("Name").GetString()!, StringComparison.Ordinal))
                        return Results.Json(new[] { engine.AppServiceObject() });
                    return Results.Json(Array.Empty<object>());
                }

                return Results.Json(list);
            });
            app.MapGet("/v1.47/services/{id}", async (string id) =>
            {
                if (id is "unhost-caddy" or "ingress-svc" && engine._ingressCreated)
                    return Results.Json(engine.IngressServiceObject());
                if (id == "external-svc")
                    return Results.Json(engine.ExternalServiceObject());
                if (id == "svc-1" && engine._currentSpec.HasValue)
                {
                    if (engine.ServiceInspectHook is { } hook)
                        await hook();
                    return Results.Json(engine.AppServiceObject());
                }
                return Results.NotFound(new { message = "no such service" });
            });
            app.MapGet("/v1.47/tasks", (HttpRequest request) =>
            {
                var filters = request.Query["filters"].FirstOrDefault() ?? "";
                if (filters.Contains("ingress-svc", StringComparison.Ordinal))
                {
                    return Results.Json(new[]
                    {
                        new { ID = "task-ingress", ServiceID = "ingress-svc", Slot = 1UL, DesiredState = "running", Status = new { State = "running", Message = "", Err = "" } }
                    });
                }
                if (filters.Contains("external-svc", StringComparison.Ordinal))
                    return Results.Json(Array.Empty<object>());

                var tasks = new List<object>();
                if (engine._runningTaskSpec is { } runningSpec)
                {
                    tasks.Add(new
                    {
                        ID = "task-running",
                        ServiceID = "svc-1",
                        Slot = 1UL,
                        DesiredState = "running",
                        CreatedAt = (engine._updateStartedAt ?? DateTimeOffset.UtcNow).AddSeconds(-30),
                        UpdatedAt = (engine._updateStartedAt ?? DateTimeOffset.UtcNow).AddSeconds(-20),
                        Spec = engine.OmitRunningTaskSpec ? (object?)null : runningSpec.GetProperty("TaskTemplate"),
                        Status = new { State = "running", Message = "started", Err = "" }
                    });
                }
                if (engine._failedReplacement && engine._currentSpec is { } currentSpec)
                {
                    object taskSpec = currentSpec.GetProperty("TaskTemplate");
                    if (engine.OmitFailedReplacementSecretFileName)
                    {
                        var parsed = JsonSerializer.Deserialize<DockerServiceTaskTemplate>(currentSpec.GetProperty("TaskTemplate").GetRawText())!;
                        var strippedSecrets = parsed.ContainerSpec?.Secrets?
                            .Select(r => r with { File = new DockerFileTarget { Name = "", UID = r.File?.UID, GID = r.File?.GID, Mode = r.File?.Mode } })
                            .ToArray();
                        taskSpec = parsed with
                        {
                            ContainerSpec = parsed.ContainerSpec is null ? null : parsed.ContainerSpec with { Secrets = strippedSecrets }
                        };
                    }
                    tasks.Add(new
                    {
                        ID = "task-failed-update",
                        ServiceID = "svc-1",
                        Slot = 1UL,
                        DesiredState = "shutdown",
                        CreatedAt = (engine._updateStartedAt ?? DateTimeOffset.UtcNow).AddSeconds(1),
                        UpdatedAt = (engine._updateStartedAt ?? DateTimeOffset.UtcNow).AddSeconds(2),
                        Spec = taskSpec,
                        Status = new { State = "failed", Message = "task failed", Err = "Config error on boot" }
                    });
                }
                return Results.Json(tasks);
            });

            await app.StartAsync();
            return engine;
        }

        // Match SwarmKit's actual controlapi/secret.go deletion check, which only checks current service specs
        // (not PreviousSpec or active task references).
        private bool IsSecretReferenced(string secretId) =>
            SpecReferencesSecret(_currentSpec, secretId);

        private static bool SpecReferencesSecret(JsonElement? spec, string secretId)
        {
            if (spec is null) return false;
            if (!spec.Value.TryGetProperty("TaskTemplate", out var tt)) return false;
            if (!tt.TryGetProperty("ContainerSpec", out var cs)) return false;
            if (!cs.TryGetProperty("Secrets", out var secrets) || secrets.ValueKind != JsonValueKind.Array) return false;
            foreach (var item in secrets.EnumerateArray())
            {
                if (item.TryGetProperty("SecretID", out var sid) && sid.GetString() == secretId)
                    return true;
            }
            return false;
        }

        private object ExternalServiceObject() => new
        {
            ID = "external-svc",
            Version = new { Index = 1UL },
            Spec = new
            {
                Name = "external",
                TaskTemplate = new
                {
                    ContainerSpec = new
                    {
                        Image = "redis:7",
                        Env = new[] { "EXTERNAL_SECRET=do-not-expose" }
                    }
                }
            },
            ServiceStatus = new { DesiredTasks = 1UL, RunningTasks = 1UL }
        };

        private object IngressServiceObject() => new
        {
            ID = "ingress-svc",
            Version = new { Index = 1UL },
            Spec = new { Name = "unhost-caddy", Labels = new Dictionary<string, string> { ["unhost.ingress.swarm"] = SwarmId } },
            ServiceStatus = new { DesiredTasks = 1UL, RunningTasks = 1UL }
        };

        private object AppServiceObject() => new
        {
            ID = "svc-1",
            Version = new { Index = _serviceVersion },
            Spec = _currentSpec!.Value,
            PreviousSpec = _previousSpec,
            ServiceStatus = new { DesiredTasks = 1UL, RunningTasks = _failedReplacement && !_keepRunningReplicaCountOnFailure ? 0UL : 1UL },
            UpdateStatus = _updateState is null ? null : new { State = _updateState, Message = _updateState, StartedAt = _updateStartedAt }
        };

        public async ValueTask DisposeAsync()
        {
            await app.DisposeAsync();
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }
}
