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

    public static async Task RemoveIngressAliasAsync(this DockerService docker, string serviceId, string? network, bool removeEmptyAttachment, string alias, CancellationToken cancellation)
    {
        var service = await docker.InspectIfPresentAsync(serviceId, cancellation);
        if (service?.Version is null)
            return;

        var current = service.Spec.TaskTemplate?.Networks ?? service.Spec.Networks;
        if (current is null)
            return;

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
            return;

        await docker.UpdateServiceAsync(service.Id, service.Version.Index, service.Spec with
        {
            Networks = null,
            TaskTemplate = (service.Spec.TaskTemplate ?? new()) with
            {
                Networks = updated.Count > 0 ? updated.ToArray() : null
            }
        }, registryAuthFrom: "spec", cancellationToken: cancellation);
    }

    public static DockerNetworkAttachmentConfig? IngressAttachment(DockerServiceListItem service, string alias) =>
        (service.Spec.TaskTemplate?.Networks ?? service.Spec.Networks)?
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

    public static async Task<DockerServiceSpec> PinImageAsync(this DockerService docker, DockerServiceSpec spec, string? registryAuth, CancellationToken cancellation)
    {
        var task = spec.TaskTemplate!;
        var container = task.ContainerSpec!;
        var reference = ImageReference().Match(container.Image ?? "");
        if (!reference.Success)
            throw new DockerOperationException(400, "Enter a valid registry image reference, such as nginx:stable.");

        var digest = reference.Groups["digest"].Value;
        if (digest.Length == 0)
        {
            try
            {
                digest = (await docker.InspectDistributionAsync(container.Image!, cancellation, registryAuth)).Descriptor.Digest;
            }
            catch (HttpRequestException error) when (error.StatusCode is { } status)
            {
                var code = (int)status is 400 or 401 or 403 or 404 ? 422 : (int)status >= 500 ? 502 : (int)status;
                throw new DockerOperationException(code, $"Could not resolve the image. Verify the registry, repository, tag and registry access. Docker reported: {error.Message}");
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

    [GeneratedRegex(@"\A(?<repository>(?:(?:[A-Za-z0-9][A-Za-z0-9.-]*|\[[0-9A-Fa-f:]+\])(?::[0-9]+)?/)?[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*(?:/[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*)*)(?::[A-Za-z0-9_][A-Za-z0-9_.-]{0,127})?(?:@(?<digest>sha256:[0-9a-f]{64}))?\z", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex ImageReference();

    [GeneratedRegex(@"\Asha256:[0-9a-f]{64}\z")]
    private static partial Regex Sha256Digest();
}
