using System.Diagnostics;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Unhost.API.Agents;
using Unhost.API.Auth;
using Unhost.API.Endpoints;
using Unhost.Application;
using Unhost.Application.Models.DTO.Request;
using Unhost.Application.Models.DTO.Response;
using Unhost.Caddy;
using Unhost.Docker;
using Unhost.Git;
using Unhost.GitHub;
using Unhost.Registry;
using Unhost.S3;

namespace Unhost.API.Mcp;

public static class McpPolicies
{
    public const string Read = "McpRead";
    public const string Write = "McpWrite";
}

public sealed record McpClusterOverviewResponse(
    LocalClusterResponse Local,
    AgentSummaryResponse[] RemoteClusters);

public sealed record McpLogLine(string Stream, string Text);

public sealed record McpApplicationLogsResponse(
    string Application,
    string? ClusterId,
    string SwarmId,
    int RequestedTail,
    int ReturnedLines,
    bool Truncated,
    McpLogLine[] Lines);

public sealed record McpGitBuildSnapshotResponse(
    GitBuildResponse Build,
    bool LogTruncated,
    int TotalLogLines);

public sealed record McpActionResultResponse(
    bool Succeeded,
    string Message,
    string? ClusterId = null,
    string? SwarmId = null,
    string? Resource = null);

public sealed record ResolvedMcpCluster(
    string? ClusterId,
    string SwarmId,
    bool IsRemote,
    SwarmApplications Applications,
    IngressRoutes Routes,
    DockerService Docker);

public sealed class McpClusterResolver(
    AgentSessionRegistry sessions,
    IAgentEnrollmentStore enrollmentStore,
    ILocalSwarmStore swarmStore,
    ISwarmApplicationStore applicationStore,
    ApplicationMutationGate gate,
    RegistryCredentials registries,
    IGitBuildStore gitBuildStore,
    GitBuildCoordinator gitBuildCoordinator,
    IApplicationDeploymentStore deploymentStore,
    DeploymentTrackingOptions deploymentOptions,
    ISwarmVolumeStore volumeStore,
    DockerService localDocker,
    SwarmApplications localApplications,
    IngressRoutes localRoutes)
{
    public static string? ValidateOptionalClusterId(string? clusterId)
    {
        if (clusterId is null)
            return null;

        var trimmed = clusterId.Trim();
        if (trimmed.Length == 0)
            throw new ApplicationProblem(400, "clusterId cannot be empty or whitespace. Omit clusterId (or pass null) to target the local Swarm, or call list_clusters for remote cluster IDs.");

        return trimmed;
    }

    public async Task<ResolvedMcpCluster> ResolveAsync(
        string? clusterId,
        bool isReadOnly,
        CancellationToken cancellationToken)
    {
        var normalizedClusterId = ValidateOptionalClusterId(clusterId);
        if (normalizedClusterId is null)
        {
            var swarm = isReadOnly
                ? await localDocker.GetSwarmCoalescedAsync(cancellationToken)
                : await localDocker.GetSwarmAsync(cancellationToken);
            var verifiedSwarmId = await localApplications.CheckClusterAsync(
                swarm.Id,
                cancellationToken,
                coalesce: isReadOnly);
            return new ResolvedMcpCluster(null, verifiedSwarmId, false, localApplications, localRoutes, localDocker);
        }

        if (!sessions.TryGet(normalizedClusterId, out var session) || session is null)
        {
            var enrolled = await enrollmentStore.ListEnrolledAsync(cancellationToken);
            var exists = enrolled.Any(a => string.Equals(a.ClusterId, normalizedClusterId, StringComparison.Ordinal));
            throw new ApplicationProblem(
                exists ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status404NotFound,
                exists
                    ? $"Remote cluster '{normalizedClusterId}' is currently offline. Call list_clusters to inspect cluster status."
                    : $"No remote cluster found with clusterId '{normalizedClusterId}'. Call list_clusters to see valid cluster IDs.");
        }

        var docker = session.Docker;
        var caddy = session.Caddy;

        Unhost.Docker.Models.DockerSwarmResponse liveSwarm;
        try
        {
            liveSwarm = isReadOnly
                ? await docker.GetSwarmCoalescedAsync(cancellationToken)
                : await docker.GetSwarmAsync(cancellationToken);
        }
        catch (HttpRequestException error) when (DockerService.IsNotActiveSwarmManagerError(error))
        {
            docker.ReadCache.ClearAll();
            throw new ApplicationProblem(409, $"Remote cluster '{normalizedClusterId}' is not managing an active Swarm. Call init_swarm first.");
        }

        if (string.IsNullOrWhiteSpace(liveSwarm.Id))
            throw new ApplicationProblem(409, $"Remote cluster '{normalizedClusterId}' does not have an active Swarm ID.");

        if (isReadOnly)
        {
            if (!await enrollmentStore.OwnsSwarmAsync(normalizedClusterId, liveSwarm.Id, cancellationToken))
                throw new ApplicationProblem(409, $"Remote cluster '{normalizedClusterId}' has not imported Swarm '{liveSwarm.Id}' yet.");
        }
        else
        {
            if (!await enrollmentStore.ClaimSwarmAsync(normalizedClusterId, liveSwarm.Id, cancellationToken))
                throw new ApplicationProblem(409, $"Swarm '{liveSwarm.Id}' is owned by a different cluster.");
        }

        var apps = new SwarmApplications(
            docker,
            swarmStore,
            applicationStore,
            gate,
            caddy,
            isRemote: true,
            registries: registries,
            gitBuildStore: gitBuildStore,
            hasActiveGitBuild: gitBuildCoordinator.HasActiveBuild,
            deploymentStore: deploymentStore,
            clusterId: normalizedClusterId,
            deploymentOptions: deploymentOptions,
            volumeStore: volumeStore);

        var routes = new IngressRoutes(
            apps,
            gate,
            caddy,
            docker,
            remoteProbe: (swarm, hostname, ct) => AgentOperations.ProbeRemoteIngressAsync(session, swarm, hostname, ct));

        return new ResolvedMcpCluster(normalizedClusterId, liveSwarm.Id, true, apps, routes, docker);
    }

    public async Task<string> ResolveSwarmIdForBuildCoordinatorAsync(
        string? clusterId,
        string buildId,
        CancellationToken cancellationToken)
    {
        var normalizedClusterId = ValidateOptionalClusterId(clusterId);
        if (string.IsNullOrWhiteSpace(buildId))
            throw new ApplicationProblem(400, "Provide a Git build ID.");

        var build = await gitBuildStore.FindBuildAsync(buildId.Trim(), cancellationToken)
            ?? throw new ApplicationProblem(404, "The Git build was not found.");

        if (normalizedClusterId is null)
        {
            if (!await swarmStore.ContainsAsync(build.SwarmId, cancellationToken, isRemote: false))
                throw new ApplicationProblem(404, "The Git build was not found in the local Swarm.");

            return build.SwarmId;
        }

        var enrolled = await enrollmentStore.ListEnrolledAsync(cancellationToken);
        var match = enrolled.FirstOrDefault(a => string.Equals(a.ClusterId, normalizedClusterId, StringComparison.Ordinal));
        if (match is null)
            throw new ApplicationProblem(404, $"No remote cluster found with clusterId '{normalizedClusterId}'. Call list_clusters to see valid cluster IDs.");

        if (!await enrollmentStore.OwnsSwarmAsync(normalizedClusterId, build.SwarmId, cancellationToken))
            throw new ApplicationProblem(404, $"No Git build '{buildId}' found for remote cluster '{normalizedClusterId}'.");

        return build.SwarmId;
    }

    public async Task<string> ResolveServiceIdAsync(
        ResolvedMcpCluster cluster,
        string application,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(application))
            throw new ApplicationProblem(400, "Provide an application name or Swarm service ID.");

        var trimmed = application.Trim();
        var record = await applicationStore.FindReadOnlyAsync(cluster.SwarmId, trimmed, cancellationToken);
        if (!string.IsNullOrWhiteSpace(record?.ServiceId))
            return record.ServiceId;

        return trimmed;
    }

    public async Task<ulong> ResolveVersionAsync(
        ResolvedMcpCluster cluster,
        string serviceId,
        ulong? explicitVersion,
        CancellationToken cancellationToken)
    {
        if (explicitVersion is { } v)
            return v;

        var inspected = await cluster.Applications.InspectAsync(cluster.SwarmId, serviceId, cancellationToken);
        return inspected.Version
            ?? throw new ApplicationProblem(409, $"Application '{serviceId}' does not have an active Swarm service version yet.");
    }

    public static async Task<McpApplicationLogsResponse> ReadApplicationLogsAsync(
        ResolvedMcpCluster cluster,
        string serviceId,
        int tail,
        CancellationToken cancellationToken)
    {
        const int maxTail = 500;
        const int maxBytes = 32 * 1024;
        var clampedTail = Math.Clamp(tail, 1, maxTail);

        var inspected = await cluster.Applications.InspectAsync(cluster.SwarmId, serviceId, cancellationToken);
        if (string.IsNullOrWhiteSpace(inspected.Id))
            throw new ApplicationProblem(404, $"Application '{serviceId}' does not have a running Swarm service ID.");

        using var response = await cluster.Docker.OpenServiceLogsAsync(inspected.Id, clampedTail, cancellationToken, follow: false);
        try
        {
            await DockerService.EnsureSuccessAsync(response, cancellationToken);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotImplemented ||
            error.Message.Contains("logging driver", StringComparison.OrdinalIgnoreCase))
        {
            throw new ApplicationProblem(
                501,
                "Docker cannot read logs with this logging driver. Configure the service to use local, json-file, or journald.");
        }

        var multiplexed = !string.Equals(
            response.Content.Headers.ContentType?.MediaType,
            "application/vnd.docker.raw-stream",
            StringComparison.OrdinalIgnoreCase);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var (lines, truncated) = await CollectLogLinesAsync(
            DockerLogReader.ReadAsync(stream, multiplexed, cancellationToken),
            clampedTail,
            maxBytes,
            cancellationToken);

        return new McpApplicationLogsResponse(
            inspected.Name,
            cluster.ClusterId,
            cluster.SwarmId,
            clampedTail,
            lines.Length,
            truncated,
            lines);
    }

    public static async Task<(McpLogLine[] Lines, bool Truncated)> CollectLogLinesAsync(
        IAsyncEnumerable<DockerLogEntry> entries,
        int maxLines,
        int maxBytes,
        CancellationToken cancellationToken = default)
    {
        var lines = new List<McpLogLine>();
        var pendingByStream = new Dictionary<string, (StringBuilder Buffer, int Bytes)>(StringComparer.Ordinal);
        var pendingOrder = new List<string>();
        var emittedBytes = 0;
        var pendingBytes = 0;
        var truncated = false;

        await foreach (var entry in entries.WithCancellation(cancellationToken))
        {
            if (string.IsNullOrEmpty(entry.Text))
                continue;

            if (string.Equals(entry.Stream, "error", StringComparison.Ordinal))
            {
                var errorBytes = Encoding.UTF8.GetByteCount(entry.Text);
                if (lines.Count >= maxLines || emittedBytes + pendingBytes + errorBytes > maxBytes)
                {
                    truncated = true;
                    break;
                }

                emittedBytes += errorBytes;
                lines.Add(new McpLogLine(entry.Stream, entry.Text));
                continue;
            }

            if (!pendingByStream.TryGetValue(entry.Stream, out var state))
            {
                state = (new StringBuilder(), 0);
                pendingByStream[entry.Stream] = state;
                pendingOrder.Add(entry.Stream);
            }

            var text = entry.Text;
            var offset = 0;
            while (offset < text.Length)
            {
                var newlineIndex = text.IndexOf('\n', offset);
                var hasNewline = newlineIndex >= 0;
                var segmentEnd = hasNewline ? newlineIndex : text.Length;
                var segmentLength = segmentEnd - offset;

                if (segmentLength > 0)
                {
                    var segmentSpan = text.AsSpan(offset, segmentLength);
                    var segmentBytes = Encoding.UTF8.GetByteCount(segmentSpan);
                    if (emittedBytes + pendingBytes + segmentBytes > maxBytes)
                    {
                        truncated = true;
                        break;
                    }

                    state.Buffer.Append(segmentSpan);
                    state.Bytes += segmentBytes;
                    pendingBytes += segmentBytes;
                    pendingByStream[entry.Stream] = state;
                }

                if (hasNewline)
                {
                    if (lines.Count >= maxLines)
                    {
                        truncated = true;
                        break;
                    }

                    if (state.Buffer.Length > 0 && state.Buffer[^1] == '\r')
                    {
                        state.Buffer.Length -= 1;
                        state.Bytes -= 1;
                        pendingBytes -= 1;
                    }

                    var lineText = state.Buffer.ToString();
                    var lineBytes = state.Bytes;
                    state.Buffer.Clear();
                    state.Bytes = 0;
                    pendingByStream[entry.Stream] = state;
                    pendingBytes -= lineBytes;
                    emittedBytes += lineBytes;
                    lines.Add(new McpLogLine(entry.Stream, lineText));

                    offset = newlineIndex + 1;
                }
                else
                {
                    offset = text.Length;
                }
            }

            if (truncated)
                break;
        }

        if (!truncated)
        {
            foreach (var streamName in pendingOrder)
            {
                var state = pendingByStream[streamName];
                if (state.Buffer.Length == 0)
                    continue;

                if (lines.Count >= maxLines)
                {
                    truncated = true;
                    break;
                }

                if (state.Buffer[^1] == '\r')
                {
                    state.Buffer.Length -= 1;
                }

                lines.Add(new McpLogLine(streamName, state.Buffer.ToString()));
            }
        }

        return (lines.ToArray(), truncated);
    }
}

public static class McpToolExecution
{
    public static readonly JsonSerializerOptions SerializerOptions = CreateSerializerOptions();

    private static JsonSerializerOptions CreateSerializerOptions()
    {
        var options = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions)
        {
            TypeInfoResolver = JsonTypeInfoResolver.Combine(
                McpJsonSerializerContext.Default,
                AppJsonSerializerContext.Default,
                McpJsonUtilities.DefaultOptions.TypeInfoResolver!)
        };
        return options;
    }

    public static CallToolResult Ok<T>(T value, JsonTypeInfo<T> typeInfo) =>
        new()
        {
            Content = [new TextContentBlock { Text = JsonSerializer.Serialize(value, typeInfo) }]
        };

    public static CallToolResult Message(string text) =>
        new()
        {
            Content = [new TextContentBlock { Text = text }]
        };

    public static CallToolResult Error(string message) =>
        new()
        {
            IsError = true,
            Content = [new TextContentBlock { Text = message }]
        };

    public static async Task<CallToolResult> RunAsync(
        Func<Task<CallToolResult>> action,
        CancellationToken cancellationToken,
        bool isCaddy = false)
    {
        try
        {
            return await action();
        }
        catch (ApplicationProblem error)
        {
            return Error(error.Message);
        }
        catch (DockerOperationException error)
        {
            return Error(error.Message);
        }
        catch (GitOperationException error)
        {
            return Error(error.Message);
        }
        catch (RegistryOperationException error)
        {
            return Error(error.Message);
        }
        catch (S3OperationException error)
        {
            return Error(error.Message);
        }
        catch (GitHubOperationException error)
        {
            return Error(error.Message);
        }
        catch (HttpRequestException error)
        {
            var message = string.IsNullOrWhiteSpace(error.Message)
                ? (isCaddy ? "Ingress request failed." : "Upstream Docker or agent request failed.")
                : error.Message;
            return Error(message);
        }
        catch (TimeoutException error)
        {
            return Error(string.IsNullOrWhiteSpace(error.Message) ? "The operation timed out." : error.Message);
        }
        catch (Exception error) when (SwarmIngress.IsDockerFailure(error, cancellationToken))
        {
            return Error("Docker is unavailable. Check the Docker connection and Swarm manager health, then retry.");
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or JsonException or NotSupportedException)
        {
            return Error(error.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Error("The operation timed out.");
        }
    }
}

public static class McpAuditFilter
{
    private static readonly string[] SafeAuditArgumentKeys =
    [
        "clusterId",
        "application",
        "name",
        "id",
        "deploymentId",
        "buildId",
        "secretName",
        "volumeName",
        "hostname",
        "objectKey",
        "action",
        "replicas",
        "image",
        "gitRef",
        "repositoryUrl",
        "targetRepository",
        "storageNodeId",
        "registryCredentialId",
        "gitHubAppId",
        "gitHubInstallationId",
        "gitHubRepositoryId",
        "gitHubRepositoryFullName",
        "autoDeployEnabled",
        "autoDeployBranch",
        "installationId",
        "repository",
        "rollback",
        "force",
        "forgetOnly",
        "keepCurrentSecrets",
        "enabled",
        "localPort",
        "publicHostname",
        "clearPublicHostname",
        "manageCaddyRoute",
        "retentionKeepCount",
        "autoGcEnabled",
        "gcIntervalHours"
    ];

    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next)
    {
        return async (context, cancellationToken) =>
        {
            var toolName = context.Params?.Name ?? string.Empty;
            var isWrite = McpToolCatalog.IsWriteTool(toolName);
            var services = context.Services;
            var logger = services?.GetService<ILoggerFactory>()?.CreateLogger("Unhost.API.Mcp.Audit");
            var user = context.User;

            var apiKeyId = user?.FindFirstValue(ApiKeyAuthenticationHandler.KeyIdClaimType) ?? "unknown";
            var apiKeyName = user?.FindFirstValue(ApiKeyAuthenticationHandler.KeyNameClaimType) ?? "unknown";
            var operatorUserId = user?.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown";
            var operatorEmail = user?.FindFirstValue(ClaimTypes.Email) ?? "unknown";
            var clientName = ResolveClientIdentity(context, services);
            var safeTargets = ExtractSafeTargets(context.Params?.Arguments);

            var sw = Stopwatch.StartNew();
            var outcome = "canceled";
            string? rejectionReason = null;
            Exception? failureException = null;
            var shouldTouchKey = false;

            try
            {
                var result = await next(context, cancellationToken);
                outcome = result.IsError == true ? "tool_error" : "succeeded";
                shouldTouchKey = true;
                return result;
            }
            catch (McpException ex)
            {
                outcome = "rejected";
                rejectionReason = ex.Message;
                throw;
            }
            catch (OperationCanceledException)
            {
                outcome = "canceled";
                shouldTouchKey = true;
                throw;
            }
            catch (Exception ex)
            {
                outcome = "failed";
                failureException = ex;
                shouldTouchKey = true;
                throw;
            }
            finally
            {
                sw.Stop();
                if (isWrite)
                {
                    if (shouldTouchKey)
                    {
                        await TouchKeyLastUsedAsync(services, apiKeyId, logger);
                    }

                    if (outcome == "rejected")
                    {
                        logger?.LogWarning(
                            "MCP write tool {ToolName} rejected api_key_id={ApiKeyId} api_key_name={ApiKeyName} operator_user_id={OperatorUserId} operator_email={OperatorEmail} client={ClientName} targets={Targets} duration_ms={DurationMs} reason={Reason}",
                            toolName,
                            apiKeyId,
                            apiKeyName,
                            operatorUserId,
                            operatorEmail,
                            clientName,
                            safeTargets,
                            sw.ElapsedMilliseconds,
                            rejectionReason);
                    }
                    else if (outcome == "failed")
                    {
                        logger?.LogWarning(
                            failureException,
                            "MCP write tool {ToolName} failed api_key_id={ApiKeyId} api_key_name={ApiKeyName} operator_user_id={OperatorUserId} operator_email={OperatorEmail} client={ClientName} targets={Targets} duration_ms={DurationMs}",
                            toolName,
                            apiKeyId,
                            apiKeyName,
                            operatorUserId,
                            operatorEmail,
                            clientName,
                            safeTargets,
                            sw.ElapsedMilliseconds);
                    }
                    else
                    {
                        logger?.LogInformation(
                            "MCP write tool {ToolName} {Outcome} api_key_id={ApiKeyId} api_key_name={ApiKeyName} operator_user_id={OperatorUserId} operator_email={OperatorEmail} client={ClientName} targets={Targets} duration_ms={DurationMs}",
                            toolName,
                            outcome,
                            apiKeyId,
                            apiKeyName,
                            operatorUserId,
                            operatorEmail,
                            clientName,
                            safeTargets,
                            sw.ElapsedMilliseconds);
                    }
                }
            }
        };
    }

    private static string ResolveClientIdentity(
        RequestContext<CallToolRequestParams> context,
        IServiceProvider? services)
    {
        var mcpName = context.Server.ClientInfo?.Name;
        if (!string.IsNullOrWhiteSpace(mcpName))
            return SanitizeHeaderValue(mcpName, 80);

        var userAgent = services?.GetService<IHttpContextAccessor>()?.HttpContext?.Request.Headers.UserAgent.ToString();
        if (!string.IsNullOrWhiteSpace(userAgent))
            return SanitizeHeaderValue(userAgent, 80);

        return "unknown";
    }

    private static string SanitizeHeaderValue(string value, int maxLength)
    {
        var cleaned = value.Trim().Replace('\r', ' ').Replace('\n', ' ');
        return cleaned.Length > maxLength ? cleaned[..maxLength] : cleaned;
    }

    private static async Task TouchKeyLastUsedAsync(
        IServiceProvider? services,
        string apiKeyId,
        ILogger? logger)
    {
        if (services is null || string.IsNullOrEmpty(apiKeyId) || apiKeyId == "unknown")
            return;

        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var apiKeys = services.GetService<OperatorApiKeys>();
            if (apiKeys is not null)
                await apiKeys.TouchLastUsedAsync(apiKeyId, force: true, timeoutCts.Token);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Could not update LastUsedAt for API key {ApiKeyId} after MCP write.", apiKeyId);
        }
    }

    private static string ExtractSafeTargets(IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
            return "{}";

        var pairs = new List<string>();
        foreach (var key in SafeAuditArgumentKeys)
        {
            if (!arguments.TryGetValue(key, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                continue;

            var rendered = value.ValueKind switch
            {
                JsonValueKind.String => SanitizeAuditValue(key, value.GetString()),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(rendered))
            {
                if (rendered.Length > 120)
                    rendered = rendered[..120] + "...";
                pairs.Add($"{key}={rendered}");
            }
        }

        return pairs.Count == 0 ? "{}" : string.Join(", ", pairs);
    }

    private static string? SanitizeAuditValue(string key, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = StripControlCharacters(raw.Trim());
        if (trimmed.Length == 0)
            return null;

        if (string.Equals(key, "repositoryUrl", StringComparison.Ordinal))
        {
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
                (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
            {
                var port = uri.IsDefaultPort ? string.Empty : $":{uri.Port}";
                return $"{uri.Scheme}://{uri.Host}{port}{uri.AbsolutePath}";
            }

            return "[redacted-url]";
        }

        if (string.Equals(key, "image", StringComparison.Ordinal) ||
            string.Equals(key, "targetRepository", StringComparison.Ordinal))
        {
            if (trimmed.StartsWith("//", StringComparison.Ordinal) ||
                trimmed.Contains("://", StringComparison.Ordinal) ||
                trimmed.Contains('?', StringComparison.Ordinal) ||
                trimmed.Contains('#', StringComparison.Ordinal))
            {
                return "[redacted-ref]";
            }

            var atIndex = trimmed.IndexOf('@');
            if (atIndex >= 0 && !HasOnlyValidTrailingOciDigest(trimmed, atIndex))
            {
                return "[redacted-ref]";
            }
        }

        return trimmed;
    }

    private static bool HasOnlyValidTrailingOciDigest(string reference, int firstAtIndex)
    {
        // Only allow a single '@' introducing a trailing '@sha256:<64 hex chars>' digest.
        if (firstAtIndex == 0 || reference.LastIndexOf('@') != firstAtIndex)
            return false;

        var suffix = reference.AsSpan(firstAtIndex);
        if (!suffix.StartsWith("@sha256:", StringComparison.OrdinalIgnoreCase))
            return false;

        var hex = suffix["@sha256:".Length..];
        if (hex.Length != 64)
            return false;

        foreach (var ch in hex)
        {
            if (!char.IsAsciiHexDigit(ch))
                return false;
        }

        return true;
    }

    private static string StripControlCharacters(string value)
    {
        var hasControl = false;
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                hasControl = true;
                break;
            }
        }

        if (!hasControl)
            return value;

        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            sb.Append(char.IsControl(ch) ? ' ' : ch);
        }
        return sb.ToString();
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(McpClusterOverviewResponse))]
[JsonSerializable(typeof(McpLogLine))]
[JsonSerializable(typeof(McpLogLine[]))]
[JsonSerializable(typeof(McpApplicationLogsResponse))]
[JsonSerializable(typeof(McpGitBuildSnapshotResponse))]
[JsonSerializable(typeof(McpActionResultResponse))]
[JsonSerializable(typeof(LocalClusterResponse))]
[JsonSerializable(typeof(ClusterNodeResponse))]
[JsonSerializable(typeof(ClusterNodeResponse[]))]
[JsonSerializable(typeof(ClusterJoinCommandsResponse))]
[JsonSerializable(typeof(AgentJoinTokenResponse))]
[JsonSerializable(typeof(AgentSummaryResponse))]
[JsonSerializable(typeof(AgentSummaryResponse[]))]
[JsonSerializable(typeof(AgentPingResponse))]
[JsonSerializable(typeof(RemoteSwarmSetupResponse))]
[JsonSerializable(typeof(AgentPkiStatusResponse))]
[JsonSerializable(typeof(AgentPkiAgentConvergenceResponse))]
[JsonSerializable(typeof(AgentPkiAgentConvergenceResponse[]))]
[JsonSerializable(typeof(ServiceListItemResponse))]
[JsonSerializable(typeof(ServiceListItemResponse[]))]
[JsonSerializable(typeof(CreateServiceResponse))]
[JsonSerializable(typeof(UpdateServiceResponse))]
[JsonSerializable(typeof(ApplicationSecretMutationResponse))]
[JsonSerializable(typeof(ApplicationSecretResponse))]
[JsonSerializable(typeof(ApplicationDeploymentHistoryResponse))]
[JsonSerializable(typeof(ApplicationDeploymentResponse))]
[JsonSerializable(typeof(ApplicationDeploymentResponse[]))]
[JsonSerializable(typeof(RedeployDeploymentResponse))]
[JsonSerializable(typeof(SwarmVolumeResponse))]
[JsonSerializable(typeof(SwarmVolumeResponse[]))]
[JsonSerializable(typeof(IngressStatusResponse))]
[JsonSerializable(typeof(BuilderStatusResponse))]
[JsonSerializable(typeof(ApplicationGitSourceResponse))]
[JsonSerializable(typeof(GitBuildSummaryResponse))]
[JsonSerializable(typeof(GitBuildSummaryResponse[]))]
[JsonSerializable(typeof(GitBuildResponse))]
[JsonSerializable(typeof(RegistryCredentialResponse))]
[JsonSerializable(typeof(RegistryCredentialResponse[]))]
[JsonSerializable(typeof(RegistryValidationResponse))]
[JsonSerializable(typeof(InternalRegistryStatusResponse))]
[JsonSerializable(typeof(InternalRegistryAgentAccessResponse))]
[JsonSerializable(typeof(InternalRegistryAgentAccessResponse[]))]
[JsonSerializable(typeof(InternalRegistryGcResponse))]
[JsonSerializable(typeof(S3ConnectionTestResponse))]
[JsonSerializable(typeof(BackupLocationResponse))]
[JsonSerializable(typeof(BackupLocationResponse[]))]
[JsonSerializable(typeof(BackupSnapshotResponse))]
[JsonSerializable(typeof(BackupSnapshotResponse[]))]
[JsonSerializable(typeof(ExportBackupResponse))]
[JsonSerializable(typeof(RestoreBackupResponse))]
[JsonSerializable(typeof(GitHubAppInstallationResponse))]
[JsonSerializable(typeof(GitHubAppInstallationResponse[]))]
[JsonSerializable(typeof(GitHubAppConnectionResponse))]
[JsonSerializable(typeof(GitHubAppConnectionResponse[]))]
[JsonSerializable(typeof(GitHubRepositoryResponse))]
[JsonSerializable(typeof(GitHubRepositoryResponse[]))]
[JsonSerializable(typeof(GitHubBranchResponse))]
[JsonSerializable(typeof(GitHubBranchResponse[]))]
[JsonSerializable(typeof(GitHubDockerfileResponse))]
[JsonSerializable(typeof(GitHubDockerfileResponse[]))]
[JsonSerializable(typeof(GitHubDockerfileListResponse))]
[JsonSerializable(typeof(GitHubWebhookDeliveryResponse))]
[JsonSerializable(typeof(GitHubWebhookDeliveryResponse[]))]
[JsonSerializable(typeof(EnvironmentVariableInput))]
[JsonSerializable(typeof(EnvironmentVariableInput[]))]
[JsonSerializable(typeof(InitialSecretInput))]
[JsonSerializable(typeof(InitialSecretInput[]))]
[JsonSerializable(typeof(VolumeMountInput))]
[JsonSerializable(typeof(VolumeMountInput[]))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(int?))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(long?))]
[JsonSerializable(typeof(ulong))]
[JsonSerializable(typeof(ulong?))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(bool?))]
internal partial class McpJsonSerializerContext : JsonSerializerContext;
