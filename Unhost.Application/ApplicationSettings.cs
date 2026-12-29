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
        if (ReferenceEquals(left, right))
            return true;

        var leftEmpty = left is null || left.Length == 0;
        var rightEmpty = right is null || right.Length == 0;
        if (leftEmpty && rightEmpty)
            return true;
        if (leftEmpty || rightEmpty)
            return false;

        if (left!.Length == right!.Length)
        {
            var exactMatch = true;
            for (var i = 0; i < left.Length; i++)
            {
                if (!string.Equals(left[i], right[i], StringComparison.Ordinal))
                {
                    exactMatch = false;
                    break;
                }
            }

            if (exactMatch)
                return true;
        }

        var leftMap = ToEnvDictionary(left);
        var rightMap = ToEnvDictionary(right);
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
        if (ReferenceEquals(left, right))
            return true;

        var leftEmpty = left is null || left.Length == 0;
        var rightEmpty = right is null || right.Length == 0;
        if (leftEmpty && rightEmpty)
            return true;
        if (leftEmpty || rightEmpty)
            return false;

        if (left!.Length == right!.Length)
        {
            var exactMatch = true;
            for (var i = 0; i < left.Length; i++)
            {
                if (!string.Equals(left[i].SecretID ?? string.Empty, right[i].SecretID ?? string.Empty, StringComparison.Ordinal) ||
                    !string.Equals(ResolveReferenceTarget(left[i], swarmSecrets), ResolveReferenceTarget(right[i], swarmSecrets), StringComparison.Ordinal))
                {
                    exactMatch = false;
                    break;
                }
            }

            if (exactMatch)
                return true;
        }

        var leftSet = ToSecretRefSet(left, swarmSecrets);
        var rightSet = ToSecretRefSet(right, swarmSecrets);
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

        var runningCount = 0;
        for (var i = 0; i < tasks.Length; i++)
        {
            if (string.Equals(tasks[i].Status?.State, "running", StringComparison.Ordinal))
                runningCount++;
        }

        if (runningCount == 0)
        {
            var waitingEnv = desiredEnv.Length == 0
                ? desiredEnv
                : new EnvironmentVariableResponse[desiredEnv.Length];
            for (var i = 0; i < desiredEnv.Length; i++)
                waitingEnv[i] = desiredEnv[i] with { ActiveStatus = "waiting", RunningValues = null };

            var desiredSecrets = BuildDesiredSecretsWithoutActive(desiredSecretRefs, swarmSecrets);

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

        var runningTasks = new DockerSwarmTask[runningCount];
        var runningIndex = 0;
        for (var i = 0; i < tasks.Length; i++)
        {
            if (string.Equals(tasks[i].Status?.State, "running", StringComparison.Ordinal))
                runningTasks[runningIndex++] = tasks[i];
        }

        if (runningCount > 1)
        {
            Array.Sort(runningTasks, static (a, b) =>
                Nullable.Compare(b.CreatedAt ?? b.UpdatedAt, a.CreatedAt ?? a.UpdatedAt));
        }

        var knownCount = 0;
        for (var i = 0; i < runningTasks.Length; i++)
        {
            if (runningTasks[i].Spec?.ContainerSpec is not null)
                knownCount++;
        }

        if (knownCount == 0)
        {
            var unknownEnv = desiredEnv.Length == 0
                ? desiredEnv
                : new EnvironmentVariableResponse[desiredEnv.Length];
            for (var i = 0; i < desiredEnv.Length; i++)
                unknownEnv[i] = desiredEnv[i] with { ActiveStatus = "unknown", RunningValues = null };

            var unknownSecrets = BuildDesiredSecretsWithoutActive(desiredSecretRefs, swarmSecrets);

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

        var knownTaskContainers = new DockerServiceContainerSpec[knownCount];
        var knownIndex = 0;
        for (var i = 0; i < runningTasks.Length; i++)
        {
            if (runningTasks[i].Spec?.ContainerSpec is { } container)
                knownTaskContainers[knownIndex++] = container;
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

        var envInSync = consistent && EnvEquals(firstContainer.Env, desiredRawEnv);
        var secretsInSync = consistent && SecretRefsEqual(firstContainer.Secrets, desiredSecretRefs, swarmSecrets);
        var inSync = envInSync && secretsInSync;

        EnvironmentVariableResponse[] desiredEnvWithStatus;
        EnvironmentVariableResponse[] activeEnv;
        if (envInSync)
        {
            if (desiredEnv.Length == 0)
            {
                desiredEnvWithStatus = desiredEnv;
                activeEnv = desiredEnv;
            }
            else
            {
                desiredEnvWithStatus = new EnvironmentVariableResponse[desiredEnv.Length];
                for (var i = 0; i < desiredEnv.Length; i++)
                {
                    var item = desiredEnv[i];
                    desiredEnvWithStatus[i] = item with { ActiveStatus = "active", RunningValues = [item.Value] };
                }
                activeEnv = ParseEnv(firstContainer.Env);
            }
        }
        else if (consistent)
        {
            var singleTaskEnvMap = ToEnvDictionary(firstContainer.Env ?? []);
            desiredEnvWithStatus = AnnotateDesiredEnvironmentSingle(desiredEnv, singleTaskEnvMap);
            activeEnv = ParseEnv(firstContainer.Env);
        }
        else
        {
            var taskEnvMaps = new Dictionary<string, string>[knownTaskContainers.Length];
            for (var i = 0; i < knownTaskContainers.Length; i++)
                taskEnvMaps[i] = ToEnvDictionary(knownTaskContainers[i].Env ?? []);
            desiredEnvWithStatus = AnnotateDesiredEnvironment(desiredEnv, taskEnvMaps, allTasksKnown);
            activeEnv = BuildActiveEnvironment(knownTaskContainers, taskEnvMaps, desiredEnv, consistent: false);
        }

        ApplicationSecretResponse[] activeSecrets;
        ApplicationSecretResponse[] desiredSecretsWithStatus;
        if (secretsInSync)
        {
            desiredSecretsWithStatus = BuildInSyncSecrets(desiredSecretRefs, swarmSecrets);
            activeSecrets = BuildInSyncActiveSecrets(firstContainer.Secrets, swarmSecrets);
        }
        else if (consistent)
        {
            var resolvedFirst = ResolveContainerSecrets(firstContainer.Secrets, swarmSecrets);
            activeSecrets = BuildConsistentActiveSecrets(resolvedFirst);
            desiredSecretsWithStatus = BuildConsistentDesiredSecrets(desiredSecretRefs, resolvedFirst, swarmSecrets);
        }
        else
        {
            var resolvedPerTask = new ResolvedSecretEntry[knownTaskContainers.Length][];
            for (var i = 0; i < knownTaskContainers.Length; i++)
                resolvedPerTask[i] = ResolveContainerSecrets(knownTaskContainers[i].Secrets, swarmSecrets);

            activeSecrets = BuildActiveSecrets(resolvedPerTask, allTasksKnown);
            desiredSecretsWithStatus = BuildDesiredSecrets(desiredSecretRefs, resolvedPerTask, allTasksKnown, swarmSecrets);
        }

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

    private readonly record struct ResolvedSecretEntry(
        string SecretId,
        string Name,
        string Target,
        int Version,
        long? UpdatedAt,
        bool Managed);

    private static ResolvedSecretEntry[] ResolveContainerSecrets(
        DockerSecretReference[]? refs,
        IReadOnlyDictionary<string, DockerSecret> swarmSecrets)
    {
        if (refs is not { Length: > 0 })
            return [];

        var resolved = new ResolvedSecretEntry[refs.Length];
        for (var i = 0; i < refs.Length; i++)
        {
            var reference = refs[i];
            var (name, target, version, updatedAt, managed) = ResolveSecretMetadata(reference, swarmSecrets);
            resolved[i] = new ResolvedSecretEntry(reference.SecretID ?? string.Empty, name, target, version, updatedAt, managed);
        }
        return resolved;
    }

    private static ApplicationSecretResponse[] BuildDesiredSecretsWithoutActive(
        DockerSecretReference[] desiredSecretRefs,
        IReadOnlyDictionary<string, DockerSecret> swarmSecrets)
    {
        if (desiredSecretRefs.Length == 0)
            return [];

        var results = new ApplicationSecretResponse[desiredSecretRefs.Length];
        for (var i = 0; i < desiredSecretRefs.Length; i++)
        {
            var reference = desiredSecretRefs[i];
            var (name, target, version, updatedAt, managed) = ResolveSecretMetadata(reference, swarmSecrets);
            results[i] = new ApplicationSecretResponse(
                name, target, MountPath(target), version, updatedAt,
                reference.SecretID ?? string.Empty, ActiveOnRunningTasks: false, ActiveVersion: null, Managed: managed);
        }

        SortDesiredSecrets(results);
        return results;
    }

    private static ApplicationSecretResponse[] BuildInSyncSecrets(
        DockerSecretReference[] desiredSecretRefs,
        IReadOnlyDictionary<string, DockerSecret> swarmSecrets)
    {
        if (desiredSecretRefs.Length == 0)
            return [];

        var results = new ApplicationSecretResponse[desiredSecretRefs.Length];
        for (var i = 0; i < desiredSecretRefs.Length; i++)
        {
            var reference = desiredSecretRefs[i];
            var (name, target, version, updatedAt, managed) = ResolveSecretMetadata(reference, swarmSecrets);
            results[i] = new ApplicationSecretResponse(
                name, target, MountPath(target), version, updatedAt,
                reference.SecretID ?? string.Empty, ActiveOnRunningTasks: true, ActiveVersion: version, Managed: managed);
        }

        SortDesiredSecrets(results);
        return results;
    }

    private static ApplicationSecretResponse[] BuildInSyncActiveSecrets(
        DockerSecretReference[]? firstSecrets,
        IReadOnlyDictionary<string, DockerSecret> swarmSecrets)
    {
        if (firstSecrets is not { Length: > 0 })
            return [];

        var resolved = ResolveContainerSecrets(firstSecrets, swarmSecrets);
        return BuildConsistentActiveSecrets(resolved);
    }

    private static ApplicationSecretResponse[] BuildConsistentActiveSecrets(ResolvedSecretEntry[] resolvedFirst)
    {
        if (resolvedFirst.Length == 0)
            return [];

        var seen = new HashSet<(string SecretId, string Target)>(resolvedFirst.Length);
        var results = new List<ApplicationSecretResponse>(resolvedFirst.Length);
        for (var i = 0; i < resolvedFirst.Length; i++)
        {
            var item = resolvedFirst[i];
            if (!seen.Add((item.SecretId, item.Target)))
                continue;

            results.Add(new ApplicationSecretResponse(
                item.Name, item.Target, MountPath(item.Target), item.Version, item.UpdatedAt,
                item.SecretId, ActiveOnRunningTasks: true, ActiveVersion: item.Version, Managed: item.Managed));
        }

        var array = results.ToArray();
        SortActiveSecrets(array);
        return array;
    }

    private static ApplicationSecretResponse[] BuildConsistentDesiredSecrets(
        DockerSecretReference[] desiredSecretRefs,
        ResolvedSecretEntry[] resolvedFirst,
        IReadOnlyDictionary<string, DockerSecret> swarmSecrets)
    {
        if (desiredSecretRefs.Length == 0)
            return [];

        var results = new ApplicationSecretResponse[desiredSecretRefs.Length];
        for (var i = 0; i < desiredSecretRefs.Length; i++)
        {
            var reference = desiredSecretRefs[i];
            var (name, target, version, updatedAt, managed) = ResolveSecretMetadata(reference, swarmSecrets);
            var secretId = reference.SecretID ?? string.Empty;
            var activeOnAll = HasResolvedSecret(resolvedFirst, secretId, target);
            int? activeVersion = null;
            for (var j = 0; j < resolvedFirst.Length; j++)
            {
                var candidate = resolvedFirst[j];
                if (candidate.Managed == managed &&
                    string.Equals(candidate.Name, name, StringComparison.Ordinal) &&
                    string.Equals(candidate.Target, target, StringComparison.Ordinal))
                {
                    activeVersion = candidate.Version;
                    break;
                }
            }

            results[i] = new ApplicationSecretResponse(
                name, target, MountPath(target), version, updatedAt,
                secretId, ActiveOnRunningTasks: activeOnAll, ActiveVersion: activeVersion, Managed: managed);
        }

        SortDesiredSecrets(results);
        return results;
    }

    private static ApplicationSecretResponse[] BuildDesiredSecrets(
        DockerSecretReference[] desiredSecretRefs,
        ResolvedSecretEntry[][] resolvedPerTask,
        bool allTasksKnown,
        IReadOnlyDictionary<string, DockerSecret> swarmSecrets)
    {
        if (desiredSecretRefs.Length == 0)
            return [];

        var results = new ApplicationSecretResponse[desiredSecretRefs.Length];
        for (var i = 0; i < desiredSecretRefs.Length; i++)
        {
            var reference = desiredSecretRefs[i];
            var (name, target, version, updatedAt, managed) = ResolveSecretMetadata(reference, swarmSecrets);
            var secretId = reference.SecretID ?? string.Empty;
            var activeOnAll = allTasksKnown && AllTasksHaveSecret(resolvedPerTask, secretId, target);
            var activeVersion = allTasksKnown
                ? FindConsistentActiveVersion(resolvedPerTask, name, target, managed)
                : null;
            results[i] = new ApplicationSecretResponse(
                name, target, MountPath(target), version, updatedAt,
                secretId, ActiveOnRunningTasks: activeOnAll, ActiveVersion: activeVersion, Managed: managed);
        }

        SortDesiredSecrets(results);
        return results;
    }

    private static EnvironmentVariableResponse[] AnnotateDesiredEnvironmentSingle(
        EnvironmentVariableResponse[] desiredEnv,
        Dictionary<string, string> singleTaskEnvMap)
    {
        if (desiredEnv.Length == 0)
            return desiredEnv;

        var results = new EnvironmentVariableResponse[desiredEnv.Length];
        for (var i = 0; i < desiredEnv.Length; i++)
        {
            var item = desiredEnv[i];
            if (!singleTaskEnvMap.TryGetValue(item.Name, out var runningValue))
            {
                results[i] = item with { ActiveStatus = "adding", RunningValues = [] };
            }
            else if (string.Equals(runningValue, item.Value, StringComparison.Ordinal))
            {
                results[i] = item with { ActiveStatus = "active", RunningValues = [runningValue] };
            }
            else
            {
                results[i] = item with { ActiveStatus = "changing", RunningValues = [runningValue] };
            }
        }

        return results;
    }

    private static void SortDesiredSecrets(ApplicationSecretResponse[] secrets)
    {
        if (secrets.Length <= 1)
            return;
        Array.Sort(secrets, static (a, b) =>
        {
            var cmp = string.CompareOrdinal(a.Name, b.Name);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Target, b.Target);
        });
    }

    private static void SortActiveSecrets(ApplicationSecretResponse[] secrets)
    {
        if (secrets.Length <= 1)
            return;
        Array.Sort(secrets, static (a, b) =>
        {
            var cmp = string.CompareOrdinal(a.Name, b.Name);
            return cmp != 0 ? cmp : a.Version.CompareTo(b.Version);
        });
    }

    private static bool HasResolvedSecret(ResolvedSecretEntry[] entries, string secretId, string target)
    {
        for (var i = 0; i < entries.Length; i++)
        {
            if (string.Equals(entries[i].SecretId, secretId, StringComparison.Ordinal) &&
                string.Equals(entries[i].Target, target, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static bool AllTasksHaveSecret(ResolvedSecretEntry[][] resolvedPerTask, string secretId, string target)
    {
        for (var i = 0; i < resolvedPerTask.Length; i++)
        {
            if (!HasResolvedSecret(resolvedPerTask[i], secretId, target))
                return false;
        }
        return true;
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
        ResolvedSecretEntry[][] resolvedPerTask,
        bool allTasksKnown)
    {
        var seen = new HashSet<(string SecretId, string Target)>();
        var results = new List<ApplicationSecretResponse>();

        for (var i = 0; i < resolvedPerTask.Length; i++)
        {
            var entries = resolvedPerTask[i];
            for (var j = 0; j < entries.Length; j++)
            {
                var item = entries[j];
                if (!seen.Add((item.SecretId, item.Target)))
                    continue;

                var activeOnAll = allTasksKnown && AllTasksHaveSecret(resolvedPerTask, item.SecretId, item.Target);
                results.Add(new ApplicationSecretResponse(
                    item.Name, item.Target, MountPath(item.Target), item.Version, item.UpdatedAt,
                    item.SecretId,
                    ActiveOnRunningTasks: activeOnAll,
                    ActiveVersion: activeOnAll ? item.Version : null,
                    Managed: item.Managed));
            }
        }

        var array = results.ToArray();
        SortActiveSecrets(array);
        return array;
    }

    private static int? FindConsistentActiveVersion(
        ResolvedSecretEntry[][] resolvedPerTask,
        string logicalName,
        string target,
        bool managed)
    {
        int? commonVersion = null;
        for (var i = 0; i < resolvedPerTask.Length; i++)
        {
            var entries = resolvedPerTask[i];
            var found = false;
            var matchedVersion = 0;
            for (var j = 0; j < entries.Length; j++)
            {
                var item = entries[j];
                if (item.Managed == managed &&
                    string.Equals(item.Name, logicalName, StringComparison.Ordinal) &&
                    string.Equals(item.Target, target, StringComparison.Ordinal))
                {
                    found = true;
                    matchedVersion = item.Version;
                    break;
                }
            }

            if (!found)
                return null;

            if (commonVersion is null)
                commonVersion = matchedVersion;
            else if (commonVersion != matchedVersion)
                return null;
        }

        return commonVersion;
    }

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
