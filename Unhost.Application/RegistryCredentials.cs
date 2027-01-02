using System.Security.Cryptography;
using Unhost.Application.Models.Database;
using Unhost.Application.Models.DTO.Request;
using Unhost.Application.Models.DTO.Response;
using Unhost.Docker.Models;
using Unhost.Registry;

namespace Unhost.Application;

public sealed class RegistryCredentials(
    IRegistryCredentialStore store,
    IRegistrySecretProtector protector,
    IRegistryValidator validator,
    ApplicationMutationGate gate,
    InternalRegistryService? internalRegistry = null)
{
    public readonly record struct ResolvedRegistryAuth(
        string? EncodedHeader,
        string? CredentialId,
        string? CredentialName,
        string? ServerAddress,
        bool IsManagedInternalRegistry = false)
    {
        public override string ToString() => nameof(ResolvedRegistryAuth);
    }

    public readonly record struct ResolvedBuildRegistryAuth(
        string? CredentialId,
        string? CredentialName,
        string? ServerAddress,
        string? Username,
        string? Secret,
        string? PushAuthHeader,
        string? BuildRegistryConfigHeader,
        bool IsManagedInternalRegistry = false)
    {
        public override string ToString() => nameof(ResolvedBuildRegistryAuth);
    }

    public async Task<RegistryCredentialResponse[]> ListAsync(CancellationToken cancellationToken)
    {
        var credentials = await store.ListAsync(cancellationToken);
        var counts = await store.CountApplicationsByCredentialAsync(cancellationToken);
        return credentials
            .Select(c => ToResponse(c, counts.GetValueOrDefault(c.Id)))
            .ToArray();
    }

    public async Task<RegistryCredentialResponse> CreateAsync(
        CreateRegistryCredentialRequest request,
        CancellationToken cancellationToken)
    {
        var name = ValidateName(request.Name);
        var serverAddress = ValidateServerAddress(request.ServerAddress);
        var username = ValidateUsername(request.Username);
        var secret = ValidateSecret(request.Secret);

        if (await store.FindByNameAsync(name, cancellationToken) is not null)
            throw new ApplicationProblem(409, $"A registry credential named '{name}' already exists. Choose another name.");

        var outcome = await validator.ValidateAsync(serverAddress, username, secret, cancellationToken);

        var id = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var credential = new RegistryCredential
        {
            Id = id,
            Name = name,
            ServerAddress = serverAddress,
            Username = username,
            EncryptedSecret = protector.Protect(secret, id, serverAddress),
            CreatedAt = now,
            UpdatedAt = now
        };

        store.Add(credential);
        await store.SaveAsync(cancellationToken);
        return ToResponse(credential, 0, outcome.Verified, outcome.Message);
    }

    public async Task<RegistryCredentialResponse> UpdateAsync(
        string id,
        UpdateRegistryCredentialRequest request,
        CancellationToken cancellationToken)
    {
        var existing = await store.FindByIdAsync(id, cancellationToken)
            ?? throw new ApplicationProblem(404, "The registry credential was not found.");

        var loadedUpdatedAt = existing.UpdatedAt;
        var name = ValidateName(request.Name);
        var serverAddress = ValidateServerAddress(request.ServerAddress);
        var username = ValidateUsername(request.Username);

        if (!string.Equals(existing.Name, name, StringComparison.Ordinal) &&
            await store.FindByNameAsync(name, cancellationToken) is not null)
        {
            throw new ApplicationProblem(409, $"A registry credential named '{name}' already exists. Choose another name.");
        }

        var serverChanged = !string.Equals(existing.ServerAddress, serverAddress, StringComparison.Ordinal);
        var usernameChanged = !string.Equals(existing.Username, username, StringComparison.Ordinal);

        if (serverChanged)
        {
            var preCounts = await store.CountApplicationsByCredentialAsync(cancellationToken);
            if (preCounts.TryGetValue(existing.Id, out var preInUseCount) && preInUseCount > 0)
            {
                throw new ApplicationProblem(409,
                    $"Cannot change the server address of '{existing.Name}' while it is used by {preInUseCount} {(preInUseCount == 1 ? "application" : "applications")}. Switch those applications or create a new registry credential.");
            }
        }

        string? secret = null;
        var secretUpdated = false;
        if (!string.IsNullOrEmpty(request.Secret))
        {
            secret = ValidateSecret(request.Secret);
            secretUpdated = true;
        }
        else if (serverChanged || usernameChanged)
        {
            throw new ApplicationProblem(400,
                "Re-enter the password or access token when changing the registry server address or username.");
        }

        RegistryValidationOutcome? outcome = null;
        if (secretUpdated)
        {
            outcome = await validator.ValidateAsync(serverAddress, username, secret!, cancellationToken);
        }

        await gate.CredentialGate.WaitAsync(cancellationToken);
        try
        {
            existing = await store.ReloadAsync(existing, cancellationToken)
                ?? throw new ApplicationProblem(404, "The registry credential was not found.");

            if (existing.UpdatedAt != loadedUpdatedAt)
            {
                throw new ApplicationProblem(409,
                    "This registry credential was modified concurrently. Refresh and try again.");
            }

            if (!string.Equals(existing.Name, name, StringComparison.Ordinal) &&
                await store.FindByNameAsync(name, cancellationToken) is not null)
            {
                throw new ApplicationProblem(409, $"A registry credential named '{name}' already exists. Choose another name.");
            }

            var counts = await store.CountApplicationsByCredentialAsync(cancellationToken);
            if (serverChanged && counts.TryGetValue(existing.Id, out var inUseCount) && inUseCount > 0)
            {
                throw new ApplicationProblem(409,
                    $"Cannot change the server address of '{existing.Name}' while it is used by {inUseCount} {(inUseCount == 1 ? "application" : "applications")}. Switch those applications or create a new registry credential.");
            }

            existing.Name = name;
            existing.ServerAddress = serverAddress;
            existing.Username = username;
            if (secretUpdated)
                existing.EncryptedSecret = protector.Protect(secret!, existing.Id, serverAddress);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            existing.UpdatedAt = now > existing.UpdatedAt ? now : existing.UpdatedAt + 1;

            await store.SaveAsync(cancellationToken);
            return ToResponse(existing, counts.GetValueOrDefault(existing.Id), outcome?.Verified, outcome?.Message);
        }
        finally
        {
            gate.CredentialGate.Release();
        }
    }

    public async Task<RegistryValidationResponse> ValidateAsync(string id, CancellationToken cancellationToken)
    {
        var existing = await store.FindByIdAsync(id, cancellationToken)
            ?? throw new ApplicationProblem(404, "The registry credential was not found.");

        var secret = UnprotectSecret(existing);
        var outcome = await validator.ValidateAsync(existing.ServerAddress, existing.Username, secret, cancellationToken);
        return new RegistryValidationResponse(true, outcome.Message, outcome.Verified);
    }

    public async Task RemoveAsync(string id, CancellationToken cancellationToken)
    {
        await gate.CredentialGate.WaitAsync(cancellationToken);
        try
        {
            var existing = await store.FindByIdAsync(id, cancellationToken)
                ?? throw new ApplicationProblem(404, "The registry credential was not found.");

            var counts = await store.CountApplicationsByCredentialAsync(cancellationToken);
            if (counts.TryGetValue(existing.Id, out var inUseCount) && inUseCount > 0)
            {
                throw new ApplicationProblem(409,
                    $"Registry credential '{existing.Name}' is currently used by {inUseCount} {(inUseCount == 1 ? "application" : "applications")}. Switch those applications to another credential or public access before removing it.");
            }

            store.Remove(existing);
            await store.SaveAsync(cancellationToken);
        }
        finally
        {
            gate.CredentialGate.Release();
        }
    }

    public Task<bool> ExistsAsync(string id, CancellationToken cancellationToken) =>
        store.FindByIdAsync(id, cancellationToken).ContinueWith(static t => t.Result is not null, cancellationToken);

    public Task<string?> TryGetEffectiveInternalRepositoryAsync(
        string swarmId,
        string applicationName,
        CancellationToken cancellationToken) =>
        internalRegistry is not null
            ? internalRegistry.TryGetEffectiveTargetRepositoryAsync(swarmId, applicationName, cancellationToken)
            : Task.FromResult<string?>(null);

    public async Task<ResolvedRegistryAuth> ResolveAuthForImageAsync(
        string? credentialId,
        string? rawRegistryAuth,
        string? imageReference,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(credentialId))
        {
            var credential = await store.FindByIdAsync(credentialId.Trim(), cancellationToken)
                ?? throw new ApplicationProblem(422,
                    "The selected registry credential was not found. Choose an existing credential in Registries.");

            if (!string.IsNullOrWhiteSpace(imageReference) &&
                !RegistryAddress.MatchesImage(credential.ServerAddress, imageReference))
            {
                var imageHost = RegistryAddress.ImageRegistryHostForScheme(credential.ServerAddress, imageReference);
                throw new ApplicationProblem(422,
                    $"Registry credential '{credential.Name}' is configured for '{credential.ServerAddress}', which does not match image registry '{imageHost}'. Choose a matching credential or update the image reference.");
            }

            var secret = UnprotectSecret(credential);
            var authHeader = new DockerRegistryAuthConfig(
                credential.Username,
                secret,
                RegistryAddress.ToDockerServerAddress(credential.ServerAddress)).EncodeHeader();

            return new ResolvedRegistryAuth(authHeader, credential.Id, credential.Name, credential.ServerAddress);
        }

        if (!string.IsNullOrWhiteSpace(rawRegistryAuth))
            return new ResolvedRegistryAuth(rawRegistryAuth, null, null, null);

        if (internalRegistry is not null &&
            await internalRegistry.TryResolvePullAuthAsync(imageReference, cancellationToken) is { } internalAuth)
        {
            return internalAuth;
        }

        return default;
    }

    public async Task<ResolvedBuildRegistryAuth> ResolveBuildAuthAsync(
        string? credentialId,
        string targetRepository,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(credentialId))
        {
            if (internalRegistry is not null &&
                await internalRegistry.TryResolveBuildAuthAsync(targetRepository, cancellationToken) is { } internalBuildAuth)
            {
                return internalBuildAuth;
            }
            return default;
        }

        var credential = await store.FindByIdAsync(credentialId.Trim(), cancellationToken)
            ?? throw new ApplicationProblem(422,
                "The selected registry credential was not found. Choose an existing credential in Registries.");

        if (!RegistryAddress.MatchesImage(credential.ServerAddress, targetRepository))
        {
            var imageHost = RegistryAddress.ImageRegistryHostForScheme(credential.ServerAddress, targetRepository);
            throw new ApplicationProblem(422,
                $"Registry credential '{credential.Name}' is configured for '{credential.ServerAddress}', which does not match target repository registry '{imageHost}'. Choose a matching credential or update the target repository.");
        }

        var secret = UnprotectSecret(credential);
        var dockerServer = RegistryAddress.ToDockerServerAddress(credential.ServerAddress);
        var authConfig = new DockerRegistryAuthConfig(credential.Username, secret, dockerServer);
        var pushHeader = authConfig.EncodeHeader();
        var buildConfigHeader = DockerRegistryAuthConfig.EncodeRegistryConfigHeader(
            new Dictionary<string, DockerRegistryAuthConfig>(StringComparer.Ordinal)
            {
                [dockerServer] = authConfig
            });

        return new ResolvedBuildRegistryAuth(
            credential.Id,
            credential.Name,
            credential.ServerAddress,
            credential.Username,
            secret,
            pushHeader,
            buildConfigHeader);
    }

    private string UnprotectSecret(RegistryCredential credential)
    {
        try
        {
            return protector.Unprotect(credential.EncryptedSecret, credential.Id, credential.ServerAddress);
        }
        catch (CryptographicException)
        {
            throw new ApplicationProblem(422,
                $"The stored secret for registry credential '{credential.Name}' could not be decrypted. Update the credential with a new password or access token.");
        }
    }

    private static string ValidateName(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 100)
            throw new ApplicationProblem(400, "Enter a registry name of up to 100 characters.");
        return trimmed;
    }

    private static string ValidateServerAddress(string? serverAddress) =>
        RegistryAddress.NormalizeServerAddress(serverAddress)
            ?? throw new ApplicationProblem(400,
                "Enter a valid HTTPS registry server address, such as ghcr.io or docker.io (HTTP is only allowed for localhost).");

    private static string ValidateUsername(string? username)
    {
        var trimmed = username?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 255)
            throw new ApplicationProblem(400, "Enter a registry username of up to 255 characters.");
        if (trimmed.Contains(':', StringComparison.Ordinal) || trimmed.Any(char.IsControl))
            throw new ApplicationProblem(400, "Registry username cannot contain colons or control characters.");
        return trimmed;
    }

    private static string ValidateSecret(string? secret)
    {
        if (string.IsNullOrEmpty(secret) || secret.Length > 4096)
            throw new ApplicationProblem(400, "Enter a registry password or access token.");
        return secret;
    }

    private static RegistryCredentialResponse ToResponse(
        RegistryCredential credential,
        int applicationCount,
        bool? verified = null,
        string? validationMessage = null) =>
        new(
            credential.Id,
            credential.Name,
            credential.ServerAddress,
            credential.Username,
            credential.CreatedAt,
            credential.UpdatedAt,
            applicationCount,
            verified,
            validationMessage);
}
