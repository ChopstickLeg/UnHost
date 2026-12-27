using Unhost.Application;
using Unhost.Application.Models.Database;
using Unhost.Application.Models.DTO.Request;
using Unhost.Docker;
using Unhost.Docker.Models;

namespace Unhost.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class ApplicationVolumesTests
{
    [Fact]
    public void ValidateVolumeName_AcceptsValidNames_AndRejectsInvalidOrReserved()
    {
        Assert.Equal("app_data-1.vol", ApplicationVolumes.ValidateVolumeName("  app_data-1.vol  "));

        Assert.Throws<ApplicationProblem>(() => ApplicationVolumes.ValidateVolumeName(""));
        Assert.Throws<ApplicationProblem>(() => ApplicationVolumes.ValidateVolumeName("-leading-dash"));
        Assert.Throws<ApplicationProblem>(() => ApplicationVolumes.ValidateVolumeName("bad name/slash"));
        Assert.Throws<ApplicationProblem>(() => ApplicationVolumes.ValidateVolumeName("app..data"));
        Assert.Throws<ApplicationProblem>(() => ApplicationVolumes.ValidateVolumeName("unhost-caddy-data-swarm1"));
        Assert.Throws<ApplicationProblem>(() => ApplicationVolumes.ValidateVolumeName("unhost-agent-cluster1"));
        Assert.Throws<ApplicationProblem>(() => ApplicationVolumes.ValidateVolumeName("unhost-data"));
        Assert.Throws<ApplicationProblem>(() => ApplicationVolumes.ValidateVolumeName("unhost_unhost-data"));

        Assert.True(ApplicationVolumes.IsReservedDockerVolume(new DockerVolume(
            "custom-platform-vol",
            Labels: new Dictionary<string, string> { ["com.docker.compose.volume"] = "unhost-data" })));
        Assert.True(ApplicationVolumes.IsReservedDockerVolume(new DockerVolume(
            "unhost_db",
            Labels: new Dictionary<string, string> { ["com.docker.compose.project"] = "unhost" })));
        Assert.False(ApplicationVolumes.IsReservedDockerVolume(new DockerVolume(
            "app-data",
            Labels: new Dictionary<string, string>
            {
                ["unhost.swarm"] = "swarm-1",
                ["unhost.volume.managed"] = "true"
            })));
    }

    [Fact]
    public void ValidateMountPath_NormalizesAbsolutePaths_AndRejectsRootRelativeOrSecrets()
    {
        Assert.Equal("/var/lib/postgresql/data", ApplicationVolumes.ValidateMountPath(" /var/lib//postgresql/data/ "));

        Assert.Throws<ApplicationProblem>(() => ApplicationVolumes.ValidateMountPath("relative/path"));
        Assert.Throws<ApplicationProblem>(() => ApplicationVolumes.ValidateMountPath("/"));
        Assert.Throws<ApplicationProblem>(() => ApplicationVolumes.ValidateMountPath("/data/../etc"));
        Assert.Throws<ApplicationProblem>(() => ApplicationVolumes.ValidateMountPath("/run/secrets"));
        Assert.Throws<ApplicationProblem>(() => ApplicationVolumes.ValidateMountPath("/run/secrets/db"));
    }

    [Fact]
    public void ValidateVolumeInputs_AllowsMultipleVolumes_AndRejectsDuplicates()
    {
        var validated = ApplicationVolumes.ValidateVolumeInputs([
            new VolumeMountInput("db-data", "/var/lib/db/", ReadOnly: false),
            new VolumeMountInput("db-backups", "/backups", ReadOnly: true)
        ]);

        Assert.Equal(2, validated.Length);
        Assert.Equal("db-data", validated[0].VolumeName);
        Assert.Equal("/var/lib/db", validated[0].MountPath);
        Assert.False(validated[0].ReadOnly);
        Assert.Equal("db-backups", validated[1].VolumeName);
        Assert.Equal("/backups", validated[1].MountPath);
        Assert.True(validated[1].ReadOnly);

        Assert.Throws<ApplicationProblem>(() => ApplicationVolumes.ValidateVolumeInputs([
            new VolumeMountInput("dup-vol", "/data"),
            new VolumeMountInput("dup-vol", "/cache")
        ]));

        Assert.Throws<ApplicationProblem>(() => ApplicationVolumes.ValidateVolumeInputs([
            new VolumeMountInput("vol-a", "/data/"),
            new VolumeMountInput("vol-b", "/data")
        ]));
    }

    [Fact]
    public void PlacementHelpers_PreserveNonNodeIdConstraints_AndRejectConflictingNodePins()
    {
        var placement = new DockerPlacement { Constraints = ["node.labels.tier==storage", "node.id==node-old"] };
        var updated = SwarmServices.WithPinnedNodeConstraint(placement, "node-new");

        Assert.NotNull(updated?.Constraints);
        Assert.Equal(["node.labels.tier==storage", "node.id==node-new"], updated.Constraints);
        Assert.Equal("node-new", SwarmServices.ExtractPinnedNodeId(updated.Constraints));

        var cleared = SwarmServices.WithPinnedNodeConstraint(updated, null);
        Assert.Equal(["node.labels.tier==storage"], cleared!.Constraints!);

        Assert.Throws<ApplicationProblem>(() => ApplicationVolumes.ResolveRequestedStorageNodeId(
            "node-a", ["node.id==node-b"]));
        Assert.Throws<ApplicationProblem>(() => ApplicationVolumes.ResolveRequestedStorageNodeId(
            "node-a", ["node.hostname==worker-1"]));
    }

    [Fact]
    public void DescribeStorage_ExplainsMissingUnavailableDrainedAndPausedNodes()
    {
        var spec = new DockerServiceSpec
        {
            Name = "ledger",
            UpdateConfig = new DockerUpdateConfig { Order = "stop-first", Parallelism = 1 },
            TaskTemplate = new DockerServiceTaskTemplate
            {
                Placement = new DockerPlacement { Constraints = ["node.id==node-2"] },
                ContainerSpec = new DockerServiceContainerSpec
                {
                    Mounts =
                    [
                        new DockerMount { Type = "volume", Source = "ledger-data", Target = "/data" },
                        new DockerMount { Type = "volume", Source = "ledger-wal", Target = "/wal" }
                    ]
                }
            }
        };
        var tracked = new Dictionary<string, SwarmVolume>(StringComparer.Ordinal)
        {
            ["ledger-data"] = new SwarmVolume
            {
                SwarmId = "swarm-1",
                Name = "ledger-data",
                StorageNodeId = "node-2",
                StorageNodeHostname = "worker-east",
                CreatedAt = 1,
                UpdatedAt = 1
            }
        };

        // Missing node
        var missing = ApplicationVolumes.DescribeStorage(spec, [], tracked);
        Assert.NotNull(missing);
        Assert.Equal("missing", missing.StorageNodeStatus);
        Assert.Equal("worker-east", missing.StorageNodeHostname);
        Assert.Equal(2, missing.Volumes.Length);
        Assert.True(missing.SingleWriterEnforced);
        Assert.Contains("no longer present", missing.WaitingReason!, StringComparison.OrdinalIgnoreCase);

        // Down node
        var downNode = new DockerNodeResponse("node-2", new("worker", "active"), new("worker-east"), new("down"), null);
        var unavailable = ApplicationVolumes.DescribeStorage(spec, [downNode], tracked);
        Assert.Equal("unavailable", unavailable!.StorageNodeStatus);
        Assert.Contains("down", unavailable.WaitingReason!, StringComparison.OrdinalIgnoreCase);

        // Drained node
        var drainedNode = new DockerNodeResponse("node-2", new("worker", "drain"), new("worker-east"), new("ready"), null);
        var drained = ApplicationVolumes.DescribeStorage(spec, [drainedNode], tracked);
        Assert.Equal("drained", drained!.StorageNodeStatus);
        Assert.Contains("drain", drained.WaitingReason!, StringComparison.OrdinalIgnoreCase);

        // Ready active node
        var healthyNode = new DockerNodeResponse("node-2", new("worker", "active"), new("worker-east"), new("ready"), null);
        var ready = ApplicationVolumes.DescribeStorage(spec, [healthyNode], tracked);
        Assert.Equal("ready", ready!.StorageNodeStatus);
        Assert.Null(ready.WaitingReason);

        // Ready active node with resource-reservation failure must NOT be misclassified as storage-node waiting.
        var resourceTask = new DockerSwarmTask(
            "task-oom", "svc-1", "running",
            new DockerTaskStatus("pending", "pending", "no suitable node (insufficient resources on 1 node)"),
            1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, spec.TaskTemplate);
        var readyWithResourceErr = ApplicationVolumes.DescribeStorage(spec, [healthyNode], tracked, [resourceTask]);
        Assert.Equal("ready", readyWithResourceErr!.StorageNodeStatus);
        Assert.Null(readyWithResourceErr.WaitingReason);
    }

    [Fact]
    public void MergeNonVolumeMounts_PreservesVolumeOptionsAndConsistencyForRetainedMounts()
    {
        var existing = new[]
        {
            new DockerMount { Type = "tmpfs", Target = "/tmp/cache" },
            new DockerMount
            {
                Type = "volume",
                Source = "app-data",
                Target = "/data/sub",
                ReadOnly = false,
                Consistency = "consistent",
                VolumeOptions = new DockerVolumeOptions
                {
                    NoCopy = true,
                    Subpath = "tenant-a",
                    DriverConfig = new DockerDriverConfig
                    {
                        Name = "local",
                        Options = new Dictionary<string, string> { ["o"] = "bind" }
                    }
                }
            }
        };

        var merged = ApplicationVolumes.MergeNonVolumeMounts(existing, [
            new ApplicationVolumes.ValidatedVolumeMount("app-data", "/data/sub", ReadOnly: true),
            new ApplicationVolumes.ValidatedVolumeMount("app-logs", "/logs", ReadOnly: false)
        ]);

        Assert.Equal(3, merged.Length);
        Assert.Contains(merged, m => m.Type == "tmpfs" && m.Target == "/tmp/cache");

        var retained = Assert.Single(merged, m => m.Source == "app-data");
        Assert.True(retained.ReadOnly);
        Assert.Equal("consistent", retained.Consistency);
        Assert.NotNull(retained.VolumeOptions);
        Assert.True(retained.VolumeOptions.NoCopy);
        Assert.Equal("tenant-a", retained.VolumeOptions.Subpath);
        Assert.Equal("local", retained.VolumeOptions.DriverConfig!.Name);

        var added = Assert.Single(merged, m => m.Source == "app-logs");
        Assert.Null(added.VolumeOptions);
    }
}
