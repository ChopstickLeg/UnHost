using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Unhost.Application;
using Unhost.Application.Models.Database;
using Unhost.Application.Models.DTO.Response;
using Unhost.Database;
using Unhost.Docker.Models;
using Unhost.Git;
using Unhost.GitHub;
using Unhost.GitHub.Models;

namespace Unhost.Tests.Integration;

[Trait("Category", "Integration")]
public sealed class GitHubWebhooksApiTests
{
    private const string SwarmId = "swarm-github-webhook-test";
    private const string WebhookSecret = "whsec_integration_test_secret_987654321";
    private const string InstallationToken = "ghs_short_lived_clone_token_abcdef";
    private const string Commit1 = "1111111111111111111111111111111111111111";
    private const string Commit2 = "2222222222222222222222222222222222222222";
    private const string Commit3 = "3333333333333333333333333333333333333333";
    private const string CommitFail = "4444444444444444444444444444444444444444";
    private const string Digest1 = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Digest2 = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task GitHubAppFlow_VerifiedPushWebhook_Deduplication_Coalescing_FailureHistory_AndMcpTools()
    {
        await using var swarmEngine = await FakeSwarmEngine.StartAsync(SwarmId);
        var fakeGitHub = new FakeGitHubClient(WebhookSecret, InstallationToken);
        var fakeCloner = new FakeGitCloner();
        var fakeBuilder = new FakeImageBuilder(Digest1);

        using var factory = new ApiFactory
        {
            DockerSocketPath = swarmEngine.SocketPath,
            CaddyAdminSocketPath = swarmEngine.SocketPath,
            GitHubClient = fakeGitHub,
            GitRepositoryCloner = fakeCloner,
            ImageBuilder = fakeBuilder
        };
        using var client = factory.NewClient();
        await SignInAsync(client);

        using var importResp = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, importResp.StatusCode);

        // 1. Create GitHub App Manifest session
        using var manifestResp = await client.PostAsJsonAsync("/api/github/apps/manifest", new
        {
            name = "unhost-ci-app",
            organization = "acme-org",
            publicBaseUrl = "https://unhost.example.com"
        });
        Assert.Equal(HttpStatusCode.OK, manifestResp.StatusCode);
        var manifest = (await manifestResp.Content.ReadFromJsonAsync<GitHubAppManifestResponse>(JsonOptions))!;
        Assert.Contains("https://github.com/organizations/acme-org/settings/apps/new?state=", manifest.SubmissionUrl);
        Assert.Contains("/api/webhooks/github/", manifest.WebhookUrl);
        Assert.Contains("/api/github/apps/callback", manifest.ManifestJson);

        // 2. Complete Manifest callback (simulating GitHub redirect)
        using var callbackResp = await client.GetAsync(
            $"/api/github/apps/callback?code=temp-gh-code&state={Uri.EscapeDataString(manifest.State)}");
        Assert.Equal(HttpStatusCode.Redirect, callbackResp.StatusCode);
        var location = callbackResp.Headers.Location?.ToString() ?? string.Empty;
        Assert.StartsWith("/github?connected=", location);
        var appId = Uri.UnescapeDataString(location["/github?connected=".Length..]);

        // Replaying the one-time state must fail cleanly
        using var replayCallback = await client.GetAsync(
            $"/api/github/apps/callback?code=temp-gh-code&state={Uri.EscapeDataString(manifest.State)}");
        Assert.Equal(HttpStatusCode.Redirect, replayCallback.StatusCode);
        Assert.Contains("error=", replayCallback.Headers.Location?.ToString() ?? string.Empty);

        // 3. List apps, sync installations, list repositories and branches (never exposing secrets)
        using var listAppsResp = await client.GetAsync("/api/github/apps");
        var listAppsJson = await listAppsResp.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, listAppsResp.StatusCode);
        Assert.DoesNotContain(WebhookSecret, listAppsJson);
        Assert.DoesNotContain("BEGIN PRIVATE KEY", listAppsJson);
        var apps = JsonSerializer.Deserialize<GitHubAppConnectionResponse[]>(listAppsJson, JsonOptions)!;
        var connectedApp = Assert.Single(apps);
        Assert.Equal(appId, connectedApp.Id);
        Assert.Equal(777001, connectedApp.GitHubAppId);
        Assert.Single(connectedApp.Installations);

        using var reposResp = await client.GetAsync($"/api/github/apps/{appId}/repositories");
        Assert.Equal(HttpStatusCode.OK, reposResp.StatusCode);
        var repos = (await reposResp.Content.ReadFromJsonAsync<GitHubRepositoryResponse[]>(JsonOptions))!;
        var repo = Assert.Single(repos);
        Assert.Equal("acme-org/demo-service", repo.FullName);

        using var branchesResp = await client.GetAsync(
            $"/api/github/apps/{appId}/branches?installationId={repo.InstallationId}&repository={Uri.EscapeDataString(repo.FullName)}");
        Assert.Equal(HttpStatusCode.OK, branchesResp.StatusCode);
        var branches = (await branchesResp.Content.ReadFromJsonAsync<GitHubBranchResponse[]>(JsonOptions))!;
        Assert.Contains(branches, b => b.Name == "main");

        // 4. Deploy an application and link it to the GitHub App repository with auto-deploy on 'main'
        using var createServiceResp = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "demo-web",
            kind = "web",
            image = $"localhost:5000/acme/demo@{Digest1}",
            mode = new { replicated = new { replicas = 1 } }
        });
        Assert.Equal(HttpStatusCode.OK, createServiceResp.StatusCode);
        var createdSvc = (await createServiceResp.Content.ReadFromJsonAsync<CreateServiceResponse>(JsonOptions))!;

        using var linkSourceResp = await client.PutAsJsonAsync(
            $"/api/docker/service/{createdSvc.Id}/git-source?swarmId={SwarmId}",
            new
            {
                repositoryUrl = repo.CloneUrl,
                defaultRef = "main",
                dockerfilePath = "Dockerfile",
                buildContext = ".",
                targetRepository = "localhost:5000/acme/demo",
                gitHubAppId = appId,
                gitHubInstallationId = repo.InstallationId,
                gitHubRepositoryId = repo.Id,
                gitHubRepositoryFullName = repo.FullName,
                autoDeployEnabled = true,
                autoDeployBranch = "main"
            });
        Assert.Equal(HttpStatusCode.OK, linkSourceResp.StatusCode);
        var savedSource = (await linkSourceResp.Content.ReadFromJsonAsync<ApplicationGitSourceResponse>(JsonOptions))!;
        Assert.Equal(appId, savedSource.GitHubAppId);
        Assert.True(savedSource.AutoDeployEnabled);
        Assert.Equal("main", savedSource.AutoDeployBranch);

        // Removing a linked GitHub App must be rejected with 409 Conflict
        using var deleteLinkedResp = await client.DeleteAsync($"/api/github/apps/{appId}");
        Assert.Equal(HttpStatusCode.Conflict, deleteLinkedResp.StatusCode);

        // 5. Reject invalid webhook signature (401) without touching DB or starting builds
        using var unauthClient = factory.NewClient();
        var pushMainPayload = BuildPushPayloadJson(repo.Id, repo.FullName, "refs/heads/main", Commit1, "alice", "Release v1");
        using var badSigResp = await SendWebhookAsync(unauthClient, appId, "push", "del-bad-sig", pushMainPayload, "wrong-secret");
        Assert.Equal(HttpStatusCode.Unauthorized, badSigResp.StatusCode);

        // 6. Accept verified ping and ignore non-matching branch + branch deletions
        using var pingResp = await SendWebhookAsync(unauthClient, appId, "ping", "del-ping-1", """{"zen":"Keep it logically awesome."}""", WebhookSecret);
        Assert.Equal(HttpStatusCode.OK, pingResp.StatusCode);
        var pingBody = (await pingResp.Content.ReadFromJsonAsync<GitHubWebhookReceiveResponse>(JsonOptions))!;
        Assert.Equal("ping", pingBody.Outcome);

        var otherBranchPayload = BuildPushPayloadJson(repo.Id, repo.FullName, "refs/heads/feature/wip", Commit1, "alice", "WIP");
        using var otherBranchResp = await SendWebhookAsync(unauthClient, appId, "push", "del-other-branch", otherBranchPayload, WebhookSecret);
        Assert.Equal(HttpStatusCode.OK, otherBranchResp.StatusCode);
        var otherBody = (await otherBranchResp.Content.ReadFromJsonAsync<GitHubWebhookReceiveResponse>(JsonOptions))!;
        Assert.Equal("ignored", otherBody.Outcome);

        var deletedPayload = BuildPushPayloadJson(repo.Id, repo.FullName, "refs/heads/main", GitHubConstants.ZeroCommitSha, "alice", "Delete", deleted: true);
        using var deletedResp = await SendWebhookAsync(unauthClient, appId, "push", "del-deleted", deletedPayload, WebhookSecret);
        Assert.Equal(HttpStatusCode.OK, deletedResp.StatusCode);
        Assert.Equal("ignored", (await deletedResp.Content.ReadFromJsonAsync<GitHubWebhookReceiveResponse>(JsonOptions))!.Outcome);

        // 7. Verified push to 'main' builds exact commit SHA with installation token & records trigger in deployment history
        fakeBuilder.NextDigest = Digest2;
        using var pushResp = await SendWebhookAsync(unauthClient, appId, "push", "del-main-1", pushMainPayload, WebhookSecret);
        Assert.Equal(HttpStatusCode.OK, pushResp.StatusCode);
        var pushBody = (await pushResp.Content.ReadFromJsonAsync<GitHubWebhookReceiveResponse>(JsonOptions))!;
        Assert.Equal("triggered", pushBody.Outcome);
        var firstBuildId = Assert.Single(pushBody.TriggeredBuildIds);

        // Duplicate delivery with the same X-GitHub-Delivery must NOT start another build!
        using var dupResp = await SendWebhookAsync(unauthClient, appId, "push", "del-main-1", pushMainPayload, WebhookSecret);
        Assert.Equal(HttpStatusCode.OK, dupResp.StatusCode);
        var dupBody = (await dupResp.Content.ReadFromJsonAsync<GitHubWebhookReceiveResponse>(JsonOptions))!;
        Assert.Equal("duplicate", dupBody.Outcome);
        Assert.Empty(dupBody.TriggeredBuildIds);

        var completedBuild1 = await WaitForBuildTerminalAsync(client, SwarmId, firstBuildId);
        Assert.Equal("succeeded", completedBuild1.Status);
        Assert.Equal("github_push", completedBuild1.Trigger);
        Assert.Equal("del-main-1", completedBuild1.WebhookDeliveryId);
        Assert.Equal(Commit1, completedBuild1.ResolvedCommit);
        Assert.DoesNotContain(InstallationToken, completedBuild1.Logs, StringComparison.Ordinal);

        // Verify cloner received the exact commit SHA + x-access-token installation token
        var firstClone = fakeCloner.RecordedRequests.First();
        Assert.Equal(Commit1, firstClone.GitRef);
        Assert.Equal(GitHubConstants.InstallationGitUsername, firstClone.Username);
        Assert.Equal(InstallationToken, firstClone.Token);

        // Verify deployment history shows trigger 'github_push', commit, branch, and notes
        var history = await client.GetFromJsonAsync<ApplicationDeploymentHistoryResponse>(
            $"/api/docker/service/{createdSvc.Id}/deployments?swarmId={SwarmId}", JsonOptions);
        Assert.NotNull(history);
        var latestDep = history!.Deployments.First();
        Assert.Equal("github_push", latestDep.Trigger);
        Assert.Equal(Commit1, latestDep.GitCommit);
        Assert.Equal("main", latestDep.GitRef);
        Assert.Equal(firstBuildId, latestDep.GitBuildId);
        Assert.Contains("alice", latestDep.Notes ?? string.Empty);

        // 8. Coalescing queue: hold Commit1-again while Commit2 and Commit3 arrive; only Commit3 should run next!
        var pauseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredPause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fakeCloner.BlockCommitOnce(Commit1, enteredPause, pauseGate.Task);

        using var burst1 = await SendWebhookAsync(unauthClient, appId, "push", "del-burst-1", pushMainPayload, WebhookSecret);
        var burst1Body = (await burst1.Content.ReadFromJsonAsync<GitHubWebhookReceiveResponse>(JsonOptions))!;
        Assert.Equal("triggered", burst1Body.Outcome);
        var burst1BuildId = Assert.Single(burst1Body.TriggeredBuildIds);

        await enteredPause.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var pushCommit2 = BuildPushPayloadJson(repo.Id, repo.FullName, "refs/heads/main", Commit2, "bob", "Intermediate commit");
        var pushCommit3 = BuildPushPayloadJson(repo.Id, repo.FullName, "refs/heads/main", Commit3, "carol", "Latest commit");
        using var burst2 = await SendWebhookAsync(unauthClient, appId, "push", "del-burst-2", pushCommit2, WebhookSecret);
        using var burst3 = await SendWebhookAsync(unauthClient, appId, "push", "del-burst-3", pushCommit3, WebhookSecret);
        Assert.Equal("queued", (await burst2.Content.ReadFromJsonAsync<GitHubWebhookReceiveResponse>(JsonOptions))!.Outcome);
        Assert.Equal("queued", (await burst3.Content.ReadFromJsonAsync<GitHubWebhookReceiveResponse>(JsonOptions))!.Outcome);

        pauseGate.SetResult();
        await WaitForBuildTerminalAsync(client, SwarmId, burst1BuildId);

        // Wait for the coalesced Commit3 build to complete
        var coalescedBuild = await WaitForCommitBuildTerminalAsync(client, SwarmId, createdSvc.Id, Commit3);
        Assert.Equal("succeeded", coalescedBuild.Status);
        Assert.Equal("github_push", coalescedBuild.Trigger);
        Assert.DoesNotContain(fakeCloner.RecordedRequests, r => r.GitRef == Commit2);

        // 9. Pre-deploy build failure is recorded in deployment history with trigger + failure reason
        fakeCloner.FailCommit(CommitFail, "Simulated clone error for bad commit");
        var failPayload = BuildPushPayloadJson(repo.Id, repo.FullName, "refs/heads/main", CommitFail, "dave", "Broken commit");
        using var failWebhookResp = await SendWebhookAsync(unauthClient, appId, "push", "del-fail-1", failPayload, WebhookSecret);
        var failWebhookBody = (await failWebhookResp.Content.ReadFromJsonAsync<GitHubWebhookReceiveResponse>(JsonOptions))!;
        var failBuildId = Assert.Single(failWebhookBody.TriggeredBuildIds);
        var failedBuild = await WaitForBuildTerminalAsync(client, SwarmId, failBuildId);
        Assert.Equal("failed", failedBuild.Status);

        var historyAfterFail = await client.GetFromJsonAsync<ApplicationDeploymentHistoryResponse>(
            $"/api/docker/service/{createdSvc.Id}/deployments?swarmId={SwarmId}", JsonOptions);
        var failedDep = historyAfterFail!.Deployments.First(d => d.GitBuildId == failBuildId);
        Assert.Equal("failed", failedDep.Status);
        Assert.Equal("github_push", failedDep.Trigger);
        Assert.Equal(CommitFail, failedDep.GitCommit);
        Assert.Equal("main", failedDep.GitRef);
        Assert.Contains("Simulated clone error", failedDep.FailureReason ?? string.Empty);

        // 10. Verify immutable repository ID matching: a different repo ID reusing the same fullName MUST be ignored!
        var spoofedRepoPayload = BuildPushPayloadJson(999999, repo.FullName, "refs/heads/main", Commit1, "eve", "Different repo ID");
        using var spoofedResp = await SendWebhookAsync(unauthClient, appId, "push", "del-wrong-repo-id", spoofedRepoPayload, WebhookSecret);
        Assert.Equal(HttpStatusCode.OK, spoofedResp.StatusCode);
        Assert.Equal("ignored", (await spoofedResp.Content.ReadFromJsonAsync<GitHubWebhookReceiveResponse>(JsonOptions))!.Outcome);

        // 11. Verify mismatched repo ID / fullName binding is rejected when configuring Git source
        using var badLinkResp = await client.PutAsJsonAsync(
            $"/api/docker/service/{createdSvc.Id}/git-source?swarmId={SwarmId}",
            new
            {
                repositoryUrl = repo.CloneUrl,
                defaultRef = "main",
                dockerfilePath = "Dockerfile",
                buildContext = ".",
                targetRepository = "localhost:5000/acme/demo",
                gitHubAppId = appId,
                gitHubInstallationId = repo.InstallationId,
                gitHubRepositoryId = repo.Id,
                gitHubRepositoryFullName = "acme-org/wrong-name",
                autoDeployEnabled = true,
                autoDeployBranch = "main"
            });
        Assert.Equal(HttpStatusCode.BadRequest, badLinkResp.StatusCode);

        // 12. MCP tools read GitHub apps, repositories, branches, and webhook deliveries
        using var keyResp = await client.PostAsJsonAsync("/api/api-keys", new { name = "gh-read", scope = "read" });
        Assert.Equal(HttpStatusCode.Created, keyResp.StatusCode);
        var readKey = (await keyResp.Content.ReadFromJsonAsync<CreateOperatorApiKeyResponse>(JsonOptions))!;
        using var mcpClient = factory.NewClient();
        mcpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", readKey.Token);
        mcpClient.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        mcpClient.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");

        var mcpAppsText = await CallMcpToolAsync(mcpClient, "list_github_apps", new { });
        Assert.Contains("unhost-ci-app", mcpAppsText);
        Assert.DoesNotContain(WebhookSecret, mcpAppsText);

        var mcpDeliveriesText = await CallMcpToolAsync(mcpClient, "list_github_webhook_deliveries", new { id = appId, limit = 10 });
        Assert.Contains("del-main-1", mcpDeliveriesText);

        var dockerfilesResp = await client.GetFromJsonAsync<GitHubDockerfileListResponse>(
            $"/api/github/apps/{appId}/dockerfiles?installationId={repo.InstallationId}&repository={Uri.EscapeDataString(repo.FullName)}&gitRef=main",
            JsonOptions);
        Assert.NotNull(dockerfilesResp);
        Assert.Contains(dockerfilesResp.Dockerfiles, d => d.Path == "services/api/Dockerfile" && d.SuggestedBuildContext == "services/api");

        var mcpDockerfilesText = await CallMcpToolAsync(mcpClient, "list_github_dockerfiles", new
        {
            id = appId,
            installationId = repo.InstallationId,
            repository = repo.FullName,
            gitRef = "main"
        });
        Assert.Contains("services/api/Dockerfile", mcpDockerfilesText);
    }

    [Fact]
    public async Task NewAppGitHubDeploy_BlocksDeletionMidBuild_IsolatesMultipleApps_AndRecoversInterruptedState()
    {
        await using var swarmEngine = await FakeSwarmEngine.StartAsync(SwarmId);
        var fakeGitHub = new FakeGitHubClient(WebhookSecret, InstallationToken);
        var fakeCloner = new FakeGitCloner();
        var fakeBuilder = new FakeImageBuilder(Digest1);

        var sharedDataDir = Path.Combine(Path.GetTempPath(), "unhost-gh-restart-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sharedDataDir);
        File.WriteAllText(Path.Combine(sharedDataDir, "bootstrap.txt"), ApiFactory.BootstrapSecret + "\r\n");

        string appId1;
        string appId2;
        string newServiceId;
        const string secret2 = "whsec_second_app_isolated_secret_12345";

        try
        {
            using (var factory = new ApiFactory(sharedDataDir)
            {
                DockerSocketPath = swarmEngine.SocketPath,
                CaddyAdminSocketPath = swarmEngine.SocketPath,
                GitHubClient = fakeGitHub,
                GitRepositoryCloner = fakeCloner,
                ImageBuilder = fakeBuilder
            })
            {
                using var client = factory.NewClient();
                await SignInAsync(client);
                using var importResp = await client.PostAsync("/api/docker/import", null);
                Assert.Equal(HttpStatusCode.NoContent, importResp.StatusCode);

                // Connect App 1
                appId1 = await ConnectAppViaManifestAsync(client, "unhost-app-one", "code-one");
                // Connect App 2 with a distinct GitHub App ID and webhook secret
                fakeGitHub.NextAppId = 777002;
                fakeGitHub.NextSlug = "unhost-app-two";
                fakeGitHub.NextWebhookSecret = secret2;
                appId2 = await ConnectAppViaManifestAsync(client, "unhost-app-two", "code-two");

                // Start a brand-new application deploy via GitHub App 1 and hold it mid-clone
                var holdEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var holdRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                fakeCloner.BlockCommitOnce("main", holdEntered, holdRelease.Task);

                using var deployResp = await client.PostAsJsonAsync($"/api/docker/git-builds/deploy?swarmId={SwarmId}", new
                {
                    name = "fresh-gh-app",
                    kind = "web",
                    replicas = 1,
                    repositoryUrl = "https://github.com/acme-org/demo-service.git",
                    gitRef = "main",
                    dockerfilePath = "Dockerfile",
                    buildContext = ".",
                    targetRepository = "localhost:5000/acme/fresh",
                    gitHubAppId = appId1,
                    gitHubInstallationId = 9001,
                    gitHubRepositoryId = 50001,
                    gitHubRepositoryFullName = "acme-org/demo-service",
                    autoDeployEnabled = true,
                    autoDeployBranch = "main"
                });
                Assert.Equal(HttpStatusCode.Accepted, deployResp.StatusCode);
                var build = (await deployResp.Content.ReadFromJsonAsync<GitBuildResponse>(JsonOptions))!;

                await holdEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

                // Deleting GitHub App 1 while the new-app build is still running MUST fail with 409 Conflict!
                using var deleteMidBuild = await client.DeleteAsync($"/api/github/apps/{appId1}");
                Assert.Equal(HttpStatusCode.Conflict, deleteMidBuild.StatusCode);

                holdRelease.SetResult();
                var completed = await WaitForBuildTerminalAsync(client, SwarmId, build.Id);
                Assert.Equal("succeeded", completed.Status);
                newServiceId = completed.ServiceId!;

                // Verify App 2's webhook endpoint rejects App 1's secret and does not match App 1's linked app
                using var unauth = factory.NewClient();
                var payload = BuildPushPayloadJson(50001, "acme-org/demo-service", "refs/heads/main", Commit2, "alice", "Cross-app test");
                using var wrongAppSig = await SendWebhookAsync(unauth, appId2, "push", "del-cross-1", payload, WebhookSecret);
                Assert.Equal(HttpStatusCode.Unauthorized, wrongAppSig.StatusCode);
                using var app2Valid = await SendWebhookAsync(unauth, appId2, "push", "del-cross-2", payload, secret2);
                Assert.Equal(HttpStatusCode.OK, app2Valid.StatusCode);
                Assert.Equal("ignored", (await app2Valid.Content.ReadFromJsonAsync<GitHubWebhookReceiveResponse>(JsonOptions))!.Outcome);

                // Seed an interrupted github_push build, a stuck 'processing' delivery, and a persisted pending push
                // to simulate an abrupt process crash before restart!
                using var scope = factory.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<UnhostDbContext>();
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                db.GitBuilds.Add(new GitBuild
                {
                    Id = "crashed-gh-build-1",
                    SwarmId = SwarmId,
                    ApplicationName = "fresh-gh-app",
                    RepositoryUrl = "https://github.com/acme-org/demo-service.git",
                    RequestedRef = Commit2,
                    DisplayGitRef = "main",
                    DockerfilePath = "Dockerfile",
                    BuildContext = ".",
                    TargetRepository = "localhost:5000/acme/fresh",
                    Trigger = "github_push",
                    WebhookDeliveryId = "del-crashed-1",
                    TriggerSummary = "GitHub push to main by crash-test",
                    Status = "running",
                    CurrentStage = "build",
                    LogText = string.Empty,
                    CreatedAt = now - 5000,
                    StartedAt = now - 4000
                });
                db.GitHubWebhookDeliveries.Add(new GitHubWebhookDelivery
                {
                    Id = "stuck-delivery-row",
                    GitHubAppConnectionId = appId1,
                    DeliveryId = "del-stuck-1",
                    EventName = "push",
                    ReceiptSequence = now * 1000L + 500,
                    Outcome = "processing",
                    ReceivedAt = now - 5000
                });
                db.GitHubWebhookDeliveries.Add(new GitHubWebhookDelivery
                {
                    Id = "older-interrupted-row",
                    GitHubAppConnectionId = appId1,
                    DeliveryId = "del-older-interrupted",
                    EventName = "push",
                    ReceiptSequence = 100,
                    Outcome = "processing",
                    ReceivedAt = now - 6000
                });
                db.GitHubWebhookDeliveries.Add(new GitHubWebhookDelivery
                {
                    Id = "partial-fanout-row",
                    GitHubAppConnectionId = appId1,
                    DeliveryId = "del-fanout-partial",
                    EventName = "push",
                    Outcome = "processing",
                    ReceivedAt = now - 5000
                });
                db.GitHubWebhookDeliveryDispatches.Add(new GitHubWebhookDeliveryDispatch
                {
                    GitHubAppConnectionId = appId1,
                    DeliveryId = "del-fanout-partial",
                    SwarmId = SwarmId,
                    ApplicationName = "fresh-gh-app",
                    BuildId = "already-dispatched-build",
                    DispatchedAt = now - 4900
                });
                var sourceEntity = db.ApplicationGitSources.Single(s => s.SwarmId == SwarmId && s.ApplicationName == "fresh-gh-app");
                sourceEntity.PendingWebhookPushJson = GitBuildCoordinator.SerializeQueuedPush(new QueuedWebhookPush(
                    SwarmId,
                    "fresh-gh-app",
                    null,
                    Commit3,
                    "main",
                    "del-resumed-1",
                    "GitHub push to main by restart-resume",
                    appId1,
                    9001,
                    50001,
                    newServiceId,
                    999));
                await db.SaveChangesAsync();
            }

            // Restart UnHost against the same SQLite directory
            using (var restartedFactory = new ApiFactory(sharedDataDir)
            {
                DockerSocketPath = swarmEngine.SocketPath,
                CaddyAdminSocketPath = swarmEngine.SocketPath,
                GitHubClient = fakeGitHub,
                GitRepositoryCloner = fakeCloner,
                ImageBuilder = fakeBuilder
            })
            {
                using var client = restartedFactory.NewClient();
                using var login = await client.PostAsJsonAsync("/api/auth/login", new
                {
                    email = "operator@example.com",
                    password = "StrongPassword!123",
                    isPersistent = false
                });
                Assert.Equal(HttpStatusCode.OK, login.StatusCode);

                // 1. Persisted pending push for Commit3 must have resumed automatically after restart
                var resumed = await WaitForCommitBuildTerminalAsync(client, SwarmId, newServiceId, Commit3);
                Assert.Equal("succeeded", resumed.Status);
                Assert.Equal("github_push", resumed.Trigger);

                // 2. Interrupted webhook build must appear as a failed attempt in deployment history with branch name (not SHA)
                var history = await client.GetFromJsonAsync<ApplicationDeploymentHistoryResponse>(
                    $"/api/docker/service/{newServiceId}/deployments?swarmId={SwarmId}", JsonOptions);
                Assert.Contains(history!.Deployments, d =>
                    d.GitBuildId == "crashed-gh-build-1" &&
                    d.Status == "failed" &&
                    d.Trigger == "github_push" &&
                    d.GitRef == "main");

                // 3. Previously stuck 'processing' delivery was marked interrupted on startup and can now be redelivered!
                using var unauth = restartedFactory.NewClient();
                var retryPayload = BuildPushPayloadJson(50001, "acme-org/demo-service", "refs/heads/main", Commit1, "retry-user", "Redelivered after crash");
                using var retryResp = await SendWebhookAsync(unauth, appId1, "push", "del-stuck-1", retryPayload, WebhookSecret);
                Assert.Equal(HttpStatusCode.OK, retryResp.StatusCode);
                var retryBody = (await retryResp.Content.ReadFromJsonAsync<GitHubWebhookReceiveResponse>(JsonOptions))!;
                Assert.Equal("triggered", retryBody.Outcome);
                var retryBuildId = Assert.Single(retryBody.TriggeredBuildIds);
                var retryBuild = await WaitForBuildTerminalAsync(client, SwarmId, retryBuildId);
                Assert.Equal("succeeded", retryBuild.Status);

                // 4. Partial fan-out redelivery must NOT re-dispatch an already claimed application
                using var partialResp = await SendWebhookAsync(unauth, appId1, "push", "del-fanout-partial", retryPayload, WebhookSecret);
                Assert.Equal(HttpStatusCode.OK, partialResp.StatusCode);
                var partialBody = (await partialResp.Content.ReadFromJsonAsync<GitHubWebhookReceiveResponse>(JsonOptions))!;
                Assert.Equal("ignored", partialBody.Outcome);
                Assert.Empty(partialBody.TriggeredBuildIds);

                // 5. Reclaimed older delivery (ReceiptSequence=100 < persisted watermark) MUST be rejected after restart!
                using (var checkScope = restartedFactory.Services.CreateScope())
                {
                    var checkDb = checkScope.ServiceProvider.GetRequiredService<UnhostDbContext>();
                    var src = checkDb.ApplicationGitSources.Single(s => s.SwarmId == SwarmId && s.ApplicationName == "fresh-gh-app");
                    var olderRow = checkDb.GitHubWebhookDeliveries.Single(d => d.DeliveryId == "del-older-interrupted");
                    Assert.Null(src.PendingWebhookPushJson);
                    Assert.True(src.LastAcceptedWebhookSequence is > 100,
                        $"Expected LastAcceptedWebhookSequence > 100, got {src.LastAcceptedWebhookSequence}");
                    Assert.Equal(100L, olderRow.ReceiptSequence);
                    Assert.Equal("interrupted", olderRow.Outcome);
                }

                var olderPayload = BuildPushPayloadJson(50001, "acme-org/demo-service", "refs/heads/main", Commit2, "old-user", "Stale redelivery");
                using var olderResp = await SendWebhookAsync(unauth, appId1, "push", "del-older-interrupted", olderPayload, WebhookSecret);
                Assert.Equal(HttpStatusCode.OK, olderResp.StatusCode);
                var olderBody = (await olderResp.Content.ReadFromJsonAsync<GitHubWebhookReceiveResponse>(JsonOptions))!;
                Assert.Equal("ignored", olderBody.Outcome);
                Assert.Empty(olderBody.TriggeredBuildIds);

                // 6. Canceling a queued push BEFORE durable persistence commits must NOT publish in-memory pending work,
                //    must mark the delivery interrupted, and redelivery must build that commit once cleanly.
                var coordinator = restartedFactory.Services.GetRequiredService<GitBuildCoordinator>();
                var activeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var activeRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                fakeCloner.BlockCommitOnce(Commit2, activeEntered, activeRelease.Task);

                var activePayload = BuildPushPayloadJson(50001, "acme-org/demo-service", "refs/heads/main", Commit2, "bob", "Hold active slot");
                using var activeResp = await SendWebhookAsync(unauth, appId1, "push", "del-hold-active", activePayload, WebhookSecret);
                Assert.Equal(HttpStatusCode.OK, activeResp.StatusCode);
                var activeBuildId = Assert.Single((await activeResp.Content.ReadFromJsonAsync<GitHubWebhookReceiveResponse>(JsonOptions))!.TriggeredBuildIds);
                await activeEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

                // Hold PendingWebhookPersistGate so the incoming queued push cancels before committing to SQLite.
                await coordinator.PendingWebhookPersistGate.WaitAsync();
                try
                {
                    var canceledPayload = BuildPushPayloadJson(50001, "acme-org/demo-service", "refs/heads/main", Commit3, "carol", "Canceled before persist");
                    using var cancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                        await SendWebhookAsync(unauth, appId1, "push", "del-canceled-pending", canceledPayload, WebhookSecret, cancelCts.Token));
                }
                finally
                {
                    coordinator.PendingWebhookPersistGate.Release();
                }

                // Release active build and wait for it to finish; canceled push MUST NOT have been handed off.
                activeRelease.SetResult();
                var finishedActive = await WaitForBuildTerminalAsync(client, SwarmId, activeBuildId);
                Assert.Equal("succeeded", finishedActive.Status);
                await Task.Delay(150);
                Assert.False(coordinator.HasActiveBuild(SwarmId, "fresh-gh-app"));

                using (var afterCancelScope = restartedFactory.Services.CreateScope())
                {
                    var checkDb = afterCancelScope.ServiceProvider.GetRequiredService<UnhostDbContext>();
                    var canceledRow = checkDb.GitHubWebhookDeliveries.Single(d => d.DeliveryId == "del-canceled-pending");
                    Assert.Equal("interrupted", canceledRow.Outcome);
                    Assert.False(checkDb.GitHubWebhookDeliveryDispatches.Any(d => d.DeliveryId == "del-canceled-pending"));
                }

                // Redelivering del-canceled-pending now MUST succeed and build Commit3 once.
                var redeliverPayload = BuildPushPayloadJson(50001, "acme-org/demo-service", "refs/heads/main", Commit3, "carol", "Canceled before persist");
                using var redeliverResp = await SendWebhookAsync(unauth, appId1, "push", "del-canceled-pending", redeliverPayload, WebhookSecret);
                Assert.Equal(HttpStatusCode.OK, redeliverResp.StatusCode);
                var redeliverBody = (await redeliverResp.Content.ReadFromJsonAsync<GitHubWebhookReceiveResponse>(JsonOptions))!;
                Assert.Equal("triggered", redeliverBody.Outcome);
                var redeliverBuildId = Assert.Single(redeliverBody.TriggeredBuildIds);
                var redeliverBuild = await WaitForBuildTerminalAsync(client, SwarmId, redeliverBuildId);
                Assert.Equal("succeeded", redeliverBuild.Status);
            }
        }
        finally
        {
            try { Directory.Delete(sharedDataDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task FailedAndPartialFanoutDeliveries_AllowRedelivery_AndRenamedRepoRefreshesCloneUrl()
    {
        await using var swarmEngine = await FakeSwarmEngine.StartAsync(SwarmId);
        var fakeGitHub = new FakeGitHubClient(WebhookSecret, InstallationToken);
        var fakeCloner = new FakeGitCloner();
        var fakeBuilder = new FakeImageBuilder(Digest1);

        using var factory = new ApiFactory
        {
            DockerSocketPath = swarmEngine.SocketPath,
            CaddyAdminSocketPath = swarmEngine.SocketPath,
            GitHubClient = fakeGitHub,
            GitRepositoryCloner = fakeCloner,
            ImageBuilder = fakeBuilder
        };
        using var client = factory.NewClient();
        await SignInAsync(client);

        using var importResp = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, importResp.StatusCode);

        var appId = await ConnectAppViaManifestAsync(client, "unhost-retry-app", "code-retry");

        // Create two applications linked to the same repository watching 'main'
        var svc1 = await CreateAndLinkAppAsync(client, "fanout-one", appId, 9001, 50001, "acme-org/demo-service");
        var svc2 = await CreateAndLinkAppAsync(client, "fanout-two", appId, 9001, 50001, "acme-org/demo-service");

        using var unauth = factory.NewClient();

        // 1. Total dispatch failure (builder unconfigured) -> Outcome='failed', redelivery after fix succeeds!
        fakeBuilder.IsConfigured = false;
        var commit1Payload = BuildPushPayloadJson(50001, "acme-org/demo-service", "refs/heads/main", Commit1, "alice", "Builder off");
        using var failedResp = await SendWebhookAsync(unauth, appId, "push", "del-builder-off", commit1Payload, WebhookSecret);
        Assert.Equal(HttpStatusCode.OK, failedResp.StatusCode);
        var failedBody = (await failedResp.Content.ReadFromJsonAsync<GitHubWebhookReceiveResponse>(JsonOptions))!;
        Assert.Equal("failed", failedBody.Outcome);
        Assert.Empty(failedBody.TriggeredBuildIds);

        fakeBuilder.IsConfigured = true;
        using var retryAllResp = await SendWebhookAsync(unauth, appId, "push", "del-builder-off", commit1Payload, WebhookSecret);
        Assert.Equal(HttpStatusCode.OK, retryAllResp.StatusCode);
        var retryAllBody = (await retryAllResp.Content.ReadFromJsonAsync<GitHubWebhookReceiveResponse>(JsonOptions))!;
        Assert.Equal("triggered", retryAllBody.Outcome);
        Assert.Equal(2, retryAllBody.TriggeredBuildIds.Length);
        foreach (var id in retryAllBody.TriggeredBuildIds)
        {
            var finished = await WaitForBuildTerminalAsync(client, SwarmId, id);
            Assert.Equal("succeeded", finished.Status);
        }

        // Subsequent redelivery of the now-succeeded event must be treated as a duplicate
        using var dupAfterSuccess = await SendWebhookAsync(unauth, appId, "push", "del-builder-off", commit1Payload, WebhookSecret);
        Assert.Equal("duplicate", (await dupAfterSuccess.Content.ReadFromJsonAsync<GitHubWebhookReceiveResponse>(JsonOptions))!.Outcome);

        // 2. Partial fan-out failure: temporarily mark fanout-two unavailable so fanout-one succeeds and fanout-two fails
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<UnhostDbContext>();
            var app2 = db.SwarmApplications.Single(a => a.SwarmId == SwarmId && a.Name == "fanout-two");
            app2.Removing = true;
            await db.SaveChangesAsync();
        }

        var commit2Payload = BuildPushPayloadJson(50001, "acme-org/demo-service", "refs/heads/main", Commit2, "bob", "Partial fanout");
        using var partialResp = await SendWebhookAsync(unauth, appId, "push", "del-partial-fanout", commit2Payload, WebhookSecret);
        Assert.Equal(HttpStatusCode.OK, partialResp.StatusCode);
        var partialBody = (await partialResp.Content.ReadFromJsonAsync<GitHubWebhookReceiveResponse>(JsonOptions))!;
        Assert.Equal("partial_failure", partialBody.Outcome);
        var partialBuild1 = Assert.Single(partialBody.TriggeredBuildIds);
        Assert.Equal("succeeded", (await WaitForBuildTerminalAsync(client, SwarmId, partialBuild1)).Status);

        // Restore fanout-two and redeliver the exact same delivery ID: ONLY fanout-two must build!
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<UnhostDbContext>();
            var app2 = db.SwarmApplications.Single(a => a.SwarmId == SwarmId && a.Name == "fanout-two");
            app2.Removing = false;
            await db.SaveChangesAsync();
        }

        using var retryPartialResp = await SendWebhookAsync(unauth, appId, "push", "del-partial-fanout", commit2Payload, WebhookSecret);
        Assert.Equal(HttpStatusCode.OK, retryPartialResp.StatusCode);
        var retryPartialBody = (await retryPartialResp.Content.ReadFromJsonAsync<GitHubWebhookReceiveResponse>(JsonOptions))!;
        Assert.Equal("triggered", retryPartialBody.Outcome);
        var partialBuild2 = Assert.Single(retryPartialBody.TriggeredBuildIds);
        Assert.NotEqual(partialBuild1, partialBuild2);
        var partialBuild2Details = await WaitForBuildTerminalAsync(client, SwarmId, partialBuild2);
        Assert.Equal("succeeded", partialBuild2Details.Status);
        Assert.Equal("fanout-two", partialBuild2Details.ApplicationName);

        // Delivery log preserves BOTH triggered build IDs across attempts, and another redelivery is a duplicate
        var deliveries = await client.GetFromJsonAsync<GitHubWebhookDeliveryResponse[]>(
            $"/api/github/apps/{appId}/deliveries?limit=10", JsonOptions);
        var partialDelivery = Assert.Single(deliveries!, d => d.DeliveryId == "del-partial-fanout");
        Assert.Equal("triggered", partialDelivery.Outcome);
        Assert.Contains(partialBuild1, partialDelivery.TriggeredBuildIds);
        Assert.Contains(partialBuild2, partialDelivery.TriggeredBuildIds);

        using var dupPartialResp = await SendWebhookAsync(unauth, appId, "push", "del-partial-fanout", commit2Payload, WebhookSecret);
        Assert.Equal("duplicate", (await dupPartialResp.Content.ReadFromJsonAsync<GitHubWebhookReceiveResponse>(JsonOptions))!.Outcome);

        // 3. Renamed repository: same immutable repo ID with new full_name refreshes stored clone URL before cloning
        var renamedPayload = BuildPushPayloadJson(50001, "acme-org/renamed-service", "refs/heads/main", Commit3, "carol", "After rename");
        using var renamedResp = await SendWebhookAsync(unauth, appId, "push", "del-renamed-repo", renamedPayload, WebhookSecret);
        Assert.Equal(HttpStatusCode.OK, renamedResp.StatusCode);
        var renamedBody = (await renamedResp.Content.ReadFromJsonAsync<GitHubWebhookReceiveResponse>(JsonOptions))!;
        Assert.Equal("triggered", renamedBody.Outcome);
        Assert.Equal(2, renamedBody.TriggeredBuildIds.Length);
        foreach (var id in renamedBody.TriggeredBuildIds)
        {
            var finished = await WaitForBuildTerminalAsync(client, SwarmId, id);
            Assert.Equal("succeeded", finished.Status);
            Assert.Equal("https://github.com/acme-org/renamed-service.git", finished.RepositoryUrl);
        }

        var renamedClones = fakeCloner.RecordedRequests.Where(r => r.GitRef == Commit3).ToArray();
        Assert.Equal(2, renamedClones.Length);
        Assert.All(renamedClones, req => Assert.Equal("https://github.com/acme-org/renamed-service.git", req.RepositoryUrl));

        var updatedSource1 = await client.GetFromJsonAsync<ApplicationGitSourceResponse>(
            $"/api/docker/service/{svc1}/git-source?swarmId={SwarmId}", JsonOptions);
        var updatedSource2 = await client.GetFromJsonAsync<ApplicationGitSourceResponse>(
            $"/api/docker/service/{svc2}/git-source?swarmId={SwarmId}", JsonOptions);
        Assert.Equal("https://github.com/acme-org/renamed-service.git", updatedSource1!.RepositoryUrl);
        Assert.Equal("acme-org/renamed-service", updatedSource1.GitHubRepositoryFullName);
        Assert.Equal("https://github.com/acme-org/renamed-service.git", updatedSource2!.RepositoryUrl);
        Assert.Equal("acme-org/renamed-service", updatedSource2.GitHubRepositoryFullName);
    }

    private static async Task<string> CreateAndLinkAppAsync(
        HttpClient client,
        string name,
        string gitHubAppId,
        long installationId,
        long repositoryId,
        string repositoryFullName)
    {
        using var createServiceResp = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name,
            kind = "web",
            image = $"localhost:5000/acme/{name}@{Digest1}",
            mode = new { replicated = new { replicas = 1 } }
        });
        Assert.Equal(HttpStatusCode.OK, createServiceResp.StatusCode);
        var createdSvc = (await createServiceResp.Content.ReadFromJsonAsync<CreateServiceResponse>(JsonOptions))!;

        using var linkSourceResp = await client.PutAsJsonAsync(
            $"/api/docker/service/{createdSvc.Id}/git-source?swarmId={SwarmId}",
            new
            {
                repositoryUrl = $"https://github.com/{repositoryFullName}.git",
                defaultRef = "main",
                dockerfilePath = "Dockerfile",
                buildContext = ".",
                targetRepository = $"localhost:5000/acme/{name}",
                gitHubAppId,
                gitHubInstallationId = installationId,
                gitHubRepositoryId = repositoryId,
                gitHubRepositoryFullName = repositoryFullName,
                autoDeployEnabled = true,
                autoDeployBranch = "main"
            });
        Assert.Equal(HttpStatusCode.OK, linkSourceResp.StatusCode);
        return createdSvc.Id;
    }

    private static async Task<string> ConnectAppViaManifestAsync(HttpClient client, string name, string code)
    {
        using var manifestResp = await client.PostAsJsonAsync("/api/github/apps/manifest", new
        {
            name,
            organization = "acme-org",
            publicBaseUrl = "https://unhost.example.com"
        });
        Assert.Equal(HttpStatusCode.OK, manifestResp.StatusCode);
        var manifest = (await manifestResp.Content.ReadFromJsonAsync<GitHubAppManifestResponse>(JsonOptions))!;

        using var callbackResp = await client.GetAsync(
            $"/api/github/apps/callback?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(manifest.State)}");
        Assert.Equal(HttpStatusCode.Redirect, callbackResp.StatusCode);
        var location = callbackResp.Headers.Location?.ToString() ?? string.Empty;
        Assert.StartsWith("/github?connected=", location);
        return Uri.UnescapeDataString(location["/github?connected=".Length..]);
    }

    private static string BuildPushPayloadJson(
        long repoId,
        string fullName,
        string gitRef,
        string afterSha,
        string pusher,
        string commitMessage,
        bool deleted = false) =>
        JsonSerializer.Serialize(new
        {
            @ref = gitRef,
            after = afterSha,
            deleted,
            head_commit = new { id = afterSha, message = commitMessage },
            pusher = new { name = pusher },
            sender = new { id = 10, login = pusher },
            repository = new
            {
                id = repoId,
                name = fullName.Split('/')[1],
                full_name = fullName,
                @private = true,
                clone_url = $"https://github.com/{fullName}.git",
                default_branch = "main"
            },
            installation = new { id = 9001 }
        });

    private static async Task<HttpResponseMessage> SendWebhookAsync(
        HttpClient client,
        string appId,
        string eventName,
        string deliveryId,
        string payloadJson,
        string signingSecret,
        CancellationToken cancellationToken = default)
    {
        var bytes = Encoding.UTF8.GetBytes(payloadJson);
        var signature = GitHubWebhookVerifier.ComputeSignature(bytes, signingSecret);
        var req = new HttpRequestMessage(HttpMethod.Post, $"/api/webhooks/github/{appId}")
        {
            Content = new ByteArrayContent(bytes)
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        req.Headers.Add(GitHubConstants.EventHeader, eventName);
        req.Headers.Add(GitHubConstants.DeliveryHeader, deliveryId);
        req.Headers.Add(GitHubConstants.Signature256Header, signature);
        return await client.SendAsync(req, cancellationToken);
    }

    private static async Task<GitBuildResponse> WaitForBuildTerminalAsync(HttpClient client, string swarmId, string buildId)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var build = await client.GetFromJsonAsync<GitBuildResponse>(
                $"/api/docker/git-builds/{buildId}?swarmId={swarmId}", JsonOptions);
            if (build is not null && build.Status is not ("queued" or "running"))
                return build;
            await Task.Delay(50);
        }

        throw new TimeoutException($"Build {buildId} did not finish in time.");
    }

    private static async Task<GitBuildSummaryResponse> WaitForCommitBuildTerminalAsync(
        HttpClient client, string swarmId, string serviceId, string commitSha)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var list = await client.GetFromJsonAsync<GitBuildSummaryResponse[]>(
                $"/api/docker/service/{serviceId}/builds?swarmId={swarmId}", JsonOptions);
            var match = list?.FirstOrDefault(b =>
                string.Equals(b.RequestedRef, commitSha, StringComparison.OrdinalIgnoreCase) &&
                b.Status is not ("queued" or "running"));
            if (match is not null)
                return match;
            await Task.Delay(50);
        }

        throw new TimeoutException($"Coalesced build for commit {commitSha} did not finish in time.");
    }

    private static async Task<string> CallMcpToolAsync(HttpClient client, string toolName, object arguments)
    {
        using var resp = await client.PostAsJsonAsync("/mcp", new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = toolName, arguments }
        });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return await resp.Content.ReadAsStringAsync();
    }

    private static async Task SignInAsync(HttpClient client)
    {
        using var setup = await client.PostAsJsonAsync("/api/auth/setup", new
        {
            email = "operator@example.com",
            password = "StrongPassword!123",
            bootstrapSecret = ApiFactory.BootstrapSecret
        });
        Assert.Equal(HttpStatusCode.Created, setup.StatusCode);

        using var login = await client.PostAsJsonAsync("/api/auth/login", new
        {
            email = "operator@example.com",
            password = "StrongPassword!123",
            isPersistent = false
        });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    private sealed class FakeGitHubClient : IGitHubClient
    {
        private readonly string _installationToken;
        private readonly string _pem;

        public long NextAppId { get; set; } = 777001;
        public string NextSlug { get; set; } = "unhost-ci-app";
        public string NextWebhookSecret { get; set; }
        public string WebBaseUrl => "https://github.com";

        public FakeGitHubClient(string webhookSecret, string installationToken)
        {
            NextWebhookSecret = webhookSecret;
            _installationToken = installationToken;
            using var rsa = RSA.Create(2048);
            _pem = rsa.ExportPkcs8PrivateKeyPem();
        }

        public Task<GitHubAppManifestConversionResponse> ConvertAppManifestAsync(string code, CancellationToken cancellationToken) =>
            Task.FromResult(new GitHubAppManifestConversionResponse(
                Id: NextAppId,
                Slug: NextSlug,
                Name: NextSlug,
                Owner: new GitHubAccount(1, "acme-org", "Organization"),
                HtmlUrl: $"https://github.com/apps/{NextSlug}",
                ClientId: "Iv1.test",
                ClientSecret: "cs_test_secret",
                WebhookSecret: NextWebhookSecret,
                Pem: _pem));

        public Task<GitHubAppInfo> GetAppAsync(long appId, string privateKeyPem, CancellationToken cancellationToken) =>
            Task.FromResult(new GitHubAppInfo(777001, "unhost-ci-app", "unhost-ci-app", "https://github.com/apps/unhost-ci-app",
                new GitHubAccount(1, "acme-org", "Organization")));

        public Task<GitHubInstallation[]> ListAppInstallationsAsync(long appId, string privateKeyPem, CancellationToken cancellationToken)
        {
            var installationId = appId == 777001 ? 9001L : 9000L + (appId % 1000);
            return Task.FromResult(new[]
            {
                new GitHubInstallation(installationId, new GitHubAccount(1, "acme-org", "Organization"), appId, "Organization", "selected",
                    $"https://github.com/organizations/acme-org/settings/installations/{installationId}")
            });
        }

        public Task<GitHubInstallationAccessTokenResponse> CreateInstallationAccessTokenAsync(
            long appId, string privateKeyPem, long installationId, long[]? repositoryIds, CancellationToken cancellationToken) =>
            Task.FromResult(new GitHubInstallationAccessTokenResponse(_installationToken, DateTimeOffset.UtcNow.AddHours(1)));

        public Task<GitHubRepository[]> ListInstallationRepositoriesAsync(string installationToken, CancellationToken cancellationToken) =>
            Task.FromResult(new[]
            {
                new GitHubRepository(
                    Id: 50001,
                    Name: "demo-service",
                    FullName: "acme-org/demo-service",
                    Private: true,
                    HtmlUrl: "https://github.com/acme-org/demo-service",
                    CloneUrl: "https://github.com/acme-org/demo-service.git",
                    DefaultBranch: "main")
            });

        public Task<GitHubBranch[]> ListRepositoryBranchesAsync(string installationToken, string owner, string repo, CancellationToken cancellationToken) =>
            Task.FromResult(new[]
            {
                new GitHubBranch("main", new GitHubBranchCommit(Commit1), true),
                new GitHubBranch("staging", new GitHubBranchCommit(Commit2), false)
            });

        public Task<GitHubDockerfileDiscoveryResult> ListRepositoryDockerfilesAsync(
            string installationToken, string owner, string repo, string gitRef, CancellationToken cancellationToken) =>
            Task.FromResult(new GitHubDockerfileDiscoveryResult(
                [
                    new GitHubDockerfileLocation("Dockerfile", "."),
                    new GitHubDockerfileLocation("services/api/Dockerfile", "services/api")
                ],
                Truncated: false));
    }

    private sealed class FakeGitCloner : IGitRepositoryCloner
    {
        private readonly ConcurrentQueue<GitCloneRequest> _requests = new();
        private readonly ConcurrentDictionary<string, string> _failures = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, (TaskCompletionSource Entered, Task Gate)> _gates = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyCollection<GitCloneRequest> RecordedRequests => _requests;

        public void BlockCommitOnce(string commit, TaskCompletionSource entered, Task gate) =>
            _gates[commit] = (entered, gate);

        public void FailCommit(string commit, string errorMessage) =>
            _failures[commit] = errorMessage;

        public async Task<string> CloneAndResolveCommitAsync(
            GitCloneRequest request, Func<string, Task> onLogLine, CancellationToken cancellationToken)
        {
            _requests.Enqueue(request);
            await onLogLine($"Cloning {request.RepositoryUrl} ref={request.GitRef} using {request.Token ?? "public"}");

            if (_gates.TryRemove(request.GitRef, out var block))
            {
                block.Entered.TrySetResult();
                await block.Gate.WaitAsync(cancellationToken);
            }

            if (_failures.TryGetValue(request.GitRef, out var failMessage))
            {
                throw new GitOperationException(422, failMessage);
            }

            Directory.CreateDirectory(request.DestinationDirectory);
            await File.WriteAllTextAsync(Path.Combine(request.DestinationDirectory, "Dockerfile"), "FROM scratch\n", cancellationToken);
            return GitBuildValidation.IsFullCommitSha(request.GitRef) ? request.GitRef : Commit1;
        }
    }

    private sealed class FakeImageBuilder(string initialDigest) : IImageBuilder
    {
        public string NextDigest { get; set; } = initialDigest;
        public bool IsConfigured { get; set; } = true;
        public string Mode => "dedicated-docker";

        public Task<BuilderStatusResponse> GetStatusAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new BuilderStatusResponse(true, true, Mode, "28.5.0"));

        public async Task BuildImageAsync(
            Stream tarContext, string dockerfilePath, string imageTag,
            Dictionary<string, string>? labels, string? registryConfigHeader,
            Func<string, Task> onLogLine, CancellationToken cancellationToken)
        {
            await onLogLine($"Built {imageTag}");
        }

        public async Task<string> PushImageAsync(
            string repository, string tag, string? registryAuthHeader,
            Func<string, Task> onLogLine, CancellationToken cancellationToken)
        {
            await onLogLine($"Pushed {repository}:{tag}");
            return NextDigest;
        }

        public Task RemoveImageTagAsync(string imageTag, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeSwarmEngine : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly ConcurrentDictionary<string, DockerServiceListItem> _services = new(StringComparer.Ordinal);
        private int _nextServiceId = 1;

        public string SocketPath { get; }

        private FakeSwarmEngine(WebApplication app, string socketPath)
        {
            _app = app;
            SocketPath = socketPath;
        }

        public static async Task<FakeSwarmEngine> StartAsync(string swarmId)
        {
            var dir = Path.Combine(Path.GetTempPath(), "unhost-gh-swarm-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var socketPath = Path.Combine(dir, "docker.sock");

            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(k => k.ListenUnixSocket(socketPath));
            var app = builder.Build();
            var engine = new FakeSwarmEngine(app, socketPath);

            app.MapGet("/version", () => Results.Text("""{"Version":"28.5.0","ApiVersion":"1.48","MinAPIVersion":"1.40"}""", "application/json"));
            app.MapGet("/v1.48/info", () => Results.Text("""{"ServerVersion":"28.5.0","Swarm":{"LocalNodeState":"active","ControlAvailable":true,"NodeID":"node-1"}}""", "application/json"));
            app.MapGet("/v1.48/swarm", () => Results.Text($$$"""{"ID":"{{{swarmId}}}"}""", "application/json"));
            app.MapGet("/v1.48/nodes", () => Results.Text("""[{"ID":"node-1","Description":{"Hostname":"mgr-1"},"Spec":{"Role":"manager","Availability":"active"},"Status":{"State":"ready"}}]""", "application/json"));
            app.MapGet("/v1.48/networks/{name}", (string name) =>
                Results.Text($$$"""{"Id":"net-ingress","Name":"{{{name}}}","Driver":"overlay","Scope":"swarm","Labels":{"unhost.ingress.swarm":"{{{swarmId}}}"}}""", "application/json"));
            app.MapGet("/v1.48/volumes/{name}", (string name) =>
                Results.Text($$$"""{"Name":"{{{name}}}","Driver":"local","Labels":{"unhost.ingress.swarm":"{{{swarmId}}}","unhost.ingress.admin":"true"}}""", "application/json"));
            app.MapGet("/v1.48/secrets", () => Results.Text("[]", "application/json"));
            app.MapGet("/v1.48/distribution/{**rest}", (string rest) =>
            {
                var image = Uri.UnescapeDataString(rest.EndsWith("/json", StringComparison.Ordinal) ? rest[..^5] : rest);
                var digest = image.Contains('@') ? image[(image.IndexOf('@') + 1)..] : Digest2;
                return Results.Text($$$"""{"Descriptor":{"digest":"{{{digest}}}"}}""", "application/json");
            });

            app.MapGet("/v1.48/services", () => Results.Text(JsonSerializer.Serialize(engine._services.Values.ToArray()), "application/json"));
            app.MapGet("/v1.48/services/{id}", (string id) =>
            {
                var found = engine._services.Values.FirstOrDefault(s =>
                    string.Equals(s.Id, id, StringComparison.Ordinal) ||
                    string.Equals(s.Spec.Name, id, StringComparison.Ordinal));
                return found is null ? Results.NotFound() : Results.Text(JsonSerializer.Serialize(found), "application/json");
            });

            app.MapPost("/v1.48/services/create", async (HttpContext ctx) =>
            {
                var spec = (await JsonSerializer.DeserializeAsync<DockerServiceSpec>(ctx.Request.Body))!;
                var id = $"svc{Interlocked.Increment(ref engine._nextServiceId)}";
                var replicas = spec.Mode?.Replicated?.Replicas ?? 1;
                var service = new DockerServiceListItem(
                    Id: id,
                    Spec: spec,
                    Version: new DockerServiceVersion(1),
                    ServiceStatus: new DockerServiceStatus(replicas, replicas),
                    UpdateStatus: null,
                    PreviousSpec: null);
                engine._services[id] = service;
                return Results.Text($$$"""{"ID":"{{{id}}}"}""", "application/json");
            });

            app.MapPost("/v1.48/services/{id}/update", async (string id, HttpContext ctx) =>
            {
                if (!engine._services.TryGetValue(id, out var existing))
                    return Results.NotFound();
                var spec = (await JsonSerializer.DeserializeAsync<DockerServiceSpec>(ctx.Request.Body))!;
                var replicas = spec.Mode?.Replicated?.Replicas ?? 1;
                var updated = existing with
                {
                    Version = new DockerServiceVersion((existing.Version?.Index ?? 1) + 1),
                    Spec = spec,
                    ServiceStatus = new DockerServiceStatus(replicas, replicas),
                    PreviousSpec = existing.Spec
                };
                engine._services[id] = updated;
                return Results.Text("""{"Warnings":null}""", "application/json");
            });

            app.MapGet("/v1.48/tasks", () =>
            {
                var tasks = engine._services.Values.Select(svc => new DockerSwarmTask(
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

            app.MapGet("/config/", () => Results.Text("{}", "application/json"));
            app.MapGet("/config/{**path}", () => Results.NotFound());
            app.MapPost("/load", () => Results.Ok());
            app.MapDelete("/config/{**path}", () => Results.Ok());

            await app.StartAsync();
            return engine;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            try
            {
                var dir = Path.GetDirectoryName(SocketPath);
                if (dir is not null && Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch { }
        }
    }
}
