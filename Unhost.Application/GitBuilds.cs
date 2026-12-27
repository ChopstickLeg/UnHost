using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Unhost.Application.Models.Database;
using Unhost.Application.Models.DTO.Request;
using Unhost.Application.Models.DTO.Response;
using Unhost.Git;

namespace Unhost.Application;

public sealed partial class GitBuilds(
    IGitBuildStore store,
    IGitSecretProtector gitSecretProtector,
    RegistryCredentials registries,
    IImageBuilder builder,
    GitBuildCoordinator coordinator,
    ISwarmApplicationStore applicationStore,
    ApplicationMutationGate gate)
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
        return source is null ? null : ToSourceResponse(source);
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

        var repo = GitBuildValidation.ValidateRepositoryUrl(request.RepositoryUrl);
        var defaultRef = GitBuildValidation.ValidateGitRef(request.DefaultRef, allowDefault: true);
        var dockerfilePath = GitBuildValidation.ValidateDockerfilePath(request.DockerfilePath);
        var buildContext = GitBuildValidation.ValidateBuildContext(request.BuildContext);
        var targetRepository = GitBuildValidation.ValidateTargetRepository(request.TargetRepository);
        var registryCredentialId = string.IsNullOrWhiteSpace(request.RegistryCredentialId)
            ? null
            : request.RegistryCredentialId.Trim();

        if (request.ClearGitCredentials && (!string.IsNullOrEmpty(request.GitToken) || !string.IsNullOrWhiteSpace(request.GitUsername)))
            throw new ApplicationProblem(400, "Do not supply Git credentials when clearing stored Git credentials.");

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

            if (registryCredentialId is not null)
            {
                await gate.CredentialGate.WaitAsync(cancellationToken);
                credentialGateHeld = true;
                _ = await registries.ResolveBuildAuthAsync(registryCredentialId, targetRepository, cancellationToken);
            }

            var existing = await store.FindSourceAsync(swarmId, inspected.Name, cancellationToken);
            if (existing is not null)
                existing = await store.ReloadSourceAsync(existing, cancellationToken);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            string? finalUsername;
            string? finalEncryptedSecret;

            if (request.ClearGitCredentials)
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
                    TargetRepository = targetRepository,
                    RegistryCredentialId = registryCredentialId,
                    GitUsername = finalUsername,
                    EncryptedGitSecret = finalEncryptedSecret,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                store.AddSource(existing);
            }
            else
            {
                existing.RepositoryUrl = repo.Url;
                existing.DefaultRef = defaultRef;
                existing.DockerfilePath = dockerfilePath;
                existing.BuildContext = buildContext;
                existing.TargetRepository = targetRepository;
                existing.RegistryCredentialId = registryCredentialId;
                existing.GitUsername = finalUsername;
                existing.EncryptedGitSecret = finalEncryptedSecret;
                existing.UpdatedAt = now;
            }

            await store.SaveAsync(cancellationToken);
            return ToSourceResponse(existing);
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
        var repo = GitBuildValidation.ValidateRepositoryUrl(request.RepositoryUrl);
        var gitRef = GitBuildValidation.ValidateGitRef(request.GitRef, allowDefault: true);
        var dockerfilePath = GitBuildValidation.ValidateDockerfilePath(request.DockerfilePath);
        var buildContext = GitBuildValidation.ValidateBuildContext(request.BuildContext);
        var targetRepository = GitBuildValidation.ValidateTargetRepository(request.TargetRepository);
        var (gitUsername, gitToken) = GitBuildValidation.ValidateGitCredentials(request.GitUsername, request.GitToken);
        if (gitUsername is not null && string.IsNullOrEmpty(gitToken))
            throw new ApplicationProblem(400, "Enter a Git access token alongside the Git username.");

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

        var registryCredentialId = string.IsNullOrWhiteSpace(request.RegistryCredentialId)
            ? null
            : request.RegistryCredentialId.Trim();

        var buildId = Guid.NewGuid().ToString("N");
        if (!coordinator.TryReserveApplicationSlot(swarmId, rawName, buildId))
            throw new ApplicationProblem(409, $"A Git build is already in progress for '{rawName}'.");

        var started = false;
        var credentialGateHeld = false;
        try
        {
            // Serialize credential resolution + queued GitBuild persistence with RegistryCredentials.RemoveAsync / UpdateAsync
            // so a referenced credential cannot be deleted or retargeted while the new-app build is active.
            if (registryCredentialId is not null)
            {
                await gate.CredentialGate.WaitAsync(cancellationToken);
                credentialGateHeld = true;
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
                DockerfilePath = dockerfilePath,
                BuildContext = buildContext,
                TargetRepository = targetRepository,
                RegistryCredentialId = resolvedRegistry.CredentialId,
                RegistryCredentialName = resolvedRegistry.CredentialName,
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
                DockerfilePath = dockerfilePath,
                BuildContext = buildContext,
                TargetRepository = targetRepository,
                GitUsername = gitUsername,
                GitToken = gitToken,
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
            if (!started)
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
        if (!string.IsNullOrEmpty(source.EncryptedGitSecret))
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

        var resolvedRegistry = await registries.ResolveBuildAuthAsync(
            source.RegistryCredentialId, source.TargetRepository, cancellationToken);

        var buildId = Guid.NewGuid().ToString("N");
        if (!coordinator.TryReserveApplicationSlot(swarmId, inspected.Name, buildId))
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
                DockerfilePath = source.DockerfilePath,
                BuildContext = source.BuildContext,
                TargetRepository = source.TargetRepository,
                RegistryCredentialId = resolvedRegistry.CredentialId,
                RegistryCredentialName = resolvedRegistry.CredentialName,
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
                DockerfilePath = source.DockerfilePath,
                BuildContext = source.BuildContext,
                TargetRepository = source.TargetRepository,
                GitUsername = source.GitUsername,
                GitToken = gitToken,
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

    public static ApplicationGitSourceResponse ToSourceResponse(ApplicationGitSource source) => new(
        source.RepositoryUrl,
        source.DefaultRef,
        source.DockerfilePath,
        source.BuildContext,
        source.TargetRepository,
        source.RegistryCredentialId,
        !string.IsNullOrEmpty(source.EncryptedGitSecret),
        source.GitUsername,
        source.CreatedAt,
        source.UpdatedAt);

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
        build.FinishedAt);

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
        build.FinishedAt);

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
        build.FinishedAt);

    [GeneratedRegex(@"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z")]
    private static partial Regex ApplicationNamePattern();
}
