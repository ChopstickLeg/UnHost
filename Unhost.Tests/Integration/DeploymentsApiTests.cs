using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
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
public sealed class DeploymentsApiTests
{
    private const string SwarmId = "swarm-deployments-test";
    private const string ImageRepo = "ghcr.io/team/app";
    private const string DigestV1 = "sha256:1111111111111111111111111111111111111111111111111111111111111111";
    private const string DigestV2 = "sha256:2222222222222222222222222222222222222222222222222222222222222222";
    private const string DigestV3 = "sha256:3333333333333333333333333333333333333333333333333333333333333333";
    private const string DigestV4 = "sha256:4444444444444444444444444444444444444444444444444444444444444444";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task DeploymentHistory_PersistsAcrossRestarts_RecordsDigestGitCommitConfigVersionAndNeverLeaksSecrets()
    {
        const string secretV1 = "super-secret-initial-!@#111";
        const string secretV2 = "super-secret-rotated-$%^222";
        const string gitCommitSha = "0123456789abcdef0123456789abcdef01234567";

        await using var engine = await DeploymentMockDockerEngine.StartAsync();
        var dataDir = Path.Combine(Path.GetTempPath(), "unhost-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        File.WriteAllText(Path.Combine(dataDir, "bootstrap.txt"), ApiFactory.BootstrapSecret + "\n");

        try
        {
            string serviceId;
            using (var factory1 = new ApiFactory(dataDir)
            {
                DockerSocketPath = engine.SocketPath,
                CaddyAdminSocketPath = engine.SocketPath,
                DeploymentPollIntervalMs = 50,
                DeploymentMinFailureAgeMs = 0
            })
            {
                using var client = factory1.NewClient();
                await DockerApiTests.SignInAsync(client);
                using var import = await client.PostAsync("/api/docker/import", null);
                Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);

                // 1. Deploy v1 with initial env var + write-only secret.
                using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
                {
                    name = "orders",
                    kind = "web",
                    image = $"{ImageRepo}@{DigestV1}",
                    mode = new { replicated = new { replicas = 1 } },
                    environmentVariables = new[] { new { name = "LOG_LEVEL", value = "info" } },
                    secrets = new[] { new { name = "db_password", value = secretV1 } }
                });
                Assert.Equal(HttpStatusCode.OK, create.StatusCode);
                serviceId = (await create.Content.ReadFromJsonAsync<CreateServiceResponse>(JsonOptions))!.Id;

                var v1 = await WaitForDeploymentStatusAsync(client, serviceId, 1, "succeeded");
                Assert.Equal("deploy", v1.Trigger);
                Assert.Equal(DigestV1, v1.ImageDigest);
                Assert.Null(v1.GitCommit);
                Assert.True(v1.IsLastWorking);
                Assert.Equal("info", Assert.Single(v1.EnvironmentVariables).Value);
                Assert.Equal("db_password", Assert.Single(v1.Secrets).Name);

                // 2. Simulate a Git-sourced update (v2) with a resolved 40-char commit SHA.
                using (var scope = factory1.Services.CreateScope())
                {
                    var apps = scope.ServiceProvider.GetRequiredService<SwarmApplications>();
                    await apps.UpdateAsync(
                        SwarmId,
                        serviceId,
                        engine.ServiceVersion,
                        new DockerServiceSpec
                        {
                            TaskTemplate = new DockerServiceTaskTemplate
                            {
                                ContainerSpec = new DockerServiceContainerSpec { Image = $"{ImageRepo}@{DigestV2}" }
                            }
                        },
                        registryAuthFrom: null,
                        rollback: null,
                        registryAuth: null,
                        CancellationToken.None,
                        deploymentSource: new DeploymentSourceMetadata("git_deploy", gitCommitSha, "main", "build-abc"));
                }

                var v2 = await WaitForDeploymentStatusAsync(client, serviceId, 2, "succeeded");
                Assert.Equal("git_deploy", v2.Trigger);
                Assert.Equal(DigestV2, v2.ImageDigest);
                Assert.Equal(gitCommitSha, v2.GitCommit);
                Assert.Equal("main", v2.GitRef);
                Assert.Equal("build-abc", v2.GitBuildId);

                // 3. Env update (v3) preserves Git commit because image digest is unchanged.
                using var envUpdate = await client.PutAsJsonAsync(
                    $"/api/docker/service/{serviceId}/env?swarmId={SwarmId}&version={engine.ServiceVersion}",
                    new { variables = new[] { new { name = "LOG_LEVEL", value = "debug" } } });
                Assert.Equal(HttpStatusCode.OK, envUpdate.StatusCode);

                var v3 = await WaitForDeploymentStatusAsync(client, serviceId, 3, "succeeded");
                Assert.Equal("env_update", v3.Trigger);
                Assert.Equal(DigestV2, v3.ImageDigest);
                Assert.Equal(gitCommitSha, v3.GitCommit);
                Assert.Equal("debug", Assert.Single(v3.EnvironmentVariables).Value);

                // 4. Secret rotation (v4) records new secret version metadata without storing secret values.
                using var rotate = await client.PostAsJsonAsync(
                    $"/api/docker/service/{serviceId}/secrets/db_password/rotate?swarmId={SwarmId}&version={engine.ServiceVersion}",
                    new { value = secretV2 });
                Assert.Equal(HttpStatusCode.OK, rotate.StatusCode);

                var v4 = await WaitForDeploymentStatusAsync(client, serviceId, 4, "succeeded");
                Assert.Equal("secret_rotate", v4.Trigger);
                Assert.Equal(2, Assert.Single(v4.Secrets).Version);
                Assert.Equal(gitCommitSha, v4.GitCommit);
            }

            // Verify zero plaintext secret values exist in SQLite ApplicationDeployments table.
            await using (var conn = new SqliteConnection($"Data Source={Path.Combine(dataDir, "unhost.db")}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT SpecSnapshotJson, COALESCE(FailureReason,''), COALESCE(RecoveryMessage,''), COALESCE(Notes,'') FROM ApplicationDeployments";
                await using var reader = await cmd.ExecuteReaderAsync();
                var rowCount = 0;
                while (await reader.ReadAsync())
                {
                    rowCount++;
                    for (var col = 0; col < 4; col++)
                    {
                        var text = reader.GetString(col);
                        Assert.DoesNotContain(secretV1, text, StringComparison.Ordinal);
                        Assert.DoesNotContain(secretV2, text, StringComparison.Ordinal);
                    }
                }
                Assert.Equal(4, rowCount);
            }

            // 5. Restart the API server on the same DataDirectory and verify full history survives!
            using (var factory2 = new ApiFactory(dataDir)
            {
                DockerSocketPath = engine.SocketPath,
                CaddyAdminSocketPath = engine.SocketPath,
                DeploymentPollIntervalMs = 50,
                DeploymentMinFailureAgeMs = 0
            })
            {
                using var client2 = factory2.NewClient();
                using var login2 = await client2.PostAsJsonAsync("/api/auth/login",
                    new { email = "operator@example.com", password = "Test-Password123!", isPersistent = false });
                Assert.Equal(HttpStatusCode.OK, login2.StatusCode);

                using var historyRes = await client2.GetAsync($"/api/docker/service/{serviceId}/deployments?swarmId={SwarmId}");
                Assert.Equal(HttpStatusCode.OK, historyRes.StatusCode);
                Assert.Equal("no-store", historyRes.Headers.CacheControl?.ToString());
                var rawHistory = await historyRes.Content.ReadAsStringAsync();
                Assert.DoesNotContain(secretV1, rawHistory, StringComparison.Ordinal);
                Assert.DoesNotContain(secretV2, rawHistory, StringComparison.Ordinal);

                var history = JsonSerializer.Deserialize<ApplicationDeploymentHistoryResponse>(rawHistory, JsonOptions)!;
                Assert.Equal(4, history.Deployments.Length);
                Assert.Equal(4, history.LatestDeployment!.ConfigVersion);
                Assert.Equal(4, history.LastWorkingDeployment!.ConfigVersion);
                Assert.Equal(gitCommitSha, history.LastWorkingDeployment.GitCommit);
                Assert.Equal(DigestV2, history.LastWorkingDeployment.ImageDigest);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dataDir))
                Directory.Delete(dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task FailedUpdate_AutomaticallyRecoversPreviousWorkingConfig_PreservesVolumes_AndReportsFailedRecovery()
    {
        await using var engine = await DeploymentMockDockerEngine.StartAsync();
        using var factory = new ApiFactory
        {
            DockerSocketPath = engine.SocketPath,
            CaddyAdminSocketPath = engine.SocketPath,
            RegistryValidator = new AlwaysValidRegistryValidator(),
            DeploymentPollIntervalMs = 50,
            DeploymentMinFailureAgeMs = 0
        };
        using var client = factory.NewClient();
        await DockerApiTests.SignInAsync(client);
        using var import = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);

        // Deploy v1 and attach a persistent volume mount on the live Swarm service.
        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "catalog",
            kind = "web",
            image = $"{ImageRepo}@{DigestV1}",
            mode = new { replicated = new { replicas = 1 } },
            environmentVariables = new[] { new { name = "APP_MODE", value = "v1" } }
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var serviceId = (await create.Content.ReadFromJsonAsync<CreateServiceResponse>(JsonOptions))!.Id;
        engine.AttachVolumeMount("catalog-data", "/var/lib/catalog");

        await WaitForDeploymentStatusAsync(client, serviceId, 1, "succeeded");

        // Update to working v2.
        using var updateV2 = await client.PostAsJsonAsync(
            $"/api/docker/service/{serviceId}/update?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new
            {
                taskTemplate = new
                {
                    containerSpec = new
                    {
                        image = $"{ImageRepo}@{DigestV2}",
                        env = new[] { "APP_MODE=v2" }
                    }
                }
            });
        Assert.Equal(HttpStatusCode.OK, updateV2.StatusCode);
        var v2 = await WaitForDeploymentStatusAsync(client, serviceId, 2, "succeeded");
        Assert.True(v2.IsLastWorking);

        // Update to broken v3 -> mock engine pauses rollout with a failing readiness/boot task.
        engine.FailNextUpdateRollout("Container exited with code 1 during startup");
        using var updateV3 = await client.PostAsJsonAsync(
            $"/api/docker/service/{serviceId}/update?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new
            {
                taskTemplate = new
                {
                    containerSpec = new
                    {
                        image = $"{ImageRepo}@{DigestV3}",
                        env = new[] { "APP_MODE=broken" }
                    }
                }
            });
        Assert.Equal(HttpStatusCode.OK, updateV3.StatusCode);

        // Monitor automatically detects the failed rollout and restores v2!
        var v3 = await WaitForDeploymentAsync(
            client, serviceId, 3,
            d => d.Status == "failed" && d.RecoveryStatus == "succeeded");
        Assert.Contains("Container exited with code 1", v3.FailureReason);
        Assert.Equal(2, v3.RecoveryTargetConfigVersion);
        Assert.Contains("v2", v3.RecoveryMessage);
        Assert.NotNull(v3.RecoveredAt);

        // Live service is restored to v2 AND volume mount is untouched!
        Assert.Equal($"{ImageRepo}@{DigestV2}", engine.CurrentImage);
        Assert.Equal(["APP_MODE=v2"], engine.CurrentEnv);
        Assert.Contains(engine.CurrentMounts, m => m.Source == "catalog-data" && m.Target == "/var/lib/catalog");

        // Inspect clearly distinguishes latest failed+recovered attempt (v3) from last working version (v2).
        using var inspectRes = await client.GetAsync($"/api/docker/service/{serviceId}?swarmId={SwarmId}");
        var inspected = (await inspectRes.Content.ReadFromJsonAsync<ServiceListItemResponse>(JsonOptions))!;
        Assert.Equal(3, inspected.LatestDeployment!.ConfigVersion);
        Assert.Equal("failed", inspected.LatestDeployment.Status);
        Assert.Equal("succeeded", inspected.LatestDeployment.RecoveryStatus);
        Assert.Equal(2, inspected.LastWorkingDeployment!.ConfigVersion);
        Assert.True(inspected.LastWorkingDeployment.IsLastWorking);

        // Now test FAILED automatic recovery (v4 fails rollout AND recovery update itself is definitively rejected by Docker with 400).
        engine.FailNextUpdateRollout("Healthcheck failed (unhealthy) with Authorization: Bearer injected-secret-token-xyz");
        engine.RejectRecoveryUpdateWithStatus = HttpStatusCode.BadRequest;
        using var updateV4 = await client.PostAsJsonAsync(
            $"/api/docker/service/{serviceId}/update?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new
            {
                taskTemplate = new
                {
                    containerSpec = new
                    {
                        image = $"{ImageRepo}@{DigestV4}",
                        env = new[] { "APP_MODE=broken-again" }
                    }
                }
            });
        Assert.Equal(HttpStatusCode.OK, updateV4.StatusCode);

        var v4 = await WaitForDeploymentAsync(
            client, serviceId, 4,
            d => d.Status == "failed" && d.RecoveryStatus == "failed");
        Assert.Contains("Healthcheck failed", v4.FailureReason);
        Assert.DoesNotContain("injected-secret-token-xyz", v4.FailureReason ?? "", StringComparison.Ordinal);
        Assert.Equal(2, v4.RecoveryTargetConfigVersion);
        Assert.Contains("Could not restore working version v2", v4.RecoveryMessage);
        Assert.NotNull(v4.RecoveredAt);
    }

    [Fact]
    public async Task InitialDeployFailure_WithNoPreviousWorkingVersion_MarksRecoverySkipped()
    {
        await using var engine = await DeploymentMockDockerEngine.StartAsync();
        engine.FailInitialCreateTasks("Image entrypoint crashed");
        using var factory = new ApiFactory
        {
            DockerSocketPath = engine.SocketPath,
            CaddyAdminSocketPath = engine.SocketPath,
            RegistryValidator = new AlwaysValidRegistryValidator(),
            DeploymentPollIntervalMs = 50,
            DeploymentMinFailureAgeMs = 0
        };
        using var client = factory.NewClient();
        await DockerApiTests.SignInAsync(client);
        using var import = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);

        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "broken-first",
            kind = "worker",
            image = $"{ImageRepo}@{DigestV1}",
            mode = new { replicated = new { replicas = 1 } }
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var serviceId = (await create.Content.ReadFromJsonAsync<CreateServiceResponse>(JsonOptions))!.Id;

        var v1 = await WaitForDeploymentAsync(
            client, serviceId, 1,
            d => d.Status == "failed" && d.RecoveryStatus == "skipped");
        Assert.Contains("Image entrypoint crashed", v1.FailureReason);
        Assert.Contains("No previous working version", v1.RecoveryMessage);

        using var historyRes = await client.GetAsync($"/api/docker/service/{serviceId}/deployments?swarmId={SwarmId}");
        var history = (await historyRes.Content.ReadFromJsonAsync<ApplicationDeploymentHistoryResponse>(JsonOptions))!;
        Assert.Null(history.LastWorkingDeployment);
    }

    [Fact]
    public async Task RedeployEarlierSuccessfulVersion_RestoresImageAndSettings_PreservesVolumes_AndRejectsFailedOrStale()
    {
        await using var engine = await DeploymentMockDockerEngine.StartAsync();
        using var factory = new ApiFactory
        {
            DockerSocketPath = engine.SocketPath,
            CaddyAdminSocketPath = engine.SocketPath,
            RegistryValidator = new AlwaysValidRegistryValidator(),
            DeploymentPollIntervalMs = 50,
            DeploymentMinFailureAgeMs = 0
        };
        using var client = factory.NewClient();
        await DockerApiTests.SignInAsync(client);
        using var import = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);

        // Deploy v1 with env + secret, then attach persistent volume mount on the live service.
        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "ledger",
            kind = "web",
            image = $"{ImageRepo}@{DigestV1}",
            mode = new { replicated = new { replicas = 1 } },
            environmentVariables = new[] { new { name = "RELEASE", value = "one" } },
            secrets = new[] { new { name = "api_token", value = "secret-token-v1" } }
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var serviceId = (await create.Content.ReadFromJsonAsync<CreateServiceResponse>(JsonOptions))!.Id;
        engine.AttachVolumeMount("ledger-vol", "/var/lib/ledger");
        var v1 = await WaitForDeploymentStatusAsync(client, serviceId, 1, "succeeded");

        // Update to working v2 (different image + env).
        using var updateV2 = await client.PostAsJsonAsync(
            $"/api/docker/service/{serviceId}/update?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new
            {
                taskTemplate = new
                {
                    containerSpec = new
                    {
                        image = $"{ImageRepo}@{DigestV2}",
                        env = new[] { "RELEASE=two" }
                    }
                }
            });
        Assert.Equal(HttpStatusCode.OK, updateV2.StatusCode);
        await WaitForDeploymentStatusAsync(client, serviceId, 2, "succeeded");

        // Update to broken v3 -> auto-recovers to v2.
        engine.FailNextUpdateRollout("OOM killed");
        using var updateV3 = await client.PostAsJsonAsync(
            $"/api/docker/service/{serviceId}/update?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new
            {
                taskTemplate = new
                {
                    containerSpec = new
                    {
                        image = $"{ImageRepo}@{DigestV3}",
                        env = new[] { "RELEASE=three" }
                    }
                }
            });
        Assert.Equal(HttpStatusCode.OK, updateV3.StatusCode);
        var v3 = await WaitForDeploymentAsync(
            client, serviceId, 3,
            d => d.Status == "failed" && d.RecoveryStatus == "succeeded");

        // Reject redeploying failed deployment v3 (409).
        using var badRedeploy = await client.PostAsJsonAsync(
            $"/api/docker/service/{serviceId}/deployments/{v3.Id}/redeploy?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { keepCurrentSecrets = false });
        Assert.Equal(HttpStatusCode.Conflict, badRedeploy.StatusCode);

        // Reject stale service version (409).
        using var staleRedeploy = await client.PostAsJsonAsync(
            $"/api/docker/service/{serviceId}/deployments/{v1.Id}/redeploy?swarmId={SwarmId}&version=999",
            new { keepCurrentSecrets = false });
        Assert.Equal(HttpStatusCode.Conflict, staleRedeploy.StatusCode);

        // Redeploy earlier successful version v1 (older than last working v2!).
        using var redeployV1 = await client.PostAsJsonAsync(
            $"/api/docker/service/{serviceId}/deployments/{v1.Id}/redeploy?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { keepCurrentSecrets = false });
        Assert.Equal(HttpStatusCode.OK, redeployV1.StatusCode);
        var redeployed = (await redeployV1.Content.ReadFromJsonAsync<RedeployDeploymentResponse>(JsonOptions))!;
        Assert.Equal(4, redeployed.Deployment.ConfigVersion);
        Assert.Equal("redeploy", redeployed.Deployment.Trigger);
        Assert.Equal(v1.Id, redeployed.Deployment.SourceDeploymentId);
        Assert.Equal(1, redeployed.Deployment.SourceConfigVersion);

        var v4 = await WaitForDeploymentStatusAsync(client, serviceId, 4, "succeeded");
        Assert.True(v4.IsLastWorking);
        Assert.Equal(DigestV1, v4.ImageDigest);
        Assert.Equal("one", Assert.Single(v4.EnvironmentVariables).Value);

        // Live Docker service matches v1 image, env, and secret AND retains the volume mount completely intact!
        Assert.Equal($"{ImageRepo}@{DigestV1}", engine.CurrentImage);
        Assert.Equal(["RELEASE=one"], engine.CurrentEnv);
        Assert.Contains(engine.CurrentMounts, m => m.Source == "ledger-vol" && m.Target == "/var/lib/ledger");

        // Remove the secret completely so v1's secret no longer exists in Swarm, then test keepCurrentSecrets=true fallback.
        using var removeSec = await client.DeleteAsync(
            $"/api/docker/service/{serviceId}/secrets/api_token?swarmId={SwarmId}&version={engine.ServiceVersion}");
        Assert.Equal(HttpStatusCode.OK, removeSec.StatusCode);
        await WaitForDeploymentStatusAsync(client, serviceId, 5, "succeeded");
        engine.Secrets.Clear();

        using var redeployWithoutKeep = await client.PostAsJsonAsync(
            $"/api/docker/service/{serviceId}/deployments/{v1.Id}/redeploy?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { keepCurrentSecrets = false });
        Assert.Equal(HttpStatusCode.Conflict, redeployWithoutKeep.StatusCode);

        using var redeployWithKeep = await client.PostAsJsonAsync(
            $"/api/docker/service/{serviceId}/deployments/{v1.Id}/redeploy?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { keepCurrentSecrets = true });
        Assert.Equal(HttpStatusCode.OK, redeployWithKeep.StatusCode);
        var kept = (await redeployWithKeep.Content.ReadFromJsonAsync<RedeployDeploymentResponse>(JsonOptions))!;
        Assert.Equal(6, kept.Deployment.ConfigVersion);
        await WaitForDeploymentStatusAsync(client, serviceId, 6, "succeeded");
    }

    [Fact]
    public async Task ResourceLimitRecovery_TransientSlotFailure_NativeRollbackFallback_AndTimeoutRecovery()
    {
        await using var engine = await DeploymentMockDockerEngine.StartAsync();
        using var factory = new ApiFactory
        {
            DockerSocketPath = engine.SocketPath,
            CaddyAdminSocketPath = engine.SocketPath,
            DeploymentPollIntervalMs = 50,
            DeploymentMinFailureAgeMs = 0,
            DeploymentRolloutTimeoutSeconds = 1,
            DeploymentRecoveryTimeoutSeconds = 2
        };
        using var client = factory.NewClient();
        await DockerApiTests.SignInAsync(client);
        using var import = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);

        // 1. Deploy v1 with 256 MiB memory limit and a historical failed task in slot 1 followed by a healthy running task.
        engine.IncludeTransientFailedTaskOnCreate = true;
        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "worker-mem",
            kind = "worker",
            image = $"{ImageRepo}@{DigestV1}",
            mode = new { replicated = new { replicas = 1 } },
            taskTemplate = new
            {
                resources = new { limits = new { memoryBytes = 256L * 1024 * 1024 } }
            }
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var serviceId = (await create.Content.ReadFromJsonAsync<CreateServiceResponse>(JsonOptions))!.Id;

        // Transient earlier failure in slot 1 MUST NOT prevent v1 from succeeding once slot 1 converges to running!
        var v1 = await WaitForDeploymentStatusAsync(client, serviceId, 1, "succeeded");
        Assert.True(v1.IsLastWorking);

        // 2. Update v2 sets a broken 8 MiB memory limit and pauses -> automatic recovery restores 256 MiB limit!
        engine.FailNextUpdateRollout("OOM killed (137)");
        using var badMemUpdate = await client.PostAsJsonAsync(
            $"/api/docker/service/{serviceId}/update?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new
            {
                taskTemplate = new
                {
                    resources = new { limits = new { memoryBytes = 8L * 1024 * 1024 } }
                }
            });
        Assert.Equal(HttpStatusCode.OK, badMemUpdate.StatusCode);
        var v2 = await WaitForDeploymentAsync(
            client, serviceId, 2,
            d => d.Status == "failed" && d.RecoveryStatus == "succeeded");
        Assert.Equal(1, v2.RecoveryTargetConfigVersion);
        Assert.Equal(256L * 1024 * 1024, engine.CurrentMemoryLimitBytes);

        // 3. Definitive 4xx rejection by Docker records a failed attempt without modifying the running service.
        engine.RejectNextUpdateWithStatus = HttpStatusCode.BadRequest;
        using var rejectedUpdate = await client.PostAsJsonAsync(
            $"/api/docker/service/{serviceId}/update?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { taskTemplate = new { containerSpec = new { image = $"{ImageRepo}@{DigestV2}" } } });
        Assert.Equal(HttpStatusCode.BadRequest, rejectedUpdate.StatusCode);
        var v3 = await WaitForDeploymentAsync(
            client, serviceId, 3,
            d => d.Status == "failed" && d.RecoveryStatus == "none");
        Assert.Contains("rejected", v3.RecoveryMessage ?? "", StringComparison.OrdinalIgnoreCase);

        // 4. Swarm native rollback_started -> rollback_paused transition triggers UnHost fallback recovery to v1!
        engine.SimulateNativeRollbackStartedThenPausedOnNextUpdate = true;
        using var nativeRollbackUpdate = await client.PostAsJsonAsync(
            $"/api/docker/service/{serviceId}/update?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { taskTemplate = new { containerSpec = new { image = $"{ImageRepo}@{DigestV3}" } } });
        Assert.Equal(HttpStatusCode.OK, nativeRollbackUpdate.StatusCode);
        var v4 = await WaitForDeploymentAsync(
            client, serviceId, 4,
            d => d.Status == "failed" && d.RecoveryStatus == "succeeded");
        Assert.Equal(1, v4.RecoveryTargetConfigVersion);
        Assert.Equal($"{ImageRepo}@{DigestV1}", engine.CurrentImage);

        // 5. Rollout timeout (stays in updating with 0 running tasks past 1s) triggers automatic recovery to v1!
        //    Also test B1: a rejected replacement update (400) while v5 is actively deploying must NOT leave v5 superseded!
        engine.StallNextUpdateRollout = true;
        using var stalledUpdate = await client.PostAsJsonAsync(
            $"/api/docker/service/{serviceId}/update?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { taskTemplate = new { containerSpec = new { image = $"{ImageRepo}@{DigestV4}" } } });
        Assert.Equal(HttpStatusCode.OK, stalledUpdate.StatusCode);

        engine.RejectNextUpdateWithStatus = HttpStatusCode.BadRequest;
        using var rejectedDuringRollout = await client.PostAsJsonAsync(
            $"/api/docker/service/{serviceId}/update?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { taskTemplate = new { containerSpec = new { image = $"{ImageRepo}@{DigestV2}" } } });
        Assert.Equal(HttpStatusCode.BadRequest, rejectedDuringRollout.StatusCode);

        var v5 = await WaitForDeploymentAsync(
            client, serviceId, 5,
            d => d.Status == "failed" && d.RecoveryStatus == "succeeded");
        Assert.Contains("timed out", v5.FailureReason ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, v5.RecoveryTargetConfigVersion);
        Assert.Equal($"{ImageRepo}@{DigestV1}", engine.CurrentImage);

        var v6 = await WaitForDeploymentAsync(
            client, serviceId, 6,
            d => d.Status == "failed" && d.RecoveryStatus == "none");
        Assert.Contains("rejected", v6.RecoveryMessage ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RejectedInitialCreate_PersistsFailedAttemptAcrossRestart_AndNextCreateSucceedsAsV2()
    {
        await using var engine = await DeploymentMockDockerEngine.StartAsync();
        var dataDir = Path.Combine(Path.GetTempPath(), "unhost-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        File.WriteAllText(Path.Combine(dataDir, "bootstrap.txt"), ApiFactory.BootstrapSecret + "\n");

        try
        {
            using (var factory1 = new ApiFactory(dataDir)
            {
                DockerSocketPath = engine.SocketPath,
                CaddyAdminSocketPath = engine.SocketPath,
                DeploymentPollIntervalMs = 50,
                DeploymentMinFailureAgeMs = 0
            })
            {
                using var client = factory1.NewClient();
                await DockerApiTests.SignInAsync(client);
                using var import = await client.PostAsync("/api/docker/import", null);
                Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);

                engine.RejectNextCreateWithStatus = HttpStatusCode.BadRequest;
                using var badCreate = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
                {
                    name = "flaky-init",
                    kind = "web",
                    image = $"{ImageRepo}@{DigestV1}",
                    mode = new { replicated = new { replicas = 1 } }
                });
                Assert.Equal(HttpStatusCode.BadRequest, badCreate.StatusCode);
            }

            // Restart API server on same DataDirectory -> failed v1 must still exist in SQLite,
            // and creating the app cleanly now becomes v2!
            using (var factory2 = new ApiFactory(dataDir)
            {
                DockerSocketPath = engine.SocketPath,
                CaddyAdminSocketPath = engine.SocketPath,
                DeploymentPollIntervalMs = 50,
                DeploymentMinFailureAgeMs = 0
            })
            {
                using var client2 = factory2.NewClient();
                using var login2 = await client2.PostAsJsonAsync("/api/auth/login",
                    new { email = "operator@example.com", password = "Test-Password123!", isPersistent = false });
                Assert.Equal(HttpStatusCode.OK, login2.StatusCode);

                using var okCreate = await client2.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
                {
                    name = "flaky-init",
                    kind = "web",
                    image = $"{ImageRepo}@{DigestV2}",
                    mode = new { replicated = new { replicas = 1 } }
                });
                Assert.Equal(HttpStatusCode.OK, okCreate.StatusCode);
                var serviceId = (await okCreate.Content.ReadFromJsonAsync<CreateServiceResponse>(JsonOptions))!.Id;

                var v2 = await WaitForDeploymentStatusAsync(client2, serviceId, 2, "succeeded");
                Assert.True(v2.IsLastWorking);

                using var historyRes = await client2.GetAsync($"/api/docker/service/{serviceId}/deployments?swarmId={SwarmId}");
                var history = (await historyRes.Content.ReadFromJsonAsync<ApplicationDeploymentHistoryResponse>(JsonOptions))!;
                Assert.Equal(2, history.Deployments.Length);
                var v1 = Assert.Single(history.Deployments, d => d.ConfigVersion == 1);
                Assert.Equal("failed", v1.Status);
                Assert.Equal("none", v1.RecoveryStatus);
                Assert.Equal(DigestV1, v1.ImageDigest);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dataDir))
                Directory.Delete(dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task InterruptedCreateReconciliation_DoesNotCreatePhantomDeployment_AndNativeRollbackUpdatesMetadata()
    {
        await using var engine = await DeploymentMockDockerEngine.StartAsync();
        using var factory = new ApiFactory
        {
            DockerSocketPath = engine.SocketPath,
            CaddyAdminSocketPath = engine.SocketPath,
            RegistryValidator = new AlwaysValidRegistryValidator(),
            DeploymentPollIntervalMs = 50,
            DeploymentMinFailureAgeMs = 0
        };
        using var client = factory.NewClient();
        await DockerApiTests.SignInAsync(client);
        using var import = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);

        // 1. Create private registry credential + app v1 (with Git commit metadata), then simulate interrupted
        //    ServiceId persistence after monitoring already promoted v1 to succeeded; ReconcileAsync must NOT
        //    create a phantom v2!
        using var createReg = await client.PostAsJsonAsync("/api/registries", new
        {
            name = "GHCR",
            serverAddress = "ghcr.io",
            username = "puller",
            secret = "ghp_native_rollback_secret_v1"
        });
        Assert.Equal(HttpStatusCode.Created, createReg.StatusCode);
        var reg = (await createReg.Content.ReadFromJsonAsync<RegistryCredentialResponse>(JsonOptions))!;

        const string commitV1 = "fedcba9876543210fedcba9876543210fedcba98";
        string serviceId;
        using (var scope = factory.Services.CreateScope())
        {
            var apps = scope.ServiceProvider.GetRequiredService<SwarmApplications>();
            var created = await apps.CreateAsync(
                SwarmId,
                new Unhost.Application.Models.DTO.Request.CreateServiceRequest
                {
                    Name = "reconcile-app",
                    Kind = "web",
                    Image = $"{ImageRepo}@{DigestV1}",
                    RegistryCredentialId = reg.Id,
                    Mode = new DockerServiceMode { Replicated = new DockerReplicatedService { Replicas = 1 } }
                },
                registryAuth: null,
                CancellationToken.None,
                deploymentSource: new DeploymentSourceMetadata("git_deploy", commitV1, "main", "build-1"));
            serviceId = created.Id;
        }

        var v1 = await WaitForDeploymentStatusAsync(client, serviceId, 1, "succeeded");
        Assert.Equal(reg.Id, v1.RegistryCredentialId);

        // Clear SwarmApplication.ServiceId to simulate crash before ServiceId was persisted, then run ReconcileAsync.
        using (var scope = factory.Services.CreateScope())
        {
            var appStore = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
            var appRecord = await appStore.FindAsync(SwarmId, "reconcile-app", CancellationToken.None);
            Assert.NotNull(appRecord);
            appRecord!.ServiceId = null;
            await appStore.SaveAsync(CancellationToken.None);

            var apps = scope.ServiceProvider.GetRequiredService<SwarmApplications>();
            var logger = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<DeploymentsApiTests>>();
            await apps.ReconcileAsync(logger, CancellationToken.None);

            var reloaded = await appStore.FindAsync(SwarmId, "reconcile-app", CancellationToken.None);
            Assert.Equal(serviceId, reloaded!.ServiceId);
        }

        using (var histRes = await client.GetAsync($"/api/docker/service/{serviceId}/deployments?swarmId={SwarmId}"))
        {
            var hist = (await histRes.Content.ReadFromJsonAsync<ApplicationDeploymentHistoryResponse>(JsonOptions))!;
            Assert.Single(hist.Deployments);
            Assert.Equal(1, hist.LastWorkingDeployment!.ConfigVersion);
        }

        // 2. Update to public non-Git v2 (clearing registry credential), then perform native rollback
        //    (PreviousSpec omitted so native rollback=previous runs): v3 must refresh ImageDigest, restore
        //    v1's GitCommit AND RegistryCredentialId (both on deployment v3 and on SwarmApplication),
        //    and promote cleanly on rollback_completed!
        using var updateV2 = await client.PostAsJsonAsync(
            $"/api/docker/service/{serviceId}/update?swarmId={SwarmId}&version={engine.ServiceVersion}&registryCredentialId=",
            new
            {
                taskTemplate = new { containerSpec = new { image = $"{ImageRepo}@{DigestV2}" } }
            });
        Assert.Equal(HttpStatusCode.OK, updateV2.StatusCode);
        var v2 = await WaitForDeploymentStatusAsync(client, serviceId, 2, "succeeded");
        Assert.Null(v2.GitCommit);
        Assert.Null(v2.RegistryCredentialId);

        engine.OmitPreviousSpecOnInspect = true;
        engine.RestorePreviousOnNativeRollback = true;
        using var nativeRb = await client.PostAsJsonAsync(
            $"/api/docker/service/{serviceId}/update?swarmId={SwarmId}&version={engine.ServiceVersion}&rollback=previous",
            new { });
        Assert.Equal(HttpStatusCode.OK, nativeRb.StatusCode);

        var v3 = await WaitForDeploymentStatusAsync(client, serviceId, 3, "succeeded");
        Assert.Equal("rollback", v3.Trigger);
        Assert.Equal(DigestV1, v3.ImageDigest);
        Assert.Equal(commitV1, v3.GitCommit);
        Assert.Equal(reg.Id, v3.RegistryCredentialId);

        using (var scope = factory.Services.CreateScope())
        {
            var appStore = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
            var appRecord = await appStore.FindAsync(SwarmId, "reconcile-app", CancellationToken.None);
            Assert.Equal(reg.Id, appRecord!.RegistryCredentialId);
        }
    }

    [Fact]
    public async Task InterruptedCreateReconciliation_HandlesFailedAdoptionAndRecreatedService()
    {
        // Case 1: Initial creation fails and monitor marks v1 failed before SwarmApplication.ServiceId is persisted.
        // ReconcileAsync adopts the existing owned Docker service and reuses failed v1 without creating phantom v2.
        await using (var engine = await DeploymentMockDockerEngine.StartAsync())
        using (var factory = new ApiFactory
        {
            DockerSocketPath = engine.SocketPath,
            CaddyAdminSocketPath = engine.SocketPath,
            DeploymentPollIntervalMs = 50,
            DeploymentMinFailureAgeMs = 0
        })
        using (var client = factory.NewClient())
        {
            await DockerApiTests.SignInAsync(client);
            using var import = await client.PostAsync("/api/docker/import", null);
            Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);

            engine.FailInitialCreateTasks("container exited with code 1");
            using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
            {
                name = "failed-adopt-app",
                kind = "web",
                image = $"{ImageRepo}@{DigestV1}",
                mode = new { replicated = new { replicas = 1 } }
            });
            Assert.Equal(HttpStatusCode.OK, create.StatusCode);
            var created = (await create.Content.ReadFromJsonAsync<CreateServiceResponse>(JsonOptions))!;
            await WaitForDeploymentStatusAsync(client, created.Id, 1, "failed");

            using (var scope = factory.Services.CreateScope())
            {
                var appStore = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
                var appRecord = await appStore.FindAsync(SwarmId, "failed-adopt-app", CancellationToken.None);
                appRecord!.ServiceId = null;
                await appStore.SaveAsync(CancellationToken.None);

                var apps = scope.ServiceProvider.GetRequiredService<SwarmApplications>();
                var logger = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<DeploymentsApiTests>>();
                await apps.ReconcileAsync(logger, CancellationToken.None);

                var reloaded = await appStore.FindAsync(SwarmId, "failed-adopt-app", CancellationToken.None);
                Assert.Equal(created.Id, reloaded!.ServiceId);
            }

            using var histRes = await client.GetAsync($"/api/docker/service/{created.Id}/deployments?swarmId={SwarmId}");
            var hist = (await histRes.Content.ReadFromJsonAsync<ApplicationDeploymentHistoryResponse>(JsonOptions))!;
            var only = Assert.Single(hist.Deployments);
            Assert.Equal(1, only.ConfigVersion);
            Assert.Equal("failed", only.Status);
            Assert.Equal(created.Id, only.ServiceId);
        }

        // Case 2: v1 succeeded, then its Docker service disappeared before SwarmApplication.ServiceId was persisted.
        // ReconcileAsync must create a fresh v2 attempt for the replacement service instead of rewriting v1's ServiceId.
        await using (var engine = await DeploymentMockDockerEngine.StartAsync())
        using (var factory = new ApiFactory
        {
            DockerSocketPath = engine.SocketPath,
            CaddyAdminSocketPath = engine.SocketPath,
            DeploymentPollIntervalMs = 50,
            DeploymentMinFailureAgeMs = 0
        })
        using (var client = factory.NewClient())
        {
            await DockerApiTests.SignInAsync(client);
            using var import = await client.PostAsync("/api/docker/import", null);
            Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);

            using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
            {
                name = "recreate-app",
                kind = "web",
                image = $"{ImageRepo}@{DigestV1}",
                mode = new { replicated = new { replicas = 1 } }
            });
            Assert.Equal(HttpStatusCode.OK, create.StatusCode);
            var created = (await create.Content.ReadFromJsonAsync<CreateServiceResponse>(JsonOptions))!;
            await WaitForDeploymentStatusAsync(client, created.Id, 1, "succeeded");

            // Simulate both interrupted ServiceId persistence and disappearance of svc-1 from Docker.
            engine.RemoveCurrentServiceDirectly();
            string replacementServiceId;
            using (var scope = factory.Services.CreateScope())
            {
                var appStore = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
                var appRecord = await appStore.FindAsync(SwarmId, "recreate-app", CancellationToken.None);
                appRecord!.ServiceId = null;
                await appStore.SaveAsync(CancellationToken.None);

                var apps = scope.ServiceProvider.GetRequiredService<SwarmApplications>();
                var logger = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<DeploymentsApiTests>>();
                await apps.ReconcileAsync(logger, CancellationToken.None);

                var reloaded = await appStore.FindAsync(SwarmId, "recreate-app", CancellationToken.None);
                Assert.NotNull(reloaded!.ServiceId);
                Assert.NotEqual(created.Id, reloaded.ServiceId);
                replacementServiceId = reloaded.ServiceId!;
            }

            var v2 = await WaitForDeploymentStatusAsync(client, replacementServiceId, 2, "succeeded");
            Assert.Equal(replacementServiceId, v2.ServiceId);

            using var histRes = await client.GetAsync($"/api/docker/service/{replacementServiceId}/deployments?swarmId={SwarmId}");
            var hist = (await histRes.Content.ReadFromJsonAsync<ApplicationDeploymentHistoryResponse>(JsonOptions))!;
            Assert.Equal(2, hist.Deployments.Length);
            var v1Record = Assert.Single(hist.Deployments, d => d.ConfigVersion == 1);
            var v2Record = Assert.Single(hist.Deployments, d => d.ConfigVersion == 2);
            Assert.Equal(created.Id, v1Record.ServiceId);
            Assert.Equal("succeeded", v1Record.Status);
            Assert.Equal(replacementServiceId, v2Record.ServiceId);
            Assert.Equal("succeeded", v2Record.Status);
        }
    }

    [Fact]
    public async Task AmbiguousReplacementFailure_ResumesPriorActiveRollout_AndUpdateGuardsVolumeScaleUp()
    {
        await using var engine = await DeploymentMockDockerEngine.StartAsync();
        using var factory = new ApiFactory
        {
            DockerSocketPath = engine.SocketPath,
            CaddyAdminSocketPath = engine.SocketPath,
            DeploymentPollIntervalMs = 50,
            DeploymentMinFailureAgeMs = 100,
            DeploymentRolloutTimeoutSeconds = 1,
            DeploymentRecoveryTimeoutSeconds = 3
        };
        using var client = factory.NewClient();
        await DockerApiTests.SignInAsync(client);
        using var import = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);

        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "guard-resume-app",
            kind = "web",
            image = $"{ImageRepo}@{DigestV1}",
            mode = new { replicated = new { replicas = 1 } }
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var created = (await create.Content.ReadFromJsonAsync<CreateServiceResponse>(JsonOptions))!;
        await WaitForDeploymentStatusAsync(client, created.Id, 1, "succeeded");

        // 1. Attach an existing writable local named volume: scaling to 2 replicas via UpdateAsync must be
        //    rejected with 400 (matching ChangeAsync), while a single-replica image update still succeeds.
        engine.AttachVolumeMount("guard-data", "/data");
        using var scaleUpViaUpdate = await client.PostAsJsonAsync(
            $"/api/docker/service/{created.Id}/update?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { mode = new { replicated = new { replicas = 2 } } });
        Assert.Equal(HttpStatusCode.BadRequest, scaleUpViaUpdate.StatusCode);
        var scaleErr = await scaleUpViaUpdate.Content.ReadAsStringAsync();
        Assert.Contains("Writable local named volumes", scaleErr, StringComparison.OrdinalIgnoreCase);

        // 2. Start a stalled v2 rollout, then submit a v3 replacement that returns an ambiguous 500 without
        //    modifying Docker: once monitor detects v3 never committed, it must mark v3 failed AND resume v2
        //    so v2 times out and automatically recovers back to v1!
        engine.StallNextUpdateRollout = true;
        using var updateV2 = await client.PostAsJsonAsync(
            $"/api/docker/service/{created.Id}/update?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { taskTemplate = new { containerSpec = new { image = $"{ImageRepo}@{DigestV2}" } } });
        Assert.Equal(HttpStatusCode.OK, updateV2.StatusCode);

        engine.RejectNextUpdateWithStatus = HttpStatusCode.InternalServerError;
        using var ambiguousV3 = await client.PostAsJsonAsync(
            $"/api/docker/service/{created.Id}/update?swarmId={SwarmId}&version={engine.ServiceVersion}",
            new { taskTemplate = new { containerSpec = new { image = $"{ImageRepo}@{DigestV3}" } } });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ambiguousV3.StatusCode);

        // v3 must fail as uncommitted, and v2 must be resumed (not stuck in superseded) and recover back to v1.
        var v3 = await WaitForDeploymentAsync(client, created.Id, 3, d => d.Status == "failed" && d.RecoveryStatus == "none");
        Assert.Contains("did not commit", v3.FailureReason!, StringComparison.OrdinalIgnoreCase);

        var v2Recovered = await WaitForDeploymentAsync(
            client, created.Id, 2,
            d => d.Status == "failed" && d.RecoveryStatus == "succeeded" && d.RecoveryTargetConfigVersion == 1);
        Assert.Equal($"{ImageRepo}@{DigestV1}", engine.CurrentImage);
        Assert.Equal("guard-data", Assert.Single(engine.CurrentMounts).Source);
    }

    private static Task<ApplicationDeploymentResponse> WaitForDeploymentStatusAsync(
        HttpClient client, string serviceId, int configVersion, string expectedStatus) =>
        WaitForDeploymentAsync(client, serviceId, configVersion, d => d.Status == expectedStatus);

    private static async Task<ApplicationDeploymentResponse> WaitForDeploymentAsync(
        HttpClient client, string serviceId, int configVersion, Func<ApplicationDeploymentResponse, bool> predicate)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        ApplicationDeploymentResponse? last = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var res = await client.GetAsync($"/api/docker/service/{serviceId}/deployments?swarmId={SwarmId}");
            if (res.StatusCode == HttpStatusCode.OK)
            {
                var history = (await res.Content.ReadFromJsonAsync<ApplicationDeploymentHistoryResponse>(JsonOptions))!;
                last = history.Deployments.FirstOrDefault(d => d.ConfigVersion == configVersion);
                if (last is not null && predicate(last))
                    return last;
            }
            await Task.Delay(50);
        }

        throw new TimeoutException(
            $"Timed out waiting for deployment v{configVersion}. Last observed: status={last?.Status}, recovery={last?.RecoveryStatus}, failure={last?.FailureReason}, recoveryMsg={last?.RecoveryMessage}");
    }

    private sealed class AlwaysValidRegistryValidator : IRegistryValidator
    {
        public Task<RegistryValidationOutcome> ValidateAsync(
            string serverAddress, string username, string secret, CancellationToken cancellationToken) =>
            Task.FromResult(new RegistryValidationOutcome(true, $"Verified credentials for '{serverAddress}'."));
    }

    private sealed class DeploymentMockDockerEngine : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly string _dir;
        private readonly Lock _lock = new();
        private DockerServiceSpec? _spec;
        private DockerServiceSpec? _previousSpec;
        private ulong _version = 1;
        private string? _updateState;
        private string? _updateMessage;
        private DateTimeOffset? _updateStartedAt;
        private readonly List<DockerSwarmTask> _tasks = [];
        private string? _failNextRolloutError;
        private string? _failInitialError;
        private int _secretCounter;
        private int _serviceCounter;
        private string _currentServiceId = "svc-1";
        private bool _ingressCreated;

        public string SocketPath { get; }
        public ConcurrentDictionary<string, DockerSecret> Secrets { get; } = new(StringComparer.Ordinal);
        public HttpStatusCode? RejectRecoveryUpdateWithStatus { get; set; }
        public HttpStatusCode? RejectNextUpdateWithStatus { get; set; }
        public HttpStatusCode? RejectNextCreateWithStatus { get; set; }
        public bool IncludeTransientFailedTaskOnCreate { get; set; }
        public bool SimulateNativeRollbackStartedThenPausedOnNextUpdate { get; set; }
        public bool StallNextUpdateRollout { get; set; }
        public bool OmitPreviousSpecOnInspect { get; set; }
        public bool RestorePreviousOnNativeRollback { get; set; }
        private int _rollbackStartedPollsRemaining;

        public ulong ServiceVersion
        {
            get { lock (_lock) return _version; }
        }

        public string? CurrentImage
        {
            get { lock (_lock) return _spec?.TaskTemplate?.ContainerSpec?.Image; }
        }

        public long? CurrentMemoryLimitBytes
        {
            get { lock (_lock) return _spec?.TaskTemplate?.Resources?.Limits?.MemoryBytes; }
        }

        public string[] CurrentEnv
        {
            get { lock (_lock) return _spec?.TaskTemplate?.ContainerSpec?.Env ?? []; }
        }

        public DockerMount[] CurrentMounts
        {
            get { lock (_lock) return _spec?.TaskTemplate?.ContainerSpec?.Mounts ?? []; }
        }

        public void AttachVolumeMount(string source, string target)
        {
            lock (_lock)
            {
                if (_spec is null) return;
                var currentContainer = _spec.TaskTemplate?.ContainerSpec ?? new DockerServiceContainerSpec();
                var existing = currentContainer.Mounts ?? [];
                _spec = _spec with
                {
                    TaskTemplate = (_spec.TaskTemplate ?? new DockerServiceTaskTemplate()) with
                    {
                        ContainerSpec = currentContainer with
                        {
                            Mounts = [.. existing, new DockerMount { Type = "volume", Source = source, Target = target, ReadOnly = false }]
                        }
                    }
                };
            }
        }

        public void FailNextUpdateRollout(string errorMessage)
        {
            lock (_lock) _failNextRolloutError = errorMessage;
        }

        public void FailInitialCreateTasks(string errorMessage)
        {
            lock (_lock) _failInitialError = errorMessage;
        }

        public void RemoveCurrentServiceDirectly()
        {
            lock (_lock)
            {
                _spec = null;
                _previousSpec = null;
                _tasks.Clear();
            }
        }

        private DeploymentMockDockerEngine(WebApplication app, string dir, string socketPath)
        {
            _app = app;
            _dir = dir;
            SocketPath = socketPath;
        }

        public static async Task<DeploymentMockDockerEngine> StartAsync()
        {
            var dir = Path.Combine(Path.GetTempPath(), "unhost-deploy-mock", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var socketPath = Path.Combine(dir, "docker.sock");

            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(k => k.ListenUnixSocket(socketPath));
            builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = null);
            var app = builder.Build();
            var engine = new DeploymentMockDockerEngine(app, dir, socketPath);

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
            app.MapGet("/config", (HttpResponse response) =>
            {
                response.Headers.ETag = "\"/config/ test\"";
                return Results.Json(new
                {
                    apps = new { http = new { servers = new { unhost = new { listen = new[] { ":443" }, routes = Array.Empty<object>() } } } }
                });
            });
            app.MapGet("/v1.47/distribution/{**rest}", (string rest) =>
            {
                var at = rest.LastIndexOf('@');
                var digest = at >= 0 ? rest[(at + 1)..] : DigestV1;
                var slash = digest.IndexOf('/');
                if (slash >= 0) digest = digest[..slash];
                return Results.Json(new { Descriptor = new { digest } });
            });

            app.MapGet("/v1.47/secrets", () => Results.Json(engine.Secrets.Values.ToArray()));
            app.MapPost("/v1.47/secrets/create", async (HttpContext ctx) =>
            {
                var body = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
                var name = body.GetProperty("Name").GetString()!;
                var labels = new Dictionary<string, string>(StringComparer.Ordinal);
                if (body.TryGetProperty("Labels", out var labelsProp) && labelsProp.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in labelsProp.EnumerateObject())
                        labels[p.Name] = p.Value.GetString() ?? "";
                }
                var id = $"sec-{Interlocked.Increment(ref engine._secretCounter)}";
                engine.Secrets[id] = new DockerSecret(id, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, new DockerSecretSpec(name, labels));
                return Results.Json(new { ID = id }, statusCode: 201);
            });
            app.MapDelete("/v1.47/secrets/{id}", (string id) =>
            {
                engine.Secrets.TryRemove(id, out _);
                return Results.NoContent();
            });

            app.MapGet("/v1.47/services", (HttpRequest request) =>
            {
                var filters = request.Query["filters"].ToString();
                if (filters.Contains("unhost-caddy", StringComparison.Ordinal))
                {
                    return engine._ingressCreated
                        ? Results.Json(new[] { engine.BuildIngressPayload() })
                        : Results.Json(Array.Empty<object>());
                }

                lock (engine._lock)
                {
                    if (engine._spec is null)
                        return Results.Json(Array.Empty<object>());
                    return Results.Json(new[] { engine.BuildServicePayloadLocked() });
                }
            });

            app.MapGet("/v1.47/services/{id}", (string id) =>
            {
                if (id is "unhost-caddy" or "caddy-svc")
                {
                    return engine._ingressCreated
                        ? Results.Json(engine.BuildIngressPayload())
                        : Results.NotFound(new { message = "no such service" });
                }

                lock (engine._lock)
                {
                    if (engine._spec is null || (id != engine._currentServiceId && id != engine._spec.Name))
                        return Results.NotFound();
                    if (engine._rollbackStartedPollsRemaining > 0)
                    {
                        engine._rollbackStartedPollsRemaining--;
                        if (engine._rollbackStartedPollsRemaining == 0 && engine._updateState == "rollback_started")
                        {
                            engine._updateState = "rollback_paused";
                            engine._updateMessage = "rollback paused due to failure of task";
                        }
                    }
                    return Results.Json(engine.BuildServicePayloadLocked());
                }
            });

            app.MapPost("/v1.47/services/create", async (HttpContext ctx) =>
            {
                var spec = await JsonSerializer.DeserializeAsync<DockerServiceSpec>(ctx.Request.Body);
                if (spec is null) return Results.BadRequest();
                if (spec.Name == "unhost-caddy")
                {
                    engine._ingressCreated = true;
                    return Results.Json(new { ID = "caddy-svc" }, statusCode: 201);
                }

                string createdServiceId;
                lock (engine._lock)
                {
                    if (engine.RejectNextCreateWithStatus is { } rejectCreate)
                    {
                        engine.RejectNextCreateWithStatus = null;
                        return Results.Json(new { message = "simulated bad create spec" }, statusCode: (int)rejectCreate);
                    }
                    createdServiceId = $"svc-{++engine._serviceCounter}";
                    engine._currentServiceId = createdServiceId;
                    engine._spec = spec;
                    engine._previousSpec = null;
                    engine._version = 1;
                    engine._updateState = null;
                    engine._updateMessage = null;
                    engine._updateStartedAt = null;
                    engine._tasks.Clear();
                    var now = DateTimeOffset.UtcNow;
                    if (engine._failInitialError is { } initErr)
                    {
                        engine._failInitialError = null;
                        engine._tasks.Add(new DockerSwarmTask(
                            $"task-init-fail-1-{createdServiceId}", createdServiceId, "shutdown",
                            new DockerTaskStatus("failed", "failed", initErr), 1, now, now, spec.TaskTemplate));
                        engine._tasks.Add(new DockerSwarmTask(
                            $"task-init-fail-2-{createdServiceId}", createdServiceId, "shutdown",
                            new DockerTaskStatus("failed", "failed", initErr), 1, now.AddMilliseconds(10), now.AddMilliseconds(10), spec.TaskTemplate));
                    }
                    else
                    {
                        if (engine.IncludeTransientFailedTaskOnCreate)
                        {
                            engine.IncludeTransientFailedTaskOnCreate = false;
                            engine._tasks.Add(new DockerSwarmTask(
                                $"task-transient-fail-{createdServiceId}", createdServiceId, "shutdown",
                                new DockerTaskStatus("failed", "failed", "transient startup glitch"), 1,
                                now.AddMilliseconds(-50), now.AddMilliseconds(-40), spec.TaskTemplate));
                        }
                        engine._tasks.Add(new DockerSwarmTask(
                            $"task-v1-{createdServiceId}", createdServiceId, "running",
                            new DockerTaskStatus("running", "started", null), 1, now, now, spec.TaskTemplate));
                    }
                }
                return Results.Json(new { ID = createdServiceId }, statusCode: 201);
            });

            app.MapPost("/v1.47/services/{id}/update", async (string id, HttpContext ctx) =>
            {
                if (id == "caddy-svc")
                    return Results.Json(new { Warnings = (string[]?)null });

                var spec = await JsonSerializer.DeserializeAsync<DockerServiceSpec>(ctx.Request.Body);
                if (spec is null) return Results.BadRequest();

                lock (engine._lock)
                {
                    if (engine._spec is null || id != engine._currentServiceId)
                        return Results.NotFound();

                    if (engine.RejectNextUpdateWithStatus is { } rejectNext)
                    {
                        engine.RejectNextUpdateWithStatus = null;
                        return Results.Json(new { message = "simulated bad update spec" }, statusCode: (int)rejectNext);
                    }

                    if (engine._updateState == "paused" && engine.RejectRecoveryUpdateWithStatus is { } rejectStatus)
                    {
                        engine.RejectRecoveryUpdateWithStatus = null;
                        return Results.Json(new { message = "simulated recovery rejection" }, statusCode: (int)rejectStatus);
                    }

                    if (engine.RestorePreviousOnNativeRollback &&
                        string.Equals(ctx.Request.Query["rollback"], "previous", StringComparison.Ordinal) &&
                        engine._previousSpec is not null)
                    {
                        engine.RestorePreviousOnNativeRollback = false;
                        engine.OmitPreviousSpecOnInspect = false;
                        var prev = engine._previousSpec;
                        engine._previousSpec = engine._spec;
                        engine._spec = prev;
                        engine._version++;
                        var rbNow = DateTimeOffset.UtcNow;
                        if (engine._updateStartedAt is { } prevRb && rbNow <= prevRb)
                            rbNow = prevRb.AddMilliseconds(1);
                        engine._updateStartedAt = rbNow;
                        engine._updateState = "rollback_completed";
                        engine._updateMessage = "rollback completed";
                        engine._tasks.RemoveAll(t => t.Status?.State == "running");
                        engine._tasks.Add(new DockerSwarmTask(
                            $"task-rb-ok-{engine._version}", engine._currentServiceId, "running",
                            new DockerTaskStatus("running", "started", null), 1, rbNow, rbNow, prev.TaskTemplate));
                        return Results.Json(new { Warnings = (string[]?)null });
                    }

                    var oldSpec = engine._spec;
                    engine._previousSpec = oldSpec;
                    engine._spec = spec;
                    engine._version++;
                    var now = DateTimeOffset.UtcNow;
                    if (engine._updateStartedAt is { } prevStarted && now <= prevStarted)
                        now = prevStarted.AddMilliseconds(1);
                    engine._updateStartedAt = now;

                    if (engine.SimulateNativeRollbackStartedThenPausedOnNextUpdate)
                    {
                        engine.SimulateNativeRollbackStartedThenPausedOnNextUpdate = false;
                        engine._updateState = "rollback_started";
                        engine._updateMessage = "rollback in progress";
                        engine._rollbackStartedPollsRemaining = 2;
                        engine._tasks.RemoveAll(t => t.Status?.State == "running");
                        engine._tasks.Add(new DockerSwarmTask(
                            $"task-rb-fail-{engine._version}", engine._currentServiceId, "shutdown",
                            new DockerTaskStatus("failed", "failed", "native rollback failed"), 1, now, now, spec.TaskTemplate));
                    }
                    else if (engine.StallNextUpdateRollout)
                    {
                        engine.StallNextUpdateRollout = false;
                        engine._updateState = "updating";
                        engine._updateMessage = "update in progress";
                        engine._tasks.RemoveAll(t => t.Status?.State == "running");
                    }
                    else if (engine._failNextRolloutError is { } failErr)
                    {
                        engine._failNextRolloutError = null;
                        engine._updateState = "paused";
                        engine._updateMessage = $"update paused due to failure of task: {failErr}";
                        engine._tasks.Add(new DockerSwarmTask(
                            $"task-fail-{engine._version}", engine._currentServiceId, "shutdown",
                            new DockerTaskStatus("failed", "failed", failErr), 1, now, now, spec.TaskTemplate));
                    }
                    else
                    {
                        engine._updateState = "completed";
                        engine._updateMessage = "update completed";
                        engine._tasks.RemoveAll(t => t.Status?.State == "running");
                        engine._tasks.Add(new DockerSwarmTask(
                            $"task-ok-{engine._version}", engine._currentServiceId, "running",
                            new DockerTaskStatus("running", "started", null), 1, now, now, spec.TaskTemplate));
                    }
                }
                return Results.Json(new { Warnings = (string[]?)null });
            });

            app.MapDelete("/v1.47/services/{id}", (string id) =>
            {
                lock (engine._lock)
                {
                    if (id == engine._currentServiceId)
                    {
                        engine._spec = null;
                        engine._tasks.Clear();
                    }
                }
                return Results.NoContent();
            });

            app.MapGet("/v1.47/tasks", (HttpRequest request) =>
            {
                var filters = request.Query["filters"].FirstOrDefault() ?? "";
                if (filters.Contains("caddy-svc", StringComparison.Ordinal))
                {
                    return Results.Json(new[]
                    {
                        new { ID = "task-ingress", ServiceID = "caddy-svc", Slot = 1UL, DesiredState = "running", Status = new { State = "running", Message = "", Err = "" } }
                    });
                }
                lock (engine._lock) return Results.Json(engine._tasks.ToArray());
            });

            await app.StartAsync();
            return engine;
        }

        private object BuildIngressPayload() => new
        {
            ID = "caddy-svc",
            Version = new { Index = 1UL },
            ServiceStatus = new { RunningTasks = 1UL, DesiredTasks = 1UL },
            Spec = new
            {
                Name = "unhost-caddy",
                Labels = new Dictionary<string, string> { ["unhost.ingress.swarm"] = SwarmId },
                Mode = new { Replicated = new { Replicas = 1UL } },
                TaskTemplate = new
                {
                    ContainerSpec = new { Image = "caddy:2-alpine" },
                    Networks = new[] { new { Target = "net-1" } }
                },
                EndpointSpec = new
                {
                    Mode = "vip",
                    Ports = new object[]
                    {
                        new { Protocol = "tcp", TargetPort = 80, PublishedPort = 80, PublishMode = "host" },
                        new { Protocol = "tcp", TargetPort = 443, PublishedPort = 443, PublishMode = "host" },
                        new { Protocol = "udp", TargetPort = 443, PublishedPort = 443, PublishMode = "host" }
                    }
                }
            }
        };

        private DockerServiceListItem BuildServicePayloadLocked()
        {
            var desired = _spec!.Mode?.Replicated?.Replicas ?? 1;
            var running = (ulong)_tasks.Count(t => t.Status?.State == "running");
            var updateStatus = _updateState is null
                ? null
                : new DockerUpdateStatus(_updateState, _updateMessage, _updateStartedAt);
            return new DockerServiceListItem(
                _currentServiceId,
                _spec,
                new DockerServiceVersion(_version),
                new DockerServiceStatus(running, desired),
                updateStatus,
                OmitPreviousSpecOnInspect ? null : _previousSpec);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            if (Directory.Exists(_dir))
                Directory.Delete(_dir, recursive: true);
        }
    }
}
