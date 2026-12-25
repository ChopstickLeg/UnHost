using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Unhost.Application;
using Unhost.Application.Models.DTO.Response;
using Unhost.Docker.Models;
using Unhost.Registry;

namespace Unhost.Tests.Integration;

[Trait("Category", "Integration")]
public sealed class GitBuildsApiTests
{
    private const string SwarmId = "swarm-git-builds-test";
    private const string DigestV1 = "sha256:1111111111111111111111111111111111111111111111111111111111111111";
    private const string DigestV2 = "sha256:2222222222222222222222222222222222222222222222222222222222222222";
    private const string DigestV3 = "sha256:3333333333333333333333333333333333333333333333333333333333333333";

    [Fact]
    public async Task BuilderStatus_ReportsConfiguredDedicatedBuilderAndDisabledBuilder()
    {
        await using var builderEngine = await MockBuilderDockerEngine.StartAsync();
        using var enabledFactory = new ApiFactory
        {
            DockerSocketPath = builderEngine.SocketPath,
            BuilderDockerHost = $"unix://{builderEngine.SocketPath}",
            BuilderEnabled = true
        };
        using var enabledClient = enabledFactory.NewClient();
        await SignInAsync(enabledClient);

        using var statusResponse = await enabledClient.GetAsync("/api/builder");
        Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
        var status = await statusResponse.Content.ReadFromJsonAsync<BuilderStatusResponse>(JsonOptions);
        Assert.True(status!.Configured);
        Assert.True(status.Reachable);
        Assert.Equal("dedicated-docker", status.Mode);
        Assert.Equal("28.5.0", status.EngineVersion);

        using var disabledFactory = new ApiFactory { BuilderEnabled = false };
        using var disabledClient = disabledFactory.NewClient();
        await SignInAsync(disabledClient);

        using var disabledResponse = await disabledClient.GetAsync("/api/builder");
        Assert.Equal(HttpStatusCode.OK, disabledResponse.StatusCode);
        var disabledStatus = await disabledResponse.Content.ReadFromJsonAsync<BuilderStatusResponse>(JsonOptions);
        Assert.False(disabledStatus!.Configured);
        Assert.False(disabledStatus.Reachable);
        Assert.Equal("disabled", disabledStatus.Mode);
    }

    [Fact]
    public async Task GitBuild_PublicAndPrivateRepos_SeparateBuilder_CommitBuild_FailureIsolation_AndSecretRedaction()
    {
        // Spin up a REAL local Git Smart HTTP server with both a public repo and an authenticated private repo.
        await using var gitServer = await LocalGitHttpServer.StartAsync(
            privateUsername: "git-deploy-user",
            privateToken: "ghp_VerySecretGitToken_987654321!");

        // Spin up TWO distinct Docker engines: one for the Swarm cluster, one for the dedicated builder!
        await using var swarmEngine = await MockSwarmDockerEngine.StartAsync(SwarmId);
        await using var builderEngine = await MockBuilderDockerEngine.StartAsync();
        builderEngine.NextDigest = DigestV1;
        swarmEngine.RegisterDigest("localhost:5000/team/demo", DigestV1);
        swarmEngine.RegisterDigest("localhost:5000/team/demo", DigestV2);
        swarmEngine.RegisterDigest("localhost:5000/team/demo", DigestV3);

        var registryValidator = new StubRegistryValidator();
        using var factory = new ApiFactory
        {
            DockerSocketPath = swarmEngine.SocketPath,
            CaddyAdminSocketPath = swarmEngine.SocketPath,
            BuilderDockerHost = $"unix://{builderEngine.SocketPath}",
            RegistryValidator = registryValidator
        };
        using var client = factory.NewClient();
        await SignInAsync(client);

        // Import the local Swarm cluster.
        using var importResponse = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, importResponse.StatusCode);

        // Create a saved private registry credential.
        const string registrySecret = "reg_SuperSecretRegistryPass_12345!";
        using var createReg = await client.PostAsJsonAsync("/api/registries", new
        {
            name = "Local Registry",
            serverAddress = "http://localhost:5000",
            username = "registry-pusher",
            secret = registrySecret
        });
        Assert.Equal(HttpStatusCode.Created, createReg.StatusCode);
        var registry = (await createReg.Content.ReadFromJsonAsync<RegistryCredentialResponse>(JsonOptions))!;

        // 1. Deploy a brand-new application from the PRIVATE Git repository on branch 'main'.
        using var deployPrivate = await client.PostAsJsonAsync($"/api/docker/git-builds/deploy?swarmId={SwarmId}", new
        {
            name = "demo-app",
            kind = "web",
            replicas = 2,
            repositoryUrl = gitServer.PrivateRepoUrl,
            gitRef = "main",
            dockerfilePath = "Dockerfile",
            buildContext = ".",
            targetRepository = "localhost:5000/team/demo",
            registryCredentialId = registry.Id,
            gitUsername = gitServer.PrivateUsername,
            gitToken = gitServer.PrivateToken,
            environmentVariables = new[] { new { name = "APP_ENV", value = "staging" } }
        });
        Assert.Equal(HttpStatusCode.Accepted, deployPrivate.StatusCode);
        var initialBuildJson = await deployPrivate.Content.ReadAsStringAsync();
        Assert.DoesNotContain(gitServer.PrivateToken, initialBuildJson, StringComparison.Ordinal);
        Assert.DoesNotContain(registrySecret, initialBuildJson, StringComparison.Ordinal);
        var startedBuild = JsonSerializer.Deserialize<GitBuildResponse>(initialBuildJson, JsonOptions)!;

        // Stream live SSE progress and logs until completion.
        var (sseEvents, finishedBuild) = await ReadBuildStreamAsync(client, SwarmId, startedBuild.Id);
        Assert.NotNull(finishedBuild);
        Assert.Equal("succeeded", finishedBuild!.Status);
        Assert.Equal("completed", finishedBuild.CurrentStage);
        Assert.Null(finishedBuild.FailedStage);
        Assert.Equal(gitServer.MainCommitSha, finishedBuild.ResolvedCommit);
        Assert.Equal(DigestV1, finishedBuild.ImageDigest);
        Assert.Equal($"localhost:5000/team/demo@{DigestV1}", finishedBuild.ImageReference);
        Assert.False(string.IsNullOrWhiteSpace(finishedBuild.ServiceId));
        Assert.Contains(sseEvents, e => e.Event == "snapshot");
        Assert.Contains(sseEvents, e => e.Event == "done");

        // Verify SSE JSON payloads are camelCase (matching frontend parser expectations).
        var snapshotEvent = sseEvents.First(e => e.Event == "snapshot");
        Assert.Contains("\"id\":", snapshotEvent.Data, StringComparison.Ordinal);
        Assert.Contains("\"currentStage\":", snapshotEvent.Data, StringComparison.Ordinal);
        Assert.DoesNotContain("\"Id\":", snapshotEvent.Data, StringComparison.Ordinal);
        var doneEvent = sseEvents.First(e => e.Event == "done");
        Assert.Contains("\"resolvedCommit\":", doneEvent.Data, StringComparison.Ordinal);
        Assert.DoesNotContain("\"ResolvedCommit\":", doneEvent.Data, StringComparison.Ordinal);
        if (sseEvents.FirstOrDefault(e => e.Event == "log") is { Event: "log", Data: var logData })
        {
            Assert.Contains("\"stage\":", logData, StringComparison.Ordinal);
            Assert.Contains("\"text\":", logData, StringComparison.Ordinal);
            Assert.DoesNotContain("\"Stage\":", logData, StringComparison.Ordinal);
        }

        // Verify neither Git nor Registry secrets appear anywhere in SSE, persisted logs, or SQLite plaintext.
        var combinedSse = string.Join("\n", sseEvents.Select(e => e.Data));
        Assert.DoesNotContain(gitServer.PrivateToken, combinedSse, StringComparison.Ordinal);
        Assert.DoesNotContain(registrySecret, combinedSse, StringComparison.Ordinal);
        Assert.DoesNotContain(gitServer.PrivateToken, finishedBuild.Logs, StringComparison.Ordinal);
        Assert.DoesNotContain(registrySecret, finishedBuild.Logs, StringComparison.Ordinal);

        // Verify build and push ran EXCLUSIVELY on the dedicated builder engine, and deploy ran on Swarm with pull auth!
        Assert.Equal(1, builderEngine.BuildCount);
        Assert.Equal(1, builderEngine.PushCount);
        Assert.Equal(1, builderEngine.UntagCount);
        Assert.Equal(0, swarmEngine.BuildCount);
        Assert.Equal(0, swarmEngine.PushCount);
        Assert.Equal($"localhost:5000/team/demo@{DigestV1}", swarmEngine.CurrentServiceImage("demo-app"));
        Assert.NotNull(swarmEngine.LastServiceAuthHeader);

        // Verify Git secret is encrypted in SQLite and never returned by API.
        var dbPath = Path.Combine(factory.DataDirectory, "unhost.db");
        string storedGitCiphertext;
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT EncryptedGitSecret FROM ApplicationGitSources WHERE SwarmId = $s AND ApplicationName = $n";
            cmd.Parameters.AddWithValue("$s", SwarmId);
            cmd.Parameters.AddWithValue("$n", "demo-app");
            storedGitCiphertext = (string)(await cmd.ExecuteScalarAsync())!;
        }
        Assert.NotEqual(gitServer.PrivateToken, storedGitCiphertext);
        Assert.DoesNotContain(gitServer.PrivateToken, storedGitCiphertext, StringComparison.Ordinal);

        using var inspectApp = await client.GetAsync($"/api/docker/service/{finishedBuild.ServiceId}?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.OK, inspectApp.StatusCode);
        var inspectJson = await inspectApp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(gitServer.PrivateToken, inspectJson, StringComparison.Ordinal);
        Assert.DoesNotContain(storedGitCiphertext, inspectJson, StringComparison.Ordinal);
        var inspected = JsonSerializer.Deserialize<ServiceListItemResponse>(inspectJson, JsonOptions)!;
        Assert.NotNull(inspected.GitSource);
        Assert.True(inspected.GitSource!.HasGitCredentials);
        Assert.Equal(gitServer.PrivateUsername, inspected.GitSource.GitUsername);
        Assert.Equal($"localhost:5000/team/demo@{DigestV1}", inspected.Image);
        Assert.Equal(DigestV1, inspected.Digest);

        // 2. Build a specific historical COMMIT SHA (short SHA!) -> deploys DigestV2 while preserving env vars!
        builderEngine.NextDigest = DigestV2;
        var shortInitialSha = gitServer.FirstCommitSha[..10];
        using var triggerCommit = await client.PostAsJsonAsync(
            $"/api/docker/service/{finishedBuild.ServiceId}/builds?swarmId={SwarmId}",
            new { gitRef = shortInitialSha });
        Assert.Equal(HttpStatusCode.Accepted, triggerCommit.StatusCode);
        var commitBuild = (await triggerCommit.Content.ReadFromJsonAsync<GitBuildResponse>(JsonOptions))!;
        var (_, commitDone) = await ReadBuildStreamAsync(client, SwarmId, commitBuild.Id);
        Assert.True(commitDone!.Status == "succeeded", $"Expected succeeded, got {commitDone.Status} ({commitDone.FailedStage}): {commitDone.ErrorMessage}\nLogs:\n{commitDone.Logs}");
        Assert.Equal(gitServer.FirstCommitSha, commitDone.ResolvedCommit);
        Assert.Equal(DigestV2, commitDone.ImageDigest);
        Assert.Equal($"localhost:5000/team/demo@{DigestV2}", swarmEngine.CurrentServiceImage("demo-app"));
        Assert.Contains("APP_ENV=staging", swarmEngine.CurrentServiceEnv("demo-app"));
        var versionBeforeFailures = swarmEngine.CurrentServiceVersion("demo-app");

        // 3. Failed CLONE (non-existent ref) leaves the running application untouched and reports failedStage='clone'.
        using var badClone = await client.PostAsJsonAsync(
            $"/api/docker/service/{finishedBuild.ServiceId}/builds?swarmId={SwarmId}",
            new { gitRef = "nonexistent-branch-xyz" });
        Assert.Equal(HttpStatusCode.Accepted, badClone.StatusCode);
        var badCloneStart = (await badClone.Content.ReadFromJsonAsync<GitBuildResponse>(JsonOptions))!;
        var (_, badCloneDone) = await ReadBuildStreamAsync(client, SwarmId, badCloneStart.Id);
        Assert.Equal("failed", badCloneDone!.Status);
        Assert.Equal("clone", badCloneDone.FailedStage);
        Assert.Null(badCloneDone.ResolvedCommit);
        Assert.DoesNotContain(gitServer.PrivateToken, badCloneDone.Logs, StringComparison.Ordinal);
        Assert.DoesNotContain(gitServer.PrivateToken, badCloneDone.ErrorMessage ?? "", StringComparison.Ordinal);
        Assert.Equal($"localhost:5000/team/demo@{DigestV2}", swarmEngine.CurrentServiceImage("demo-app"));
        Assert.Equal(versionBeforeFailures, swarmEngine.CurrentServiceVersion("demo-app"));

        // 4. Failed BUILD (builder returns build error, echoing secret to test redaction!) leaves running app untouched,
        //    records resolvedCommit, and reports failedStage='build'.
        builderEngine.FailNextBuildWith = $"Step 2/2 failed with leaked {gitServer.PrivateToken} and {registrySecret}";
        using var badBuild = await client.PostAsJsonAsync(
            $"/api/docker/service/{finishedBuild.ServiceId}/builds?swarmId={SwarmId}",
            new { gitRef = "main" });
        Assert.Equal(HttpStatusCode.Accepted, badBuild.StatusCode);
        var badBuildStart = (await badBuild.Content.ReadFromJsonAsync<GitBuildResponse>(JsonOptions))!;
        var (_, badBuildDone) = await ReadBuildStreamAsync(client, SwarmId, badBuildStart.Id);
        Assert.Equal("failed", badBuildDone!.Status);
        Assert.Equal("build", badBuildDone.FailedStage);
        Assert.Equal(gitServer.MainCommitSha, badBuildDone.ResolvedCommit);
        Assert.DoesNotContain(gitServer.PrivateToken, badBuildDone.Logs, StringComparison.Ordinal);
        Assert.DoesNotContain(registrySecret, badBuildDone.Logs, StringComparison.Ordinal);
        Assert.DoesNotContain(gitServer.PrivateToken, badBuildDone.ErrorMessage ?? "", StringComparison.Ordinal);
        Assert.DoesNotContain(registrySecret, badBuildDone.ErrorMessage ?? "", StringComparison.Ordinal);
        Assert.Equal($"localhost:5000/team/demo@{DigestV2}", swarmEngine.CurrentServiceImage("demo-app"));
        Assert.Equal(versionBeforeFailures, swarmEngine.CurrentServiceVersion("demo-app"));

        // 5. Failed PUSH (builder returns push auth error echoing secret) leaves running app untouched,
        //    records resolvedCommit, and reports failedStage='push'.
        builderEngine.FailNextPushWith = $"denied pushing with {registrySecret}";
        using var badPush = await client.PostAsJsonAsync(
            $"/api/docker/service/{finishedBuild.ServiceId}/builds?swarmId={SwarmId}",
            new { gitRef = "main" });
        Assert.Equal(HttpStatusCode.Accepted, badPush.StatusCode);
        var badPushStart = (await badPush.Content.ReadFromJsonAsync<GitBuildResponse>(JsonOptions))!;
        var (_, badPushDone) = await ReadBuildStreamAsync(client, SwarmId, badPushStart.Id);
        Assert.Equal("failed", badPushDone!.Status);
        Assert.Equal("push", badPushDone.FailedStage);
        Assert.Equal(gitServer.MainCommitSha, badPushDone.ResolvedCommit);
        Assert.DoesNotContain(registrySecret, badPushDone.Logs, StringComparison.Ordinal);
        Assert.DoesNotContain(registrySecret, badPushDone.ErrorMessage ?? "", StringComparison.Ordinal);
        Assert.Equal($"localhost:5000/team/demo@{DigestV2}", swarmEngine.CurrentServiceImage("demo-app"));
        Assert.Equal(versionBeforeFailures, swarmEngine.CurrentServiceVersion("demo-app"));

        // 6. Git source security: changing repo host without re-entering Git token is rejected with 400!
        using var hostSwap = await client.PutAsJsonAsync(
            $"/api/docker/service/{finishedBuild.ServiceId}/git-source?swarmId={SwarmId}",
            new
            {
                repositoryUrl = "https://attacker.example.com/steal.git",
                defaultRef = "main",
                dockerfilePath = "Dockerfile",
                buildContext = ".",
                targetRepository = "localhost:5000/team/demo",
                registryCredentialId = registry.Id
            });
        Assert.Equal(HttpStatusCode.BadRequest, hostSwap.StatusCode);

        // Switching to PUBLIC repository with clearGitCredentials=true works and builds without Git auth!
        using var switchPublic = await client.PutAsJsonAsync(
            $"/api/docker/service/{finishedBuild.ServiceId}/git-source?swarmId={SwarmId}",
            new
            {
                repositoryUrl = gitServer.PublicRepoUrl,
                defaultRef = "main",
                dockerfilePath = "Dockerfile",
                buildContext = ".",
                targetRepository = "localhost:5000/team/demo",
                registryCredentialId = registry.Id,
                clearGitCredentials = true
            });
        Assert.Equal(HttpStatusCode.OK, switchPublic.StatusCode);
        var publicSource = (await switchPublic.Content.ReadFromJsonAsync<ApplicationGitSourceResponse>(JsonOptions))!;
        Assert.False(publicSource.HasGitCredentials);
        Assert.Null(publicSource.GitUsername);

        builderEngine.NextDigest = DigestV3;
        using var publicBuild = await client.PostAsJsonAsync(
            $"/api/docker/service/{finishedBuild.ServiceId}/builds?swarmId={SwarmId}",
            new { gitRef = "main" });
        Assert.Equal(HttpStatusCode.Accepted, publicBuild.StatusCode);
        var publicStart = (await publicBuild.Content.ReadFromJsonAsync<GitBuildResponse>(JsonOptions))!;
        var (_, publicDone) = await ReadBuildStreamAsync(client, SwarmId, publicStart.Id);
        Assert.Equal("succeeded", publicDone!.Status);
        Assert.Equal(gitServer.MainCommitSha, publicDone.ResolvedCommit);
        Assert.Equal(DigestV3, publicDone.ImageDigest);
        Assert.Equal($"localhost:5000/team/demo@{DigestV3}", swarmEngine.CurrentServiceImage("demo-app"));

        // 7. Build history contains all 6 builds in reverse chronological order.
        using var historyRes = await client.GetAsync($"/api/docker/service/{finishedBuild.ServiceId}/builds?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.OK, historyRes.StatusCode);
        var history = (await historyRes.Content.ReadFromJsonAsync<GitBuildSummaryResponse[]>(JsonOptions))!;
        Assert.Equal(6, history.Length);
        Assert.Equal("succeeded", history[0].Status);

        // 8. Cancel an in-flight build cleanly during build stage: reports 'canceled', releases slot, leaves running app untouched.
        var blockBuild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var buildEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        builderEngine.BlockNextBuild = blockBuild;
        builderEngine.BuildEntered = buildEntered;
        using var startCancelable = await client.PostAsJsonAsync(
            $"/api/docker/service/{finishedBuild.ServiceId}/builds?swarmId={SwarmId}",
            new { gitRef = "main" });
        Assert.Equal(HttpStatusCode.Accepted, startCancelable.StatusCode);
        var cancelableBuild = (await startCancelable.Content.ReadFromJsonAsync<GitBuildResponse>(JsonOptions))!;

        await buildEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var cancelRes = await client.PostAsync(
            $"/api/docker/git-builds/{cancelableBuild.Id}/cancel?swarmId={SwarmId}", null);
        Assert.Equal(HttpStatusCode.OK, cancelRes.StatusCode);
        blockBuild.TrySetResult();

        var (_, canceledDone) = await ReadBuildStreamAsync(client, SwarmId, cancelableBuild.Id);
        Assert.Equal("canceled", canceledDone!.Status);
        Assert.Equal("build", canceledDone.FailedStage);
        Assert.Equal($"localhost:5000/team/demo@{DigestV3}", swarmEngine.CurrentServiceImage("demo-app"));

        // Verify remote agent coordinator-only build endpoints enforce ownership (409 for unowned cluster)
        // and allow inspecting/canceling builds for an owned remote swarm even when the agent is offline.
        using var remoteUnowned = await client.GetAsync($"/api/agents/missing-cluster/docker/git-builds/{finishedBuild.Id}?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.Conflict, remoteUnowned.StatusCode);

        const string offlineClusterId = "offline-cluster-1";
        const string offlineSwarmId = "remote-swarm-offline";
        const string offlineBuildId = "remote-build-offline-1";
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            cmd.CommandText = """
                INSERT INTO LocalSwarms (Id, IsRemote) VALUES ($swarm, 1);
                INSERT INTO RemoteAgents (ClusterId, Label, Hostname, AgentVersion, ImageDigest, SwarmId, CertificateSerial, CertificateExpiresAt, EnrolledAt)
                VALUES ($cluster, 'offline-remote', 'remote-mgr', '0.1.0', '', $swarm, 'SER1', $exp, $now);
                INSERT INTO GitBuilds (Id, SwarmId, ApplicationName, ClusterId, RepositoryUrl, RequestedRef, DockerfilePath, BuildContext, TargetRepository, Status, CurrentStage, LogText, LogTruncated, CreatedAt)
                VALUES ($build, $swarm, 'remote-app', $cluster, 'https://example.com/repo.git', 'main', 'Dockerfile', '.', 'localhost:5000/remote-app', 'succeeded', 'completed', 'ok\n', 0, $now);
                """;
            cmd.Parameters.AddWithValue("$swarm", offlineSwarmId);
            cmd.Parameters.AddWithValue("$cluster", offlineClusterId);
            cmd.Parameters.AddWithValue("$build", offlineBuildId);
            cmd.Parameters.AddWithValue("$now", nowMs);
            cmd.Parameters.AddWithValue("$exp", nowMs + 86_400_000);
            await cmd.ExecuteNonQueryAsync();
        }

        using var remoteOfflineRead = await client.GetAsync($"/api/agents/{offlineClusterId}/docker/git-builds/{offlineBuildId}?swarmId={offlineSwarmId}");
        Assert.Equal(HttpStatusCode.OK, remoteOfflineRead.StatusCode);
        using var remoteOfflineCancel = await client.PostAsync($"/api/agents/{offlineClusterId}/docker/git-builds/{offlineBuildId}/cancel?swarmId={offlineSwarmId}", null);
        Assert.Equal(HttpStatusCode.OK, remoteOfflineCancel.StatusCode);

        // 9. Registry credential cannot be deleted while referenced by app or Git source (409),
        //    and removing the application frees the Git source & registry credential!
        using var delRegWhileUsed = await client.DeleteAsync($"/api/registries/{registry.Id}");
        Assert.Equal(HttpStatusCode.Conflict, delRegWhileUsed.StatusCode);

        using var removeApp = await client.DeleteAsync($"/api/docker/service/{finishedBuild.ServiceId}?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.NoContent, removeApp.StatusCode);

        // 10. Active new-app build protects its registry credential from deletion (409) AND remains cancelable
        //     even if the local Swarm manager becomes unavailable during the build!
        var blockNewApp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredNewApp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        builderEngine.BlockNextBuild = blockNewApp;
        builderEngine.BuildEntered = enteredNewApp;
        using var startProtected = await client.PostAsJsonAsync($"/api/docker/git-builds/deploy?swarmId={SwarmId}", new
        {
            name = "transient-app",
            kind = "worker",
            replicas = 1,
            repositoryUrl = gitServer.PublicRepoUrl,
            gitRef = "main",
            dockerfilePath = "Dockerfile",
            buildContext = ".",
            targetRepository = "localhost:5000/team/transient",
            registryCredentialId = registry.Id
        });
        Assert.Equal(HttpStatusCode.Accepted, startProtected.StatusCode);
        var protectedBuild = (await startProtected.Content.ReadFromJsonAsync<GitBuildResponse>(JsonOptions))!;
        await enteredNewApp.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Credential deletion must be blocked (409) while the active new-app build references it.
        using var delDuringActiveBuild = await client.DeleteAsync($"/api/registries/{registry.Id}");
        Assert.Equal(HttpStatusCode.Conflict, delDuringActiveBuild.StatusCode);

        // Simulate local Swarm manager unavailability: coordinator-only read and cancel must still succeed!
        swarmEngine.SimulateUnavailable = true;
        try
        {
            using var readWhileSwarmDown = await client.GetAsync($"/api/docker/git-builds/{protectedBuild.Id}?swarmId={SwarmId}");
            Assert.Equal(HttpStatusCode.OK, readWhileSwarmDown.StatusCode);
            using var cancelWhileSwarmDown = await client.PostAsync($"/api/docker/git-builds/{protectedBuild.Id}/cancel?swarmId={SwarmId}", null);
            Assert.Equal(HttpStatusCode.OK, cancelWhileSwarmDown.StatusCode);
            blockNewApp.TrySetResult();

            var (_, protectedCanceled) = await ReadBuildStreamAsync(client, SwarmId, protectedBuild.Id);
            Assert.Equal("canceled", protectedCanceled!.Status);
        }
        finally
        {
            swarmEngine.SimulateUnavailable = false;
        }

        // Once the new-app build terminates (canceled), completed history must NOT block deleting the credential.
        using var delRegAfter = await client.DeleteAsync($"/api/registries/{registry.Id}");
        Assert.Equal(HttpStatusCode.NoContent, delRegAfter.StatusCode);
    }

    private static async Task<(List<(string Event, string Data)> Events, GitBuildResponse? Final)> ReadBuildStreamAsync(
        HttpClient client, string swarmId, string buildId)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/docker/git-builds/{buildId}/stream?swarmId={swarmId}");
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var events = new List<(string Event, string Data)>();
        GitBuildResponse? finalBuild = null;

        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var currentEvent = "";
        var dataLines = new List<string>();
        while (await reader.ReadLineAsync(cts.Token) is { } line)
        {
            if (line.Length == 0)
            {
                if (currentEvent.Length > 0 && dataLines.Count > 0)
                {
                    var data = string.Join("\n", dataLines);
                    events.Add((currentEvent, data));
                    if (currentEvent == "done")
                    {
                        finalBuild = JsonSerializer.Deserialize<GitBuildResponse>(data, JsonOptions);
                        break;
                    }
                }
                currentEvent = "";
                dataLines.Clear();
            }
            else if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                currentEvent = line["event:".Length..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                dataLines.Add(line["data:".Length..].TrimStart());
            }
        }

        return (events, finalBuild);
    }

    private static async Task SignInAsync(HttpClient client)
    {
        using var setup = await client.PostAsJsonAsync("/api/auth/setup", new
        {
            email = "operator@example.com",
            password = "Strong-Password123!",
            bootstrapSecret = ApiFactory.BootstrapSecret
        });
        Assert.Equal(HttpStatusCode.Created, setup.StatusCode);

        using var login = await client.PostAsJsonAsync("/api/auth/login", new
        {
            email = "operator@example.com",
            password = "Strong-Password123!",
            isPersistent = false
        });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private sealed class StubRegistryValidator : IRegistryValidator
    {
        public Task<RegistryValidationOutcome> ValidateAsync(
            string serverAddress, string username, string secret, CancellationToken cancellationToken) =>
            Task.FromResult(new RegistryValidationOutcome(true, $"Validated {serverAddress}"));
    }

    private sealed class LocalGitHttpServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly string _rootDir;

        public string PublicRepoUrl { get; }
        public string PrivateRepoUrl { get; }
        public string PrivateUsername { get; }
        public string PrivateToken { get; }
        public string FirstCommitSha { get; }
        public string MainCommitSha { get; }

        private LocalGitHttpServer(
            WebApplication app,
            string rootDir,
            string publicRepoUrl,
            string privateRepoUrl,
            string privateUsername,
            string privateToken,
            string firstCommitSha,
            string mainCommitSha)
        {
            _app = app;
            _rootDir = rootDir;
            PublicRepoUrl = publicRepoUrl;
            PrivateRepoUrl = privateRepoUrl;
            PrivateUsername = privateUsername;
            PrivateToken = privateToken;
            FirstCommitSha = firstCommitSha;
            MainCommitSha = mainCommitSha;
        }

        public static async Task<LocalGitHttpServer> StartAsync(string privateUsername, string privateToken)
        {
            var rootDir = Path.Combine(Path.GetTempPath(), "unhost-git-server", Guid.NewGuid().ToString("N"));
            var workDir = Path.Combine(rootDir, "work");
            var bareDir = Path.Combine(rootDir, "repos");
            var publicBare = Path.Combine(bareDir, "public.git");
            var privateBare = Path.Combine(bareDir, "private.git");
            Directory.CreateDirectory(workDir);
            Directory.CreateDirectory(bareDir);

            await RunGitAsync(workDir, "init", "-b", "main");
            await RunGitAsync(workDir, "config", "user.email", "test@example.com");
            await RunGitAsync(workDir, "config", "user.name", "Test Author");
            await File.WriteAllTextAsync(Path.Combine(workDir, "Dockerfile"), "FROM scratch\nLABEL version=1\n");
            await RunGitAsync(workDir, "add", ".");
            await RunGitAsync(workDir, "commit", "-m", "Initial commit");
            var firstSha = (await RunGitAsync(workDir, "rev-parse", "HEAD")).Trim();

            await File.WriteAllTextAsync(Path.Combine(workDir, "Dockerfile"), "FROM scratch\nLABEL version=2\n");
            await RunGitAsync(workDir, "add", ".");
            await RunGitAsync(workDir, "commit", "-m", "Second commit");
            var mainSha = (await RunGitAsync(workDir, "rev-parse", "HEAD")).Trim();

            await RunGitAsync(rootDir, "clone", "--bare", workDir, publicBare);
            await RunGitAsync(publicBare, "config", "http.receivepack", "false");
            await RunGitAsync(publicBare, "update-server-info");

            await RunGitAsync(rootDir, "clone", "--bare", workDir, privateBare);
            await RunGitAsync(privateBare, "config", "http.receivepack", "false");
            await RunGitAsync(privateBare, "update-server-info");

            var expectedAuth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{privateUsername}:{privateToken}"));
            var gitExecPath = (await RunGitAsync(rootDir, "--exec-path")).Trim();
            var backendBinary = Path.Combine(gitExecPath, "git-http-backend");

            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();

            app.Map("/{**path}", async (HttpContext ctx) =>
            {
                var pathInfo = ctx.Request.Path.Value ?? "/";
                if (pathInfo.StartsWith("/private.git", StringComparison.Ordinal))
                {
                    var auth = ctx.Request.Headers.Authorization.ToString();
                    if (!string.Equals(auth, expectedAuth, StringComparison.Ordinal))
                    {
                        ctx.Response.StatusCode = 401;
                        ctx.Response.Headers.WWWAuthenticate = "Basic realm=\"PrivateGit\"";
                        return;
                    }
                }

                var psi = new ProcessStartInfo
                {
                    FileName = backendBinary,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                };
                psi.Environment["GIT_PROJECT_ROOT"] = bareDir;
                psi.Environment["GIT_HTTP_EXPORT_ALL"] = "1";
                psi.Environment["PATH_INFO"] = pathInfo;
                psi.Environment["REQUEST_METHOD"] = ctx.Request.Method;
                psi.Environment["QUERY_STRING"] = ctx.Request.QueryString.HasValue
                    ? ctx.Request.QueryString.Value![1..]
                    : string.Empty;
                if (!string.IsNullOrEmpty(ctx.Request.ContentType))
                    psi.Environment["CONTENT_TYPE"] = ctx.Request.ContentType;
                if (ctx.Request.ContentLength is { } len)
                    psi.Environment["CONTENT_LENGTH"] = len.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (ctx.Request.Headers.TryGetValue("Git-Protocol", out var gitProto))
                    psi.Environment["HTTP_GIT_PROTOCOL"] = gitProto.ToString();

                using var proc = Process.Start(psi)!;
                if (ctx.Request.Method == "POST")
                {
                    await ctx.Request.Body.CopyToAsync(proc.StandardInput.BaseStream, ctx.RequestAborted);
                }
                proc.StandardInput.Close();

                using var ms = new MemoryStream();
                await proc.StandardOutput.BaseStream.CopyToAsync(ms, ctx.RequestAborted);
                await proc.WaitForExitAsync(ctx.RequestAborted);

                var raw = ms.ToArray();
                var sep = FindHeaderBodySeparator(raw);
                var headerText = sep >= 0 ? Encoding.ASCII.GetString(raw, 0, sep) : string.Empty;
                var bodyOffset = sep >= 0 ? sep + 4 : 0;
                if (sep < 0)
                {
                    var lfSep = FindLfSeparator(raw);
                    if (lfSep >= 0)
                    {
                        headerText = Encoding.ASCII.GetString(raw, 0, lfSep);
                        bodyOffset = lfSep + 2;
                    }
                }

                var status = 200;
                foreach (var headerLine in headerText.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
                {
                    var colon = headerLine.IndexOf(':');
                    if (colon <= 0) continue;
                    var key = headerLine[..colon].Trim();
                    var val = headerLine[(colon + 1)..].Trim();
                    if (key.Equals("Status", StringComparison.OrdinalIgnoreCase))
                    {
                        if (int.TryParse(val.Split(' ')[0], out var parsed))
                            status = parsed;
                    }
                    else
                    {
                        ctx.Response.Headers[key] = val;
                    }
                }

                ctx.Response.StatusCode = status;
                await ctx.Response.Body.WriteAsync(raw.AsMemory(bodyOffset), ctx.RequestAborted);
            });

            await app.StartAsync();
            var baseUrl = app.Urls.Single().TrimEnd('/');
            return new LocalGitHttpServer(
                app,
                rootDir,
                $"{baseUrl}/public.git",
                $"{baseUrl}/private.git",
                privateUsername,
                privateToken,
                firstSha,
                mainSha);
        }

        private static int FindHeaderBodySeparator(byte[] data)
        {
            for (var i = 0; i <= data.Length - 4; i++)
            {
                if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                    return i;
            }
            return -1;
        }

        private static int FindLfSeparator(byte[] data)
        {
            for (var i = 0; i <= data.Length - 2; i++)
            {
                if (data[i] == '\n' && data[i + 1] == '\n')
                    return i;
            }
            return -1;
        }

        private static async Task<string> RunGitAsync(string workDir, params string[] args)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = workDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            using var p = Process.Start(psi)!;
            var stdout = await p.StandardOutput.ReadToEndAsync();
            var stderr = await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            if (p.ExitCode != 0)
                throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {stderr}");
            return stdout;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            try
            {
                if (Directory.Exists(_rootDir))
                    Directory.Delete(_rootDir, recursive: true);
            }
            catch { }
        }
    }

    private sealed class MockBuilderDockerEngine : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly string _dir;
        public string SocketPath { get; }
        public string NextDigest { get; set; } = DigestV1;
        public string? FailNextBuildWith { get; set; }
        public string? FailNextPushWith { get; set; }
        public TaskCompletionSource? BlockNextBuild { get; set; }
        public TaskCompletionSource? BuildEntered { get; set; }
        public int BuildCount { get; private set; }
        public int PushCount { get; private set; }
        public int UntagCount { get; private set; }

        private MockBuilderDockerEngine(WebApplication app, string dir, string socketPath)
        {
            _app = app;
            _dir = dir;
            SocketPath = socketPath;
        }

        public static async Task<MockBuilderDockerEngine> StartAsync()
        {
            var dir = Path.Combine(Path.GetTempPath(), "unhost-mock-builder", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var socketPath = Path.Combine(dir, "builder.sock");
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(k => k.ListenUnixSocket(socketPath));
            var app = builder.Build();
            var instance = new MockBuilderDockerEngine(app, dir, socketPath);

            app.MapGet("/version", () => Results.Text("""{"Version":"28.5.0","ApiVersion":"1.48","MinAPIVersion":"1.40"}""", "application/json"));

            app.MapPost("/v1.48/build", async (HttpContext ctx) =>
            {
                instance.BuildCount++;
                // Drain tar body so client write completes cleanly.
                await ctx.Request.Body.CopyToAsync(Stream.Null, ctx.RequestAborted);
                var entered = instance.BuildEntered;
                instance.BuildEntered = null;
                entered?.TrySetResult();
                var blocker = instance.BlockNextBuild;
                instance.BlockNextBuild = null;
                if (blocker is not null)
                {
                    await blocker.Task.WaitAsync(ctx.RequestAborted);
                }
                var fail = instance.FailNextBuildWith;
                instance.FailNextBuildWith = null;
                if (fail is not null)
                {
                    var errJson = JsonSerializer.Serialize(new { error = fail, errorDetail = new { code = 1, message = fail } });
                    return Results.Text($"{{\"stream\":\"Step 1/2 : FROM scratch\\n\"}}\n{errJson}\n", "application/json");
                }

                return Results.Text("""
                    {"stream":"Step 1/2 : FROM scratch\n"}
                    {"stream":"Step 2/2 : LABEL built=true\n"}
                    {"stream":"Successfully built abcdef123456\n"}
                    """, "application/json");
            });

            app.MapPost("/v1.48/images/{**rest}", (HttpContext ctx, string rest) =>
            {
                if (!rest.EndsWith("/push", StringComparison.Ordinal))
                    return Results.NotFound();

                instance.PushCount++;
                var fail = instance.FailNextPushWith;
                instance.FailNextPushWith = null;
                if (fail is not null)
                {
                    var errJson = JsonSerializer.Serialize(new { error = fail, errorDetail = new { message = fail } });
                    return Results.Text($"{{\"status\":\"Preparing\"}}\n{errJson}\n", "application/json");
                }

                var digest = instance.NextDigest;
                return Results.Text($$$"""
                    {"status":"The push refers to repository"}
                    {"status":"Pushed","id":"layer0"}
                    {"aux":{"Tag":"unhost","Digest":"{{{digest}}}","Size":123}}
                    """, "application/json");
            });

            app.MapDelete("/v1.48/images/{**rest}", () =>
            {
                instance.UntagCount++;
                return Results.Text("[]", "application/json");
            });

            await app.StartAsync();
            return instance;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { }
        }
    }

    private sealed class MockSwarmDockerEngine : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly string _dir;
        private readonly string _swarmId;
        private readonly ConcurrentDictionary<string, DockerServiceListItem> _servicesById = new(StringComparer.Ordinal);
        private readonly HashSet<string> _knownDigests = new(StringComparer.Ordinal);
        private ulong _versionCounter = 10;

        public string SocketPath { get; }
        public int BuildCount { get; private set; }
        public int PushCount { get; private set; }
        public string? LastServiceAuthHeader { get; private set; }
        public bool SimulateUnavailable { get; set; }

        private MockSwarmDockerEngine(WebApplication app, string dir, string socketPath, string swarmId)
        {
            _app = app;
            _dir = dir;
            SocketPath = socketPath;
            _swarmId = swarmId;
        }

        public void RegisterDigest(string repository, string digest) =>
            _knownDigests.Add($"{repository}@{digest}");

        public string? CurrentServiceImage(string name) =>
            _servicesById.Values.FirstOrDefault(s => s.Spec.Name == name)?.Spec.TaskTemplate?.ContainerSpec?.Image;

        public string[] CurrentServiceEnv(string name) =>
            _servicesById.Values.FirstOrDefault(s => s.Spec.Name == name)?.Spec.TaskTemplate?.ContainerSpec?.Env ?? [];

        public ulong? CurrentServiceVersion(string name) =>
            _servicesById.Values.FirstOrDefault(s => s.Spec.Name == name)?.Version?.Index;

        public static async Task<MockSwarmDockerEngine> StartAsync(string swarmId)
        {
            var dir = Path.Combine(Path.GetTempPath(), "unhost-mock-swarm", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var socketPath = Path.Combine(dir, "swarm.sock");
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(k => k.ListenUnixSocket(socketPath));
            var app = builder.Build();
            var instance = new MockSwarmDockerEngine(app, dir, socketPath, swarmId);

            app.MapGet("/version", () => Results.Text("""{"Version":"28.5.0","ApiVersion":"1.48","MinAPIVersion":"1.40"}""", "application/json"));
            app.MapGet("/v1.48/info", () => instance.SimulateUnavailable
                ? Results.StatusCode(503)
                : Results.Text("""{"ServerVersion":"28.5.0","Swarm":{"LocalNodeState":"active","ControlAvailable":true,"NodeID":"node-1"}}""", "application/json"));
            app.MapGet("/v1.48/swarm", () => instance.SimulateUnavailable
                ? Results.StatusCode(503)
                : Results.Text($$$"""{"ID":"{{{swarmId}}}"}""", "application/json"));
            app.MapGet("/v1.48/nodes", () => Results.Text("""[{"ID":"node-1","Description":{"Hostname":"mgr-1"},"Spec":{"Role":"manager","Availability":"active"},"Status":{"State":"ready"}}]""", "application/json"));

            // Track if build/push ever accidentally hits Swarm instead of dedicated builder.
            app.MapPost("/v1.48/build", () => { instance.BuildCount++; return Results.StatusCode(500); });
            app.MapPost("/v1.48/images/{**rest}", () => { instance.PushCount++; return Results.StatusCode(500); });

            // Ingress setup endpoints (no-op success for import).
            app.MapGet("/v1.48/networks/{name}", (string name) =>
                Results.Text($$$"""{"Id":"net-ingress","Name":"{{{name}}}","Driver":"overlay","Scope":"swarm","Labels":{"unhost.ingress.swarm":"{{{swarmId}}}"}}""", "application/json"));
            app.MapGet("/v1.48/volumes/{name}", (string name) =>
                Results.Text($$$"""{"Name":"{{{name}}}","Driver":"local","Labels":{"unhost.ingress.swarm":"{{{swarmId}}}","unhost.ingress.admin":"true"}}""", "application/json"));

            // Distribution inspect verifies pushed digest.
            app.MapGet("/v1.48/distribution/{**rest}", (string rest) =>
            {
                var image = Uri.UnescapeDataString(rest.EndsWith("/json", StringComparison.Ordinal) ? rest[..^5] : rest);
                if (!instance._knownDigests.Contains(image))
                    return Results.Json(new { message = $"manifest unknown: {image}" }, statusCode: 404);
                var digest = image[(image.IndexOf('@') + 1)..];
                return Results.Text($$$"""{"Descriptor":{"digest":"{{{digest}}}"}}""", "application/json");
            });

            app.MapGet("/v1.48/services", () =>
            {
                var all = instance._servicesById.Values.ToArray();
                return Results.Text(JsonSerializer.Serialize(all), "application/json");
            });

            app.MapGet("/v1.48/services/{id}", (string id) =>
            {
                var found = instance._servicesById.TryGetValue(id, out var svc)
                    ? svc
                    : instance._servicesById.Values.FirstOrDefault(s => s.Spec.Name == id);
                if (found is null) return Results.NotFound();
                return Results.Text(JsonSerializer.Serialize(found), "application/json");
            });

            app.MapPost("/v1.48/services/create", async (HttpContext ctx) =>
            {
                instance.LastServiceAuthHeader = ctx.Request.Headers["X-Registry-Auth"].FirstOrDefault();
                var spec = (await JsonSerializer.DeserializeAsync<DockerServiceSpec>(ctx.Request.Body))!;
                var id = "svc" + Guid.NewGuid().ToString("N")[..12];
                var ver = Interlocked.Increment(ref instance._versionCounter);
                var replicas = spec.Mode?.Replicated?.Replicas ?? 1;
                var item = new DockerServiceListItem(
                    id,
                    spec,
                    new DockerServiceVersion(ver),
                    new DockerServiceStatus(replicas, replicas),
                    null,
                    null);
                instance._servicesById[id] = item;
                return Results.Text($$$"""{"ID":"{{{id}}}"}""", "application/json");
            });

            app.MapPost("/v1.48/services/{id}/update", async (HttpContext ctx, string id) =>
            {
                if (!instance._servicesById.TryGetValue(id, out var existing))
                    return Results.NotFound();
                instance.LastServiceAuthHeader = ctx.Request.Headers["X-Registry-Auth"].FirstOrDefault();
                var spec = (await JsonSerializer.DeserializeAsync<DockerServiceSpec>(ctx.Request.Body))!;
                var ver = Interlocked.Increment(ref instance._versionCounter);
                var replicas = spec.Mode?.Replicated?.Replicas ?? 1;
                var updated = existing with
                {
                    Spec = spec,
                    Version = new DockerServiceVersion(ver),
                    ServiceStatus = new DockerServiceStatus(replicas, replicas),
                    PreviousSpec = existing.Spec
                };
                instance._servicesById[id] = updated;
                return Results.Text("""{"Warnings":null}""", "application/json");
            });

            app.MapDelete("/v1.48/services/{id}", (string id) =>
            {
                instance._servicesById.TryRemove(id, out _);
                return Results.NoContent();
            });

            app.MapGet("/v1.48/tasks", () =>
            {
                var tasks = instance._servicesById.Values.Select(svc => new DockerSwarmTask(
                    $"task-{svc.Id}",
                    svc.Id,
                    "running",
                    new DockerTaskStatus("running", "started", null),
                    1,
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow,
                    svc.Spec.TaskTemplate)).ToArray();
                return Results.Text(JsonSerializer.Serialize(tasks), "application/json");
            });

            app.MapGet("/v1.48/secrets", () => Results.Text("[]", "application/json"));

            // Caddy admin stub so Swarm import succeeds cleanly.
            app.MapGet("/config/", () => Results.Text("{}", "application/json"));
            app.MapGet("/config/{**path}", () => Results.NotFound());
            app.MapPost("/load", () => Results.Ok());
            app.MapDelete("/config/{**path}", () => Results.Ok());

            await app.StartAsync();
            return instance;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { }
        }
    }
}
