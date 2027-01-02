using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Unhost.Application.Models.Database;
using Unhost.Application.Models.DTO.Response;
using Unhost.Git;
using Unhost.GitHub;
using Unhost.GitHub.Models;

namespace Unhost.Application;

public sealed class GitHubWebhookProcessor(
    IGitHubStore store,
    GitHubApps gitHubApps,
    GitBuilds gitBuilds,
    GitBuildCoordinator coordinator,
    IServiceScopeFactory scopeFactory,
    ILogger<GitHubWebhookProcessor> logger)
{
    private static readonly TimeSpan StaleProcessingWindow = TimeSpan.FromMinutes(2);

    public async Task<GitHubWebhookReceiveResponse> ProcessWebhookAsync(
        string appConnectionId,
        string? eventName,
        string? deliveryId,
        string? signature256,
        ReadOnlyMemory<byte> rawBody,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(appConnectionId))
            throw new ApplicationProblem(404, "GitHub webhook endpoint not found.");

        var app = await store.FindAppAsync(appConnectionId.Trim(), cancellationToken)
            ?? throw new ApplicationProblem(404, "GitHub webhook endpoint not found.");

        var normalizedEvent = eventName?.Trim();
        var normalizedDelivery = deliveryId?.Trim();
        if (string.IsNullOrEmpty(normalizedEvent) || normalizedEvent.Length > 64 ||
            string.IsNullOrEmpty(normalizedDelivery) || normalizedDelivery.Length > 128)
        {
            throw new ApplicationProblem(400, "Missing or invalid GitHub webhook headers.");
        }

        var webhookSecret = gitHubApps.UnprotectWebhookSecret(app);
        if (!GitHubWebhookVerifier.VerifySignature(rawBody.Span, webhookSecret, signature256))
        {
            logger.LogWarning("Rejected GitHub webhook delivery {DeliveryId} for app {AppId}: invalid signature.",
                normalizedDelivery, app.Id);
            throw new ApplicationProblem(401, "Invalid GitHub webhook signature.");
        }

        // Assign monotonic arrival order immediately upon verified receipt, before async DB/fan-out work,
        // so out-of-order older deliveries cannot queue behind or revert a newer verified push.
        var receiptSequence = coordinator.NextWebhookSequence();

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var staleCutoffMs = DateTimeOffset.UtcNow.Subtract(StaleProcessingWindow).ToUnixTimeMilliseconds();
        var candidateRecord = new GitHubWebhookDelivery
        {
            Id = Guid.NewGuid().ToString("N"),
            GitHubAppConnectionId = app.Id,
            DeliveryId = normalizedDelivery,
            EventName = normalizedEvent,
            ReceiptSequence = receiptSequence,
            Outcome = "processing",
            ReceivedAt = nowMs
        };

        var deliveryRecord = await store.TryRecordOrReclaimDeliveryAsync(candidateRecord, staleCutoffMs, cancellationToken);
        if (deliveryRecord is null)
        {
            logger.LogInformation("Ignored duplicate GitHub webhook delivery {DeliveryId} for app {AppId}.",
                normalizedDelivery, app.Id);
            return new GitHubWebhookReceiveResponse(
                DeliveryId: normalizedDelivery,
                EventName: normalizedEvent,
                Outcome: "duplicate",
                Detail: "Duplicate delivery ignored; this event was already processed.",
                TriggeredBuildIds: []);
        }

        // Always reuse the delivery's original persisted sequence so a reclaimed older delivery
        // can never receive a newer sequence number and supersede a newer push.
        var effectiveSequence = deliveryRecord.ReceiptSequence > 0
            ? deliveryRecord.ReceiptSequence
            : receiptSequence;

        var finalized = false;
        try
        {
            if (string.Equals(normalizedEvent, "ping", StringComparison.OrdinalIgnoreCase))
            {
                deliveryRecord.Outcome = "ping";
                deliveryRecord.Detail = "Webhook endpoint verified.";
                await store.SaveAsync(cancellationToken);
                finalized = true;
                return ToReceiveResponse(deliveryRecord, []);
            }

            if (string.Equals(normalizedEvent, "installation", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalizedEvent, "installation_repositories", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    await gitHubApps.SyncInstallationsAsync(app.Id, cancellationToken);
                    deliveryRecord.Outcome = "synced";
                    deliveryRecord.Detail = "Synchronized GitHub App installations.";
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    logger.LogWarning(error, "Could not sync installations on {Event} webhook for app {AppId}.", normalizedEvent, app.Id);
                    deliveryRecord.Outcome = "ignored";
                    deliveryRecord.Detail = "Installation event received; sync can be retried from the GitHub page.";
                }

                await store.SaveAsync(cancellationToken);
                finalized = true;
                return ToReceiveResponse(deliveryRecord, []);
            }

            if (!string.Equals(normalizedEvent, "push", StringComparison.OrdinalIgnoreCase))
            {
                deliveryRecord.Outcome = "ignored";
                deliveryRecord.Detail = $"Event '{normalizedEvent}' is not configured to trigger deployments.";
                await store.SaveAsync(cancellationToken);
                finalized = true;
                return ToReceiveResponse(deliveryRecord, []);
            }

            ParsedGitHubPushEvent pushEvent;
            try
            {
                pushEvent = GitHubWebhookVerifier.ParsePushPayload(normalizedDelivery, rawBody.Span);
            }
            catch (GitHubOperationException error)
            {
                deliveryRecord.Outcome = "failed";
                deliveryRecord.Detail = error.Message;
                await store.SaveAsync(cancellationToken);
                finalized = true;
                throw;
            }

            deliveryRecord.RepositoryId = pushEvent.RepositoryId;
            deliveryRecord.RepositoryFullName = pushEvent.RepositoryFullName;
            deliveryRecord.Ref = pushEvent.Ref;
            deliveryRecord.BranchName = pushEvent.BranchName;
            deliveryRecord.CommitSha = pushEvent.CommitSha;
            deliveryRecord.Pusher = pushEvent.PusherName;

            if (pushEvent.IsDeleted)
            {
                deliveryRecord.Outcome = "ignored";
                deliveryRecord.Detail = "Branch deletion push ignored.";
                await store.SaveAsync(cancellationToken);
                finalized = true;
                return ToReceiveResponse(deliveryRecord, []);
            }

            if (string.IsNullOrEmpty(pushEvent.BranchName))
            {
                deliveryRecord.Outcome = "ignored";
                deliveryRecord.Detail = $"Non-branch ref '{pushEvent.Ref}' ignored.";
                await store.SaveAsync(cancellationToken);
                finalized = true;
                return ToReceiveResponse(deliveryRecord, []);
            }

            if (!GitBuildValidation.IsFullCommitSha(pushEvent.CommitSha))
            {
                deliveryRecord.Outcome = "ignored";
                deliveryRecord.Detail = "Push payload did not contain a valid 40-character commit SHA.";
                await store.SaveAsync(cancellationToken);
                finalized = true;
                return ToReceiveResponse(deliveryRecord, []);
            }

            var matchedSources = await store.FindAutoDeploySourcesAsync(
                app.Id,
                pushEvent.RepositoryId,
                pushEvent.RepositoryFullName,
                pushEvent.BranchName,
                cancellationToken);

            if (matchedSources.Length == 0)
            {
                deliveryRecord.Outcome = "ignored";
                deliveryRecord.Detail = $"No auto-deploy applications matched {pushEvent.RepositoryFullName} ({pushEvent.BranchName}).";
                await store.SaveAsync(cancellationToken);
                finalized = true;
                return ToReceiveResponse(deliveryRecord, []);
            }

            var triggeredBuildIds = new List<string>();
            var queuedApps = new List<string>();
            var skippedApps = new List<string>();
            var failedApps = new List<string>();

            foreach (var source in matchedSources)
            {
                try
                {
                    var clusterId = await store.FindActiveClusterIdForSwarmAsync(source.SwarmId, cancellationToken);
                    var result = await gitBuilds.HandleWebhookPushAsync(
                        source,
                        clusterId,
                        pushEvent,
                        effectiveSequence,
                        cancellationToken);

                    if (result.BuildId is not null)
                    {
                        triggeredBuildIds.Add(result.BuildId);
                    }
                    else if (result.Queued)
                    {
                        queuedApps.Add(source.ApplicationName);
                    }
                    else if (result.AlreadyDispatched || result.Superseded)
                    {
                        skippedApps.Add(source.ApplicationName);
                    }
                    else if (result.FailureReason is not null)
                    {
                        failedApps.Add($"{source.ApplicationName}: {result.FailureReason}");
                    }
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    logger.LogWarning(error, "Failed to dispatch GitHub push build for {SwarmId}/{App}.",
                        source.SwarmId, source.ApplicationName);
                    failedApps.Add($"{source.ApplicationName}: {error.Message}");
                }
            }

            var previousBuildIds = GitHubApps.DeserializeBuildIds(deliveryRecord.TriggeredBuildIdsJson);
            var allBuildIds = previousBuildIds
                .Concat(triggeredBuildIds)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            var summaryParts = new List<string>();
            if (triggeredBuildIds.Count > 0)
                summaryParts.Add($"Started {triggeredBuildIds.Count} build{(triggeredBuildIds.Count == 1 ? string.Empty : "s")}");
            if (queuedApps.Count > 0)
                summaryParts.Add($"Queued latest push for {string.Join(", ", queuedApps)}");
            if (skippedApps.Count > 0)
                summaryParts.Add($"Skipped already-dispatched or superseded push for {string.Join(", ", skippedApps)}");
            if (failedApps.Count > 0)
                summaryParts.Add($"Failed: {string.Join("; ", failedApps)}");

            var hasSucceededOrPriorWork = triggeredBuildIds.Count > 0 || queuedApps.Count > 0 ||
                previousBuildIds.Length > 0 || skippedApps.Count > 0;
            if (failedApps.Count > 0)
            {
                deliveryRecord.Outcome = hasSucceededOrPriorWork ? "partial_failure" : "failed";
            }
            else if (triggeredBuildIds.Count > 0)
            {
                deliveryRecord.Outcome = "triggered";
            }
            else if (queuedApps.Count > 0)
            {
                deliveryRecord.Outcome = "queued";
            }
            else if (previousBuildIds.Length > 0)
            {
                deliveryRecord.Outcome = "triggered";
            }
            else
            {
                deliveryRecord.Outcome = "ignored";
            }

            deliveryRecord.Detail = summaryParts.Count > 0
                ? string.Join(". ", summaryParts) + "."
                : "No builds were started.";
            deliveryRecord.TriggeredBuildIdsJson = allBuildIds.Length > 0
                ? GitHubApps.SerializeBuildIds(allBuildIds)
                : null;
            await store.SaveAsync(CancellationToken.None);
            finalized = true;

            return ToReceiveResponse(deliveryRecord, triggeredBuildIds.ToArray());
        }
        finally
        {
            if (!finalized)
            {
                try
                {
                    // Use an isolated scope/DbContext so any uncommitted tracked entities from a canceled
                    // dispatch attempt (e.g. an unstarted GitBuild or delivery claim) are never flushed here.
                    using var interruptScope = scopeFactory.CreateScope();
                    var isolatedStore = interruptScope.ServiceProvider.GetRequiredService<IGitHubStore>();
                    await isolatedStore.MarkDeliveryInterruptedAsync(
                        deliveryRecord.Id,
                        "Webhook processing was interrupted before completion; GitHub redelivery will be accepted.",
                        CancellationToken.None);
                }
                catch
                {
                    // Best-effort transition; stale processing records are also reclaimable after the window.
                }
            }
        }
    }

    private static GitHubWebhookReceiveResponse ToReceiveResponse(
        GitHubWebhookDelivery record,
        string[] triggeredBuildIds) =>
        new(
            DeliveryId: record.DeliveryId,
            EventName: record.EventName,
            Outcome: record.Outcome,
            Detail: record.Detail,
            TriggeredBuildIds: triggeredBuildIds);
}
