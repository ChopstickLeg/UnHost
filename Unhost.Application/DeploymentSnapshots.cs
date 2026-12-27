using System.Text.Json;
using System.Text.Json.Serialization;
using Unhost.Application.Models.Database;
using Unhost.Application.Models.DTO.Response;
using Unhost.Docker;
using Unhost.Docker.Models;

namespace Unhost.Application;

public sealed record DeploymentSecretSnapshot(
    string Name,
    string Target,
    int Version,
    string SecretId,
    string SecretName,
    string? Uid = "0",
    string? Gid = "0",
    uint? Mode = ApplicationSettings.DefaultSecretFileMode);

public sealed record DeploymentSpecSnapshot(
    string? Image,
    string[]? Env,
    DeploymentSecretSnapshot[]? Secrets,
    string[]? Command,
    string[]? Args,
    string? Dir,
    string? User,
    DockerHealthConfig? Healthcheck,
    string? StopSignal,
    long? StopGracePeriod,
    DockerUpdateConfig? UpdateConfig,
    DockerRollbackConfig? RollbackConfig,
    ulong Replicas,
    string? Kind,
    string? RegistryCredentialId,
    ulong? ForceUpdate = null,
    Dictionary<string, string>? ContainerLabels = null,
    string? Hostname = null,
    string[]? Groups = null,
    DockerContainerPrivileges? Privileges = null,
    bool? TTY = null,
    bool? OpenStdin = null,
    bool? ReadOnly = null,
    string[]? Hosts = null,
    DockerDnsConfig? DNSConfig = null,
    long? OomScoreAdj = null,
    DockerConfigReference[]? Configs = null,
    string? Isolation = null,
    bool? Init = null,
    Dictionary<string, string>? Sysctls = null,
    string[]? CapabilityAdd = null,
    string[]? CapabilityDrop = null,
    DockerUlimit[]? Ulimits = null,
    DockerTaskResources? Resources = null,
    DockerRestartPolicy? RestartPolicy = null,
    string? Runtime = null,
    DockerLogDriver? LogDriver = null);

public readonly record struct ResolvedSnapshotSecrets(
    DockerSecretReference[]? References,
    string[] Notes,
    string? MissingSecretError);

public static class DeploymentSnapshots
{
    private static readonly DeploymentSnapshotJsonContext Json = DeploymentSnapshotJsonContext.Default;

    public static string? ExtractDigest(string? image)
    {
        if (string.IsNullOrWhiteSpace(image))
            return null;
        var separator = image.IndexOf('@');
        return separator < 0 || separator == image.Length - 1
            ? null
            : image[(separator + 1)..];
    }

    public static DeploymentSpecSnapshot Capture(
        DockerServiceSpec spec,
        IReadOnlyDictionary<string, DockerSecret>? swarmSecrets,
        string? registryCredentialId,
        string? kind)
    {
        var task = spec.TaskTemplate;
        var container = task?.ContainerSpec;
        var env = container?.Env is { Length: > 0 } ? container.Env.ToArray() : null;
        var secretRefs = container?.Secrets;
        DeploymentSecretSnapshot[]? secrets = null;
        if (secretRefs is { Length: > 0 })
        {
            var resolved = new DeploymentSecretSnapshot[secretRefs.Length];
            var secretMap = swarmSecrets ?? new Dictionary<string, DockerSecret>(StringComparer.Ordinal);
            for (var i = 0; i < secretRefs.Length; i++)
            {
                var reference = secretRefs[i];
                var (name, target, version, _, _) = ApplicationSettings.ResolveSecretMetadata(reference, secretMap);
                resolved[i] = new DeploymentSecretSnapshot(
                    Name: name,
                    Target: target,
                    Version: version,
                    SecretId: reference.SecretID ?? string.Empty,
                    SecretName: reference.SecretName ?? string.Empty,
                    Uid: reference.File?.UID ?? "0",
                    Gid: reference.File?.GID ?? "0",
                    Mode: reference.File?.Mode ?? ApplicationSettings.DefaultSecretFileMode);
            }
            secrets = resolved;
        }

        return new DeploymentSpecSnapshot(
            Image: container?.Image,
            Env: env,
            Secrets: secrets,
            Command: container?.Command?.ToArray(),
            Args: container?.Args?.ToArray(),
            Dir: container?.Dir,
            User: container?.User,
            Healthcheck: container?.Healthcheck,
            StopSignal: container?.StopSignal,
            StopGracePeriod: container?.StopGracePeriod,
            UpdateConfig: spec.UpdateConfig,
            RollbackConfig: spec.RollbackConfig,
            Replicas: spec.Mode?.Replicated?.Replicas ?? 1,
            Kind: kind,
            RegistryCredentialId: string.IsNullOrWhiteSpace(registryCredentialId) ? null : registryCredentialId.Trim(),
            ForceUpdate: task?.ForceUpdate,
            ContainerLabels: container?.Labels is { Count: > 0 } ? new Dictionary<string, string>(container.Labels, StringComparer.Ordinal) : null,
            Hostname: container?.Hostname,
            Groups: container?.Groups?.ToArray(),
            Privileges: container?.Privileges,
            TTY: container?.TTY,
            OpenStdin: container?.OpenStdin,
            ReadOnly: container?.ReadOnly,
            Hosts: container?.Hosts?.ToArray(),
            DNSConfig: container?.DNSConfig,
            OomScoreAdj: container?.OomScoreAdj,
            Configs: container?.Configs?.ToArray(),
            Isolation: container?.Isolation,
            Init: container?.Init,
            Sysctls: container?.Sysctls is { Count: > 0 } ? new Dictionary<string, string>(container.Sysctls, StringComparer.Ordinal) : null,
            CapabilityAdd: container?.CapabilityAdd?.ToArray(),
            CapabilityDrop: container?.CapabilityDrop?.ToArray(),
            Ulimits: container?.Ulimits?.ToArray(),
            Resources: task?.Resources,
            RestartPolicy: task?.RestartPolicy,
            Runtime: task?.Runtime,
            LogDriver: task?.LogDriver);
    }

    public static string Serialize(DeploymentSpecSnapshot snapshot) =>
        JsonSerializer.Serialize(snapshot, Json.DeploymentSpecSnapshot);

    public static DeploymentSpecSnapshot? Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize(json, Json.DeploymentSpecSnapshot);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static ResolvedSnapshotSecrets ResolveSecrets(
        DeploymentSecretSnapshot[]? snapshotSecrets,
        DockerServiceSpec liveSpec,
        IReadOnlyDictionary<string, DockerSecret> liveSwarmSecrets,
        bool keepCurrentSecrets = false)
    {
        if (keepCurrentSecrets)
        {
            var currentRefs = liveSpec.TaskTemplate?.ContainerSpec?.Secrets;
            return new ResolvedSnapshotSecrets(
                currentRefs is { Length: > 0 } ? currentRefs.ToArray() : null,
                ["Retained currently attached secrets."],
                null);
        }

        if (snapshotSecrets is not { Length: > 0 })
            return new ResolvedSnapshotSecrets(null, [], null);

        var liveRefs = liveSpec.TaskTemplate?.ContainerSpec?.Secrets ?? [];
        var liveBySecretId = new Dictionary<string, DockerSecretReference>(StringComparer.Ordinal);
        var liveByLogicalKey = new Dictionary<(string Name, string Target), (DockerSecretReference Ref, int Version)>();
        foreach (var liveRef in liveRefs)
        {
            if (!string.IsNullOrWhiteSpace(liveRef.SecretID))
                liveBySecretId[liveRef.SecretID] = liveRef;

            var (name, target, version, _, managed) = ApplicationSettings.ResolveSecretMetadata(liveRef, liveSwarmSecrets);
            if (managed)
                liveByLogicalKey[(name, target)] = (liveRef, version);
        }

        var references = new List<DockerSecretReference>(snapshotSecrets.Length);
        var notes = new List<string>();

        foreach (var item in snapshotSecrets)
        {
            if (!string.IsNullOrWhiteSpace(item.SecretId) && liveSwarmSecrets.ContainsKey(item.SecretId))
            {
                references.Add(new DockerSecretReference
                {
                    SecretID = item.SecretId,
                    SecretName = string.IsNullOrWhiteSpace(item.SecretName)
                        ? liveSwarmSecrets[item.SecretId].Spec.Name
                        : item.SecretName,
                    File = new DockerFileTarget
                    {
                        Name = item.Target,
                        UID = item.Uid ?? "0",
                        GID = item.Gid ?? "0",
                        Mode = item.Mode ?? ApplicationSettings.DefaultSecretFileMode
                    }
                });
                continue;
            }

            if (!string.IsNullOrWhiteSpace(item.SecretId) && liveBySecretId.TryGetValue(item.SecretId, out var attachedRef))
            {
                // Preserve unchanged externally owned (or still-attached) secret references directly
                // without requiring them to appear in application-owned secret listings.
                references.Add(attachedRef);
                continue;
            }

            if (liveByLogicalKey.TryGetValue((item.Name, item.Target), out var activeMatch))
            {
                references.Add(activeMatch.Ref);
                notes.Add($"Secret '{item.Name}' v{item.Version} was pruned from Docker Swarm; retained active v{activeMatch.Version}.");
                continue;
            }

            return new ResolvedSnapshotSecrets(
                null,
                notes.ToArray(),
                $"Secret '{item.Name}' (v{item.Version}) is no longer in Docker Swarm and its value is not stored by UnHost. Re-add the secret or redeploy with current secrets.");
        }

        return new ResolvedSnapshotSecrets(
            references.Count > 0 ? references.ToArray() : null,
            notes.ToArray(),
            null);
    }

    public static DockerServiceSpec ApplyToLiveSpec(
        DockerServiceSpec liveSpec,
        DeploymentSpecSnapshot snapshot,
        DockerSecretReference[]? resolvedSecrets,
        Dictionary<string, string> restoredLabels,
        bool forceUpdateIfUnchanged)
    {
        var liveTask = liveSpec.TaskTemplate ?? new DockerServiceTaskTemplate();
        var liveContainer = liveTask.ContainerSpec ?? new DockerServiceContainerSpec();

        // Preserve live Mounts (volumes), Placement, Networks (ingress), EndpointSpec, and Mode (replicas)
        // so rolling back an image or settings leaves volume contents and public routes intact, while
        // restoring all mutable runtime settings (image, env, secrets, limits, restart policy, healthcheck, etc.).
        var restoredContainer = liveContainer with
        {
            Image = snapshot.Image ?? liveContainer.Image,
            Labels = snapshot.ContainerLabels is { Count: > 0 }
                ? new Dictionary<string, string>(snapshot.ContainerLabels, StringComparer.Ordinal)
                : null,
            Command = snapshot.Command?.ToArray(),
            Args = snapshot.Args?.ToArray(),
            Hostname = snapshot.Hostname,
            Env = snapshot.Env is { Length: > 0 } ? snapshot.Env.ToArray() : null,
            Dir = snapshot.Dir,
            User = snapshot.User,
            Groups = snapshot.Groups?.ToArray(),
            Privileges = snapshot.Privileges,
            TTY = snapshot.TTY,
            OpenStdin = snapshot.OpenStdin,
            ReadOnly = snapshot.ReadOnly,
            StopSignal = snapshot.StopSignal,
            StopGracePeriod = snapshot.StopGracePeriod,
            Healthcheck = snapshot.Healthcheck,
            Hosts = snapshot.Hosts?.ToArray(),
            DNSConfig = snapshot.DNSConfig,
            Secrets = resolvedSecrets is { Length: > 0 } ? resolvedSecrets : null,
            OomScoreAdj = snapshot.OomScoreAdj,
            Configs = snapshot.Configs?.ToArray(),
            Isolation = snapshot.Isolation,
            Init = snapshot.Init,
            Sysctls = snapshot.Sysctls is { Count: > 0 }
                ? new Dictionary<string, string>(snapshot.Sysctls, StringComparer.Ordinal)
                : null,
            CapabilityAdd = snapshot.CapabilityAdd?.ToArray(),
            CapabilityDrop = snapshot.CapabilityDrop?.ToArray(),
            Ulimits = snapshot.Ulimits?.ToArray()
        };

        var restoredTask = liveTask with
        {
            ContainerSpec = restoredContainer,
            Resources = snapshot.Resources,
            RestartPolicy = snapshot.RestartPolicy,
            Runtime = snapshot.Runtime,
            LogDriver = snapshot.LogDriver
        };

        if (forceUpdateIfUnchanged && TaskTemplatesSemanticallyEqual(liveTask, restoredTask))
        {
            restoredTask = restoredTask with
            {
                ForceUpdate = checked(liveTask.ForceUpdate.GetValueOrDefault() + 1)
            };
        }

        var mode = liveSpec.Mode?.Replicated is not null
            ? liveSpec.Mode
            : new DockerServiceMode { Replicated = new DockerReplicatedService { Replicas = snapshot.Replicas } };

        var restoredSpec = liveSpec with
        {
            Labels = restoredLabels,
            Mode = mode,
            TaskTemplate = restoredTask,
            UpdateConfig = snapshot.UpdateConfig,
            RollbackConfig = snapshot.RollbackConfig
        };

        if (SwarmServices.HasWritableLocalVolume(restoredSpec))
        {
            if ((restoredSpec.Mode?.Replicated?.Replicas ?? 1) > 1)
            {
                restoredSpec = restoredSpec with
                {
                    Mode = new DockerServiceMode { Replicated = new DockerReplicatedService { Replicas = 1 } }
                };
            }
            restoredSpec = SwarmServices.EnforceSingleWriterUpdatePolicy(restoredSpec);
        }

        return restoredSpec;
    }

    public static DockerSecretReference[]? ToSecretReferences(DeploymentSecretSnapshot[]? snapshotSecrets)
    {
        if (snapshotSecrets is not { Length: > 0 })
            return null;

        var references = new DockerSecretReference[snapshotSecrets.Length];
        for (var i = 0; i < snapshotSecrets.Length; i++)
        {
            var item = snapshotSecrets[i];
            references[i] = new DockerSecretReference
            {
                SecretID = item.SecretId,
                SecretName = item.SecretName,
                File = new DockerFileTarget
                {
                    Name = item.Target,
                    UID = item.Uid ?? "0",
                    GID = item.Gid ?? "0",
                    Mode = item.Mode ?? ApplicationSettings.DefaultSecretFileMode
                }
            };
        }
        return references;
    }

    public static bool TaskTemplateMatchesSnapshot(
        DockerServiceTaskTemplate? template,
        DeploymentSpecSnapshot snapshot,
        IReadOnlyDictionary<string, DockerSecret>? swarmSecrets = null,
        bool relaxedSecrets = false,
        bool checkForceUpdate = false,
        ulong? expectedForceUpdate = null)
    {
        if (template?.ContainerSpec is not { } container)
            return false;

        if (checkForceUpdate)
        {
            var targetForceUpdate = expectedForceUpdate ?? snapshot.ForceUpdate.GetValueOrDefault();
            if (template.ForceUpdate.GetValueOrDefault() != targetForceUpdate)
                return false;
        }

        if (!string.Equals(container.Image, snapshot.Image, StringComparison.Ordinal))
            return false;

        if (!ApplicationSettings.EnvEquals(container.Env, snapshot.Env))
            return false;

        if (!SecretsMatch(container.Secrets, snapshot.Secrets, swarmSecrets, relaxedSecrets))
            return false;

        return RuntimeSettingsEqual(template, container, snapshot);
    }

    public static bool SpecMatchesSnapshot(
        DockerServiceSpec liveSpec,
        DeploymentSpecSnapshot snapshot,
        IReadOnlyDictionary<string, DockerSecret>? swarmSecrets = null,
        bool checkForceUpdate = false) =>
        TaskTemplateMatchesSnapshot(
            liveSpec.TaskTemplate, snapshot, swarmSecrets,
            relaxedSecrets: false, checkForceUpdate: checkForceUpdate);

    public static bool SpecMatchesSnapshotRelaxedSecrets(
        DockerServiceSpec liveSpec,
        DeploymentSpecSnapshot snapshot,
        IReadOnlyDictionary<string, DockerSecret>? swarmSecrets = null,
        bool checkForceUpdate = false,
        ulong? expectedForceUpdate = null) =>
        TaskTemplateMatchesSnapshot(
            liveSpec.TaskTemplate, snapshot, swarmSecrets,
            relaxedSecrets: true, checkForceUpdate: checkForceUpdate, expectedForceUpdate: expectedForceUpdate);

    private static bool SecretsMatch(
        DockerSecretReference[]? liveRefs,
        DeploymentSecretSnapshot[]? snapshotSecrets,
        IReadOnlyDictionary<string, DockerSecret>? swarmSecrets,
        bool relaxedSecrets)
    {
        var expectedSecrets = ToSecretReferences(snapshotSecrets);
        if (ApplicationSettings.SecretRefsEqual(liveRefs, expectedSecrets, swarmSecrets))
            return true;

        if (!relaxedSecrets)
            return false;

        if (snapshotSecrets is not { Length: > 0 })
            return liveRefs is not { Length: > 0 };

        var actual = liveRefs ?? [];
        if (actual.Length != snapshotSecrets.Length)
            return false;

        var secretMap = swarmSecrets ?? new Dictionary<string, DockerSecret>(StringComparer.Ordinal);
        var liveTargets = new HashSet<(string Name, string Target)>();
        foreach (var liveRef in actual)
        {
            var (name, target, _, _, _) = ApplicationSettings.ResolveSecretMetadata(liveRef, secretMap);
            liveTargets.Add((name, target));
        }

        foreach (var expected in snapshotSecrets)
        {
            if (!liveTargets.Contains((expected.Name, expected.Target)))
                return false;
        }

        return true;
    }

    private const long DefaultStopGracePeriodNs = 10_000_000_000L;
    private const long DefaultRestartDelayNs = 5_000_000_000L;

    private static bool TaskTemplatesSemanticallyEqual(
        DockerServiceTaskTemplate left,
        DockerServiceTaskTemplate right)
    {
        var leftContainer = left.ContainerSpec;
        var rightContainer = right.ContainerSpec;
        if (leftContainer is null && rightContainer is null)
            return true;
        if (leftContainer is null || rightContainer is null)
            return false;

        if (!string.Equals(leftContainer.Image, rightContainer.Image, StringComparison.Ordinal))
            return false;

        if (!ApplicationSettings.EnvEquals(leftContainer.Env, rightContainer.Env))
            return false;

        if (!ApplicationSettings.SecretRefsEqual(leftContainer.Secrets, rightContainer.Secrets, swarmSecrets: null))
            return false;

        var leftComparable = BuildRuntimeComparable(left, leftContainer);
        var rightComparable = BuildRuntimeComparable(right, rightContainer);
        var leftBytes = JsonSerializer.SerializeToUtf8Bytes(leftComparable, Json.DeploymentRuntimeComparable);
        var rightBytes = JsonSerializer.SerializeToUtf8Bytes(rightComparable, Json.DeploymentRuntimeComparable);
        return leftBytes.AsSpan().SequenceEqual(rightBytes);
    }

    private static DeploymentRuntimeComparable BuildRuntimeComparable(
        DockerServiceTaskTemplate template,
        DockerServiceContainerSpec container) =>
        new(
            Command: NullIfEmpty(container.Command),
            Args: NullIfEmpty(container.Args),
            Dir: NullIfEmpty(container.Dir),
            User: NullIfEmpty(container.User),
            Hostname: NullIfEmpty(container.Hostname),
            Groups: NullIfEmpty(container.Groups),
            Privileges: NormalizePrivileges(container.Privileges),
            TTY: container.TTY == true ? true : null,
            OpenStdin: container.OpenStdin == true ? true : null,
            ReadOnly: container.ReadOnly == true ? true : null,
            StopSignal: NullIfEmpty(container.StopSignal),
            StopGracePeriod: NormalizeStopGracePeriod(container.StopGracePeriod),
            Healthcheck: NormalizeHealthcheck(container.Healthcheck),
            Hosts: NullIfEmpty(container.Hosts),
            DNSConfig: NormalizeDnsConfig(container.DNSConfig),
            OomScoreAdj: NormalizeOomScoreAdj(container.OomScoreAdj),
            Configs: NullIfEmpty(container.Configs),
            Isolation: NormalizeIsolation(container.Isolation),
            Init: container.Init == true ? true : null,
            Sysctls: NullIfEmpty(container.Sysctls),
            CapabilityAdd: NullIfEmpty(container.CapabilityAdd),
            CapabilityDrop: NullIfEmpty(container.CapabilityDrop),
            Ulimits: NullIfEmpty(container.Ulimits),
            ContainerLabels: NullIfEmpty(container.Labels),
            Resources: NormalizeResources(template.Resources),
            RestartPolicy: NormalizeRestartPolicy(template.RestartPolicy),
            Runtime: NormalizeRuntime(template.Runtime),
            LogDriver: NormalizeLogDriver(template.LogDriver));

    private static bool RuntimeSettingsEqual(
        DockerServiceTaskTemplate template,
        DockerServiceContainerSpec container,
        DeploymentSpecSnapshot snapshot)
    {
        var actual = BuildRuntimeComparable(template, container);

        var expected = new DeploymentRuntimeComparable(
            Command: NullIfEmpty(snapshot.Command),
            Args: NullIfEmpty(snapshot.Args),
            Dir: NullIfEmpty(snapshot.Dir),
            User: NullIfEmpty(snapshot.User),
            Hostname: NullIfEmpty(snapshot.Hostname),
            Groups: NullIfEmpty(snapshot.Groups),
            Privileges: NormalizePrivileges(snapshot.Privileges),
            TTY: snapshot.TTY == true ? true : null,
            OpenStdin: snapshot.OpenStdin == true ? true : null,
            ReadOnly: snapshot.ReadOnly == true ? true : null,
            StopSignal: NullIfEmpty(snapshot.StopSignal),
            StopGracePeriod: NormalizeStopGracePeriod(snapshot.StopGracePeriod),
            Healthcheck: NormalizeHealthcheck(snapshot.Healthcheck),
            Hosts: NullIfEmpty(snapshot.Hosts),
            DNSConfig: NormalizeDnsConfig(snapshot.DNSConfig),
            OomScoreAdj: NormalizeOomScoreAdj(snapshot.OomScoreAdj),
            Configs: NullIfEmpty(snapshot.Configs),
            Isolation: NormalizeIsolation(snapshot.Isolation),
            Init: snapshot.Init == true ? true : null,
            Sysctls: NullIfEmpty(snapshot.Sysctls),
            CapabilityAdd: NullIfEmpty(snapshot.CapabilityAdd),
            CapabilityDrop: NullIfEmpty(snapshot.CapabilityDrop),
            Ulimits: NullIfEmpty(snapshot.Ulimits),
            ContainerLabels: NullIfEmpty(snapshot.ContainerLabels),
            Resources: NormalizeResources(snapshot.Resources),
            RestartPolicy: NormalizeRestartPolicy(snapshot.RestartPolicy),
            Runtime: NormalizeRuntime(snapshot.Runtime),
            LogDriver: NormalizeLogDriver(snapshot.LogDriver));

        var leftBytes = JsonSerializer.SerializeToUtf8Bytes(actual, Json.DeploymentRuntimeComparable);
        var rightBytes = JsonSerializer.SerializeToUtf8Bytes(expected, Json.DeploymentRuntimeComparable);
        return leftBytes.AsSpan().SequenceEqual(rightBytes);
    }

    private static long? NormalizeStopGracePeriod(long? value) =>
        value is null or DefaultStopGracePeriodNs ? null : value;

    private static long? NormalizeOomScoreAdj(long? value) =>
        value is null or 0 ? null : value;

    private static string? NormalizeIsolation(string? value) =>
        string.IsNullOrEmpty(value) || string.Equals(value, "default", StringComparison.OrdinalIgnoreCase)
            ? null
            : value;

    private static string? NormalizeRuntime(string? value) =>
        string.IsNullOrEmpty(value) || string.Equals(value, "container", StringComparison.OrdinalIgnoreCase)
            ? null
            : value;

    private static DockerDnsConfig? NormalizeDnsConfig(DockerDnsConfig? dns)
    {
        if (dns is null)
            return null;
        var nameservers = NullIfEmpty(dns.Nameservers);
        var search = NullIfEmpty(dns.Search);
        var options = NullIfEmpty(dns.Options);
        return nameservers is null && search is null && options is null
            ? null
            : new DockerDnsConfig { Nameservers = nameservers, Search = search, Options = options };
    }

    private static DockerTaskResources? NormalizeResources(DockerTaskResources? resources)
    {
        if (resources is null)
            return null;

        DockerResourceLimits? limits = null;
        if (resources.Limits is { } rawLimits)
        {
            var nano = rawLimits.NanoCPUs is null or 0 ? null : rawLimits.NanoCPUs;
            var mem = rawLimits.MemoryBytes is null or 0 ? null : rawLimits.MemoryBytes;
            var pids = rawLimits.Pids is null or 0 ? null : rawLimits.Pids;
            if (nano is not null || mem is not null || pids is not null)
                limits = new DockerResourceLimits { NanoCPUs = nano, MemoryBytes = mem, Pids = pids };
        }

        DockerResourceReservations? reservations = null;
        if (resources.Reservations is { } rawRes)
        {
            var nano = rawRes.NanoCPUs is null or 0 ? null : rawRes.NanoCPUs;
            var mem = rawRes.MemoryBytes is null or 0 ? null : rawRes.MemoryBytes;
            var generic = NullIfEmpty(rawRes.GenericResources);
            if (nano is not null || mem is not null || generic is not null)
                reservations = new DockerResourceReservations { NanoCPUs = nano, MemoryBytes = mem, GenericResources = generic };
        }

        var swap = resources.SwapBytes is null or 0 ? null : resources.SwapBytes;
        var swappiness = resources.MemorySwappiness;
        return limits is null && reservations is null && swap is null && swappiness is null
            ? null
            : new DockerTaskResources
            {
                Limits = limits,
                Reservations = reservations,
                SwapBytes = swap,
                MemorySwappiness = swappiness
            };
    }

    private static DockerRestartPolicy? NormalizeRestartPolicy(DockerRestartPolicy? policy)
    {
        if (policy is null)
            return null;
        var condition = string.IsNullOrEmpty(policy.Condition) ? "any" : policy.Condition;
        var delay = policy.Delay is null or DefaultRestartDelayNs ? null : policy.Delay;
        var maxAttempts = policy.MaxAttempts is null or 0 ? null : policy.MaxAttempts;
        var window = policy.Window is null or 0 ? null : policy.Window;
        if (string.Equals(condition, "any", StringComparison.OrdinalIgnoreCase) &&
            delay is null && maxAttempts is null && window is null)
        {
            return null;
        }
        return new DockerRestartPolicy
        {
            Condition = condition,
            Delay = delay,
            MaxAttempts = maxAttempts,
            Window = window
        };
    }

    private static DockerLogDriver? NormalizeLogDriver(DockerLogDriver? driver)
    {
        if (driver is null)
            return null;
        var name = NullIfEmpty(driver.Name);
        var options = NullIfEmpty(driver.Options);
        return name is null && options is null
            ? null
            : new DockerLogDriver { Name = name, Options = options };
    }

    private static DockerContainerPrivileges? NormalizePrivileges(DockerContainerPrivileges? privileges)
    {
        if (privileges is null)
            return null;
        return privileges.CredentialSpec is null &&
            privileges.SELinuxContext is null &&
            privileges.Seccomp is null &&
            privileges.AppArmor is null &&
            privileges.NoNewPrivileges != true
            ? null
            : privileges;
    }

    private static DockerHealthConfig? NormalizeHealthcheck(DockerHealthConfig? healthcheck)
    {
        if (healthcheck is null)
            return null;
        var test = NullIfEmpty(healthcheck.Test);
        return test is null &&
            healthcheck.Interval is null or 0 &&
            healthcheck.Timeout is null or 0 &&
            healthcheck.Retries is null or 0 &&
            healthcheck.StartPeriod is null or 0 &&
            healthcheck.StartInterval is null or 0
            ? null
            : healthcheck with { Test = test };
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
    private static T[]? NullIfEmpty<T>(T[]? values) => values is { Length: > 0 } ? values : null;
    private static Dictionary<string, string>? NullIfEmpty(Dictionary<string, string>? values) =>
        values is { Count: > 0 } ? new Dictionary<string, string>(values.OrderBy(kv => kv.Key, StringComparer.Ordinal), StringComparer.Ordinal) : null;

    public static ApplicationDeploymentResponse ToResponse(
        ApplicationDeployment entity,
        string? lastWorkingDeploymentId)
    {
        var snapshot = Deserialize(entity.SpecSnapshotJson);
        var env = ApplicationSettings.ParseEnv(snapshot?.Env);
        var secrets = snapshot?.Secrets is { Length: > 0 }
            ? snapshot.Secrets
                .Select(s => new DeploymentSecretReferenceResponse(
                    s.Name,
                    s.Target,
                    ApplicationSettings.MountPath(s.Target),
                    s.Version,
                    s.SecretId))
                .ToArray()
            : [];

        return new ApplicationDeploymentResponse(
            Id: entity.Id,
            SwarmId: entity.SwarmId,
            ApplicationName: entity.ApplicationName,
            ServiceId: entity.ServiceId,
            ConfigVersion: entity.ConfigVersion,
            Trigger: entity.Trigger,
            Image: entity.Image,
            ImageDigest: entity.ImageDigest,
            GitCommit: entity.GitCommit,
            GitRef: entity.GitRef,
            GitBuildId: entity.GitBuildId,
            RegistryCredentialId: entity.RegistryCredentialId,
            SourceDeploymentId: entity.SourceDeploymentId,
            SourceConfigVersion: entity.SourceConfigVersion,
            Status: entity.Status,
            IsLastWorking: string.Equals(entity.Id, lastWorkingDeploymentId, StringComparison.Ordinal),
            FailureReason: entity.FailureReason,
            RecoveryStatus: entity.RecoveryStatus,
            RecoveryTargetDeploymentId: entity.RecoveryTargetDeploymentId,
            RecoveryTargetConfigVersion: entity.RecoveryTargetConfigVersion,
            RecoveryMessage: entity.RecoveryMessage,
            Notes: entity.Notes,
            EnvironmentVariables: env,
            Secrets: secrets,
            DesiredReplicas: entity.DesiredReplicas >= 0 ? (ulong)entity.DesiredReplicas : 0,
            CreatedAt: entity.CreatedAt,
            FinishedAt: entity.FinishedAt,
            RecoveredAt: entity.RecoveredAt);
    }
}

internal sealed record DeploymentRuntimeComparable(
    string[]? Command,
    string[]? Args,
    string? Dir,
    string? User,
    string? Hostname,
    string[]? Groups,
    DockerContainerPrivileges? Privileges,
    bool? TTY,
    bool? OpenStdin,
    bool? ReadOnly,
    string? StopSignal,
    long? StopGracePeriod,
    DockerHealthConfig? Healthcheck,
    string[]? Hosts,
    DockerDnsConfig? DNSConfig,
    long? OomScoreAdj,
    DockerConfigReference[]? Configs,
    string? Isolation,
    bool? Init,
    Dictionary<string, string>? Sysctls,
    string[]? CapabilityAdd,
    string[]? CapabilityDrop,
    DockerUlimit[]? Ulimits,
    Dictionary<string, string>? ContainerLabels,
    DockerTaskResources? Resources,
    DockerRestartPolicy? RestartPolicy,
    string? Runtime,
    DockerLogDriver? LogDriver);

[JsonSerializable(typeof(DeploymentSpecSnapshot))]
[JsonSerializable(typeof(DeploymentRuntimeComparable))]
internal partial class DeploymentSnapshotJsonContext : JsonSerializerContext;
