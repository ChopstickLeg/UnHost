using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Unhost.Application.Models.Database;
using Unhost.Application.Models.DTO.Request;
using Unhost.Application.Models.DTO.Response;
using Unhost.Git;
using Unhost.GitHub;
using Unhost.GitHub.Models;
using Unhost.Registry;

namespace Unhost.Application;

public readonly record struct WebhookBuildDispatchResult(
    string? BuildId,
    bool Queued,
    string? FailureReason,
    bool AlreadyDispatched = false,
    bool Superseded = false);

public sealed partial class GitBuilds(
    IGitBuildStore store,
    IGitSecretProtector gitSecretProtector,
    RegistryCredentials registries,
    IImageBuilder builder,
    GitBuildCoordinator coordinator,
    ISwarmApplicationStore applicationStore,
    ApplicationMutationGate gate,
    GitHubApps? gitHubApps = null,
    IGitHubStore? gitHubStore = null,
    InternalRegistryService? internalRegistry = null)
{
    private const int DefaultHistoryLimit = 20;

    public Task<BuilderStatusResponse> GetBuilderStatusAsync(CancellationToken cancellationToken) =>
        builder.GetStatusAsync(cancellationToken);

    public async Task<ApplicationGitSourceResponse?> GetGitSourceAsync(
        SwarmApplications apps,
        string swarmId,
        string serviceIdOrName,
        CancellationToken cancellationToken)
    {
        var inspected = await apps.InspectAsync(swarmId, serviceIdOrName, cancellationToken);
        if (!inspected.Managed)
            throw new ApplicationProblem(403, "Git sources can only be configured for UnHost-managed applications.");

        var source = await store.FindSourceAsync(swarmId, inspected.Name, cancellationToken);
        if (source is null)
            return null;

        var effectiveRepo = source.UseInternalRegistry && internalRegistry is not null
            ? await internalRegistry.TryGetEffectiveTargetRepositoryAsync(swarmId, inspected.Name, cancellationToken)
            : source.TargetRepository;
        return ToSourceResponse(source, effectiveRepo);
    }

    public async Task<ApplicationGitSourceResponse> UpsertGitSourceAsync(
        SwarmApplications apps,
        string swarmId,
        string serviceIdOrName,
        UpsertApplicationGitSourceRequest request,
        CancellationToken cancellationToken)
    {
        var inspected = await apps.InspectAsync(swarmId, serviceIdOrName, cancellationToken);
        if (!inspected.Managed)
            throw new ApplicationProblem(403, "Git sources can only be configured for UnHost-managed applications.");

        if (inspected.RolloutStatus is "pending" or "missing" or "removing")
            throw new ApplicationProblem(409, "Wait for the application to finish deploying before configuring its Git source.");

        var defaultRef = GitBuildValidation.ValidateGitRef(request.DefaultRef, allowDefault: true);
        var dockerfilePath = GitBuildValidation.ValidateDockerfilePath(request.DockerfilePath);
        var buildContext = GitBuildValidation.ValidateBuildContext(request.BuildContext);
        var registryCredentialId = string.IsNullOrWhiteSpace(request.RegistryCredentialId)
            ? null
            : request.RegistryCredentialId.Trim();
        var (useInternalRegistry, storedTargetRepository, effectiveTargetRepository) = await ResolveTargetRepositoryConfigAsync(
            swarmId,
            inspected.Name,
            request.TargetRepository,
            registryCredentialId,
            cancellationToken);
        var gitHubAppId = string.IsNullOrWhiteSpace(request.GitHubAppId)
            ? null
            : request.GitHubAppId.Trim();

        if (request.ClearGitCredentials && (!string.IsNullOrEmpty(request.GitToken) || !string.IsNullOrWhiteSpace(request.GitUsername)))
            throw new ApplicationProblem(400, "Do not supply Git credentials when clearing stored Git credentials.");

        if (gitHubAppId is not null && (!string.IsNullOrEmpty(request.GitToken) || !string.IsNullOrWhiteSpace(request.GitUsername)))
            throw new ApplicationProblem(400, "Do not supply manual Git credentials when linking a GitHub App repository.");

        var (autoDeployEnabled, autoDeployBranch) = ValidateAutoDeployConfig(
            gitHubAppId is not null, request.AutoDeployEnabled, request.AutoDeployBranch, defaultRef);

        NormalizedGitRepository repo;
        long? gitHubInstallationId = null;
        long? gitHubRepositoryId = null;
        string? gitHubRepositoryFullName = null;

        var swarmGate = gate.ForSwarm(swarmId);
        await swarmGate.WaitAsync(cancellationToken);
        var credentialGateHeld = false;
        try
        {
            // Revalidate under the Swarm gate via ReloadAsync (bypassing EF's tracked cache from pre-gate inspect)
            // so concurrent removal or replacement cannot attach credentials to a removing/different application.
            var trackedApp = await applicationStore.FindAsync(swarmId, inspected.Name, cancellationToken);
            if (trackedApp is not null)
                trackedApp = await applicationStore.ReloadAsync(trackedApp, cancellationToken);
            if (trackedApp is null || trackedApp.Removing ||
                !string.Equals(trackedApp.ServiceId, inspected.Id, StringComparison.Ordinal))
                throw new ApplicationProblem(409, "The application is being removed or is no longer managed in this Swarm cluster.");

            if (registryCredentialId is not null || gitHubAppId is not null)
            {
                await gate.CredentialGate.WaitAsync(cancellationToken);
                credentialGateHeld = true;
            }

            if (registryCredentialId is not null)
            {
                _ = await registries.ResolveBuildAuthAsync(registryCredentialId, effectiveTargetRepository, cancellationToken);
            }

            if (gitHubAppId is not null)
            {
                if (gitHubApps is null)
                    throw new ApplicationProblem(503, "GitHub App integration is not enabled.");

                var linked = await gitHubApps.ValidateRepositoryLinkAsync(
                    gitHubAppId,
                    request.GitHubInstallationId,
                    request.GitHubRepositoryId,
                    request.GitHubRepositoryFullName,
                    cancellationToken);
                repo = GitBuildValidation.ValidateRepositoryUrl(linked.CloneUrl);
                gitHubInstallationId = linked.InstallationId;
                gitHubRepositoryId = linked.RepositoryId;
                gitHubRepositoryFullName = linked.RepositoryFullName;
            }
            else
            {
                repo = GitBuildValidation.ValidateRepositoryUrl(request.RepositoryUrl);
            }

            var existing = await store.FindSourceAsync(swarmId, inspected.Name, cancellationToken);
            if (existing is not null)
                existing = await store.ReloadSourceAsync(existing, cancellationToken);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            string? finalUsername;
            string? finalEncryptedSecret;

            if (gitHubAppId is not null || request.ClearGitCredentials)
            {
                finalUsername = null;
                finalEncryptedSecret = null;
            }
            else if (!string.IsNullOrEmpty(request.GitToken))
            {
                var (validatedUser, validatedToken) = GitBuildValidation.ValidateGitCredentials(request.GitUsername, request.GitToken);
                finalUsername = validatedUser;
                finalEncryptedSecret = gitSecretProtector.Protect(validatedToken!, swarmId, inspected.Name, repo.Origin);
            }
            else if (existing is not null && !string.IsNullOrEmpty(existing.EncryptedGitSecret))
            {
                var existingOrigin = GitBuildValidation.ExtractOriginOrFallback(existing.RepositoryUrl);
                var originChanged = !string.Equals(existingOrigin, repo.Origin, StringComparison.OrdinalIgnoreCase);
                var requestedUser = string.IsNullOrWhiteSpace(request.GitUsername) ? existing.GitUsername : request.GitUsername.Trim();
                var userChanged = !string.Equals(existing.GitUsername, requestedUser, StringComparison.Ordinal);

                if (originChanged || userChanged)
                {
                    throw new ApplicationProblem(400,
                        "Re-enter the Git access token when changing the repository host or Git username, or choose to clear Git credentials.");
                }

                finalUsername = existing.GitUsername;
                finalEncryptedSecret = existing.EncryptedGitSecret;
            }
            else if (!string.IsNullOrWhiteSpace(request.GitUsername))
            {
                throw new ApplicationProblem(400, "Enter a Git access token alongside the Git username.");
            }
            else
            {
                finalUsername = null;
                finalEncryptedSecret = null;
            }

            if (existing is null)
            {
                existing = new ApplicationGitSource
                {
                    SwarmId = swarmId,
                    ApplicationName = inspected.Name,
                    RepositoryUrl = repo.Url,
                    DefaultRef = defaultRef,
                    DockerfilePath = dockerfilePath,
                    BuildContext = buildContext,
                    TargetRepository = storedTargetRepository,
                    UseInternalRegistry = useInternalRegistry,
                    RegistryCredentialId = registryCredentialId,
                    GitUsername = finalUsername,
                    EncryptedGitSecret = finalEncryptedSecret,
                    GitHubAppId = gitHubAppId,
                    GitHubInstallationId = gitHubInstallationId,
                    GitHubRepositoryId = gitHubRepositoryId,
                    GitHubRepositoryFullName = gitHubRepositoryFullName,
                    AutoDeployEnabled = autoDeployEnabled,
                    AutoDeployBranch = autoDeployBranch,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                store.AddSource(existing);
            }
            else
            {
                var webhookTargetChanged =
                    !string.Equals(existing.GitHubAppId, gitHubAppId, StringComparison.Ordinal) ||
                    existing.GitHubInstallationId != gitHubInstallationId ||
                    existing.GitHubRepositoryId != gitHubRepositoryId ||
                    existing.AutoDeployEnabled != autoDeployEnabled ||
                    !string.Equals(existing.AutoDeployBranch, autoDeployBranch, StringComparison.Ordinal);

                existing.RepositoryUrl = repo.Url;
                existing.DefaultRef = defaultRef;
                existing.DockerfilePath = dockerfilePath;
                existing.BuildContext = buildContext;
                existing.TargetRepository = storedTargetRepository;
                existing.UseInternalRegistry = useInternalRegistry;
                existing.RegistryCredentialId = registryCredentialId;
                existing.GitUsername = finalUsername;
                existing.EncryptedGitSecret = finalEncryptedSecret;
                existing.GitHubAppId = gitHubAppId;
                existing.GitHubInstallationId = gitHubInstallationId;
                existing.GitHubRepositoryId = gitHubRepositoryId;
                existing.GitHubRepositoryFullName = gitHubRepositoryFullName;
                existing.AutoDeployEnabled = autoDeployEnabled;
                existing.AutoDeployBranch = autoDeployBranch;
                if (webhookTargetChanged)
                {
                    existing.PendingWebhookPushJson = null;
                    coordinator.ClearPendingWebhookPush(swarmId, inspected.Name);
                }
                existing.UpdatedAt = now;
            }

            await store.SaveAsync(cancellationToken);
            return ToSourceResponse(existing, effectiveTargetRepository);
        }
        finally
        {
            if (credentialGateHeld)
                gate.CredentialGate.Release();
            swarmGate.Release();
        }
    }

    public async Task RemoveGitSourceAsync(
        SwarmApplications apps,
        string swarmId,
        string serviceIdOrName,
        CancellationToken cancellationToken)
    {
        var inspected = await apps.InspectAsync(swarmId, serviceIdOrName, cancellationToken);
        if (!inspected.Managed)
            throw new ApplicationProblem(403, "Git sources can only be modified for UnHost-managed applications.");

        if (coordinator.HasActiveBuild(swarmId, inspected.Name))
            throw new ApplicationProblem(409, "Wait for or cancel the active Git build before removing the Git source.");

        var existing = await store.FindSourceAsync(swarmId, inspected.Name, cancellationToken);
        if (existing is null)
            return;

        coordinator.ClearPendingWebhookPush(swarmId, inspected.Name);
        store.RemoveSource(existing);
        await store.SaveAsync(cancellationToken);
    }

    public async Task<GitBuildResponse> StartNewApplicationBuildAsync(
        SwarmApplications apps,
        string swarmId,
        string? clusterId,
        CreateGitApplicationRequest request,
        CancellationToken cancellationToken)
    {
        if (!builder.IsConfigured)
            throw new ApplicationProblem(503, "No Docker builder is configured for Git builds.");

        if (request.Name is not { } rawName || !ApplicationNamePattern().IsMatch(rawName))
            throw new ApplicationProblem(400, "Enter an application name of up to 63 lowercase letters, digits or hyphens. Start and end with a letter or digit.");

        var kind = request.Kind ?? "web";
        if (kind is not ("web" or "worker"))
            throw new ApplicationProblem(400, "Choose application kind 'web' or 'worker'.");

        var replicas = request.Replicas ?? 1;
        var gitRef = GitBuildValidation.ValidateGitRef(request.GitRef, allowDefault: true);
        var dockerfilePath = GitBuildValidation.ValidateDockerfilePath(request.DockerfilePath);
        var buildContext = GitBuildValidation.ValidateBuildContext(request.BuildContext);
        var registryCredentialId = string.IsNullOrWhiteSpace(request.RegistryCredentialId)
            ? null
            : request.RegistryCredentialId.Trim();
        var (useInternalRegistry, _, targetRepository) = await ResolveTargetRepositoryConfigAsync(
            swarmId,
            rawName,
            request.TargetRepository,
            registryCredentialId,
            cancellationToken);
        var gitHubAppId = string.IsNullOrWhiteSpace(request.GitHubAppId)
            ? null
            : request.GitHubAppId.Trim();

        string? gitUsername = null;
        string? gitToken = null;
        if (gitHubAppId is not null)
        {
            if (!string.IsNullOrEmpty(request.GitToken) || !string.IsNullOrWhiteSpace(request.GitUsername))
                throw new ApplicationProblem(400, "Do not supply manual Git credentials when linking a GitHub App repository.");
        }
        else
        {
            (gitUsername, gitToken) = GitBuildValidation.ValidateGitCredentials(request.GitUsername, request.GitToken);
            if (gitUsername is not null && string.IsNullOrEmpty(gitToken))
                throw new ApplicationProblem(400, "Enter a Git access token alongside the Git username.");
        }

        var (autoDeployEnabled, autoDeployBranch) = ValidateAutoDeployConfig(
            gitHubAppId is not null, request.AutoDeployEnabled, request.AutoDeployBranch, gitRef);

        // Validate initial env vars, secrets, and storage volumes upfront so invalid inputs fail synchronously.
        if (request.EnvironmentVariables is not null)
            _ = ApplicationSettings.NormalizeAndValidateEnv(request.EnvironmentVariables);
        if (request.Secrets is not null)
            _ = ApplicationSettings.ValidateInitialSecrets(request.Secrets);
        var initialVolumes = ApplicationVolumes.ValidateVolumeInputs(request.Volumes);
        if (initialVolumes.Length > 0)
        {
            if (string.IsNullOrWhiteSpace(request.StorageNodeId))
                throw new ApplicationProblem(400, "Select the Swarm storage node that holds the named volume data.");
            if (initialVolumes.Any(v => !v.ReadOnly) && replicas > 1)
                throw new ApplicationProblem(400, ApplicationVolumes.SingleWriterReplicaMessage);
        }
        else if (!string.IsNullOrWhiteSpace(request.StorageNodeId))
        {
            throw new ApplicationProblem(400, "Attach at least one named volume when specifying a storage node.");
        }

        await apps.CheckClusterAsync(swarmId, cancellationToken);
        if (await applicationStore.FindAsync(swarmId, rawName, cancellationToken) is not null)
            throw new ApplicationProblem(409, "An application with this name already exists. Open the application to trigger a Git build.");

        var liveServices = await apps.ListAsync(swarmId, cancellationToken);
        if (liveServices.Any(s => string.Equals(s.Name, rawName, StringComparison.Ordinal)))
            throw new ApplicationProblem(409, "A Docker service already uses this application name. Choose another name.");

        var buildId = Guid.NewGuid().ToString("N");
        var started = false;
        var slotReserved = false;
        var credentialGateHeld = false;
        try
        {
            // Serialize credential/GitHub App validation + slot reservation with RegistryCredentials / GitHubApps removal
            // so a referenced credential or GitHub App cannot be deleted before the active build reference is registered.
            if (registryCredentialId is not null || gitHubAppId is not null)
            {
                await gate.CredentialGate.WaitAsync(cancellationToken);
                credentialGateHeld = true;
            }

            if (!coordinator.TryReserveApplicationSlot(swarmId, rawName, buildId, gitHubAppId))
                throw new ApplicationProblem(409, $"A Git build is already in progress for '{rawName}'.");
            slotReserved = true;

            NormalizedGitRepository repo;
            long? gitHubInstallationId = null;
            long? gitHubRepositoryId = null;
            string? gitHubRepositoryFullName = null;
            if (gitHubAppId is not null)
            {
                if (gitHubApps is null)
                    throw new ApplicationProblem(503, "GitHub App integration is not enabled.");

                var linked = await gitHubApps.ValidateRepositoryLinkAsync(
                    gitHubAppId,
                    request.GitHubInstallationId,
                    request.GitHubRepositoryId,
                    request.GitHubRepositoryFullName,
                    cancellationToken);
                repo = GitBuildValidation.ValidateRepositoryUrl(linked.CloneUrl);
                gitHubInstallationId = linked.InstallationId;
                gitHubRepositoryId = linked.RepositoryId;
                gitHubRepositoryFullName = linked.RepositoryFullName;
            }
            else
            {
                repo = GitBuildValidation.ValidateRepositoryUrl(request.RepositoryUrl);
            }

            var resolvedRegistry = await registries.ResolveBuildAuthAsync(registryCredentialId, targetRepository, cancellationToken);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var buildRecord = new GitBuild
            {
                Id = buildId,
                SwarmId = swarmId,
                ApplicationName = rawName,
                ClusterId = clusterId,
                RepositoryUrl = repo.Url,
                RequestedRef = gitRef,
                DisplayGitRef = gitRef,
                DockerfilePath = dockerfilePath,
                BuildContext = buildContext,
                TargetRepository = targetRepository,
                RegistryCredentialId = resolvedRegistry.CredentialId,
                RegistryCredentialName = resolvedRegistry.CredentialName,
                Trigger = "git_deploy",
                Status = "queued",
                CurrentStage = "queued",
                LogText = string.Empty,
                CreatedAt = now
            };

            store.AddBuild(buildRecord);
            await store.SaveAsync(cancellationToken);

            var plan = new GitBuildExecutionPlan
            {
                BuildId = buildId,
                SwarmId = swarmId,
                ApplicationName = rawName,
                ClusterId = clusterId,
                IsNewApplication = true,
                NewApplicationKind = kind,
                NewApplicationReplicas = replicas,
                InitialEnvironmentVariables = request.EnvironmentVariables,
                InitialSecrets = request.Secrets,
                InitialStorageNodeId = string.IsNullOrWhiteSpace(request.StorageNodeId) ? null : request.StorageNodeId.Trim(),
                InitialVolumes = request.Volumes,
                Repository = repo,
                GitRef = gitRef,
                DisplayGitRef = gitRef,
                DockerfilePath = dockerfilePath,
                BuildContext = buildContext,
                TargetRepository = targetRepository,
                UseInternalRegistry = useInternalRegistry,
                GitUsername = gitUsername,
                GitToken = gitToken,
                GitHubAppId = gitHubAppId,
                GitHubInstallationId = gitHubInstallationId,
                GitHubRepositoryId = gitHubRepositoryId,
                GitHubRepositoryFullName = gitHubRepositoryFullName,
                AutoDeployEnabled = autoDeployEnabled,
                AutoDeployBranch = autoDeployBranch,
                Trigger = "git_deploy",
                RegistryAuth = resolvedRegistry
            };

            coordinator.StartBuild(buildRecord, plan);
            started = true;
            return ToBuildResponse(buildRecord);
        }
        finally
        {
            if (credentialGateHeld)
                gate.CredentialGate.Release();
            if (slotReserved && !started)
                coordinator.ReleaseApplicationSlot(swarmId, rawName, buildId);
        }
    }

    public async Task<GitBuildResponse> StartExistingApplicationBuildAsync(
        SwarmApplications apps,
        string swarmId,
        string? clusterId,
        string serviceIdOrName,
        TriggerGitBuildRequest? request,
        CancellationToken cancellationToken)
    {
        if (!builder.IsConfigured)
            throw new ApplicationProblem(503, "No Docker builder is configured for Git builds.");

        var inspected = await apps.InspectAsync(swarmId, serviceIdOrName, cancellationToken);
        if (!inspected.Managed)
            throw new ApplicationProblem(403, "Git builds can only be started for UnHost-managed applications.");

        if (inspected.RolloutStatus is "pending" or "missing" or "removing" || inspected.Version is null)
            throw new ApplicationProblem(409, "Wait for the application to become live before triggering a Git build.");

        var source = await store.FindSourceAsync(swarmId, inspected.Name, cancellationToken)
            ?? throw new ApplicationProblem(400, "Configure a Git source for this application before starting a build.");

        var repo = GitBuildValidation.ValidateRepositoryUrl(source.RepositoryUrl);
        var gitRef = string.IsNullOrWhiteSpace(request?.GitRef)
            ? GitBuildValidation.ValidateGitRef(source.DefaultRef)
            : GitBuildValidation.ValidateGitRef(request.GitRef);

        string? gitToken = null;
        if (source.GitHubAppId is null && !string.IsNullOrEmpty(source.EncryptedGitSecret))
        {
            try
            {
                gitToken = gitSecretProtector.Unprotect(source.EncryptedGitSecret, swarmId, inspected.Name, repo.Origin);
            }
            catch (CryptographicException)
            {
                throw new ApplicationProblem(422,
                    "The stored Git access token for this application could not be decrypted. Update the Git source with a new access token.");
            }
        }

        var (effectiveTargetRepository, useInternalRegistry) = await ResolveSourceTargetRepositoryForBuildAsync(
            source, cancellationToken);
        var resolvedRegistry = await registries.ResolveBuildAuthAsync(
            source.RegistryCredentialId, effectiveTargetRepository, cancellationToken);

        var buildId = Guid.NewGuid().ToString("N");
        if (!coordinator.TryReserveApplicationSlot(swarmId, inspected.Name, buildId, source.GitHubAppId))
            throw new ApplicationProblem(409, $"A Git build is already in progress for '{inspected.Name}'.");

        var started = false;
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var buildRecord = new GitBuild
            {
                Id = buildId,
                SwarmId = swarmId,
                ApplicationName = inspected.Name,
                ClusterId = clusterId,
                RepositoryUrl = source.RepositoryUrl,
                RequestedRef = gitRef,
                DisplayGitRef = gitRef,
                DockerfilePath = source.DockerfilePath,
                BuildContext = source.BuildContext,
                TargetRepository = effectiveTargetRepository,
                RegistryCredentialId = resolvedRegistry.CredentialId,
                RegistryCredentialName = resolvedRegistry.CredentialName,
                Trigger = "git_deploy",
                Status = "queued",
                CurrentStage = "queued",
                LogText = string.Empty,
                CreatedAt = now
            };

            store.AddBuild(buildRecord);
            await store.SaveAsync(cancellationToken);

            var plan = new GitBuildExecutionPlan
            {
                BuildId = buildId,
                SwarmId = swarmId,
                ApplicationName = inspected.Name,
                ClusterId = clusterId,
                IsNewApplication = false,
                ExistingServiceId = inspected.Id,
                Repository = repo,
                GitRef = gitRef,
                DisplayGitRef = gitRef,
                DockerfilePath = source.DockerfilePath,
                BuildContext = source.BuildContext,
                TargetRepository = effectiveTargetRepository,
                UseInternalRegistry = useInternalRegistry,
                GitUsername = source.GitHubAppId is null ? source.GitUsername : null,
                GitToken = gitToken,
                GitHubAppId = source.GitHubAppId,
                GitHubInstallationId = source.GitHubInstallationId,
                GitHubRepositoryId = source.GitHubRepositoryId,
                GitHubRepositoryFullName = source.GitHubRepositoryFullName,
                AutoDeployEnabled = source.AutoDeployEnabled,
                AutoDeployBranch = source.AutoDeployBranch,
                Trigger = "git_deploy",
                RegistryAuth = resolvedRegistry
            };

            coordinator.StartBuild(buildRecord, plan);
            started = true;
            return ToBuildResponse(buildRecord);
        }
        finally
        {
            if (!started)
                coordinator.ReleaseApplicationSlot(swarmId, inspected.Name, buildId);
        }
    }

    public async Task<WebhookBuildDispatchResult> HandleWebhookPushAsync(
        ApplicationGitSource matchedSource,
        string? clusterId,
        ParsedGitHubPushEvent pushEvent,
        long receiptSequence,
        CancellationToken cancellationToken)
    {
        var swarmGate = gate.ForSwarm(matchedSource.SwarmId);
        await swarmGate.WaitAsync(cancellationToken);
        try
        {
            // Reload source & application under the same Swarm gate used by UpsertGitSourceAsync so
            // a concurrent repository relink or auto-deploy toggle cannot race with webhook dispatch.
            var source = await store.FindSourceAsync(matchedSource.SwarmId, matchedSource.ApplicationName, cancellationToken);
            if (source is not null)
                source = await store.ReloadSourceAsync(source, cancellationToken);

            if (source is null ||
                !source.AutoDeployEnabled ||
                string.IsNullOrWhiteSpace(source.GitHubAppId) ||
                !string.Equals(source.GitHubAppId, matchedSource.GitHubAppId, StringComparison.Ordinal) ||
                source.GitHubInstallationId is not { } installationId ||
                installationId != matchedSource.GitHubInstallationId ||
                (pushEvent.InstallationId is { } payloadInstallationId && installationId != payloadInstallationId) ||
                source.GitHubRepositoryId is not { } repositoryId ||
                repositoryId != pushEvent.RepositoryId)
            {
                return new WebhookBuildDispatchResult(null, false, null, Superseded: true);
            }

            var watchedBranch = string.IsNullOrWhiteSpace(source.AutoDeployBranch)
                ? source.DefaultRef
                : source.AutoDeployBranch;
            var branch = pushEvent.BranchName ?? watchedBranch;
            if (!string.Equals(watchedBranch, branch, StringComparison.Ordinal))
                return new WebhookBuildDispatchResult(null, false, null, Superseded: true);

            if (source.LastAcceptedWebhookSequence is { } persistedHighWater &&
                receiptSequence < persistedHighWater)
            {
                return new WebhookBuildDispatchResult(null, false, null, Superseded: true);
            }

            if (gitHubStore is not null &&
                await gitHubStore.HasDeliveryDispatchAsync(
                    source.GitHubAppId, pushEvent.DeliveryId, source.SwarmId, source.ApplicationName, cancellationToken))
            {
                return new WebhookBuildDispatchResult(null, false, null, AlreadyDispatched: true);
            }

            var trackedApp = await applicationStore.FindReadOnlyAsync(source.SwarmId, source.ApplicationName, cancellationToken);
            if (trackedApp is null || trackedApp.Removing || string.IsNullOrWhiteSpace(trackedApp.ServiceId))
            {
                return new WebhookBuildDispatchResult(null, false, "Application is not currently deployed in this Swarm cluster.");
            }

            // If the linked repository was renamed on GitHub, refresh its stored full name and canonical
            // clone URL before building or queueing so git clone (which disables HTTP redirects when
            // credentials are supplied) uses the current URL.
            var (refreshedCloneUrl, normalizedFullName) = ResolveWebhookCloneUrl(source.RepositoryUrl, pushEvent.RepositoryFullName);
            if (!string.Equals(source.GitHubRepositoryFullName, normalizedFullName, StringComparison.Ordinal) ||
                !string.Equals(source.RepositoryUrl, refreshedCloneUrl, StringComparison.Ordinal))
            {
                GitBuildValidation.ValidateRepositoryUrl(refreshedCloneUrl);
                source.GitHubRepositoryFullName = normalizedFullName;
                source.RepositoryUrl = refreshedCloneUrl;
                source.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }

            var triggerSummary = FormatWebhookTriggerSummary(branch, pushEvent.CommitSha, pushEvent.PusherName, pushEvent.CommitMessage, pushEvent.DeliveryId);
            var queuedRequest = new QueuedWebhookPush(
                SwarmId: source.SwarmId,
                ApplicationName: source.ApplicationName,
                ClusterId: clusterId,
                CommitSha: pushEvent.CommitSha,
                BranchName: branch,
                DeliveryId: pushEvent.DeliveryId,
                TriggerSummary: triggerSummary,
                GitHubAppId: source.GitHubAppId,
                GitHubInstallationId: installationId,
                GitHubRepositoryId: repositoryId,
                ServiceId: trackedApp.ServiceId,
                Sequence: receiptSequence);

            return await StartOrQueueWebhookPushLockedAsync(
                source, trackedApp, queuedRequest, preReservedBuildId: null, recordDeliveryClaim: true, cancellationToken);
        }
        finally
        {
            swarmGate.Release();
        }
    }

    internal async Task StartQueuedWebhookPushAsync(
        QueuedWebhookPush queued,
        string preReservedBuildId,
        CancellationToken cancellationToken)
    {
        var handedOffToRunner = false;
        try
        {
            var swarmGate = gate.ForSwarm(queued.SwarmId);
            await swarmGate.WaitAsync(cancellationToken);
            try
            {
                var source = await store.FindSourceAsync(queued.SwarmId, queued.ApplicationName, cancellationToken);
                if (source is not null)
                    source = await store.ReloadSourceAsync(source, cancellationToken);

                var sourceStillMatches = source is not null &&
                    source.AutoDeployEnabled &&
                    string.Equals(source.GitHubAppId, queued.GitHubAppId, StringComparison.Ordinal) &&
                    source.GitHubInstallationId == queued.GitHubInstallationId &&
                    source.GitHubRepositoryId == queued.GitHubRepositoryId &&
                    string.Equals(
                        string.IsNullOrWhiteSpace(source.AutoDeployBranch) ? source.DefaultRef : source.AutoDeployBranch,
                        queued.BranchName,
                        StringComparison.Ordinal);

                var trackedApp = sourceStillMatches
                    ? await applicationStore.FindReadOnlyAsync(queued.SwarmId, queued.ApplicationName, cancellationToken)
                    : null;

                var appStillMatches = trackedApp is not null &&
                    !trackedApp.Removing &&
                    string.Equals(trackedApp.ServiceId, queued.ServiceId, StringComparison.Ordinal);

                if (!sourceStillMatches || !appStillMatches)
                {
                    if (source is not null && !string.IsNullOrEmpty(source.PendingWebhookPushJson))
                    {
                        var persisted = GitBuildCoordinator.DeserializeQueuedPush(source.PendingWebhookPushJson);
                        if (persisted is null || persisted.Sequence <= queued.Sequence)
                        {
                            source.PendingWebhookPushJson = null;
                            await store.SaveAsync(cancellationToken);
                        }
                    }
                    return;
                }

                // Clear PendingWebhookPushJson on the tracked source entity WITHOUT saving separately so the
                // pending marker clear and the new GitBuild insert commit atomically in a single SQLite transaction.
                if (!string.IsNullOrEmpty(source!.PendingWebhookPushJson))
                {
                    var persisted = GitBuildCoordinator.DeserializeQueuedPush(source.PendingWebhookPushJson);
                    if (persisted is null || persisted.Sequence <= queued.Sequence)
                    {
                        source.PendingWebhookPushJson = null;
                    }
                }

                var result = await StartOrQueueWebhookPushLockedAsync(
                    source, trackedApp!, queued, preReservedBuildId, recordDeliveryClaim: false, cancellationToken);
                handedOffToRunner = result.BuildId is not null;
                if (!handedOffToRunner && source.PendingWebhookPushJson is null)
                {
                    await store.SaveAsync(cancellationToken);
                }
            }
            finally
            {
                swarmGate.Release();
            }
        }
        finally
        {
            if (!handedOffToRunner)
            {
                coordinator.ReleaseApplicationSlotOrTransferNext(queued.SwarmId, queued.ApplicationName, preReservedBuildId);
            }
        }
    }

    private async Task<WebhookBuildDispatchResult> StartOrQueueWebhookPushLockedAsync(
        ApplicationGitSource source,
        SwarmApplication trackedApp,
        QueuedWebhookPush push,
        string? preReservedBuildId,
        bool recordDeliveryClaim,
        CancellationToken cancellationToken)
    {
        if (!builder.IsConfigured)
        {
            const string reason = "No Docker builder is configured for Git builds.";
            await coordinator.RecordPreDeployWebhookFailureAsync(
                source.SwarmId,
                source.ApplicationName,
                push.ClusterId,
                buildId: null,
                commitSha: push.CommitSha,
                branchName: push.BranchName,
                triggerSummary: push.TriggerSummary,
                failedStage: "queued",
                errorMessage: reason,
                startedAt: null,
                finishedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                alreadyHoldsSwarmGate: true);
            return new WebhookBuildDispatchResult(null, false, reason);
        }

        var repo = GitBuildValidation.ValidateRepositoryUrl(source.RepositoryUrl);
        string effectiveTargetRepository;
        bool useInternalRegistry;
        RegistryCredentials.ResolvedBuildRegistryAuth resolvedRegistry;
        try
        {
            (effectiveTargetRepository, useInternalRegistry) = await ResolveSourceTargetRepositoryForBuildAsync(
                source, cancellationToken);
            resolvedRegistry = await registries.ResolveBuildAuthAsync(
                source.RegistryCredentialId, effectiveTargetRepository, cancellationToken);
        }
        catch (ApplicationProblem problem)
        {
            await coordinator.RecordPreDeployWebhookFailureAsync(
                source.SwarmId,
                source.ApplicationName,
                push.ClusterId,
                buildId: null,
                commitSha: push.CommitSha,
                branchName: push.BranchName,
                triggerSummary: push.TriggerSummary,
                failedStage: "queued",
                errorMessage: problem.Message,
                startedAt: null,
                finishedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                alreadyHoldsSwarmGate: true);
            return new WebhookBuildDispatchResult(null, false, problem.Message);
        }

        var buildId = preReservedBuildId ?? Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var claimAlreadyCommitted = false;
        if (preReservedBuildId is null)
        {
            if (!coordinator.TryReserveIfIdle(source.SwarmId, source.ApplicationName, buildId, push.GitHubAppId))
            {
                // Commit durable pending work, delivery claim, and sequence watermark BEFORE publishing
                // into the in-memory pending queue so cancellation can never leave an unclaimed handoff.
                await PersistPendingWebhookPushAndClaimAsync(source, push, recordDeliveryClaim, now, cancellationToken);
                claimAlreadyCommitted = true;

                var published = coordinator.PublishCommittedWebhookPush(source.SwarmId, source.ApplicationName, buildId, push);
                if (published == WebhookSlotResult.QueuedLatest)
                    return new WebhookBuildDispatchResult(null, true, null);
                if (published == WebhookSlotResult.Superseded)
                    return new WebhookBuildDispatchResult(null, false, null, Superseded: true);

                // The active build finished while we were committing to SQLite and we now own the slot:
                // clear PendingWebhookPushJson atomically alongside inserting the new GitBuild below.
                var existingPending = GitBuildCoordinator.DeserializeQueuedPush(source.PendingWebhookPushJson);
                if (existingPending is null || existingPending.Sequence <= push.Sequence)
                    source.PendingWebhookPushJson = null;
            }
        }

        var started = false;
        try
        {
            var buildRecord = new GitBuild
            {
                Id = buildId,
                SwarmId = source.SwarmId,
                ApplicationName = source.ApplicationName,
                ClusterId = push.ClusterId,
                RepositoryUrl = source.RepositoryUrl,
                RequestedRef = push.CommitSha,
                DisplayGitRef = push.BranchName,
                DockerfilePath = source.DockerfilePath,
                BuildContext = source.BuildContext,
                TargetRepository = effectiveTargetRepository,
                RegistryCredentialId = resolvedRegistry.CredentialId,
                RegistryCredentialName = resolvedRegistry.CredentialName,
                Trigger = "github_push",
                WebhookDeliveryId = push.DeliveryId,
                TriggerSummary = push.TriggerSummary,
                Status = "queued",
                CurrentStage = "queued",
                LogText = string.Empty,
                CreatedAt = now
            };

            store.AddBuild(buildRecord);
            if (!source.LastAcceptedWebhookSequence.HasValue || push.Sequence > source.LastAcceptedWebhookSequence.Value)
                source.LastAcceptedWebhookSequence = push.Sequence;

            if (recordDeliveryClaim && !claimAlreadyCommitted && gitHubStore is not null)
            {
                gitHubStore.AddDeliveryDispatch(new GitHubWebhookDeliveryDispatch
                {
                    GitHubAppConnectionId = push.GitHubAppId,
                    DeliveryId = push.DeliveryId,
                    SwarmId = source.SwarmId,
                    ApplicationName = source.ApplicationName,
                    BuildId = buildId,
                    DispatchedAt = now
                });
            }
            await store.SaveAsync(claimAlreadyCommitted ? CancellationToken.None : cancellationToken);
            coordinator.RecordAcceptedWebhookSequence(source.SwarmId, source.ApplicationName, push.Sequence);

            var plan = new GitBuildExecutionPlan
            {
                BuildId = buildId,
                SwarmId = source.SwarmId,
                ApplicationName = source.ApplicationName,
                ClusterId = push.ClusterId,
                IsNewApplication = false,
                ExistingServiceId = trackedApp.ServiceId,
                Repository = repo,
                GitRef = push.CommitSha,
                DisplayGitRef = push.BranchName,
                DockerfilePath = source.DockerfilePath,
                BuildContext = source.BuildContext,
                TargetRepository = effectiveTargetRepository,
                UseInternalRegistry = useInternalRegistry,
                GitUsername = null,
                GitToken = null,
                GitHubAppId = source.GitHubAppId,
                GitHubInstallationId = source.GitHubInstallationId,
                GitHubRepositoryId = source.GitHubRepositoryId,
                GitHubRepositoryFullName = source.GitHubRepositoryFullName,
                AutoDeployEnabled = source.AutoDeployEnabled,
                AutoDeployBranch = source.AutoDeployBranch,
                Trigger = "github_push",
                WebhookDeliveryId = push.DeliveryId,
                TriggerSummary = push.TriggerSummary,
                RegistryAuth = resolvedRegistry
            };

            coordinator.StartBuild(buildRecord, plan);
            started = true;
            return new WebhookBuildDispatchResult(buildId, false, null);
        }
        finally
        {
            if (preReservedBuildId is null && !started)
                coordinator.ReleaseApplicationSlotOrTransferNext(source.SwarmId, source.ApplicationName, buildId);
        }
    }

    private async Task PersistPendingWebhookPushAndClaimAsync(
        ApplicationGitSource trackedSource,
        QueuedWebhookPush push,
        bool recordDeliveryClaim,
        long nowMs,
        CancellationToken cancellationToken)
    {
        await coordinator.PendingWebhookPersistGate.WaitAsync(cancellationToken);
        try
        {
            // Always persist durable pending work when sequence is at least as new as any stored pending push
            // (even if an active build just popped the in-memory slot and is now waiting on swarmGate to start it),
            // so a crash before the handed-off build commits never loses the claimed delivery.
            var existing = GitBuildCoordinator.DeserializeQueuedPush(trackedSource.PendingWebhookPushJson);
            if (existing is null || push.Sequence >= existing.Sequence)
            {
                trackedSource.PendingWebhookPushJson = GitBuildCoordinator.SerializeQueuedPush(push);
            }
            if (!trackedSource.LastAcceptedWebhookSequence.HasValue || push.Sequence > trackedSource.LastAcceptedWebhookSequence.Value)
            {
                trackedSource.LastAcceptedWebhookSequence = push.Sequence;
            }

            if (recordDeliveryClaim && gitHubStore is not null)
            {
                gitHubStore.AddDeliveryDispatch(new GitHubWebhookDeliveryDispatch
                {
                    GitHubAppConnectionId = push.GitHubAppId,
                    DeliveryId = push.DeliveryId,
                    SwarmId = trackedSource.SwarmId,
                    ApplicationName = trackedSource.ApplicationName,
                    BuildId = null,
                    DispatchedAt = nowMs
                });
            }

            await store.SaveAsync(cancellationToken);
        }
        finally
        {
            coordinator.PendingWebhookPersistGate.Release();
        }
    }

    private (string CloneUrl, string RepositoryFullName) ResolveWebhookCloneUrl(
        string existingRepositoryUrl,
        string repositoryFullName)
    {
        if (gitHubApps is not null)
            return gitHubApps.ResolveCanonicalCloneUrl(repositoryFullName);

        var (owner, repo) = GitHubValidation.ParseRepositoryFullName(repositoryFullName);
        var baseUrl = Uri.TryCreate(existingRepositoryUrl, UriKind.Absolute, out var existingUri)
            ? existingUri.GetLeftPart(UriPartial.Authority)
            : "https://github.com";
        return (GitHubValidation.NormalizeCloneUrl(baseUrl, owner, repo), $"{owner}/{repo}");
    }

    public async Task<GitBuildSummaryResponse[]> ListBuildsAsync(
        SwarmApplications apps,
        string swarmId,
        string serviceIdOrName,
        CancellationToken cancellationToken)
    {
        var inspected = await apps.InspectAsync(swarmId, serviceIdOrName, cancellationToken);
        if (!inspected.Managed)
            return [];

        var builds = await store.ListBuildsAsync(swarmId, inspected.Name, DefaultHistoryLimit, cancellationToken);
        return builds.Select(b =>
        {
            if (coordinator.TryGetActiveSnapshot(swarmId, b.Id) is { } live)
                return ToSummaryResponse(live);
            return ToSummaryResponse(b);
        }).ToArray();
    }

    public async Task<GitBuildResponse> GetBuildAsync(
        string swarmId,
        string buildId,
        CancellationToken cancellationToken)
    {
        if (coordinator.TryGetActiveSnapshot(swarmId, buildId) is { } live)
            return live;

        var record = await store.FindBuildInSwarmAsync(swarmId, buildId, cancellationToken)
            ?? throw new ApplicationProblem(404, "The Git build was not found in this Swarm cluster.");

        return ToBuildResponse(record);
    }

    public async Task<GitBuildResponse> CancelBuildAsync(
        string swarmId,
        string buildId,
        CancellationToken cancellationToken)
    {
        var record = await store.FindBuildInSwarmAsync(swarmId, buildId, cancellationToken)
            ?? throw new ApplicationProblem(404, "The Git build was not found in this Swarm cluster.");

        var cancelResult = coordinator.TryCancelBuild(swarmId, buildId);
        if (cancelResult == CancelBuildResult.AlreadyDeploying)
            throw new ApplicationProblem(409, "Deployment has already started and can no longer be canceled.");

        if (coordinator.TryGetActiveSnapshot(swarmId, buildId) is { } live)
            return live;

        return ToBuildResponse(record);
    }

    public static ApplicationGitSourceResponse ToSourceResponse(
        ApplicationGitSource source,
        string? effectiveTargetRepository = null) => new(
        source.RepositoryUrl,
        source.DefaultRef,
        source.DockerfilePath,
        source.BuildContext,
        source.TargetRepository,
        source.RegistryCredentialId,
        !string.IsNullOrEmpty(source.EncryptedGitSecret),
        source.GitUsername,
        source.CreatedAt,
        source.UpdatedAt,
        source.GitHubAppId,
        source.GitHubInstallationId,
        source.GitHubRepositoryId,
        source.GitHubRepositoryFullName,
        source.AutoDeployEnabled,
        source.AutoDeployBranch,
        source.UseInternalRegistry,
        effectiveTargetRepository ?? (string.IsNullOrWhiteSpace(source.TargetRepository) ? null : source.TargetRepository));

    private async Task<(bool UseInternalRegistry, string StoredTargetRepository, string EffectiveTargetRepository)> ResolveTargetRepositoryConfigAsync(
        string swarmId,
        string applicationName,
        string? requestedTargetRepository,
        string? registryCredentialId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(requestedTargetRepository))
        {
            if (registryCredentialId is not null)
            {
                throw new ApplicationProblem(
                    400,
                    "Specify a custom target image repository when selecting an external registry credential, or leave both empty to use the UnHost internal registry.");
            }

            if (internalRegistry is null)
            {
                var validatedFallback = GitBuildValidation.ValidateTargetRepository(requestedTargetRepository);
                return (false, validatedFallback, validatedFallback);
            }

            var config = await internalRegistry.GetOrCreateConfigAsync(cancellationToken);
            if (!config.Enabled)
            {
                throw new ApplicationProblem(
                    409,
                    "The UnHost internal container registry is disabled. Enable it in Registries or provide a custom target image repository.");
            }

            var effective = InternalRegistryNaming.BuildFullRepository(
                InternalRegistryNaming.ResolveEffectiveHost(config.LocalPort, config.PublicHostname),
                swarmId,
                applicationName);
            return (true, string.Empty, effective);
        }

        var validated = GitBuildValidation.ValidateTargetRepository(requestedTargetRepository);
        return (false, validated, validated);
    }

    private async Task<(string EffectiveTargetRepository, bool UseInternalRegistry)> ResolveSourceTargetRepositoryForBuildAsync(
        ApplicationGitSource source,
        CancellationToken cancellationToken)
    {
        if (source.UseInternalRegistry || string.IsNullOrWhiteSpace(source.TargetRepository))
        {
            if (internalRegistry is null)
            {
                throw new ApplicationProblem(
                    503,
                    "The UnHost internal container registry is not available. Configure a custom target image repository for this application.");
            }

            var config = await internalRegistry.GetOrCreateConfigAsync(cancellationToken);
            if (!config.Enabled)
            {
                throw new ApplicationProblem(
                    409,
                    "The UnHost internal container registry is disabled. Enable it in Registries or configure a custom target image repository.");
            }

            var effective = InternalRegistryNaming.BuildFullRepository(
                InternalRegistryNaming.ResolveEffectiveHost(config.LocalPort, config.PublicHostname),
                source.SwarmId,
                source.ApplicationName);
            return (effective, true);
        }

        // Preserve explicit repository overrides (even when pointing at a custom path on the internal
        // registry host); internal auth and lease handling are driven by RegistryAuth.IsManagedInternalRegistry.
        return (source.TargetRepository, false);
    }

    private static (bool Enabled, string? Branch) ValidateAutoDeployConfig(
        bool hasGitHubApp,
        bool autoDeployEnabled,
        string? rawAutoDeployBranch,
        string defaultRef)
    {
        if (!autoDeployEnabled)
        {
            if (hasGitHubApp && !string.IsNullOrWhiteSpace(rawAutoDeployBranch))
            {
                var normalizedOptional = NormalizeBranchName(rawAutoDeployBranch);
                return (false, normalizedOptional);
            }
            return (false, null);
        }

        if (!hasGitHubApp)
            throw new ApplicationProblem(400, "Link a GitHub App repository to enable automatic push deployments.");

        var candidate = string.IsNullOrWhiteSpace(rawAutoDeployBranch) ? defaultRef : rawAutoDeployBranch;
        var branch = NormalizeBranchName(candidate);
        if (GitBuildValidation.IsFullCommitSha(branch))
            throw new ApplicationProblem(400, "Auto-deploy requires a Git branch name (not a commit SHA).");

        return (true, branch);
    }

    private static string NormalizeBranchName(string rawBranch)
    {
        var trimmed = rawBranch.Trim();
        if (trimmed.StartsWith("refs/heads/", StringComparison.Ordinal))
            trimmed = trimmed["refs/heads/".Length..];
        return GitBuildValidation.ValidateGitRef(trimmed, allowDefault: false);
    }

    private static string FormatWebhookTriggerSummary(
        string branch,
        string commitSha,
        string? pusher,
        string? commitMessage,
        string deliveryId)
    {
        var shortSha = commitSha.Length > 7 ? commitSha[..7] : commitSha;
        var shortDelivery = deliveryId.Length > 12 ? deliveryId[..12] : deliveryId;
        var actor = string.IsNullOrWhiteSpace(pusher) ? "GitHub" : pusher;
        var summary = $"GitHub push to {branch} by {actor} ({shortSha}, delivery {shortDelivery})";
        if (!string.IsNullOrWhiteSpace(commitMessage))
        {
            summary += $": {commitMessage}";
        }
        return summary.Length <= 280 ? summary : summary[..277] + "...";
    }

    private static GitBuildSummaryResponse ToSummaryResponse(GitBuild build) => new(
        build.Id,
        build.SwarmId,
        build.ApplicationName,
        build.RepositoryUrl,
        build.RequestedRef,
        build.ResolvedCommit,
        build.DockerfilePath,
        build.BuildContext,
        build.TargetRepository,
        build.RegistryCredentialId,
        build.RegistryCredentialName,
        build.Status,
        build.CurrentStage,
        build.FailedStage,
        build.ImageDigest,
        build.ImageReference,
        build.ServiceId,
        build.ErrorMessage,
        build.CreatedAt,
        build.StartedAt,
        build.FinishedAt,
        build.Trigger,
        build.WebhookDeliveryId,
        build.TriggerSummary);

    private static GitBuildSummaryResponse ToSummaryResponse(GitBuildResponse build) => new(
        build.Id,
        build.SwarmId,
        build.ApplicationName,
        build.RepositoryUrl,
        build.RequestedRef,
        build.ResolvedCommit,
        build.DockerfilePath,
        build.BuildContext,
        build.TargetRepository,
        build.RegistryCredentialId,
        build.RegistryCredentialName,
        build.Status,
        build.CurrentStage,
        build.FailedStage,
        build.ImageDigest,
        build.ImageReference,
        build.ServiceId,
        build.ErrorMessage,
        build.CreatedAt,
        build.StartedAt,
        build.FinishedAt,
        build.Trigger,
        build.WebhookDeliveryId,
        build.TriggerSummary);

    private static GitBuildResponse ToBuildResponse(GitBuild build) => new(
        build.Id,
        build.SwarmId,
        build.ApplicationName,
        build.RepositoryUrl,
        build.RequestedRef,
        build.ResolvedCommit,
        build.DockerfilePath,
        build.BuildContext,
        build.TargetRepository,
        build.RegistryCredentialId,
        build.RegistryCredentialName,
        build.Status,
        build.CurrentStage,
        build.FailedStage,
        build.ImageDigest,
        build.ImageReference,
        build.ServiceId,
        build.ErrorMessage,
        build.LogText,
        build.LogTruncated,
        build.CreatedAt,
        build.StartedAt,
        build.FinishedAt,
        build.Trigger,
        build.WebhookDeliveryId,
        build.TriggerSummary);

    [GeneratedRegex(@"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z")]
    private static partial Regex ApplicationNamePattern();
}
