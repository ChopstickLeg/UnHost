using Unhost.Application;
using Unhost.Docker.Models;

namespace Unhost.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class DeploymentSnapshotTests
{
    private const string DigestV1 = "sha256:1111111111111111111111111111111111111111111111111111111111111111";
    private const string DigestV2 = "sha256:2222222222222222222222222222222222222222222222222222222222222222";

    [Fact]
    public void CaptureAndApply_PreservesMountsPlacementAndIngressWhileRestoringImageAndSettings()
    {
        var secretLabels = ApplicationSettings.BuildSecretLabels(
            "swarm-1", "billing", "intent-1", "db_password", "db_password", 1, 1700000000000,
            "unhost.swarm", "unhost.application", "unhost.intent");
        var swarmSecrets = new Dictionary<string, DockerSecret>(StringComparer.Ordinal)
        {
            ["sec-1"] = new("sec-1", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, new("uh-intent-db-v1", secretLabels))
        };

        var v1Spec = new DockerServiceSpec
        {
            Name = "billing",
            Mode = new() { Replicated = new() { Replicas = 1 } },
            TaskTemplate = new()
            {
                ContainerSpec = new()
                {
                    Image = $"ghcr.io/team/app@{DigestV1}",
                    Env = ["LOG_LEVEL=info"],
                    Secrets = [ApplicationSettings.BuildSecretReference("sec-1", "uh-intent-db-v1", "db_password")]
                }
            }
        };

        var snapshot = DeploymentSnapshots.Capture(v1Spec, swarmSecrets, "cred-1", "web");
        var json = DeploymentSnapshots.Serialize(snapshot);
        var roundTripped = DeploymentSnapshots.Deserialize(json)!;

        Assert.Equal($"ghcr.io/team/app@{DigestV1}", roundTripped.Image);
        Assert.Equal(DigestV1, DeploymentSnapshots.ExtractDigest(roundTripped.Image));
        Assert.Equal(["LOG_LEVEL=info"], roundTripped.Env!);
        var savedSecret = Assert.Single(roundTripped.Secrets!);
        Assert.Equal("db_password", savedSecret.Name);
        Assert.Equal("sec-1", savedSecret.SecretId);
        Assert.Equal(1, savedSecret.Version);

        // Live v2 service has a volume mount, placement constraint, ingress network, and 2 replicas.
        var liveMount = new DockerMount
        {
            Type = "volume",
            Source = "billing-data",
            Target = "/var/lib/data",
            ReadOnly = false
        };
        var liveIngress = new DockerNetworkAttachmentConfig
        {
            Target = "unhost-ingress",
            Aliases = ["route-svc-1"]
        };
        var livePlacement = new DockerPlacement { Constraints = ["node.id==node-1"] };
        var liveSpec = new DockerServiceSpec
        {
            Name = "billing",
            Mode = new() { Replicated = new() { Replicas = 2 } },
            TaskTemplate = new()
            {
                Placement = livePlacement,
                Networks = [liveIngress],
                ContainerSpec = new()
                {
                    Image = $"ghcr.io/team/app@{DigestV2}",
                    Env = ["LOG_LEVEL=debug", "EXTRA=1"],
                    Mounts = [liveMount]
                }
            }
        };

        var resolved = DeploymentSnapshots.ResolveSecrets(roundTripped.Secrets, liveSpec, swarmSecrets);
        Assert.Null(resolved.MissingSecretError);
        var restored = DeploymentSnapshots.ApplyToLiveSpec(
            liveSpec, roundTripped, resolved.References,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["unhost.application"] = "billing" },
            forceUpdateIfUnchanged: true);

        // Image, env, and secrets restored to v1.
        Assert.Equal($"ghcr.io/team/app@{DigestV1}", restored.TaskTemplate!.ContainerSpec!.Image);
        Assert.Equal(["LOG_LEVEL=info"], restored.TaskTemplate.ContainerSpec.Env!);
        Assert.Equal("sec-1", Assert.Single(restored.TaskTemplate.ContainerSpec.Secrets!).SecretID);

        // Live volumes/mounts, placement, and ingress network remain intact; writable local volume
        // enforces single-writer replicas (<= 1) and stop-first rollout/rollback order.
        var preservedMount = Assert.Single(restored.TaskTemplate.ContainerSpec.Mounts!);
        Assert.Equal("billing-data", preservedMount.Source);
        Assert.Equal("/var/lib/data", preservedMount.Target);
        Assert.Equal(["node.id==node-1"], restored.TaskTemplate.Placement!.Constraints!);
        Assert.Equal("unhost-ingress", Assert.Single(restored.TaskTemplate.Networks!).Target);
        Assert.Equal(1ul, restored.Mode!.Replicated!.Replicas);
        Assert.Equal("stop-first", restored.UpdateConfig!.Order);
        Assert.Equal(1ul, restored.UpdateConfig.Parallelism);
        Assert.Equal("stop-first", restored.RollbackConfig!.Order);
        Assert.Equal(1ul, restored.RollbackConfig.Parallelism);

        // When no writable local volume is attached (e.g. read-only volume), live replica count > 1 is preserved.
        var readOnlyLive = liveSpec with
        {
            TaskTemplate = liveSpec.TaskTemplate! with
            {
                ContainerSpec = liveSpec.TaskTemplate.ContainerSpec! with
                {
                    Mounts = [liveMount with { ReadOnly = true }]
                }
            }
        };
        var readOnlyRestored = DeploymentSnapshots.ApplyToLiveSpec(
            readOnlyLive, roundTripped, resolved.References,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["unhost.application"] = "billing" },
            forceUpdateIfUnchanged: false);
        Assert.Equal(2ul, readOnlyRestored.Mode!.Replicated!.Replicas);
    }

    [Fact]
    public void ResolveSecrets_RetainsActiveRotatedVersionWhenHistoricalSecretWasPruned_AndErrorsWhenCompletelyRemoved()
    {
        var v2Labels = ApplicationSettings.BuildSecretLabels(
            "swarm-1", "billing", "intent-1", "db_password", "db_password", 2, 1700000005000,
            "unhost.swarm", "unhost.application", "unhost.intent");
        var liveSwarmSecrets = new Dictionary<string, DockerSecret>(StringComparer.Ordinal)
        {
            ["sec-v2"] = new("sec-v2", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, new("uh-intent-db-v2", v2Labels))
        };

        var liveSpecWithV2 = new DockerServiceSpec
        {
            Name = "billing",
            TaskTemplate = new()
            {
                ContainerSpec = new()
                {
                    Image = $"ghcr.io/team/app@{DigestV2}",
                    Secrets = [ApplicationSettings.BuildSecretReference("sec-v2", "uh-intent-db-v2", "db_password")]
                }
            }
        };

        var historicalSecrets = new[]
        {
            new DeploymentSecretSnapshot("db_password", "db_password", 1, "sec-v1-pruned", "uh-intent-db-v1")
        };

        // Rotated secret: v1 was pruned, v2 is active on the service -> retains v2 with note.
        var rotatedResult = DeploymentSnapshots.ResolveSecrets(historicalSecrets, liveSpecWithV2, liveSwarmSecrets);
        Assert.Null(rotatedResult.MissingSecretError);
        Assert.Equal("sec-v2", Assert.Single(rotatedResult.References!).SecretID);
        Assert.Contains("retained active v2", Assert.Single(rotatedResult.Notes));

        // Completely removed secret: neither v1 nor any live version exists -> returns clear error unless keepCurrentSecrets=true.
        var liveSpecNoSecrets = new DockerServiceSpec
        {
            Name = "billing",
            TaskTemplate = new() { ContainerSpec = new() { Image = $"ghcr.io/team/app@{DigestV2}" } }
        };
        var removedResult = DeploymentSnapshots.ResolveSecrets(
            historicalSecrets, liveSpecNoSecrets, new Dictionary<string, DockerSecret>(StringComparer.Ordinal));
        Assert.NotNull(removedResult.MissingSecretError);
        Assert.Contains("db_password", removedResult.MissingSecretError);

        var keepCurrentResult = DeploymentSnapshots.ResolveSecrets(
            historicalSecrets, liveSpecNoSecrets, new Dictionary<string, DockerSecret>(StringComparer.Ordinal),
            keepCurrentSecrets: true);
        Assert.Null(keepCurrentResult.MissingSecretError);
        Assert.Null(keepCurrentResult.References);
    }

    [Fact]
    public void CaptureAndApply_RestoresResourcesAndRestartPolicyAndDetectsRuntimeMismatch()
    {
        var workingSpec = new DockerServiceSpec
        {
            Name = "api",
            Mode = new() { Replicated = new() { Replicas = 1 } },
            TaskTemplate = new()
            {
                Resources = new() { Limits = new() { MemoryBytes = 256 * 1024 * 1024 } },
                RestartPolicy = new() { Condition = "on-failure", MaxAttempts = 3 },
                ContainerSpec = new()
                {
                    Image = $"ghcr.io/team/app@{DigestV1}",
                    Command = ["dotnet", "app.dll"]
                }
            }
        };

        var snapshot = DeploymentSnapshots.Capture(workingSpec, null, null, "web");
        var brokenLiveSpec = workingSpec with
        {
            TaskTemplate = workingSpec.TaskTemplate with
            {
                Resources = new() { Limits = new() { MemoryBytes = 8 * 1024 * 1024 } },
                RestartPolicy = new() { Condition = "none" },
                ContainerSpec = workingSpec.TaskTemplate.ContainerSpec with
                {
                    Mounts = [new() { Type = "volume", Source = "api-data", Target = "/data" }]
                }
            }
        };

        Assert.False(DeploymentSnapshots.SpecMatchesSnapshot(brokenLiveSpec, snapshot));

        var restored = DeploymentSnapshots.ApplyToLiveSpec(
            brokenLiveSpec,
            snapshot,
            null,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["unhost.application"] = "api" },
            forceUpdateIfUnchanged: true);

        Assert.Equal(256 * 1024 * 1024, restored.TaskTemplate!.Resources!.Limits!.MemoryBytes);
        Assert.Equal("on-failure", restored.TaskTemplate.RestartPolicy!.Condition);
        Assert.Equal("api-data", Assert.Single(restored.TaskTemplate.ContainerSpec!.Mounts!).Source);
        Assert.True(DeploymentSnapshots.SpecMatchesSnapshot(restored, snapshot));
    }

    [Fact]
    public void SanitizeDiagnosticText_RedactsCredentialsAndBoundsLength()
    {
        var cases = new (string Input, string[] MustNotContain)[]
        {
            ("pull failed for https://alice:s3cr3tpass@registry.internal/v2", ["s3cr3tpass"]),
            ("Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig", ["eyJhbGciOiJIUzI1NiJ9", "payload.sig"]),
            ("Authorization: Basic dXNlcjpwYXNzd29yZA==", ["dXNlcjpwYXNzd29yZA=="]),
            ("failed with Basic YTpi", ["YTpi"]),
            ("Authorization: Digest username=\"alice\", realm=\"reg\", nonce=\"secret-nonce-123\", response=\"deadbeef9999\"", ["secret-nonce-123", "deadbeef9999"]),
            ("Authorization: Negotiate YWJjZA==", ["YWJjZA=="]),
            ("Authorization: ApiKey sk-live-secret-123", ["sk-live-secret-123"]),
            ("Proxy-Authorization: Negotiate cHJveHktc2VjcmV0", ["cHJveHktc2VjcmV0"]),
            ("Proxy-Authorization: ApiKey proxy-key-456", ["proxy-key-456"]),
            ("{\"password\":\"json\\\"pw-999\",\"token\":\"json-tok-888\",\"proxy-authorization\":\"json-proxy-777\"}", ["pw-999", "json-tok-888", "json-proxy-777"]),
            ("registry error token=my-secret-token", ["my-secret-token"]),
            ("key leak\n-----BEGIN PRIVATE KEY-----\nABCDEF\n-----END PRIVATE KEY-----", ["ABCDEF"])
        };

        foreach (var (input, forbidden) in cases)
        {
            var sanitized = SwarmApplications.SanitizeDiagnosticText(input, "fallback", maxLength: 600);
            Assert.Contains("[REDACTED]", sanitized, StringComparison.Ordinal);
            Assert.DoesNotContain('\n', sanitized);
            foreach (var secret in forbidden)
                Assert.DoesNotContain(secret, sanitized, StringComparison.Ordinal);
        }

        var oversized = new string('x', 500);
        var bounded = SwarmApplications.SanitizeDiagnosticText(oversized, "fallback", maxLength: 100);
        Assert.True(bounded.Length <= 100);
        Assert.EndsWith("…", bounded, StringComparison.Ordinal);
    }

    [Fact]
    public void SpecAndTaskMatching_IgnoresDockerSwarmDefaultFieldPopulation()
    {
        // Pre-dispatch create spec omits Swarm server-side defaults.
        var createSpec = new DockerServiceSpec
        {
            Name = "demo-app",
            Mode = new() { Replicated = new() { Replicas = 1 } },
            TaskTemplate = new()
            {
                ContainerSpec = new()
                {
                    Image = $"localhost:5000/demo-app@{DigestV1}",
                    Env = ["APP_BANNER=hello-v1"]
                }
            }
        };
        var snapshot = DeploymentSnapshots.Capture(createSpec, null, null, "web");

        // Live Docker Swarm service spec populates server-side defaults.
        var liveSwarmSpec = new DockerServiceSpec
        {
            Name = "demo-app",
            Mode = new() { Replicated = new() { Replicas = 1 } },
            TaskTemplate = new()
            {
                ContainerSpec = new()
                {
                    Image = $"localhost:5000/demo-app@{DigestV1}",
                    Env = ["APP_BANNER=hello-v1"],
                    StopGracePeriod = 10_000_000_000L,
                    DNSConfig = new DockerDnsConfig(),
                    Isolation = "default"
                },
                Resources = new DockerTaskResources(),
                RestartPolicy = new DockerRestartPolicy
                {
                    Condition = "any",
                    Delay = 5_000_000_000L,
                    MaxAttempts = 0
                },
                ForceUpdate = 0,
                Runtime = "container"
            }
        };

        // Live Docker Swarm task spec omits most defaults while keeping Isolation="default" and ForceUpdate=0.
        var liveTaskTemplate = new DockerServiceTaskTemplate
        {
            ContainerSpec = new()
            {
                Image = $"localhost:5000/demo-app@{DigestV1}",
                Env = ["APP_BANNER=hello-v1"],
                Isolation = "default"
            },
            ForceUpdate = 0
        };

        Assert.True(DeploymentSnapshots.SpecMatchesSnapshot(liveSwarmSpec, snapshot, checkForceUpdate: true));
        Assert.True(DeploymentSnapshots.TaskTemplateMatchesSnapshot(liveTaskTemplate, snapshot, checkForceUpdate: true));

        // Capture from live Swarm spec must also match the sparser live task spec.
        var liveSnapshot = DeploymentSnapshots.Capture(liveSwarmSpec, null, null, "web");
        Assert.True(DeploymentSnapshots.TaskTemplateMatchesSnapshot(liveTaskTemplate, liveSnapshot, checkForceUpdate: true));

        // Non-default changes (including explicit Delay = 0 vs 5s default) must still be detected as mismatches.
        var customRestart = liveSwarmSpec with
        {
            TaskTemplate = liveSwarmSpec.TaskTemplate with
            {
                RestartPolicy = new DockerRestartPolicy { Condition = "on-failure", MaxAttempts = 2 }
            }
        };
        Assert.False(DeploymentSnapshots.SpecMatchesSnapshot(customRestart, snapshot));

        var zeroDelayRestart = liveSwarmSpec with
        {
            TaskTemplate = liveSwarmSpec.TaskTemplate with
            {
                RestartPolicy = new DockerRestartPolicy { Condition = "any", Delay = 0 }
            }
        };
        Assert.False(DeploymentSnapshots.SpecMatchesSnapshot(zeroDelayRestart, snapshot));

        // Redeploying an initial snapshot (omitting Swarm defaults) onto a live Swarm service that has
        // server-populated defaults must still recognize semantic equivalence and increment ForceUpdate.
        var forcedRedeploy = DeploymentSnapshots.ApplyToLiveSpec(
            liveSwarmSpec,
            snapshot,
            resolvedSecrets: null,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["unhost.application"] = "demo-app" },
            forceUpdateIfUnchanged: true);
        Assert.Equal(1ul, forcedRedeploy.TaskTemplate!.ForceUpdate);
    }

    [Fact]
    public void ResolveSecrets_PreservesUnchangedExternallyOwnedSecretReferences()
    {
        var externalRef = new DockerSecretReference
        {
            SecretID = "ext-sec-1",
            SecretName = "corp-shared-tls",
            File = new DockerFileTarget { Name = "tls.key", UID = "0", GID = "0", Mode = 292 }
        };

        var liveSpec = new DockerServiceSpec
        {
            Name = "billing",
            TaskTemplate = new()
            {
                ContainerSpec = new()
                {
                    Image = $"ghcr.io/team/app@{DigestV2}",
                    Secrets = [externalRef]
                }
            }
        };

        // Snapshot captured with the external secret, while LoadApplicationSecretsAsync returns only app-owned secrets (empty).
        var snapshot = DeploymentSnapshots.Capture(liveSpec, swarmSecrets: null, null, "web");
        var resolved = DeploymentSnapshots.ResolveSecrets(
            snapshot.Secrets,
            liveSpec,
            liveSwarmSecrets: new Dictionary<string, DockerSecret>(StringComparer.Ordinal));

        Assert.Null(resolved.MissingSecretError);
        var preserved = Assert.Single(resolved.References!);
        Assert.Equal("ext-sec-1", preserved.SecretID);
        Assert.Equal("corp-shared-tls", preserved.SecretName);
        Assert.Equal("tls.key", preserved.File!.Name);
    }
}
