using System.Text.RegularExpressions;
using System.Net;
using System.Text.Json;
using Unhost.Docker.Models;

namespace Unhost.Docker;

public static partial class SwarmServices
{
    public readonly record struct IngressAttachmentRollback(bool Changed, bool CreatedNewAttachment);

    public static async Task<IngressAttachmentRollback> AttachIngressAsync(this DockerService docker, DockerServiceListItem service, string network, string alias, CancellationToken cancellation)
    {
        if (IngressAttachment(service, alias)?.Target == network)
            return new(false, false);

        var existing = (service.Spec.TaskTemplate?.Networks ?? service.Spec.Networks)?
            .FirstOrDefault(item => item.Target == network);
        var ingress = (existing ?? new() { Target = network }) with
        {
            Aliases = [.. (existing?.Aliases ?? []).Where(value => value != alias), alias]
        };
        await docker.UpdateServiceAsync(service.Id, service.Version!.Index, AttachIngress(service.Spec, ingress),
            registryAuthFrom: "spec", cancellationToken: cancellation);
        return new(true, existing is null);
    }

    public static bool HasNetworkAttachment(DockerServiceListItem service, string network) =>
        (service.Spec.TaskTemplate?.Networks ?? service.Spec.Networks)?.Any(item => item.Target == network) == true;

    public static DockerServiceSpec? RemoveIngressAliasFromSpec(
        DockerServiceSpec spec, string? network, bool removeEmptyAttachment, string alias)
    {
        var current = spec.TaskTemplate?.Networks ?? spec.Networks;
        if (current is null)
            return null;

        var updated = new List<DockerNetworkAttachmentConfig>(current.Length);
        var changed = false;
        foreach (var item in current)
        {
            if (item.Aliases?.Contains(alias) != true || (network is not null && item.Target != network))
            {
                updated.Add(item);
                continue;
            }

            changed = true;
            var remainingAliases = item.Aliases.Where(value => value != alias).ToArray();
            if (!removeEmptyAttachment || remainingAliases.Length > 0 || item.DriverOpts is { Count: > 0 })
                updated.Add(item with { Aliases = remainingAliases.Length > 0 ? remainingAliases : null });
        }

        if (!changed)
            return null;

        return spec with
        {
            Networks = null,
            TaskTemplate = (spec.TaskTemplate ?? new()) with
            {
                Networks = updated.Count > 0 ? updated.ToArray() : null
            }
        };
    }

    public static async Task RemoveIngressAliasAsync(this DockerService docker, string serviceId, string? network, bool removeEmptyAttachment, string alias, CancellationToken cancellation)
    {
        var service = await docker.InspectIfPresentAsync(serviceId, cancellation);
        if (service?.Version is null)
            return;

        if (RemoveIngressAliasFromSpec(service.Spec, network, removeEmptyAttachment, alias) is not { } updatedSpec)
            return;

        await docker.UpdateServiceAsync(service.Id, service.Version.Index, updatedSpec,
            registryAuthFrom: "spec", cancellationToken: cancellation);
    }

    public static DockerNetworkAttachmentConfig? IngressAttachment(DockerServiceListItem service, string alias) =>
        IngressAttachment(service.Spec, alias);

    public static DockerNetworkAttachmentConfig? IngressAttachment(DockerServiceSpec spec, string alias) =>
        (spec.TaskTemplate?.Networks ?? spec.Networks)?
            .FirstOrDefault(item => item.Aliases?.Contains(alias) == true);

    public static DockerServiceSpec AttachIngress(DockerServiceSpec spec, DockerNetworkAttachmentConfig ingress) =>
        spec with
        {
            Networks = null,
            TaskTemplate = (spec.TaskTemplate ?? new()) with
            {
                Networks = [.. (spec.TaskTemplate?.Networks ?? spec.Networks ?? []).Where(item => item.Target != ingress.Target), ingress]
            }
        };

    public static async Task<DockerServiceListItem?> InspectByExactNameAsync(this DockerService docker, string name, CancellationToken cancellation)
    {
        var services = await docker.ListServicesByNameAsync(name, cancellation);
        return services.FirstOrDefault(service => service.Spec.Name == name);
    }

    public static async Task<DockerServiceListItem?> InspectIfPresentAsync(this DockerService docker, string id, CancellationToken cancellation)
    {
        try
        {
            return await docker.InspectServiceAsync(id, cancellation);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public static DockerServiceSpec MergeSpec(DockerServiceSpec current, DockerServiceSpec incoming)
    {
        var currentTask = current.TaskTemplate;
        var incomingTask = incoming.TaskTemplate;
        var currentContainer = currentTask?.ContainerSpec;
        var incomingContainer = incomingTask?.ContainerSpec;
        var mergedContainer = incomingContainer is null
            ? currentContainer ?? new()
            : currentContainer is null
                ? incomingContainer
                : incomingContainer with
                {
                    Image = incomingContainer.Image ?? currentContainer.Image,
                    Labels = incomingContainer.Labels ?? currentContainer.Labels,
                    Command = incomingContainer.Command ?? currentContainer.Command,
                    Args = incomingContainer.Args ?? currentContainer.Args,
                    Hostname = incomingContainer.Hostname ?? currentContainer.Hostname,
                    Env = incomingContainer.Env ?? currentContainer.Env,
                    Dir = incomingContainer.Dir ?? currentContainer.Dir,
                    User = incomingContainer.User ?? currentContainer.User,
                    Groups = incomingContainer.Groups ?? currentContainer.Groups,
                    Privileges = incomingContainer.Privileges ?? currentContainer.Privileges,
                    TTY = incomingContainer.TTY ?? currentContainer.TTY,
                    OpenStdin = incomingContainer.OpenStdin ?? currentContainer.OpenStdin,
                    ReadOnly = incomingContainer.ReadOnly ?? currentContainer.ReadOnly,
                    Mounts = incomingContainer.Mounts ?? currentContainer.Mounts,
                    StopSignal = incomingContainer.StopSignal ?? currentContainer.StopSignal,
                    StopGracePeriod = incomingContainer.StopGracePeriod ?? currentContainer.StopGracePeriod,
                    Healthcheck = incomingContainer.Healthcheck ?? currentContainer.Healthcheck,
                    Hosts = incomingContainer.Hosts ?? currentContainer.Hosts,
                    DNSConfig = incomingContainer.DNSConfig ?? currentContainer.DNSConfig,
                    Secrets = incomingContainer.Secrets ?? currentContainer.Secrets,
                    OomScoreAdj = incomingContainer.OomScoreAdj ?? currentContainer.OomScoreAdj,
                    Configs = incomingContainer.Configs ?? currentContainer.Configs,
                    Isolation = incomingContainer.Isolation ?? currentContainer.Isolation,
                    Init = incomingContainer.Init ?? currentContainer.Init,
                    Sysctls = incomingContainer.Sysctls ?? currentContainer.Sysctls,
                    CapabilityAdd = incomingContainer.CapabilityAdd ?? currentContainer.CapabilityAdd,
                    CapabilityDrop = incomingContainer.CapabilityDrop ?? currentContainer.CapabilityDrop,
                    Ulimits = incomingContainer.Ulimits ?? currentContainer.Ulimits,
                };
        var mergedTask = incomingTask is null
            ? (currentTask ?? new()) with { ForceUpdate = currentTask?.ForceUpdate, ContainerSpec = mergedContainer }
            : (currentTask is null ? incomingTask : incomingTask with
            {
                PluginSpec = incomingTask.PluginSpec ?? currentTask.PluginSpec,
                NetworkAttachmentSpec = incomingTask.NetworkAttachmentSpec ?? currentTask.NetworkAttachmentSpec,
                Resources = incomingTask.Resources ?? currentTask.Resources,
                RestartPolicy = incomingTask.RestartPolicy ?? currentTask.RestartPolicy,
                Placement = incomingTask.Placement ?? currentTask.Placement,
                Runtime = incomingTask.Runtime ?? currentTask.Runtime,
                Networks = incomingTask.Networks ?? currentTask.Networks,
                LogDriver = incomingTask.LogDriver ?? currentTask.LogDriver,
            }) with
            {
                ForceUpdate = currentTask?.ForceUpdate,
                ContainerSpec = mergedContainer,
            };

        return incoming with
        {
            Name = current.Name,
            Mode = incoming.Mode ?? current.Mode,
            Labels = incoming.Labels ?? current.Labels,
            TaskTemplate = mergedTask,
            UpdateConfig = incoming.UpdateConfig ?? current.UpdateConfig,
            RollbackConfig = incoming.RollbackConfig ?? current.RollbackConfig,
            Networks = incoming.Networks ?? current.Networks,
            EndpointSpec = incoming.EndpointSpec ?? current.EndpointSpec,
        };
    }

    public static async Task<DockerServiceSpec> PinImageAsync(
        this DockerService docker,
        DockerServiceSpec spec,
        string? registryAuth,
        CancellationToken cancellation,
        string? credentialName = null,
        bool verifyDigest = false)
    {
        var task = spec.TaskTemplate!;
        var container = task.ContainerSpec!;
        var reference = ImageReference().Match(container.Image ?? "");
        if (!reference.Success)
            throw new DockerOperationException(400, "Enter a valid registry image reference, such as nginx:stable.");

        var digest = reference.Groups["digest"].Value;
        if (digest.Length == 0 || verifyDigest)
        {
            try
            {
                var resolvedDigest = (await docker.InspectDistributionAsync(container.Image!, cancellation, registryAuth)).Descriptor.Digest;
                if (!Sha256Digest().IsMatch(resolvedDigest))
                    throw new DockerOperationException(502, "The registry did not return a valid SHA-256 image digest.");

                if (digest.Length > 0 && !string.Equals(resolvedDigest, digest, StringComparison.OrdinalIgnoreCase))
                    throw new DockerOperationException(502, "The registry returned a different digest than the requested pinned image.");

                digest = resolvedDigest;
            }
            catch (HttpRequestException error) when (error.StatusCode is { } status)
            {
                var (code, message) = ClassifyImageResolutionError(container.Image!, status, error.Message, registryAuth, credentialName);
                throw new DockerOperationException(code, message);
            }
            catch (JsonException)
            {
                throw new DockerOperationException(502, "The registry did not return a usable image digest.");
            }
        }

        if (!Sha256Digest().IsMatch(digest))
            throw new DockerOperationException(502, "The registry did not return a valid SHA-256 image digest.");

        return spec with
        {
            TaskTemplate = task with { ContainerSpec = container with { Image = $"{reference.Groups["repository"].Value}@{digest}" } }
        };
    }

    private static (int StatusCode, string Message) ClassifyImageResolutionError(
        string image,
        HttpStatusCode status,
        string dockerMessage,
        string? registryAuth,
        string? credentialName)
    {
        var isAuthError = status == HttpStatusCode.Unauthorized ||
            dockerMessage.Contains("unauthorized", StringComparison.OrdinalIgnoreCase) ||
            dockerMessage.Contains("authentication required", StringComparison.OrdinalIgnoreCase) ||
            dockerMessage.Contains("invalid username", StringComparison.OrdinalIgnoreCase) ||
            dockerMessage.Contains("incorrect username", StringComparison.OrdinalIgnoreCase) ||
            dockerMessage.Contains("token expired", StringComparison.OrdinalIgnoreCase);

        if (isAuthError)
        {
            if (!string.IsNullOrWhiteSpace(credentialName))
            {
                return (422, $"Registry authentication failed using saved credential '{credentialName}'. The credential may be expired, revoked, or incorrect. Update it in Registries and try again.");
            }

            if (!string.IsNullOrEmpty(registryAuth))
            {
                return (422, "Registry authentication failed. The supplied credentials may be expired, revoked, or incorrect.");
            }

            return (422, $"Registry authentication is required to resolve '{image}'. Select a saved registry credential and try again.");
        }

        var isForbidden = status == HttpStatusCode.Forbidden ||
            dockerMessage.Contains("denied", StringComparison.OrdinalIgnoreCase) ||
            dockerMessage.Contains("forbidden", StringComparison.OrdinalIgnoreCase);

        if (isForbidden)
        {
            if (!string.IsNullOrWhiteSpace(credentialName))
            {
                return (422, $"Registry denied access to '{image}' using saved credential '{credentialName}'. Verify that the credential has pull permissions for this repository.");
            }

            return (422, $"Registry denied access to '{image}'. If this is a private image, select a saved registry credential with pull permissions.");
        }

        var isNotFound = status == HttpStatusCode.NotFound ||
            dockerMessage.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
            dockerMessage.Contains("manifest unknown", StringComparison.OrdinalIgnoreCase) ||
            dockerMessage.Contains("name unknown", StringComparison.OrdinalIgnoreCase);

        if (isNotFound)
        {
            var reason = dockerMessage.Contains("manifest unknown", StringComparison.OrdinalIgnoreCase)
                ? " (manifest unknown)"
                : "";
            if (!string.IsNullOrWhiteSpace(credentialName))
            {
                return (422, $"Image '{image}' was not found{reason} using saved credential '{credentialName}'. Verify the repository, tag, and that the credential has access to it.");
            }

            return (422, $"Image '{image}' was not found{reason}. Verify the registry, repository, and tag, or select a saved registry credential if the image is private.");
        }

        if ((int)status >= 500)
        {
            return (502, $"Could not resolve image '{image}' because the registry or Docker daemon returned an upstream error (HTTP {(int)status}). Try again later.");
        }

        var fallbackCode = (int)status is 400 or 401 or 403 or 404 ? 422 : (int)status;
        return (fallbackCode, $"Could not resolve image '{image}'. Verify the registry, repository, tag, and registry access.");
    }

    public static bool HasWritableLocalVolume(DockerServiceSpec spec) =>
        spec.TaskTemplate?.ContainerSpec?.Mounts is { Length: > 0 } mounts &&
        mounts.Any(IsWritableLocalVolumeMount);

    public static bool IsNamedVolumeMount(DockerMount mount) =>
        (mount.Type is null || string.Equals(mount.Type, "volume", StringComparison.OrdinalIgnoreCase)) &&
        !string.IsNullOrWhiteSpace(mount.Source);

    public static bool IsWritableLocalVolumeMount(DockerMount mount) =>
        IsNamedVolumeMount(mount) && mount.ReadOnly != true;

    public static string? ExtractPinnedNodeId(string[]? constraints)
    {
        if (constraints is not { Length: > 0 })
            return null;

        string? pinned = null;
        foreach (var raw in constraints)
        {
            if (TryParsePinnedNodeId(raw, out var nodeId))
            {
                if (pinned is not null && !string.Equals(pinned, nodeId, StringComparison.Ordinal))
                    return null; // Conflicting node.id constraints.
                pinned = nodeId;
            }
        }

        return pinned;
    }

    public static bool TryParsePinnedNodeId(string? constraint, out string nodeId)
    {
        nodeId = string.Empty;
        if (string.IsNullOrWhiteSpace(constraint))
            return false;

        var trimmed = constraint.Trim();
        var separator = trimmed.IndexOf("==", StringComparison.Ordinal);
        if (separator <= 0)
            return false;

        var lhs = trimmed[..separator].Trim();
        if (!string.Equals(lhs, "node.id", StringComparison.OrdinalIgnoreCase))
            return false;

        var rhs = trimmed[(separator + 2)..].Trim();
        if (string.IsNullOrEmpty(rhs))
            return false;

        nodeId = rhs;
        return true;
    }

    public static bool IsNodeIdentityConstraint(string? constraint)
    {
        if (string.IsNullOrWhiteSpace(constraint))
            return false;

        var trimmed = constraint.Trim();
        var sepIdx = trimmed.IndexOf("==", StringComparison.Ordinal);
        if (sepIdx < 0) sepIdx = trimmed.IndexOf("!=", StringComparison.Ordinal);
        if (sepIdx <= 0)
            return false;

        var lhs = trimmed[..sepIdx].Trim();
        return string.Equals(lhs, "node.id", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(lhs, "node.hostname", StringComparison.OrdinalIgnoreCase);
    }

    public static DockerPlacement? WithPinnedNodeConstraint(
        DockerPlacement? placement, string? storageNodeId, bool stripAllNodeIdentityConstraints = false)
    {
        var preserved = (placement?.Constraints ?? [])
            .Where(constraint => stripAllNodeIdentityConstraints
                ? !IsNodeIdentityConstraint(constraint)
                : !TryParsePinnedNodeId(constraint, out _))
            .ToList();

        if (!string.IsNullOrWhiteSpace(storageNodeId))
            preserved.Add($"node.id=={storageNodeId.Trim()}");

        if (preserved.Count == 0 && placement is null)
            return null;

        var updated = (placement ?? new()) with
        {
            Constraints = preserved.Count > 0 ? preserved.ToArray() : null
        };

        return updated.Constraints is null &&
            updated.Preferences is null &&
            updated.MaxReplicas is null &&
            updated.Platforms is null
            ? null
            : updated;
    }

    public static DockerServiceSpec EnforceSingleWriterUpdatePolicy(DockerServiceSpec spec) =>
        spec with
        {
            UpdateConfig = (spec.UpdateConfig ?? new()) with
            {
                Order = "stop-first",
                Parallelism = 1
            },
            RollbackConfig = (spec.RollbackConfig ?? new()) with
            {
                Order = "stop-first",
                Parallelism = 1
            }
        };

    [GeneratedRegex(@"\A(?<repository>(?:(?:[A-Za-z0-9][A-Za-z0-9.-]*|\[[0-9A-Fa-f:]+\])(?::[0-9]+)?/)?[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*(?:/[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*)*)(?::[A-Za-z0-9_][A-Za-z0-9_.-]{0,127})?(?:@(?<digest>sha256:[0-9a-f]{64}))?\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex ImageReference();

    [GeneratedRegex(@"\Asha256:[0-9a-f]{64}\z")]
    private static partial Regex Sha256Digest();
}
