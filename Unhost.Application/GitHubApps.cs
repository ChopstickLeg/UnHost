using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Unhost.Application.Models.Database;
using Unhost.Application.Models.DTO.Request;
using Unhost.Application.Models.DTO.Response;
using Unhost.GitHub;
using Unhost.GitHub.Models;

namespace Unhost.Application;

public sealed class GitHubApps(
    IGitHubStore store,
    IGitHubClient client,
    IGitHubSecretProtector secretProtector,
    ApplicationMutationGate gate,
    GitBuildCoordinator? coordinator = null)
{
    public const string PrivateKeyPurpose = "private-key";
    public const string WebhookSecretPurpose = "webhook-secret";
    public const string ClientSecretPurpose = "client-secret";
    private const int DefaultDeliveryHistoryLimit = 50;
    private static readonly TimeSpan ManifestSessionTtl = TimeSpan.FromHours(1);

    public async Task<GitHubAppConnectionResponse[]> ListAsync(CancellationToken cancellationToken)
    {
        var apps = await store.ListAppsAsync(cancellationToken);
        if (apps.Length == 0)
            return [];

        var allInstallations = await store.ListAllInstallationsAsync(cancellationToken);
        var linkedCounts = await store.CountLinkedApplicationsByAppAsync(cancellationToken);
        var installationsByApp = allInstallations
            .GroupBy(x => x.GitHubAppConnectionId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(i => i.AccountLogin, StringComparer.OrdinalIgnoreCase).ToArray(), StringComparer.Ordinal);

        return apps
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .Select(app => ToResponse(
                app,
                installationsByApp.GetValueOrDefault(app.Id) ?? [],
                linkedCounts.GetValueOrDefault(app.Id)))
            .ToArray();
    }

    public async Task<GitHubAppConnectionResponse> GetAsync(string id, CancellationToken cancellationToken)
    {
        var app = await store.FindAppAsync(id, cancellationToken)
            ?? throw new ApplicationProblem(404, "The GitHub App connection was not found.");

        var installations = await store.ListInstallationsAsync(app.Id, cancellationToken);
        var linkedCount = await store.CountLinkedApplicationsAsync(app.Id, cancellationToken);
        return ToResponse(app, installations, linkedCount);
    }

    public async Task<GitHubAppManifestResponse> CreateManifestSessionAsync(
        string operatorUserId,
        CreateGitHubAppManifestRequest request,
        string? fallbackPublicBaseUrl,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(operatorUserId))
            throw new ApplicationProblem(401, "Sign in before creating a GitHub App.");

        var appName = GitHubValidation.ValidateAppName(request.Name);
        var organization = GitHubValidation.ValidateOrganization(request.Organization);
        var rawPublicUrl = !string.IsNullOrWhiteSpace(request.PublicBaseUrl)
            ? request.PublicBaseUrl
            : fallbackPublicBaseUrl;
        var publicBaseUrl = GitHubValidation.ValidatePublicBaseUrl(rawPublicUrl);

        var now = DateTimeOffset.UtcNow;
        var nowMs = now.ToUnixTimeMilliseconds();
        await store.PruneExpiredManifestSessionsAsync(nowMs, cancellationToken);

        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var webhookRouteId = Guid.NewGuid().ToString("N");
        var expiresAt = now.Add(ManifestSessionTtl).ToUnixTimeMilliseconds();

        var manifest = GitHubValidation.BuildAppManifest(appName, publicBaseUrl, webhookRouteId);
        var manifestJson = GitHubValidation.SerializeManifest(manifest);
        var submissionUrl = GitHubValidation.BuildManifestSubmissionUrl(client.WebBaseUrl, organization, state);

        store.AddManifestSession(new GitHubManifestSession
        {
            State = state,
            OperatorUserId = operatorUserId,
            AppName = appName,
            Organization = organization,
            PublicBaseUrl = publicBaseUrl,
            WebhookRouteId = webhookRouteId,
            CreatedAt = nowMs,
            ExpiresAt = expiresAt
        });
        await store.SaveAsync(cancellationToken);

        return new GitHubAppManifestResponse(
            State: state,
            SubmissionUrl: submissionUrl,
            ManifestJson: manifestJson,
            WebhookUrl: manifest.HookAttributes.Url,
            ExpiresAt: expiresAt);
    }

    public async Task<GitHubAppConnectionResponse> CompleteManifestCallbackAsync(
        string operatorUserId,
        string? code,
        string? state,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(operatorUserId))
            throw new ApplicationProblem(401, "Sign in before completing GitHub App creation.");

        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(state))
            throw new ApplicationProblem(400, "GitHub callback is missing the required code or state parameter.");

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var session = await store.FindManifestSessionAsync(state.Trim(), cancellationToken);
        if (session is null || session.ExpiresAt <= nowMs)
        {
            if (session is not null)
            {
                store.RemoveManifestSession(session);
                await store.SaveAsync(cancellationToken);
            }
            throw new ApplicationProblem(400, "The GitHub App creation session expired or was already used. Start again from the GitHub page.");
        }

        if (!CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(session.OperatorUserId),
                System.Text.Encoding.UTF8.GetBytes(operatorUserId)))
        {
            throw new ApplicationProblem(403, "This GitHub App creation session belongs to a different operator.");
        }

        // Consume the one-time manifest state before converting the code with GitHub.
        var webhookRouteId = session.WebhookRouteId;
        var publicBaseUrl = session.PublicBaseUrl;
        store.RemoveManifestSession(session);
        await store.SaveAsync(cancellationToken);

        var converted = await client.ConvertAppManifestAsync(code.Trim(), cancellationToken);
        if (converted.Id <= 0 || string.IsNullOrWhiteSpace(converted.Slug) ||
            string.IsNullOrWhiteSpace(converted.Pem) || string.IsNullOrWhiteSpace(converted.WebhookSecret))
        {
            throw new ApplicationProblem(502, "GitHub returned an incomplete GitHub App manifest response.");
        }

        var existingByGitHubId = await store.FindAppByGitHubIdAsync(converted.Id, cancellationToken);
        if (existingByGitHubId is not null)
            throw new ApplicationProblem(409, $"GitHub App '{converted.Name}' (#{converted.Id}) is already connected to UnHost.");

        var connection = new GitHubAppConnection
        {
            Id = webhookRouteId,
            GitHubAppId = converted.Id,
            Name = string.IsNullOrWhiteSpace(converted.Name) ? converted.Slug : converted.Name.Trim(),
            Slug = converted.Slug.Trim(),
            OwnerLogin = converted.Owner?.Login?.Trim() ?? "unknown",
            OwnerType = converted.Owner?.Type?.Trim() ?? "User",
            HtmlUrl = string.IsNullOrWhiteSpace(converted.HtmlUrl)
                ? $"{client.WebBaseUrl}/apps/{Uri.EscapeDataString(converted.Slug.Trim())}"
                : converted.HtmlUrl.Trim(),
            PublicBaseUrl = publicBaseUrl,
            ClientId = converted.ClientId?.Trim() ?? string.Empty,
            EncryptedClientSecret = string.IsNullOrEmpty(converted.ClientSecret)
                ? string.Empty
                : secretProtector.Protect(converted.ClientSecret, webhookRouteId, ClientSecretPurpose),
            EncryptedPrivateKeyPem = secretProtector.Protect(converted.Pem, webhookRouteId, PrivateKeyPurpose),
            EncryptedWebhookSecret = secretProtector.Protect(converted.WebhookSecret, webhookRouteId, WebhookSecretPurpose),
            CreatedAt = nowMs,
            UpdatedAt = nowMs
        };

        store.AddApp(connection);
        await store.SaveAsync(cancellationToken);

        GitHubAppInstallation[] syncedInstallations = [];
        try
        {
            syncedInstallations = await SyncInstallationsInternalAsync(connection, converted.Pem, cancellationToken);
        }
        catch
        {
            // Installation sync is best-effort right after creation because the app has not been installed yet.
        }

        return ToResponse(connection, syncedInstallations, linkedApplicationCount: 0);
    }

    public async Task<GitHubAppConnectionResponse> SyncInstallationsAsync(string appConnectionId, CancellationToken cancellationToken)
    {
        var app = await store.FindAppAsync(appConnectionId, cancellationToken)
            ?? throw new ApplicationProblem(404, "The GitHub App connection was not found.");

        var pem = UnprotectPrivateKey(app);
        var installations = await SyncInstallationsInternalAsync(app, pem, cancellationToken);
        var linkedCount = await store.CountLinkedApplicationsAsync(app.Id, cancellationToken);
        return ToResponse(app, installations, linkedCount);
    }

    public async Task<GitHubRepositoryResponse[]> ListRepositoriesAsync(
        string appConnectionId,
        long? installationId,
        CancellationToken cancellationToken)
    {
        var app = await store.FindAppAsync(appConnectionId, cancellationToken)
            ?? throw new ApplicationProblem(404, "The GitHub App connection was not found.");

        var pem = UnprotectPrivateKey(app);
        var installations = await store.ListInstallationsAsync(app.Id, cancellationToken);
        if (installations.Length == 0)
        {
            installations = await SyncInstallationsInternalAsync(app, pem, cancellationToken);
        }

        var targets = installationId is { } requestedId
            ? installations.Where(i => i.InstallationId == requestedId).ToArray()
            : installations.Where(i => i.SuspendedAt is null).ToArray();

        if (installationId is not null && targets.Length == 0)
        {
            // Retry once after syncing in case the operator just installed the app on GitHub.
            installations = await SyncInstallationsInternalAsync(app, pem, cancellationToken);
            targets = installations.Where(i => i.InstallationId == installationId.Value).ToArray();
            if (targets.Length == 0)
                throw new ApplicationProblem(404, "The GitHub App installation was not found. Install the app on GitHub and sync installations.");
        }

        if (targets.Length == 0)
            return [];

        var byRepoId = new Dictionary<long, GitHubRepositoryResponse>();
        foreach (var installation in targets)
        {
            var tokenResponse = await client.CreateInstallationAccessTokenAsync(
                app.GitHubAppId, pem, installation.InstallationId, repositoryIds: null, cancellationToken);
            var repos = await client.ListInstallationRepositoriesAsync(tokenResponse.Token, cancellationToken);
            foreach (var repo in repos)
            {
                if (!byRepoId.ContainsKey(repo.Id))
                {
                    byRepoId[repo.Id] = new GitHubRepositoryResponse(
                        Id: repo.Id,
                        InstallationId: installation.InstallationId,
                        Name: repo.Name,
                        FullName: repo.FullName,
                        Private: repo.Private,
                        HtmlUrl: repo.HtmlUrl,
                        CloneUrl: string.IsNullOrWhiteSpace(repo.CloneUrl)
                            ? $"{client.WebBaseUrl}/{repo.FullName}.git"
                            : repo.CloneUrl,
                        DefaultBranch: string.IsNullOrWhiteSpace(repo.DefaultBranch) ? "main" : repo.DefaultBranch,
                        Archived: repo.Archived,
                        Disabled: repo.Disabled);
                }
            }
        }

        return byRepoId.Values
            .OrderBy(r => r.FullName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<GitHubBranchResponse[]> ListBranchesAsync(
        string appConnectionId,
        long installationId,
        string repositoryFullName,
        CancellationToken cancellationToken)
    {
        var app = await store.FindAppAsync(appConnectionId, cancellationToken)
            ?? throw new ApplicationProblem(404, "The GitHub App connection was not found.");

        var (owner, repo) = GitHubValidation.ParseRepositoryFullName(repositoryFullName);
        var installation = await store.FindInstallationAsync(app.Id, installationId, cancellationToken);
        var pem = UnprotectPrivateKey(app);
        if (installation is null)
        {
            var synced = await SyncInstallationsInternalAsync(app, pem, cancellationToken);
            installation = synced.FirstOrDefault(i => i.InstallationId == installationId)
                ?? throw new ApplicationProblem(404, "The GitHub App installation was not found.");
        }

        if (installation.SuspendedAt is not null)
            throw new ApplicationProblem(422, "This GitHub App installation is suspended.");

        var tokenResponse = await client.CreateInstallationAccessTokenAsync(
            app.GitHubAppId, pem, installation.InstallationId, repositoryIds: null, cancellationToken);
        var branches = await client.ListRepositoryBranchesAsync(tokenResponse.Token, owner, repo, cancellationToken);

        return branches
            .Select(b => new GitHubBranchResponse(b.Name, b.Commit.Sha, b.Protected))
            .OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<GitHubDockerfileListResponse> ListDockerfilesAsync(
        string appConnectionId,
        long installationId,
        string repositoryFullName,
        string? gitRef,
        CancellationToken cancellationToken)
    {
        var app = await store.FindAppAsync(appConnectionId, cancellationToken)
            ?? throw new ApplicationProblem(404, "The GitHub App connection was not found.");

        var (owner, repo) = GitHubValidation.ParseRepositoryFullName(repositoryFullName);
        var normalizedRef = string.IsNullOrWhiteSpace(gitRef) ? "HEAD" : gitRef.Trim();
        var installation = await store.FindInstallationAsync(app.Id, installationId, cancellationToken);
        var pem = UnprotectPrivateKey(app);
        if (installation is null)
        {
            var synced = await SyncInstallationsInternalAsync(app, pem, cancellationToken);
            installation = synced.FirstOrDefault(i => i.InstallationId == installationId)
                ?? throw new ApplicationProblem(404, "The GitHub App installation was not found.");
        }

        if (installation.SuspendedAt is not null)
            throw new ApplicationProblem(422, "This GitHub App installation is suspended.");

        var tokenResponse = await client.CreateInstallationAccessTokenAsync(
            app.GitHubAppId, pem, installation.InstallationId, repositoryIds: null, cancellationToken);
        var discovered = await client.ListRepositoryDockerfilesAsync(
            tokenResponse.Token, owner, repo, normalizedRef, cancellationToken);

        return new GitHubDockerfileListResponse(
            Dockerfiles: discovered.Dockerfiles
                .Select(d => new GitHubDockerfileResponse(d.Path, d.SuggestedBuildContext))
                .ToArray(),
            Truncated: discovered.Truncated);
    }

    public async Task RemoveAsync(string appConnectionId, CancellationToken cancellationToken)
    {
        await gate.CredentialGate.WaitAsync(cancellationToken);
        try
        {
            var app = await store.FindAppAsync(appConnectionId, cancellationToken)
                ?? throw new ApplicationProblem(404, "The GitHub App connection was not found.");

            var linkedCount = await store.CountLinkedApplicationsAsync(app.Id, cancellationToken);
            if (linkedCount > 0)
            {
                throw new ApplicationProblem(409,
                    $"Cannot remove GitHub App '{app.Name}' because {linkedCount} application{(linkedCount == 1 ? " is" : "s are")} still linked to it. Detach or update those Git sources first.");
            }

            if (coordinator?.HasActiveBuildsForGitHubApp(app.Id) == true)
            {
                throw new ApplicationProblem(409,
                    $"Cannot remove GitHub App '{app.Name}' while a Git build using it is in progress. Wait for or cancel the active build first.");
            }

            store.RemoveApp(app);
            await store.SaveAsync(cancellationToken);
        }
        finally
        {
            gate.CredentialGate.Release();
        }
    }

    public async Task<GitHubWebhookDeliveryResponse[]> ListWebhookDeliveriesAsync(
        string appConnectionId,
        int limit,
        CancellationToken cancellationToken)
    {
        var app = await store.FindAppAsync(appConnectionId, cancellationToken)
            ?? throw new ApplicationProblem(404, "The GitHub App connection was not found.");

        var clamped = Math.Clamp(limit <= 0 ? DefaultDeliveryHistoryLimit : limit, 1, 200);
        var items = await store.ListDeliveriesAsync(app.Id, clamped, cancellationToken);
        return items.Select(ToDeliveryResponse).ToArray();
    }

    public async Task<(string CloneUrl, long InstallationId, long RepositoryId, string RepositoryFullName)> ValidateRepositoryLinkAsync(
        string appConnectionId,
        long? installationId,
        long? repositoryId,
        string? repositoryFullName,
        CancellationToken cancellationToken)
    {
        var app = await store.FindAppAsync(appConnectionId, cancellationToken)
            ?? throw new ApplicationProblem(422, "The selected GitHub App connection was not found.");

        if (installationId is not { } validInstallationId || validInstallationId <= 0)
            throw new ApplicationProblem(400, "Select a GitHub App installation for this repository.");

        if (repositoryId is not { } validRepoId || validRepoId <= 0)
            throw new ApplicationProblem(400, "Select a GitHub repository from the connected GitHub App.");

        var (owner, repo) = GitHubValidation.ParseRepositoryFullName(repositoryFullName);
        var installation = await store.FindInstallationAsync(app.Id, validInstallationId, cancellationToken);
        if (installation is null)
        {
            var pem = UnprotectPrivateKey(app);
            var synced = await SyncInstallationsInternalAsync(app, pem, cancellationToken);
            installation = synced.FirstOrDefault(i => i.InstallationId == validInstallationId)
                ?? throw new ApplicationProblem(422, "The selected GitHub App installation is no longer available.");
        }

        if (installation.SuspendedAt is not null)
            throw new ApplicationProblem(422, "The selected GitHub App installation is suspended.");

        // Verify the immutable repository ID and name against GitHub for this installation so
        // callers cannot bind an arbitrary repository ID/name combination.
        var pemForVerify = UnprotectPrivateKey(app);
        var tokenResponse = await client.CreateInstallationAccessTokenAsync(
            app.GitHubAppId, pemForVerify, validInstallationId, repositoryIds: null, cancellationToken);
        var accessibleRepos = await client.ListInstallationRepositoriesAsync(tokenResponse.Token, cancellationToken);
        var matchedRepo = accessibleRepos.FirstOrDefault(r => r.Id == validRepoId);
        if (matchedRepo is null)
        {
            throw new ApplicationProblem(422,
                $"Repository '{owner}/{repo}' (#{validRepoId}) is not accessible under the selected GitHub App installation.");
        }

        if (!string.Equals(matchedRepo.FullName, $"{owner}/{repo}", StringComparison.OrdinalIgnoreCase))
        {
            throw new ApplicationProblem(400,
                $"Repository ID {validRepoId} belongs to '{matchedRepo.FullName}', not '{owner}/{repo}'. Refresh the repository list and retry.");
        }

        var (verifiedOwner, verifiedRepoName) = GitHubValidation.ParseRepositoryFullName(matchedRepo.FullName);
        var cloneUrl = !string.IsNullOrWhiteSpace(matchedRepo.CloneUrl)
            ? matchedRepo.CloneUrl.Trim()
            : GitHubValidation.NormalizeCloneUrl(client.WebBaseUrl, verifiedOwner, verifiedRepoName);
        return (cloneUrl, validInstallationId, matchedRepo.Id, $"{verifiedOwner}/{verifiedRepoName}");
    }

    public (string CloneUrl, string RepositoryFullName) ResolveCanonicalCloneUrl(string repositoryFullName)
    {
        var (owner, repo) = GitHubValidation.ParseRepositoryFullName(repositoryFullName);
        var normalizedFullName = $"{owner}/{repo}";
        return (GitHubValidation.NormalizeCloneUrl(client.WebBaseUrl, owner, repo), normalizedFullName);
    }

    public async Task<string> MintInstallationCloneTokenAsync(
        string appConnectionId,
        long installationId,
        long? repositoryId,
        CancellationToken cancellationToken)
    {
        var app = await store.FindAppAsync(appConnectionId, cancellationToken)
            ?? throw new ApplicationProblem(422, "The linked GitHub App connection is no longer available.");

        var pem = UnprotectPrivateKey(app);
        var repoIds = repositoryId is { } id && id > 0 ? new[] { id } : null;
        var tokenResponse = await client.CreateInstallationAccessTokenAsync(
            app.GitHubAppId, pem, installationId, repoIds, cancellationToken);
        return tokenResponse.Token;
    }

    public string UnprotectWebhookSecret(GitHubAppConnection connection)
    {
        try
        {
            return secretProtector.Unprotect(connection.EncryptedWebhookSecret, connection.Id, WebhookSecretPurpose);
        }
        catch (CryptographicException)
        {
            throw new ApplicationProblem(422,
                $"The webhook secret for GitHub App '{connection.Name}' could not be decrypted.");
        }
    }

    private string UnprotectPrivateKey(GitHubAppConnection connection)
    {
        try
        {
            return secretProtector.Unprotect(connection.EncryptedPrivateKeyPem, connection.Id, PrivateKeyPurpose);
        }
        catch (CryptographicException)
        {
            throw new ApplicationProblem(422,
                $"The private key for GitHub App '{connection.Name}' could not be decrypted.");
        }
    }

    private async Task<GitHubAppInstallation[]> SyncInstallationsInternalAsync(
        GitHubAppConnection connection,
        string privateKeyPem,
        CancellationToken cancellationToken)
    {
        var remoteInstallations = await client.ListAppInstallationsAsync(
            connection.GitHubAppId, privateKeyPem, cancellationToken);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var entities = remoteInstallations
            .Select(item => new GitHubAppInstallation
            {
                InstallationId = item.Id,
                GitHubAppConnectionId = connection.Id,
                AccountLogin = item.Account?.Login?.Trim() ?? $"installation-{item.Id}",
                AccountType = item.Account?.Type?.Trim() ?? item.TargetType ?? "User",
                RepositorySelection = item.RepositorySelection?.Trim() ?? "selected",
                HtmlUrl = string.IsNullOrWhiteSpace(item.HtmlUrl) ? null : item.HtmlUrl.Trim(),
                SuspendedAt = item.SuspendedAt?.ToUnixTimeMilliseconds(),
                SyncedAt = nowMs
            })
            .OrderBy(i => i.AccountLogin, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        await store.ReplaceInstallationsAsync(connection.Id, entities, cancellationToken);
        connection.UpdatedAt = nowMs;
        await store.SaveAsync(cancellationToken);
        return entities;
    }

    private GitHubAppConnectionResponse ToResponse(
        GitHubAppConnection app,
        GitHubAppInstallation[] installations,
        int linkedApplicationCount) =>
        new(
            Id: app.Id,
            GitHubAppId: app.GitHubAppId,
            Name: app.Name,
            Slug: app.Slug,
            OwnerLogin: app.OwnerLogin,
            OwnerType: app.OwnerType,
            HtmlUrl: app.HtmlUrl,
            InstallUrl: GitHubValidation.BuildInstallUrl(client.WebBaseUrl, app.Slug),
            WebhookUrl: GitHubValidation.BuildWebhookUrl(app.PublicBaseUrl, app.Id),
            PublicBaseUrl: app.PublicBaseUrl,
            Installations: installations
                .Select(i => new GitHubAppInstallationResponse(
                    i.InstallationId,
                    i.AccountLogin,
                    i.AccountType,
                    i.RepositorySelection,
                    i.HtmlUrl,
                    i.SuspendedAt,
                    i.SyncedAt))
                .ToArray(),
            LinkedApplicationCount: linkedApplicationCount,
            CreatedAt: app.CreatedAt,
            UpdatedAt: app.UpdatedAt);

    internal static GitHubWebhookDeliveryResponse ToDeliveryResponse(GitHubWebhookDelivery delivery)
    {
        var buildIds = DeserializeBuildIds(delivery.TriggeredBuildIdsJson);

        return new GitHubWebhookDeliveryResponse(
            Id: delivery.Id,
            DeliveryId: delivery.DeliveryId,
            EventName: delivery.EventName,
            RepositoryId: delivery.RepositoryId,
            RepositoryFullName: delivery.RepositoryFullName,
            Ref: delivery.Ref,
            BranchName: delivery.BranchName,
            CommitSha: delivery.CommitSha,
            Pusher: delivery.Pusher,
            Outcome: delivery.Outcome,
            Detail: delivery.Detail,
            TriggeredBuildIds: buildIds,
            ReceivedAt: delivery.ReceivedAt);
    }

    internal static string[] DeserializeBuildIds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            return JsonSerializer.Deserialize(
                json,
                GitHubDeliveryJsonContext.Default.StringArray) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static string SerializeBuildIds(string[] buildIds) =>
        JsonSerializer.Serialize(buildIds, GitHubDeliveryJsonContext.Default.StringArray);
}

[JsonSerializable(typeof(string[]))]
internal partial class GitHubDeliveryJsonContext : JsonSerializerContext;
