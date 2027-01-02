extern alias AgentApp;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentApp::Unhost.Agent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Unhost.API.Agents;
using Unhost.Application;
using Unhost.Application.Models.Database;
using Unhost.Application.Models.DTO.Response;
using Unhost.Caddy;
using Unhost.Database;
using Unhost.Docker;
using Unhost.Docker.Models;
using Unhost.Git;
using Unhost.Registry;

namespace Unhost.Tests.Integration;

[Trait("Category", "Integration")]
public sealed class InternalRegistryApiTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task InternalRegistry_ProvisionConfigureRotateAndGc_ProtectsActiveAndRollbackDigests()
    {
        await using var engine = await MockInternalSwarmEngine.StartAsync("swarm-1");
        var provisioner = new FakeInternalRegistryProvisioner();
        var registryClient = new FakeInternalRegistryClient();

        using var factory = new ApiFactory
        {
            DockerSocketPath = engine.SocketPath,
            CaddyAdminSocketPath = engine.SocketPath,
            InternalRegistryProvisioner = provisioner,
            InternalRegistryClient = registryClient
        };
        using var client = factory.NewClient();
        await DockerApiTests.SignInAsync(client);

        // Initial status reports enabled, not yet provisioned, default port 5050.
        var initial = await client.GetFromJsonAsync<InternalRegistryStatusResponse>("/api/registries/internal", JsonOptions);
        Assert.NotNull(initial);
        Assert.True(initial!.Enabled);
        Assert.False(initial.Provisioned);
        Assert.Equal("not_provisioned", initial.State);
        Assert.Equal(5050, initial.LocalPort);
        Assert.Equal("127.0.0.1:5050", initial.EffectiveHost);
        Assert.Equal("loopback-and-agent-tunnel", initial.AccessMode);

        // Provisioning starts container with valid bcrypt htpasswd and probes /v2/.
        using var provisionResp = await client.PostAsync("/api/registries/internal/provision", null);
        Assert.Equal(HttpStatusCode.OK, provisionResp.StatusCode);
        var provisioned = (await provisionResp.Content.ReadFromJsonAsync<InternalRegistryStatusResponse>(JsonOptions))!;
        Assert.True(provisioned.Provisioned);
        Assert.True(provisioned.Running);
        Assert.True(provisioned.Healthy);
        Assert.Equal("running", provisioned.State);
        Assert.NotNull(provisioner.LastSpec);
        Assert.StartsWith("$2b$", provisioner.LastSpec!.PasswordBcryptHash, StringComparison.Ordinal);

        // Seed 5 digests in registry for unhost/swarm-1/web:
        // d1 (expired), d2 (expired), d3 (rollback-eligible lastWorking), d4 (currently deployed),
        // dPrev (only referenced by live Swarm PreviousSpec, NOT in SQLite!).
        const string repo = "unhost/swarm-1/web";
        var d1 = "sha256:" + new string('1', 64);
        var d2 = "sha256:" + new string('2', 64);
        var d3 = "sha256:" + new string('3', 64);
        var d4 = "sha256:" + new string('4', 64);
        var dPrev = "sha256:" + new string('5', 64);
        registryClient.SeedTag(repo, "unhost-111", d1);
        registryClient.SeedTag(repo, "unhost-222", d2);
        registryClient.SeedTag(repo, "unhost-333", d3);
        registryClient.SeedTag(repo, "unhost-444", d4);
        registryClient.SeedTag(repo, "unhost-555", dPrev);
        engine.SeedLiveServiceWithPreviousSpec(
            "svc-1", "web", $"127.0.0.1:5050/{repo}@{d4}", $"127.0.0.1:5050/{repo}@{dPrev}");

        // Seed SQLite state: retention = 2, active app pinned to d4, succeeded deployments d3 & d4,
        // old builds d1 & d2 created 2 hours ago (outside grace window).
        var oldTimestamp = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeMilliseconds();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<UnhostDbContext>();
            db.LocalSwarms.Add(new LocalSwarm { Id = "swarm-1", IsRemote = false });
            db.SwarmApplications.Add(new SwarmApplication
            {
                SwarmId = "swarm-1",
                Name = "web",
                IntentId = "intent-1",
                RequestHash = "hash-1",
                ServiceId = "svc-1",
                PinnedSpec = JsonSerializer.Serialize(new DockerServiceSpec
                {
                    Name = "web",
                    TaskTemplate = new DockerServiceTaskTemplate
                    {
                        ContainerSpec = new DockerServiceContainerSpec { Image = $"127.0.0.1:5050/{repo}@{d4}" }
                    }
                })
            });
            db.ApplicationDeployments.AddRange(
                new ApplicationDeployment
                {
                    Id = "dep-3",
                    SwarmId = "swarm-1",
                    ApplicationName = "web",
                    ServiceId = "svc-1",
                    IntentId = "intent-1",
                    ConfigVersion = 3,
                    Image = $"127.0.0.1:5050/{repo}@{d3}",
                    Status = "succeeded",
                    RecoveryStatus = "none",
                    Trigger = "git_deploy",
                    SpecSnapshotJson = "{}",
                    CreatedAt = oldTimestamp
                },
                new ApplicationDeployment
                {
                    Id = "dep-4",
                    SwarmId = "swarm-1",
                    ApplicationName = "web",
                    ServiceId = "svc-1",
                    IntentId = "intent-1",
                    ConfigVersion = 4,
                    Image = $"127.0.0.1:5050/{repo}@{d4}",
                    Status = "succeeded",
                    RecoveryStatus = "none",
                    Trigger = "git_deploy",
                    SpecSnapshotJson = "{}",
                    CreatedAt = oldTimestamp + 1000
                });
            await db.SaveChangesAsync();
        }

        // Update retention keep count to 1: even with retention = 1, both active (d4) AND
        // immediate rollback working deployment (d3) MUST remain protected!
        using var updateResp = await client.PutAsJsonAsync("/api/registries/internal", new
        {
            retentionKeepCount = 1,
            autoGcEnabled = true,
            gcIntervalHours = 12
        });
        Assert.Equal(HttpStatusCode.OK, updateResp.StatusCode);

        // Changing localPort while an active application still references 127.0.0.1:5050 must be rejected with 409!
        using var portChangeBlocked = await client.PutAsJsonAsync("/api/registries/internal", new
        {
            localPort = 5055
        });
        Assert.Equal(HttpStatusCode.Conflict, portChangeBlocked.StatusCode);

        // Run garbage collection: d1 and d2 must be deleted; d3 (rollback), d4 (active), and dPrev (PreviousSpec) must remain protected!
        using var gcResp = await client.PostAsync("/api/registries/internal/gc", null);
        Assert.Equal(HttpStatusCode.OK, gcResp.StatusCode);
        var gc = (await gcResp.Content.ReadFromJsonAsync<InternalRegistryGcResponse>(JsonOptions))!;
        Assert.True(gc.Succeeded);
        Assert.Equal(2, gc.ManifestsDeleted);
        Assert.Equal(3, gc.ProtectedDigests);
        Assert.Equal(1, gc.RepositoriesScanned);
        Assert.Equal(1, provisioner.GcRunCount);
        Assert.Contains((repo, d1), registryClient.DeletedManifests);
        Assert.Contains((repo, d2), registryClient.DeletedManifests);
        Assert.DoesNotContain((repo, d3), registryClient.DeletedManifests);
        Assert.DoesNotContain((repo, d4), registryClient.DeletedManifests);
        Assert.DoesNotContain((repo, dPrev), registryClient.DeletedManifests);

        // Rotate credentials: first stages overlapping credentials (previous + new) while refreshing
        // Swarm services, then retires the previous credential from htpasswd once all clusters refresh!
        var previousUser = provisioner.LastSpec!.Username;
        var previousHash = provisioner.LastSpec!.PasswordBcryptHash;
        using var rotateResp = await client.PostAsync("/api/registries/internal/rotate-credentials", null);
        Assert.Equal(HttpStatusCode.OK, rotateResp.StatusCode);
        Assert.True(provisioner.RecordedSpecs.Count >= 3);
        var stagedSpec = provisioner.RecordedSpecs[^2];
        var retiredSpec = provisioner.RecordedSpecs[^1];
        Assert.NotEqual(previousUser, stagedSpec.Username);
        Assert.NotEqual(previousHash, stagedSpec.PasswordBcryptHash);
        Assert.Equal(previousUser, stagedSpec.PreviousUsername);
        Assert.Equal(previousHash, stagedSpec.PreviousPasswordBcryptHash);
        Assert.Equal(stagedSpec.Username, retiredSpec.Username);
        Assert.Null(retiredSpec.PreviousUsername);
        Assert.Null(retiredSpec.PreviousPasswordBcryptHash);

        // Reject GC with 409 when an internal push lease is active.
        var coordinator = factory.Services.GetRequiredService<InternalRegistryCoordinator>();
        using (await coordinator.AcquirePushLeaseAsync(CancellationToken.None))
        {
            using var conflictGc = await client.PostAsync("/api/registries/internal/gc", null);
            Assert.Equal(HttpStatusCode.Conflict, conflictGc.StatusCode);
        }

        // Invalid hostname is rejected with 400.
        using var badHost = await client.PutAsJsonAsync("/api/registries/internal", new
        {
            publicHostname = "https://registry.example.com:443/path"
        });
        Assert.Equal(HttpStatusCode.BadRequest, badHost.StatusCode);
    }

    [Fact]
    public async Task InternalRegistry_GcFailsClosed_WhenRegisteredClusterIsUnreachable()
    {
        var provisioner = new FakeInternalRegistryProvisioner();
        var registryClient = new FakeInternalRegistryClient();

        using var factory = new ApiFactory
        {
            DockerSocketPath = Path.Combine(Path.GetTempPath(), "unhost-nonexistent-" + Guid.NewGuid().ToString("N") + ".sock"),
            InternalRegistryProvisioner = provisioner,
            InternalRegistryClient = registryClient
        };
        using var client = factory.NewClient();
        await DockerApiTests.SignInAsync(client);

        using var provisionResp = await client.PostAsync("/api/registries/internal/provision", null);
        Assert.Equal(HttpStatusCode.OK, provisionResp.StatusCode);

        const string repo = "unhost/swarm-offline/web";
        var d1 = "sha256:" + new string('a', 64);
        registryClient.SeedTag(repo, "unhost-aaa", d1);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<UnhostDbContext>();
            db.LocalSwarms.Add(new LocalSwarm { Id = "swarm-offline", IsRemote = false });
            await db.SaveChangesAsync();
        }

        // GC MUST fail closed with 503 and delete zero manifests when a registered local cluster cannot be inspected.
        using var gcResp = await client.PostAsync("/api/registries/internal/gc", null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, gcResp.StatusCode);
        Assert.Empty(registryClient.DeletedManifests);
        Assert.Equal(0, provisioner.GcRunCount);
    }

    [Fact]
    public async Task InternalRegistry_LockedSwarmFailsClosed_AndOfflineAgentBlocksSecondRotation()
    {
        await using var engine = await MockInternalSwarmEngine.StartAsync("swarm-locked");
        var provisioner = new FakeInternalRegistryProvisioner();
        var registryClient = new FakeInternalRegistryClient();

        using var factory = new ApiFactory
        {
            DockerSocketPath = engine.SocketPath,
            CaddyAdminSocketPath = engine.SocketPath,
            InternalRegistryProvisioner = provisioner,
            InternalRegistryClient = registryClient
        };
        using var client = factory.NewClient();
        await DockerApiTests.SignInAsync(client);

        using var provisionResp = await client.PostAsync("/api/registries/internal/provision", null);
        Assert.Equal(HttpStatusCode.OK, provisionResp.StatusCode);

        const string repo = "unhost/swarm-locked/web";
        var d1 = "sha256:" + new string('b', 64);
        registryClient.SeedTag(repo, "unhost-bbb", d1);

        // 1. Locked Swarm manager MUST fail closed for both GC and endpoint changes!
        engine.SwarmLocked = true;
        using (var lockedGc = await client.PostAsync("/api/registries/internal/gc", null))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, lockedGc.StatusCode);
        }
        Assert.Empty(registryClient.DeletedManifests);

        using (var lockedPortChange = await client.PutAsJsonAsync("/api/registries/internal", new { localPort = 5058 }))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, lockedPortChange.StatusCode);
        }

        // 2. Enroll an offline remote agent: first rotation succeeds keeping the previous credential
        // staged; a second rotation while the agent is still offline MUST be rejected with 409 so
        // the offline agent's working credentials are never discarded!
        engine.SwarmLocked = false;
        using (var scope = factory.Services.CreateScope())
        {
            var enrollmentStore = scope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
            var issued = await enrollmentStore.CreateTokenAsync("offline-remote-cluster", cancellationToken: CancellationToken.None);
            await enrollmentStore.RecordEnrollmentAsync(
                issued.ClusterId,
                "remote-offline-host",
                "0.1.0",
                "serial-offline-agent",
                DateTimeOffset.UtcNow.AddDays(30),
                label: "offline-remote-cluster",
                cancellationToken: CancellationToken.None);
        }

        var originalUser = provisioner.LastSpec!.Username;
        using (var rot1 = await client.PostAsync("/api/registries/internal/rotate-credentials", null))
        {
            Assert.Equal(HttpStatusCode.OK, rot1.StatusCode);
        }
        Assert.Equal(originalUser, provisioner.LastSpec!.PreviousUsername);

        using (var rot2 = await client.PostAsync("/api/registries/internal/rotate-credentials", null))
        {
            Assert.Equal(HttpStatusCode.Conflict, rot2.StatusCode);
        }
        // Original previous credential is still intact!
        Assert.Equal(originalUser, provisioner.LastSpec!.PreviousUsername);

        // 3. Transient Docker inspection failure (docker_unavailable / indeterminate status) MUST fail
        // rotation with 503 BEFORE mutating stored credentials!
        var usernameBeforeFailure = (await client.GetFromJsonAsync<InternalRegistryStatusResponse>("/api/registries/internal", JsonOptions))!.Username;
        provisioner.SimulateDockerUnavailable = true;
        using (var unavailableRot = await client.PostAsync("/api/registries/internal/rotate-credentials", null))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailableRot.StatusCode);
        }
        provisioner.SimulateDockerUnavailable = false;
        var usernameAfterFailure = (await client.GetFromJsonAsync<InternalRegistryStatusResponse>("/api/registries/internal", JsonOptions))!.Username;
        Assert.Equal(usernameBeforeFailure, usernameAfterFailure);
    }

    [Fact]
    public async Task GitDeploy_DefaultsToInternalRegistry_AutoAuthenticatesPushAndDeploy_AndSupportsExternalOverride()
    {
        await using var engine = await MockInternalSwarmEngine.StartAsync("swarm-test");
        var provisioner = new FakeInternalRegistryProvisioner();
        var registryClient = new FakeInternalRegistryClient();
        var cloner = new StubGitCloner();
        var builder = new RecordingImageBuilder();

        using var factory = new ApiFactory
        {
            DockerSocketPath = engine.SocketPath,
            CaddyAdminSocketPath = engine.SocketPath,
            InternalRegistryProvisioner = provisioner,
            InternalRegistryClient = registryClient,
            GitRepositoryCloner = cloner,
            ImageBuilder = builder
        };
        using var client = factory.NewClient();
        await DockerApiTests.SignInAsync(client);

        using var importResp = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, importResp.StatusCode);

        // Reject external credential when targetRepository is omitted.
        using var invalidCombo = await client.PostAsJsonAsync("/api/docker/git-builds/deploy?swarmId=swarm-test", new
        {
            name = "bad-app",
            kind = "web",
            replicas = 1,
            repositoryUrl = "https://github.com/org/demo.git",
            gitRef = "main",
            registryCredentialId = "some-external-cred"
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalidCombo.StatusCode);

        // Zero-config Git deploy: NO targetRepository and NO registryCredentialId!
        using var deployResp = await client.PostAsJsonAsync("/api/docker/git-builds/deploy?swarmId=swarm-test", new
        {
            name = "hello-internal",
            kind = "web",
            replicas = 1,
            repositoryUrl = "https://github.com/org/demo.git",
            gitRef = "main"
        });
        Assert.Equal(HttpStatusCode.Accepted, deployResp.StatusCode);
        var build = (await deployResp.Content.ReadFromJsonAsync<GitBuildResponse>(JsonOptions))!;
        Assert.Equal("127.0.0.1:5050/unhost/swarm-test/hello-internal", build.TargetRepository);
        Assert.Null(build.RegistryCredentialId);
        Assert.Equal(InternalRegistryService.ManagedCredentialDisplayName, build.RegistryCredentialName);

        // Poll until build completes.
        var finalBuild = await WaitForBuildTerminalAsync(client, $"/api/docker/git-builds/{build.Id}?swarmId=swarm-test");
        Assert.Equal("succeeded", finalBuild.Status);
        Assert.Equal(1, provisioner.EnsureCount);
        Assert.NotNull(builder.LastBuildRegistryConfigHeader);
        Assert.NotEmpty(builder.LastBuildRegistryConfigHeader!);
        Assert.NotNull(builder.LastPushAuthHeader);
        Assert.NotEmpty(builder.LastPushAuthHeader!);
        Assert.Equal("127.0.0.1:5050/unhost/swarm-test/hello-internal", builder.LastPushedRepository);
        // Both Docker distribution inspect and Swarm CreateService received internal registry auth automatically!
        Assert.False(string.IsNullOrWhiteSpace(engine.DistributionRegistryAuth));
        Assert.False(string.IsNullOrWhiteSpace(engine.CreateRegistryAuth));

        // Deploy a second revision (v2) with a distinct digest so SwarmKit's PreviousSpec holds v1!
        var v1Image = finalBuild.ImageReference!;
        var v2Digest = "sha256:" + new string('9', 64);
        builder.NextPushDigest = v2Digest;
        engine.NextDistributionDigest = v2Digest;
        using var rebuildResp = await client.PostAsJsonAsync(
            "/api/docker/service/service-int-1/builds?swarmId=swarm-test", new { gitRef = "main" });
        Assert.Equal(HttpStatusCode.Accepted, rebuildResp.StatusCode);
        var rebuild = (await rebuildResp.Content.ReadFromJsonAsync<GitBuildResponse>(JsonOptions))!;
        var finalRebuild = await WaitForBuildTerminalAsync(client, $"/api/docker/git-builds/{rebuild.Id}?swarmId=swarm-test");
        Assert.Equal("succeeded", finalRebuild.Status);
        Assert.EndsWith(v2Digest, finalRebuild.ImageReference!, StringComparison.Ordinal);

        // Rotate credentials TWICE: proactively refreshes Swarm service X-Registry-Auth, AND preserves v1
        // as the rollback target even though SwarmKit overwrites live PreviousSpec with v2 on each refresh!
        var initialAuth = engine.CreateRegistryAuth!;
        using var rotateResp1 = await client.PostAsync("/api/registries/internal/rotate-credentials", null);
        Assert.Equal(HttpStatusCode.OK, rotateResp1.StatusCode);
        using var rotateResp2 = await client.PostAsync("/api/registries/internal/rotate-credentials", null);
        Assert.Equal(HttpStatusCode.OK, rotateResp2.StatusCode);
        Assert.NotEmpty(engine.UpdateRequests);
        var proactiveRefresh = engine.UpdateRequests[^1];
        Assert.False(string.IsNullOrWhiteSpace(proactiveRefresh.RegistryAuth));
        Assert.NotEqual(initialAuth, proactiveRefresh.RegistryAuth);
        Assert.Null(proactiveRefresh.RegistryAuthFrom);

        // Trigger rollback=previous AFTER the two credential rotations: MUST restore v1 (NOT v2!)
        // with the freshly rotated X-Registry-Auth header!
        engine.NextDistributionDigest = DockerApiTests.ImageDigest;
        var currentVersion = engine.GetServiceVersion("service-int-1");
        using var rollbackResp = await client.PostAsJsonAsync(
            $"/api/docker/service/service-int-1/update?swarmId=swarm-test&version={currentVersion}&rollback=previous",
            new { Name = "hello-internal" });
        Assert.Equal(HttpStatusCode.OK, rollbackResp.StatusCode);
        var rollbackUpdate = engine.UpdateRequests[^1];
        Assert.Equal(proactiveRefresh.RegistryAuth, rollbackUpdate.RegistryAuth);
        Assert.Null(rollbackUpdate.RegistryAuthFrom);
        Assert.Equal(v1Image, rollbackUpdate.Image);

        // Rotate again (now PreviousSpec is v2 and Spec is v1), then apply an env-var change:
        // the env-var change MUST clear PreservedPreviousSpec so a subsequent rollback restores
        // the immediate predecessor (v1 pre-env-change), NOT the older pre-rotation revision (v2)!
        using var rotateResp3 = await client.PostAsync("/api/registries/internal/rotate-credentials", null);
        Assert.Equal(HttpStatusCode.OK, rotateResp3.StatusCode);
        var latestRefresh = engine.UpdateRequests[^1];
        Assert.NotEqual(proactiveRefresh.RegistryAuth, latestRefresh.RegistryAuth);
        var envVersion = engine.GetServiceVersion("service-int-1");
        using var envResp = await client.PutAsJsonAsync(
            $"/api/docker/service/service-int-1/env?swarmId=swarm-test&version={envVersion}",
            new { variables = new[] { new { name = "APP_MODE", value = "staging" } } });
        Assert.Equal(HttpStatusCode.OK, envResp.StatusCode);
        var afterEnvVersion = engine.GetServiceVersion("service-int-1");
        using var rollbackAfterEnvResp = await client.PostAsJsonAsync(
            $"/api/docker/service/service-int-1/update?swarmId=swarm-test&version={afterEnvVersion}&rollback=previous",
            new { Name = "hello-internal" });
        Assert.Equal(HttpStatusCode.OK, rollbackAfterEnvResp.StatusCode);
        Assert.Equal(v1Image, engine.UpdateRequests[^1].Image);

        using (var restartReq = new HttpRequestMessage(HttpMethod.Post, "/api/docker/service/service-int-1/restart?swarmId=swarm-test"))
        {
            restartReq.Headers.Add("Idempotency-Key", "restart-after-rotation-1");
            using var restartResp = await client.SendAsync(restartReq);
            Assert.Equal(HttpStatusCode.NoContent, restartResp.StatusCode);
        }
        var restartUpdate = engine.UpdateRequests[^1];
        Assert.Equal(latestRefresh.RegistryAuth, restartUpdate.RegistryAuth);
        Assert.Null(restartUpdate.RegistryAuthFrom);

        // Persisted Git source marks UseInternalRegistry = true and exposes EffectiveTargetRepository.
        var source = await client.GetFromJsonAsync<ApplicationGitSourceResponse>(
            "/api/docker/service/service-int-1/git-source?swarmId=swarm-test", JsonOptions);
        Assert.NotNull(source);
        Assert.True(source!.UseInternalRegistry);
        Assert.Equal(string.Empty, source.TargetRepository);
        Assert.Equal("127.0.0.1:5050/unhost/swarm-test/hello-internal", source.EffectiveTargetRepository);
        Assert.Null(source.RegistryCredentialId);

        // Explicit custom repository path on the internal registry host MUST remain preserved
        // across rebuilds (not overwritten back to UseInternalRegistry=true / empty TargetRepository)!
        builder.NextPushDigest = DockerApiTests.ImageDigest;
        engine.NextDistributionDigest = DockerApiTests.ImageDigest;
        using var customInternalResp = await client.PutAsJsonAsync("/api/docker/service/service-int-1/git-source?swarmId=swarm-test", new
        {
            repositoryUrl = "https://github.com/org/demo.git",
            defaultRef = "main",
            dockerfilePath = "Dockerfile",
            buildContext = ".",
            targetRepository = "127.0.0.1:5050/custom/team-app"
        });
        Assert.Equal(HttpStatusCode.OK, customInternalResp.StatusCode);
        using var customRebuildResp = await client.PostAsJsonAsync(
            "/api/docker/service/service-int-1/builds?swarmId=swarm-test", new { gitRef = "main" });
        Assert.Equal(HttpStatusCode.Accepted, customRebuildResp.StatusCode);
        var customRebuild = (await customRebuildResp.Content.ReadFromJsonAsync<GitBuildResponse>(JsonOptions))!;
        var customFinal = await WaitForBuildTerminalAsync(client, $"/api/docker/git-builds/{customRebuild.Id}?swarmId=swarm-test");
        Assert.Equal("succeeded", customFinal.Status);
        Assert.Equal("127.0.0.1:5050/custom/team-app", builder.LastPushedRepository);
        var afterCustomSource = await client.GetFromJsonAsync<ApplicationGitSourceResponse>(
            "/api/docker/service/service-int-1/git-source?swarmId=swarm-test", JsonOptions);
        Assert.NotNull(afterCustomSource);
        Assert.False(afterCustomSource!.UseInternalRegistry);
        Assert.Equal("127.0.0.1:5050/custom/team-app", afterCustomSource.TargetRepository);

        // Updating Git source to an external target repository switches off UseInternalRegistry.
        using var overrideResp = await client.PutAsJsonAsync("/api/docker/service/service-int-1/git-source?swarmId=swarm-test", new
        {
            repositoryUrl = "https://github.com/org/demo.git",
            defaultRef = "main",
            dockerfilePath = "Dockerfile",
            buildContext = ".",
            targetRepository = "ghcr.io/acme/hello-internal"
        });
        Assert.Equal(HttpStatusCode.OK, overrideResp.StatusCode);
        var overridden = (await overrideResp.Content.ReadFromJsonAsync<ApplicationGitSourceResponse>(JsonOptions))!;
        Assert.False(overridden.UseInternalRegistry);
        Assert.Equal("ghcr.io/acme/hello-internal", overridden.TargetRepository);
        Assert.Equal("ghcr.io/acme/hello-internal", overridden.EffectiveTargetRepository);
    }

    [Fact]
    public async Task AgentRegistryProxy_StreamsOciPullsOverMtlsGrpc_EnforcesReadOnly_AndHonorsRevocation()
    {
        // Spin up a real local HTTP server acting as the control plane's internal registry backend.
        var largeBlob = new byte[200 * 1024]; // > 3 x 64 KiB streaming chunks
        RandomNumberGenerator.Fill(largeBlob);
        var blobDigest = "sha256:" + Convert.ToHexString(SHA256.HashData(largeBlob)).ToLowerInvariant();
        var seenAuthHeaders = new ConcurrentQueue<string>();

        await using var backendRegistry = await LocalStubOciRegistry.StartAsync(largeBlob, blobDigest, seenAuthHeaders);
        var provisioner = new FakeInternalRegistryProvisioner(backendRegistry.BaseUri);

        // Start a real mTLS gRPC control-plane server wired with InternalRegistryService!
        await using var controlPlane = await TestInternalRegistryGrpcServer.StartAsync(provisioner);

        using var agentDir = new TempDirectory();
        await using var engine = await DockerApiTests.Engine.StartAsync("active", manager: true);
        using var docker = new DockerService(engine.SocketPath);
        using var caddy = CaddyService.ConnectToSocket(engine.SocketPath);
        var token = await controlPlane.CreateTokenAsync();

        var runner = new AgentRunner(
            new AgentOptions(
                ControlPlaneUrl: controlPlane.GrpcUrl,
                DataDirectory: agentDir.Path,
                JoinToken: token.Token,
                CaFingerprintSha256: controlPlane.CaFingerprint,
                DockerSocketPath: engine.SocketPath,
                CaddyAdminSocketPath: engine.SocketPath,
                AgentVersion: "0.1.0-test",
                CaCertificateBase64: controlPlane.CaBase64,
                RegistryProxyListenAddress: "127.0.0.1:0"),
            new AgentCommandHandler(docker, caddy));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var running = runner.RunAsync(ct: cts.Token);

        try
        {
            // Wait until agent connects and sends HelloNotice with RegistryProxyPort.
            AgentSession? session = null;
            while (!controlPlane.Sessions.TryGet(token.ClusterId, out session) || session is null || !session.HelloReceived)
                await Task.Delay(50, cts.Token);

            Assert.True(session.RegistryProxyEnabled);
            Assert.True(session.RegistryProxyPort > 0);
            Assert.Equal(runner.RegistryProxyBoundPort, session.RegistryProxyPort);

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{runner.RegistryProxyBoundPort}") };

            // 1. HEAD /v2/unhost/swarm-1/app/manifests/latest forwards auth & headers.
            using (var headReq = new HttpRequestMessage(HttpMethod.Head, "/v2/unhost/swarm-1/app/manifests/latest"))
            {
                headReq.Headers.Authorization = new AuthenticationHeaderValue("Basic", "dW5ob3N0OnNlY3JldA==");
                using var headResp = await http.SendAsync(headReq, cts.Token);
                Assert.Equal(HttpStatusCode.OK, headResp.StatusCode);
                Assert.Equal(blobDigest, headResp.Headers.GetValues("Docker-Content-Digest").Single());
                Assert.Equal(largeBlob.Length, headResp.Content.Headers.ContentLength);
            }

            // 2. GET /v2/unhost/swarm-1/app/blobs/<digest> streams all 200 KiB byte-for-byte over mTLS gRPC!
            using (var getReq = new HttpRequestMessage(HttpMethod.Get, $"/v2/unhost/swarm-1/app/blobs/{blobDigest}"))
            {
                getReq.Headers.Authorization = new AuthenticationHeaderValue("Basic", "dW5ob3N0OnNlY3JldA==");
                using var getResp = await http.SendAsync(getReq, cts.Token);
                Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
                var downloaded = await getResp.Content.ReadAsByteArrayAsync(cts.Token);
                Assert.Equal(largeBlob, downloaded);
            }

            Assert.Contains("Basic dW5ob3N0OnNlY3JldA==", seenAuthHeaders);

            // 3. Read-only enforcement: write methods are blocked with 405 Method Not Allowed.
            using (var putResp = await http.PutAsync("/v2/unhost/swarm-1/app/manifests/latest", new StringContent("{}"), cts.Token))
            {
                Assert.Equal(HttpStatusCode.MethodNotAllowed, putResp.StatusCode);
            }
            using (var deleteResp = await http.DeleteAsync($"/v2/unhost/swarm-1/app/manifests/{blobDigest}", cts.Token))
            {
                Assert.Equal(HttpStatusCode.MethodNotAllowed, deleteResp.StatusCode);
            }

            // 4. Path restriction: non-/v2 paths return 404.
            using (var badPathResp = await http.GetAsync("/api/status", cts.Token))
            {
                Assert.Equal(HttpStatusCode.NotFound, badPathResp.StatusCode);
            }

            // 5. Revoking the agent immediately blocks further registry pulls through the tunnel!
            await controlPlane.RevokeAsync(token.ClusterId);
            using (var revokedResp = await http.GetAsync($"/v2/unhost/swarm-1/app/blobs/{blobDigest}", cts.Token))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, revokedResp.StatusCode);
            }
        }
        finally
        {
            await cts.CancelAsync();
            try { await running; } catch (OperationCanceledException) { }
        }
    }

    private static async Task<GitBuildResponse> WaitForBuildTerminalAsync(HttpClient client, string url)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var build = (await client.GetFromJsonAsync<GitBuildResponse>(url, JsonOptions))!;
            if (build.Status is "succeeded" or "failed" or "canceled")
                return build;
            await Task.Delay(50);
        }
        throw new TimeoutException("Timed out waiting for Git build to finish.");
    }

    private sealed class FakeInternalRegistryProvisioner(Uri? endpoint = null) : IInternalRegistryProvisioner
    {
        private readonly Uri _endpoint = endpoint ?? new Uri("http://127.0.0.1:5050/");
        public bool Provisioned { get; private set; } = endpoint is not null;
        public bool Running { get; private set; } = endpoint is not null;
        public bool SimulateDockerUnavailable { get; set; }
        public int EnsureCount { get; private set; }
        public int GcRunCount { get; private set; }
        public InternalRegistryContainerSpec? LastSpec { get; private set; }
        public List<InternalRegistryContainerSpec> RecordedSpecs { get; } = [];

        public Task<InternalRegistryContainerStatus> EnsureProvisionedAsync(
            InternalRegistryContainerSpec spec, CancellationToken cancellationToken)
        {
            EnsureCount++;
            LastSpec = spec;
            RecordedSpecs.Add(spec);
            Provisioned = true;
            Running = true;
            return Task.FromResult(new InternalRegistryContainerStatus(
                Provisioned: true,
                Running: true,
                State: "running",
                ContainerId: "fake-reg-container",
                Image: spec.Image,
                BoundLocalPort: spec.LocalPort,
                InternalApiEndpoint: _endpoint,
                DiskUsageBytes: 1024 * 1024,
                Error: null));
        }

        public Task<InternalRegistryContainerStatus> GetStatusAsync(
            int configuredLocalPort, bool includeDiskUsage, CancellationToken cancellationToken)
        {
            if (SimulateDockerUnavailable)
            {
                return Task.FromResult(new InternalRegistryContainerStatus(
                    false, false, "docker_unavailable", null, null, null, null, null, "Local Docker Engine is unavailable."));
            }

            if (!Provisioned)
            {
                return Task.FromResult(new InternalRegistryContainerStatus(
                    false, false, "not_provisioned", null, null, null, null, null, null));
            }

            return Task.FromResult(new InternalRegistryContainerStatus(
                Provisioned: true,
                Running: Running,
                State: Running ? "running" : "stopped",
                ContainerId: "fake-reg-container",
                Image: "registry:2",
                BoundLocalPort: configuredLocalPort,
                InternalApiEndpoint: Running ? _endpoint : null,
                DiskUsageBytes: includeDiskUsage && Running ? 1024 * 1024 : null,
                Error: Running ? null : "Stopped"));
        }

        public Task<InternalRegistryGarbageCollectResult> RunGarbageCollectAsync(CancellationToken cancellationToken)
        {
            GcRunCount++;
            return Task.FromResult(new InternalRegistryGarbageCollectResult(0, "0 blobs eligible for deletion", 2 * 1024 * 1024, 1024 * 1024));
        }

        public Task StopIfProvisionedAsync(CancellationToken cancellationToken)
        {
            Running = false;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeInternalRegistryClient : IInternalRegistryClient
    {
        private readonly Dictionary<string, Dictionary<string, string>> _tagsByRepo = new(StringComparer.Ordinal);
        public List<(string Repo, string Digest)> DeletedManifests { get; } = [];

        public void SeedTag(string repo, string tag, string digest)
        {
            if (!_tagsByRepo.TryGetValue(repo, out var tags))
            {
                tags = new Dictionary<string, string>(StringComparer.Ordinal);
                _tagsByRepo[repo] = tags;
            }
            tags[tag] = digest;
        }

        public Task<InternalRegistryProbeResult> ProbeAsync(Uri endpoint, string username, string password, CancellationToken cancellationToken) =>
            Task.FromResult(new InternalRegistryProbeResult(true, null));

        public Task<string[]> ListRepositoriesAsync(Uri endpoint, string username, string password, CancellationToken cancellationToken) =>
            Task.FromResult(_tagsByRepo.Keys.ToArray());

        public Task<string[]> ListTagsAsync(Uri endpoint, string username, string password, string repository, CancellationToken cancellationToken) =>
            Task.FromResult(_tagsByRepo.TryGetValue(repository, out var tags) ? tags.Keys.ToArray() : []);

        public Task<InternalRegistryManifestInfo?> HeadManifestAsync(Uri endpoint, string username, string password, string repository, string reference, CancellationToken cancellationToken)
        {
            if (_tagsByRepo.TryGetValue(repository, out var tags) && tags.TryGetValue(reference, out var digest))
                return Task.FromResult<InternalRegistryManifestInfo?>(new InternalRegistryManifestInfo(digest, 512));
            return Task.FromResult<InternalRegistryManifestInfo?>(null);
        }

        public Task<bool> DeleteManifestAsync(Uri endpoint, string username, string password, string repository, string digest, CancellationToken cancellationToken)
        {
            DeletedManifests.Add((repository, digest));
            if (_tagsByRepo.TryGetValue(repository, out var tags))
            {
                foreach (var key in tags.Where(kv => kv.Value == digest).Select(kv => kv.Key).ToArray())
                    tags.Remove(key);
            }
            return Task.FromResult(true);
        }

        public Task<HttpResponseMessage> SendReadOnlyProxyAsync(
            Uri endpoint, string method, string pathAndQuery, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class StubGitCloner : IGitRepositoryCloner
    {
        public Task<string> CloneAndResolveCommitAsync(
            GitCloneRequest request, Func<string, Task> onLogLine, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(request.DestinationDirectory);
            File.WriteAllText(Path.Combine(request.DestinationDirectory, "Dockerfile"), "FROM scratch\n");
            return Task.FromResult("0123456789abcdef0123456789abcdef01234567");
        }
    }

    private sealed class RecordingImageBuilder : IImageBuilder
    {
        public bool IsConfigured => true;
        public string Mode => "local-docker";
        public string? LastPushedRepository { get; private set; }
        public string? LastPushAuthHeader { get; private set; }
        public string? LastBuildRegistryConfigHeader { get; private set; }
        public string NextPushDigest { get; set; } = DockerApiTests.ImageDigest;

        public Task<BuilderStatusResponse> GetStatusAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new BuilderStatusResponse(true, true, Mode, "28.5.0", null));

        public Task BuildImageAsync(
            Stream tarContext, string dockerfilePath, string imageTag, Dictionary<string, string>? labels,
            string? registryConfigHeader, Func<string, Task> onLogLine, CancellationToken cancellationToken)
        {
            LastBuildRegistryConfigHeader = registryConfigHeader;
            return onLogLine($"Built {imageTag}");
        }

        public async Task<string> PushImageAsync(
            string repository, string tag, string? registryAuthHeader, Func<string, Task> onLogLine, CancellationToken cancellationToken)
        {
            LastPushedRepository = repository;
            LastPushAuthHeader = registryAuthHeader;
            await onLogLine($"Pushed {repository}:{tag}");
            return NextPushDigest;
        }

        public Task RemoveImageTagAsync(string imageTag, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class LocalStubOciRegistry : IAsyncDisposable
    {
        private static readonly JsonSerializerOptions DockerJson = new();
        private readonly WebApplication _app;
        public Uri BaseUri { get; }

        private LocalStubOciRegistry(WebApplication app, Uri baseUri)
        {
            _app = app;
            BaseUri = baseUri;
        }

        public static async Task<LocalStubOciRegistry> StartAsync(
            byte[] blob, string digest, ConcurrentQueue<string> seenAuthHeaders)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();

            app.MapMethods("/v2/{**rest}", ["GET", "HEAD"], async (HttpContext ctx) =>
            {
                if (ctx.Request.Headers.TryGetValue("Authorization", out var auth))
                    seenAuthHeaders.Enqueue(auth.ToString());

                ctx.Response.Headers["Docker-Distribution-Api-Version"] = "registry/2.0";
                ctx.Response.Headers["Docker-Content-Digest"] = digest;
                ctx.Response.ContentType = "application/octet-stream";
                ctx.Response.ContentLength = blob.Length;
                if (HttpMethods.IsGet(ctx.Request.Method))
                {
                    await ctx.Response.Body.WriteAsync(blob, ctx.RequestAborted);
                }
            });

            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            return new LocalStubOciRegistry(app, new Uri(address));
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed class TestInternalRegistryGrpcServer : IAsyncDisposable
    {
        private static readonly JsonSerializerOptions DockerJson = new();
        private readonly WebApplication _app;
        private readonly TempDirectory _dir;
        public string GrpcUrl { get; }
        public AgentSessionRegistry Sessions { get; }
        public string CaFingerprint { get; }
        public string CaBase64 { get; }

        private TestInternalRegistryGrpcServer(
            WebApplication app, TempDirectory dir, string grpcUrl,
            AgentSessionRegistry sessions, string caFingerprint, string caBase64)
        {
            _app = app;
            _dir = dir;
            GrpcUrl = grpcUrl;
            Sessions = sessions;
            CaFingerprint = caFingerprint;
            CaBase64 = caBase64;
        }

        public static async Task<TestInternalRegistryGrpcServer> StartAsync(IInternalRegistryProvisioner provisioner)
        {
            var dir = new TempDirectory();
            var ca = new AgentCertificateAuthority(dir.Path);
            var sessions = new AgentSessionRegistry();
            var (fingerprint, caRaw) = ca.ExportActiveCaMaterial();

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton(ca);
            builder.Services.AddSingleton(sessions);
            builder.Services.AddSingleton<InternalRegistryCoordinator>();
            builder.Services.AddSingleton(new InternalRegistryOptions { GcCheckInterval = TimeSpan.Zero });
            builder.Services.AddSingleton<IInternalRegistrySecretProtector, PassThroughSecretProtector>();
            builder.Services.AddSingleton<IInternalRegistryClient, InternalRegistryClient>();
            builder.Services.AddSingleton(provisioner);
            builder.Services.AddScoped<InternalRegistryService>();
            var connStr = builder.Services.AddUnhostDatabase(dir.Path);
            builder.Services.AddGrpc();

            builder.WebHost.ConfigureKestrel(k =>
            {
                k.Listen(IPAddress.Loopback, 0, listen =>
                {
                    listen.Protocols = HttpProtocols.Http2;
                    listen.UseHttps(https =>
                    {
                        https.ServerCertificateSelector = (_, _) => ca.ServerCertificate;
                        https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
                        https.ClientCertificateValidation = (_, _, _) => true;
                    });
                });
            });

            var app = builder.Build();
            SqliteMigrations.Apply(connStr);
            app.MapGrpcService<AgentControlGrpcService>();
            await app.StartAsync();

            // Seed internal registry config row so OpenProxyReadStreamAsync finds Enabled=true.
            using (var scope = app.Services.CreateScope())
            {
                _ = await scope.ServiceProvider.GetRequiredService<InternalRegistryService>()
                    .GetOrCreateConfigAsync(CancellationToken.None);
            }

            var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            return new TestInternalRegistryGrpcServer(app, dir, url, sessions, fingerprint, Convert.ToBase64String(caRaw));
        }

        public async Task<IssuedJoinToken> CreateTokenAsync()
        {
            using var scope = _app.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
            return await store.CreateTokenAsync("remote-proxy-test", cancellationToken: CancellationToken.None);
        }

        public async Task RevokeAsync(string clusterId)
        {
            using var scope = _app.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
            await store.RevokeClusterAsync(clusterId, CancellationToken.None);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            _dir.Dispose();
        }

        private sealed class PassThroughSecretProtector : IInternalRegistrySecretProtector
        {
            public string Protect(string plaintext) => plaintext;
            public string Unprotect(string ciphertext) => ciphertext;
        }
    }

    private sealed class MockInternalSwarmEngine : IAsyncDisposable
    {
        private static readonly JsonSerializerOptions DockerJson = new();
        private readonly WebApplication _app;
        private readonly string _dir;
        public string SocketPath { get; }
        public string? DistributionRegistryAuth { get; private set; }
        public string? CreateRegistryAuth { get; private set; }
        public string NextDistributionDigest { get; set; } = DockerApiTests.ImageDigest;
        public bool SwarmLocked { get; set; }
        public List<(string ServiceId, string? RegistryAuth, string? RegistryAuthFrom, string? Image)> UpdateRequests { get; } = [];
        private JsonElement? _createdServiceSpec;
        private readonly Dictionary<string, (ulong Version, JsonElement Spec, JsonElement? PreviousSpec)> _servicesById = new(StringComparer.Ordinal);
        private bool _ingressCreated;

        public ulong GetServiceVersion(string serviceId) => _servicesById[serviceId].Version;

        public void SeedLiveServiceWithPreviousSpec(string serviceId, string name, string image, string previousImage)
        {
            var spec = JsonSerializer.SerializeToElement(new
            {
                Name = name,
                Labels = new Dictionary<string, string> { ["unhost.application"] = "true" },
                TaskTemplate = new { ContainerSpec = new { Image = image } }
            }, DockerJson);
            var previousSpec = JsonSerializer.SerializeToElement(new
            {
                Name = name,
                Labels = new Dictionary<string, string> { ["unhost.application"] = "true" },
                TaskTemplate = new { ContainerSpec = new { Image = previousImage } }
            }, DockerJson);
            _servicesById[serviceId] = (1UL, spec, previousSpec);
        }

        private MockInternalSwarmEngine(WebApplication app, string dir, string socketPath)
        {
            _app = app;
            _dir = dir;
            SocketPath = socketPath;
        }

        public static async Task<MockInternalSwarmEngine> StartAsync(string swarmId)
        {
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "unhost-intreg-sock-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var socketPath = System.IO.Path.Combine(dir, "docker.sock");

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.ListenUnixSocket(socketPath));
            var app = builder.Build();
            var instance = new MockInternalSwarmEngine(app, dir, socketPath);

            app.MapGet("/version", () => Results.Json(new { Version = "28.5.0", ApiVersion = "1.47", MinAPIVersion = "1.42" }, DockerJson));
            app.MapGet("/config/", (HttpResponse resp) =>
            {
                resp.Headers.ETag = "\"1\"";
                return Results.Json(new { admin = new { config = new { persist = true } }, apps = new { http = new { servers = new { } } } });
            });

            var api = app.MapGroup("/v1.47");
            api.MapGet("/info", () => Results.Json(new
            {
                ServerVersion = "28.5.0",
                Swarm = new { LocalNodeState = "active", ControlAvailable = true, NodeID = "node-mgr-1" }
            }, DockerJson));
            api.MapGet("/swarm", () => Results.Json(new
            {
                ID = swarmId,
                JoinTokens = new { Worker = "SWMTKN-1-worker", Manager = "SWMTKN-1-manager" }
            }, DockerJson));
            api.MapGet("/nodes", () => Results.Json(new[]
            {
                new
                {
                    ID = "node-mgr-1",
                    Spec = new { Role = "manager", Availability = "active" },
                    Description = new { Hostname = "mgr-1" },
                    Status = new { State = "ready" },
                    ManagerStatus = new { Addr = "127.0.0.1:2377" }
                }
            }, DockerJson));
            api.MapGet("/networks/unhost-ingress", () =>
                instance._ingressCreated
                    ? Results.Json(new { Id = "net-ingress-1", Name = "unhost-ingress", Driver = "overlay", Scope = "swarm", Labels = new Dictionary<string, string> { ["unhost.ingress.swarm"] = swarmId } }, DockerJson)
                    : Results.NotFound());
            api.MapPost("/networks/create", () =>
            {
                instance._ingressCreated = true;
                return Results.Json(new { Id = "net-ingress-1" }, DockerJson);
            });
            api.MapGet("/volumes/{name}", (string name) =>
                Results.Json(new
                {
                    Name = name,
                    Driver = "local",
                    Labels = name == "unhost-caddy-admin"
                        ? new Dictionary<string, string> { ["unhost.ingress.admin"] = "true" }
                        : new Dictionary<string, string> { ["unhost.ingress.swarm"] = swarmId }
                }, DockerJson));
            api.MapPost("/volumes/create", async (HttpRequest req) =>
            {
                using var doc = await JsonDocument.ParseAsync(req.Body);
                var name = doc.RootElement.GetProperty("Name").GetString()!;
                return Results.Json(new
                {
                    Name = name,
                    Driver = "local",
                    Labels = name == "unhost-caddy-admin"
                        ? new Dictionary<string, string> { ["unhost.ingress.admin"] = "true" }
                        : new Dictionary<string, string> { ["unhost.ingress.swarm"] = swarmId }
                }, DockerJson);
            });
            api.MapGet("/distribution/{**path}", (HttpRequest req) =>
            {
                instance.DistributionRegistryAuth = req.Headers["X-Registry-Auth"].ToString();
                return Results.Json(new
                {
                    Descriptor = new { digest = instance.NextDistributionDigest, mediaType = "application/vnd.oci.image.manifest.v1+json", size = 512 },
                    Platforms = new[] { new { architecture = "amd64", os = "linux" } }
                }, DockerJson);
            });
            api.MapGet("/services", () =>
            {
                if (instance.SwarmLocked)
                {
                    return Results.Json(
                        new { message = "Swarm is encrypted and needs to be unlocked before it can be used." },
                        DockerJson,
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }

                var list = new List<object>();
                foreach (var kv in instance._servicesById)
                {
                    list.Add(new
                    {
                        ID = kv.Key,
                        Version = new { Index = kv.Value.Version },
                        Spec = kv.Value.Spec,
                        PreviousSpec = kv.Value.PreviousSpec,
                        ServiceStatus = new { RunningTasks = 1UL, DesiredTasks = 1UL }
                    });
                }
                return Results.Json(list, DockerJson);
            });
            api.MapGet("/services/{id}", (string id) =>
            {
                if (instance._servicesById.TryGetValue(id, out var entry))
                {
                    return Results.Json(new
                    {
                        ID = id,
                        Version = new { Index = entry.Version },
                        Spec = entry.Spec,
                        PreviousSpec = entry.PreviousSpec,
                        ServiceStatus = new { RunningTasks = 1UL, DesiredTasks = 1UL }
                    }, DockerJson);
                }
                var byName = instance._servicesById.FirstOrDefault(kv =>
                    kv.Value.Spec.TryGetProperty("Name", out var n) && string.Equals(n.GetString(), id, StringComparison.Ordinal));
                if (!string.IsNullOrEmpty(byName.Key))
                {
                    return Results.Json(new
                    {
                        ID = byName.Key,
                        Version = new { Index = byName.Value.Version },
                        Spec = byName.Value.Spec,
                        PreviousSpec = byName.Value.PreviousSpec,
                        ServiceStatus = new { RunningTasks = 1UL, DesiredTasks = 1UL }
                    }, DockerJson);
                }
                return Results.NotFound();
            });
            api.MapPost("/services/create", async (HttpRequest req) =>
            {
                using var doc = await JsonDocument.ParseAsync(req.Body);
                var cloned = doc.RootElement.Clone();
                var name = cloned.GetProperty("Name").GetString()!;
                var id = name == SwarmIngress.IngressName ? "svc-caddy-1" : "service-int-1";
                instance._servicesById[id] = (1UL, cloned, null);
                if (id != "svc-caddy-1")
                {
                    instance._createdServiceSpec = cloned;
                    instance.CreateRegistryAuth = req.Headers["X-Registry-Auth"].ToString();
                }
                return Results.Json(new { ID = id }, DockerJson);
            });
            api.MapPost("/services/{id}/update", async (string id, HttpRequest req) =>
            {
                if (!instance._servicesById.TryGetValue(id, out var existing))
                    return Results.NotFound();
                using var doc = await JsonDocument.ParseAsync(req.Body);
                var cloned = doc.RootElement.Clone();
                var auth = req.Headers.TryGetValue("X-Registry-Auth", out var authVal) ? authVal.ToString() : null;
                var authFrom = req.Query.TryGetValue("registryAuthFrom", out var authFromVal) ? authFromVal.ToString() : null;
                string? updatedImage = null;
                if (cloned.TryGetProperty("TaskTemplate", out var tt) &&
                    tt.TryGetProperty("ContainerSpec", out var cs) &&
                    cs.TryGetProperty("Image", out var img))
                {
                    updatedImage = img.GetString();
                }
                instance.UpdateRequests.Add((id, string.IsNullOrEmpty(auth) ? null : auth, string.IsNullOrEmpty(authFrom) ? null : authFrom, updatedImage));
                instance._servicesById[id] = (existing.Version + 1, cloned, existing.Spec);
                return Results.Json(new { Warnings = Array.Empty<string>() }, DockerJson);
            });
            api.MapGet("/tasks", () =>
            {
                var tasks = instance._servicesById.Keys.Select(id => new
                {
                    ID = "task-" + id,
                    ServiceID = id,
                    NodeID = "node-mgr-1",
                    DesiredState = "running",
                    Status = new { State = "running", Message = "started" }
                }).ToArray();
                return Results.Json(tasks, DockerJson);
            });
            api.MapGet("/secrets", () => Results.Json(Array.Empty<object>(), DockerJson));

            await app.StartAsync();
            return instance;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "unhost-intreg-test-" + Guid.NewGuid().ToString("N"));
        public TempDirectory() => Directory.CreateDirectory(Path);
        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch { }
        }
    }
}
