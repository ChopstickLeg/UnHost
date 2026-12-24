using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Unhost.Application.Models.DTO.Request;
using Unhost.Application.Models.DTO.Response;
using Unhost.Docker.Models;

namespace Unhost.Application;

public static partial class ApplicationSettings
{
    public const string SecretNameLabel = "unhost.secret.name";
    public const string SecretTargetLabel = "unhost.secret.target";
    public const string SecretVersionLabel = "unhost.secret.version";
    public const string SecretUpdatedAtLabel = "unhost.secret.updated_at";

    public const int MaxSecretBytes = 500 * 1024;
    public const int MaxEnvKeyLength = 256;
    public const int MaxEnvVariableCount = 500;
    public const int MaxSecretCount = 100;
    public const uint DefaultSecretFileMode = 292; // 0444 octal: readable by non-root containers

    public readonly record struct ValidatedSecretInput(string Name, string Target, byte[] ValueBytes)
    {
        public override string ToString() => nameof(ValidatedSecretInput);
    }

    public static string[] NormalizeAndValidateEnv(EnvironmentVariableInput[]? inputs)
    {
        if (inputs is null || inputs.Length == 0)
            return [];

        if (inputs.Length > MaxEnvVariableCount)
            throw new ApplicationProblem(400, $"An application can define at most {MaxEnvVariableCount} environment variables.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var entries = new string[inputs.Length];
        for (var i = 0; i < inputs.Length; i++)
        {
            var item = inputs[i] ?? throw new ApplicationProblem(400, "Environment variable entries cannot be null.");
            var key = ValidateEnvKey(item.Name);
            if (!seen.Add(key))
                throw new ApplicationProblem(400, $"Duplicate environment variable '{key}'.");

            var value = ValidateEnvValue(key, item.Value);
            entries[i] = $"{key}={value}";
        }

        return entries;
    }

    public static string[]? NormalizeAndValidateRawEnv(string[]? rawEnv)
    {
        if (rawEnv is null)
            return null;

        if (rawEnv.Length == 0)
            return [];

        if (rawEnv.Length > MaxEnvVariableCount)
            throw new ApplicationProblem(400, $"An application can define at most {MaxEnvVariableCount} environment variables.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var entries = new string[rawEnv.Length];
        for (var i = 0; i < rawEnv.Length; i++)
        {
            var raw = rawEnv[i];
            if (raw is null)
                throw new ApplicationProblem(400, "Environment variable entries cannot be null.");

            var equals = raw.IndexOf('=');
            if (equals <= 0)
                throw new ApplicationProblem(400, "Environment variables must use KEY=VALUE format.");

            var key = ValidateEnvKey(raw[..equals]);
            if (!seen.Add(key))
                throw new ApplicationProblem(400, $"Duplicate environment variable '{key}'.");

            var value = ValidateEnvValue(key, raw[(equals + 1)..]);
            entries[i] = $"{key}={value}";
        }

        return entries;
    }

    public static EnvironmentVariableResponse[] ParseEnv(string[]? rawEnv)
    {
        if (rawEnv is not { Length: > 0 })
            return [];

        var results = new List<EnvironmentVariableResponse>(rawEnv.Length);
        foreach (var entry in rawEnv)
        {
            if (string.IsNullOrEmpty(entry))
                continue;

            var equals = entry.IndexOf('=');
            if (equals < 0)
                results.Add(new EnvironmentVariableResponse(entry, string.Empty));
            else
                results.Add(new EnvironmentVariableResponse(entry[..equals], entry[(equals + 1)..]));
        }

        return results.ToArray();
    }

    public static bool EnvEquals(string[]? left, string[]? right)
    {
        var leftEmpty = left is null || left.Length == 0;
        var rightEmpty = right is null || right.Length == 0;
        if (leftEmpty && rightEmpty)
            return true;
        if (leftEmpty || rightEmpty)
            return false;

        var leftMap = ToEnvDictionary(left!);
        var rightMap = ToEnvDictionary(right!);
        if (leftMap.Count != rightMap.Count)
            return false;

        foreach (var (key, value) in leftMap)
        {
            if (!rightMap.TryGetValue(key, out var other) || !string.Equals(value, other, StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    public static string ValidateSecretName(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed) ||
            trimmed.Contains("..", StringComparison.Ordinal) ||
            !SecretNameRegex().IsMatch(trimmed))
        {
            throw new ApplicationProblem(400,
                "Enter a secret name of 1 to 64 letters, digits, dots, underscores, or hyphens, starting with a letter or digit.");
        }

        return trimmed;
    }

    public static string ValidateSecretTarget(string? target, string logicalName)
    {
        if (string.IsNullOrWhiteSpace(target))
            return logicalName;

        var trimmed = target.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal) || !SecretNameRegex().IsMatch(trimmed))
        {
            throw new ApplicationProblem(400,
                "Enter a secret filename of 1 to 64 letters, digits, dots, underscores, or hyphens without path separators.");
        }

        return trimmed;
    }

    public static byte[] ValidateSecretValue(string? value)
    {
        if (string.IsNullOrEmpty(value))
            throw new ApplicationProblem(400, "Enter a secret value.");

        var bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length >= MaxSecretBytes)
            throw new ApplicationProblem(413, "Secret value must be smaller than Docker Swarm's 500 KiB limit (512,000 bytes).");

        return bytes;
    }

    public static ValidatedSecretInput[] ValidateInitialSecrets(InitialSecretInput[]? inputs)
    {
        if (inputs is null || inputs.Length == 0)
            return [];

        if (inputs.Length > MaxSecretCount)
            throw new ApplicationProblem(400, $"An application can define at most {MaxSecretCount} secrets.");

        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var seenTargets = new HashSet<string>(StringComparer.Ordinal);
        var validated = new ValidatedSecretInput[inputs.Length];

        for (var i = 0; i < inputs.Length; i++)
        {
            var item = inputs[i] ?? throw new ApplicationProblem(400, "Secret entries cannot be null.");
            var name = ValidateSecretName(item.Name);
            var target = ValidateSecretTarget(item.Target, name);
            if (!seenNames.Add(name))
                throw new ApplicationProblem(400, $"Duplicate secret name '{name}'.");
            if (!seenTargets.Add(target))
                throw new ApplicationProblem(400, $"Duplicate secret mount target '{target}'.");

            var bytes = ValidateSecretValue(item.Value);
            validated[i] = new ValidatedSecretInput(name, target, bytes);
        }

        return validated;
    }

    public static string BuildDockerSecretName(string intentId, string logicalName, int version)
    {
        var intentPrefix = intentId.Length > 12 ? intentId[..12] : intentId;
        var nameHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(logicalName)))[..8].ToLowerInvariant();
        Span<byte> random = stackalloc byte[4];
        RandomNumberGenerator.Fill(random);
        var suffix = Convert.ToHexString(random).ToLowerInvariant();
        return FormattableString.Invariant($"uh-{intentPrefix}-{nameHash}-v{version}-{suffix}");
    }

    public static Dictionary<string, string> BuildSecretLabels(
        string swarmId,
        string appName,
        string intentId,
        string logicalName,
        string target,
        int version,
        long updatedAtMs,
        string swarmLabel,
        string applicationLabel,
        string intentLabel) =>
        new(StringComparer.Ordinal)
        {
            [swarmLabel] = swarmId,
            [applicationLabel] = appName,
            [intentLabel] = intentId,
            [SecretNameLabel] = logicalName,
            [SecretTargetLabel] = target,
            [SecretVersionLabel] = FormattableString.Invariant($"{version}"),
            [SecretUpdatedAtLabel] = FormattableString.Invariant($"{updatedAtMs}")
        };

    public static DockerSecretReference BuildSecretReference(string dockerSecretId, string dockerSecretName, string target) =>
        new()
        {
            SecretID = dockerSecretId,
            SecretName = dockerSecretName,
            File = new DockerFileTarget
            {
                Name = target,
                UID = "0",
                GID = "0",
                Mode = DefaultSecretFileMode
            }
        };

    public static string MountPath(string target) =>
        target.StartsWith('/') ? target : $"/run/secrets/{target}";

    public static bool SecretRefsEqual(
        DockerSecretReference[]? left,
        DockerSecretReference[]? right,
        IReadOnlyDictionary<string, DockerSecret>? swarmSecrets = null)
    {
        var leftEmpty = left is null || left.Length == 0;
        var rightEmpty = right is null || right.Length == 0;
        if (leftEmpty && rightEmpty)
            return true;
        if (leftEmpty || rightEmpty)
            return false;

        var leftSet = ToSecretRefSet(left!, swarmSecrets);
        var rightSet = ToSecretRefSet(right!, swarmSecrets);
        return leftSet.SetEquals(rightSet);
    }

    private static string ResolveReferenceTarget(
        DockerSecretReference reference,
        IReadOnlyDictionary<string, DockerSecret>? swarmSecrets = null)
    {
        if (!string.IsNullOrWhiteSpace(reference.File?.Name))
            return reference.File.Name;

        if (swarmSecrets is not null && !string.IsNullOrEmpty(reference.SecretID) &&
            swarmSecrets.TryGetValue(reference.SecretID, out var secret) &&
            secret.Spec.Labels?.GetValueOrDefault(SecretTargetLabel) is { } labelTarget &&
            !string.IsNullOrWhiteSpace(labelTarget))
        {
            return labelTarget;
        }

        if (!string.IsNullOrWhiteSpace(reference.SecretName))
            return reference.SecretName;

        if (!string.IsNullOrWhiteSpace(reference.SecretID))
            return reference.SecretID;

        return "secret";
    }

    public static (string Name, string Target, int Version, long? UpdatedAt, bool Managed) ResolveSecretMetadata(
        DockerSecretReference reference,
        IReadOnlyDictionary<string, DockerSecret> swarmSecrets)
    {
        DockerSecret? secret = null;
        if (!string.IsNullOrEmpty(reference.SecretID))
            swarmSecrets.TryGetValue(reference.SecretID, out secret);

        var managed = secret is not null;
        var labels = secret?.Spec.Labels;
        var target = ResolveReferenceTarget(reference, swarmSecrets);

        var name = labels?.GetValueOrDefault(SecretNameLabel);
        if (string.IsNullOrWhiteSpace(name))
            name = target;

        var version = 1;
        if (labels?.GetValueOrDefault(SecretVersionLabel) is { } versionText &&
            int.TryParse(versionText, out var parsedVersion) && parsedVersion > 0)
        {
            version = parsedVersion;
        }

        long? updatedAt = null;
        if (labels?.GetValueOrDefault(SecretUpdatedAtLabel) is { } updatedText &&
            long.TryParse(updatedText, out var parsedUpdated) && parsedUpdated > 0)
        {
            updatedAt = parsedUpdated;
        }
        else if (secret?.UpdatedAt is { } dt)
        {
            updatedAt = dt.ToUnixTimeMilliseconds();
        }
        else if (secret?.CreatedAt is { } created)
        {
            updatedAt = created.ToUnixTimeMilliseconds();
        }

        return (name, target, version, updatedAt, managed);
    }

    public static ApplicationSettingsResponse DescribeSettings(
        DockerServiceListItem service,
        DockerSwarmTask[] tasks,
        IReadOnlyDictionary<string, DockerSecret> swarmSecrets,
        ulong desiredReplicas)
    {
        var desiredContainer = service.Spec.TaskTemplate?.ContainerSpec;
        var desiredRawEnv = desiredContainer?.Env;
        var desiredEnv = ParseEnv(desiredRawEnv);
        var desiredSecretRefs = desiredContainer?.Secrets ?? [];

        var runningTasks = tasks
            .Where(task => string.Equals(task.Status?.State, "running", StringComparison.Ordinal))
            .OrderByDescending(task => task.CreatedAt ?? task.UpdatedAt)
            .ToArray();

        if (runningTasks.Length == 0)
        {
            var waitingEnv = desiredEnv
                .Select(item => item with { ActiveStatus = "waiting", RunningValues = null })
                .ToArray();
            var desiredSecrets = desiredSecretRefs
                .Select(reference =>
                {
                    var (name, target, version, updatedAt, managed) = ResolveSecretMetadata(reference, swarmSecrets);
                    return new ApplicationSecretResponse(
                        name, target, MountPath(target), version, updatedAt,
                        reference.SecretID ?? string.Empty, ActiveOnRunningTasks: false, ActiveVersion: null, Managed: managed);
                })
                .OrderBy(secret => secret.Name, StringComparer.Ordinal)
                .ThenBy(secret => secret.Target, StringComparer.Ordinal)
                .ToArray();

            return new ApplicationSettingsResponse(
                waitingEnv,
                desiredSecrets,
                ActiveEnvironmentVariables: null,
                ActiveSecrets: null,
                InSync: desiredReplicas == 0,
                RunningTaskCount: 0,
                RunningTasksConsistent: true,
                TaskSpecsComplete: true);
        }

        var knownTaskContainers = runningTasks
            .Select(task => task.Spec?.ContainerSpec)
            .Where(container => container is not null)
            .Select(container => container!)
            .ToArray();

        if (knownTaskContainers.Length == 0)
        {
            var unknownEnv = desiredEnv
                .Select(item => item with { ActiveStatus = "unknown", RunningValues = null })
                .ToArray();
            var unknownSecrets = desiredSecretRefs
                .Select(reference =>
                {
                    var (name, target, version, updatedAt, managed) = ResolveSecretMetadata(reference, swarmSecrets);
                    return new ApplicationSecretResponse(
                        name, target, MountPath(target), version, updatedAt,
                        reference.SecretID ?? string.Empty, ActiveOnRunningTasks: false, ActiveVersion: null, Managed: managed);
                })
                .OrderBy(secret => secret.Name, StringComparer.Ordinal)
                .ThenBy(secret => secret.Target, StringComparer.Ordinal)
                .ToArray();

            return new ApplicationSettingsResponse(
                unknownEnv,
                unknownSecrets,
                ActiveEnvironmentVariables: null,
                ActiveSecrets: null,
                InSync: false,
                RunningTaskCount: runningTasks.Length,
                RunningTasksConsistent: false,
                TaskSpecsComplete: false);
        }

        var allTasksKnown = knownTaskContainers.Length == runningTasks.Length;
        var firstContainer = knownTaskContainers[0];
        var consistent = allTasksKnown;
        if (consistent)
        {
            for (var i = 1; i < knownTaskContainers.Length; i++)
            {
                if (!EnvEquals(firstContainer.Env, knownTaskContainers[i].Env) ||
                    !SecretRefsEqual(firstContainer.Secrets, knownTaskContainers[i].Secrets, swarmSecrets))
                {
                    consistent = false;
                    break;
                }
            }
        }

        var inSync = consistent &&
            EnvEquals(firstContainer.Env, desiredRawEnv) &&
            SecretRefsEqual(firstContainer.Secrets, desiredSecretRefs, swarmSecrets);

        var taskEnvMaps = knownTaskContainers
            .Select(container => ToEnvDictionary(container.Env ?? []))
            .ToArray();
        var desiredEnvWithStatus = AnnotateDesiredEnvironment(desiredEnv, taskEnvMaps, allTasksKnown);
        var activeEnv = BuildActiveEnvironment(knownTaskContainers, taskEnvMaps, desiredEnv, consistent);
        var activeSecrets = BuildActiveSecrets(knownTaskContainers, allTasksKnown, swarmSecrets);

        var desiredSecretsWithStatus = desiredSecretRefs
            .Select(reference =>
            {
                var (name, target, version, updatedAt, managed) = ResolveSecretMetadata(reference, swarmSecrets);
                var activeOnAll = allTasksKnown && knownTaskContainers.All(container =>
                    HasSecretReference(container.Secrets, reference.SecretID, target, swarmSecrets));
                var activeVersion = allTasksKnown
                    ? FindConsistentActiveVersion(knownTaskContainers, name, target, managed, swarmSecrets)
                    : null;
                return new ApplicationSecretResponse(
                    name, target, MountPath(target), version, updatedAt,
                    reference.SecretID ?? string.Empty, ActiveOnRunningTasks: activeOnAll, ActiveVersion: activeVersion, Managed: managed);
            })
            .OrderBy(secret => secret.Name, StringComparer.Ordinal)
            .ThenBy(secret => secret.Target, StringComparer.Ordinal)
            .ToArray();

        return new ApplicationSettingsResponse(
            desiredEnvWithStatus,
            desiredSecretsWithStatus,
            activeEnv,
            activeSecrets,
            inSync,
            runningTasks.Length,
            consistent,
            allTasksKnown);
    }

    private static EnvironmentVariableResponse[] AnnotateDesiredEnvironment(
        EnvironmentVariableResponse[] desiredEnv,
        Dictionary<string, string>[] taskEnvMaps,
        bool allTasksKnown)
    {
        if (desiredEnv.Length == 0)
            return desiredEnv;

        var results = new EnvironmentVariableResponse[desiredEnv.Length];
        for (var i = 0; i < desiredEnv.Length; i++)
        {
            var item = desiredEnv[i];
            if (!allTasksKnown)
            {
                results[i] = item with { ActiveStatus = "unknown", RunningValues = null };
                continue;
            }

            var presentCount = 0;
            var distinctValues = new List<string>();
            var seenValues = new HashSet<string>(StringComparer.Ordinal);
            foreach (var map in taskEnvMaps)
            {
                if (!map.TryGetValue(item.Name, out var runningValue))
                    continue;
                presentCount++;
                if (seenValues.Add(runningValue))
                    distinctValues.Add(runningValue);
            }

            if (presentCount == 0)
            {
                results[i] = item with { ActiveStatus = "adding", RunningValues = [] };
            }
            else if (presentCount == taskEnvMaps.Length && distinctValues.Count == 1)
            {
                var single = distinctValues[0];
                results[i] = string.Equals(single, item.Value, StringComparison.Ordinal)
                    ? item with { ActiveStatus = "active", RunningValues = [single] }
                    : item with { ActiveStatus = "changing", RunningValues = [single] };
            }
            else
            {
                results[i] = item with { ActiveStatus = "mixed", RunningValues = distinctValues.ToArray() };
            }
        }

        return results;
    }

    private static EnvironmentVariableResponse[] BuildActiveEnvironment(
        DockerServiceContainerSpec[] knownTaskContainers,
        Dictionary<string, string>[] taskMaps,
        EnvironmentVariableResponse[] desiredEnv,
        bool consistent)
    {
        if (consistent)
            return ParseEnv(knownTaskContainers[0].Env);

        var desiredMap = new Dictionary<string, string>(desiredEnv.Length, StringComparer.Ordinal);
        foreach (var item in desiredEnv)
            desiredMap[item.Name] = item.Value;

        var allKeys = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in desiredEnv)
        {
            if (taskMaps.Any(map => map.ContainsKey(item.Name)) && seen.Add(item.Name))
                allKeys.Add(item.Name);
        }

        var extraKeys = taskMaps
            .SelectMany(map => map.Keys)
            .Where(key => seen.Add(key))
            .OrderBy(key => key, StringComparer.Ordinal);
        allKeys.AddRange(extraKeys);

        var results = new List<EnvironmentVariableResponse>(allKeys.Count);
        foreach (var key in allKeys)
        {
            string? chosen = null;
            var distinctValues = new List<string>();
            var seenValues = new HashSet<string>(StringComparer.Ordinal);
            var hasDesired = desiredMap.TryGetValue(key, out var desiredValue);
            foreach (var map in taskMaps)
            {
                if (!map.TryGetValue(key, out var value))
                    continue;

                if (seenValues.Add(value))
                    distinctValues.Add(value);

                chosen ??= value;
                if (hasDesired && !string.Equals(value, desiredValue, StringComparison.Ordinal))
                    chosen = value;
            }

            if (chosen is not null)
                results.Add(new EnvironmentVariableResponse(key, chosen, RunningValues: distinctValues.ToArray()));
        }

        return results.ToArray();
    }

    private static ApplicationSecretResponse[] BuildActiveSecrets(
        DockerServiceContainerSpec[] knownTaskContainers,
        bool allTasksKnown,
        IReadOnlyDictionary<string, DockerSecret> swarmSecrets)
    {
        var seen = new HashSet<(string SecretId, string Target)>();
        var results = new List<ApplicationSecretResponse>();

        foreach (var container in knownTaskContainers)
        {
            foreach (var reference in container.Secrets ?? [])
            {
                var (name, target, version, updatedAt, managed) = ResolveSecretMetadata(reference, swarmSecrets);
                var key = (reference.SecretID ?? string.Empty, target);
                if (!seen.Add(key))
                    continue;

                var activeOnAll = allTasksKnown && knownTaskContainers.All(c =>
                    HasSecretReference(c.Secrets, reference.SecretID, target, swarmSecrets));
                results.Add(new ApplicationSecretResponse(
                    name, target, MountPath(target), version, updatedAt,
                    reference.SecretID ?? string.Empty,
                    ActiveOnRunningTasks: activeOnAll,
                    ActiveVersion: activeOnAll ? version : null,
                    Managed: managed));
            }
        }

        return results
            .OrderBy(secret => secret.Name, StringComparer.Ordinal)
            .ThenBy(secret => secret.Version)
            .ToArray();
    }

    private static int? FindConsistentActiveVersion(
        DockerServiceContainerSpec[] taskContainers,
        string logicalName,
        string target,
        bool managed,
        IReadOnlyDictionary<string, DockerSecret> swarmSecrets)
    {
        int? commonVersion = null;
        foreach (var container in taskContainers)
        {
            var match = (container.Secrets ?? [])
                .Select(r => (Ref: r, Meta: ResolveSecretMetadata(r, swarmSecrets)))
                .FirstOrDefault(item =>
                    item.Meta.Managed == managed &&
                    string.Equals(item.Meta.Name, logicalName, StringComparison.Ordinal) &&
                    string.Equals(item.Meta.Target, target, StringComparison.Ordinal));
            if (match.Ref is null)
                return null;

            if (commonVersion is null)
                commonVersion = match.Meta.Version;
            else if (commonVersion != match.Meta.Version)
                return null;
        }

        return commonVersion;
    }

    private static bool HasSecretReference(
        DockerSecretReference[]? refs,
        string? secretId,
        string target,
        IReadOnlyDictionary<string, DockerSecret>? swarmSecrets = null) =>
        refs is { Length: > 0 } &&
        refs.Any(r =>
            string.Equals(r.SecretID, secretId, StringComparison.Ordinal) &&
            string.Equals(ResolveReferenceTarget(r, swarmSecrets), target, StringComparison.Ordinal));

    private static Dictionary<string, string> ToEnvDictionary(string[] entries)
    {
        var map = new Dictionary<string, string>(entries.Length, StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (string.IsNullOrEmpty(entry))
                continue;
            var equals = entry.IndexOf('=');
            if (equals < 0)
                map[entry] = string.Empty;
            else
                map[entry[..equals]] = entry[(equals + 1)..];
        }

        return map;
    }

    private static HashSet<(string SecretId, string Target)> ToSecretRefSet(
        DockerSecretReference[] refs,
        IReadOnlyDictionary<string, DockerSecret>? swarmSecrets = null)
    {
        var set = new HashSet<(string SecretId, string Target)>();
        foreach (var reference in refs)
        {
            set.Add((reference.SecretID ?? string.Empty, ResolveReferenceTarget(reference, swarmSecrets)));
        }

        return set;
    }

    private static string ValidateEnvKey(string? key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > MaxEnvKeyLength || !EnvKeyRegex().IsMatch(key))
        {
            throw new ApplicationProblem(400,
                "Environment variable names must start with a letter or underscore and contain only letters, digits, and underscores (up to 256 characters).");
        }

        return key;
    }

    private static string ValidateEnvValue(string key, string? value)
    {
        var normalized = value ?? string.Empty;
        if (normalized.Contains('\0'))
            throw new ApplicationProblem(400, $"Environment variable '{key}' cannot contain NUL characters.");

        return normalized;
    }

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]*\z")]
    private static partial Regex EnvKeyRegex();

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z")]
    private static partial Regex SecretNameRegex();
}
