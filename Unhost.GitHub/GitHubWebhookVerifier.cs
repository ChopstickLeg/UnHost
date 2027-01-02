using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Unhost.GitHub.Models;

namespace Unhost.GitHub;

public static class GitHubWebhookVerifier
{
    private const string Sha256Prefix = "sha256=";
    private const string HeadsPrefix = "refs/heads/";

    public static bool VerifySignature(ReadOnlySpan<byte> payloadBytes, string webhookSecret, string? signatureHeader)
    {
        if (string.IsNullOrEmpty(webhookSecret) || string.IsNullOrWhiteSpace(signatureHeader))
            return false;

        var trimmed = signatureHeader.Trim();
        if (!trimmed.StartsWith(Sha256Prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var hex = trimmed[Sha256Prefix.Length..];
        if (hex.Length != 64)
            return false;

        byte[] providedHash;
        try
        {
            providedHash = Convert.FromHexString(hex);
        }
        catch (FormatException)
        {
            return false;
        }

        if (providedHash.Length != SHA256.HashSizeInBytes)
            return false;

        var secretBytes = Encoding.UTF8.GetBytes(webhookSecret);
        var expectedHash = HMACSHA256.HashData(secretBytes, payloadBytes);
        return CryptographicOperations.FixedTimeEquals(expectedHash, providedHash);
    }

    public static string ComputeSignature(ReadOnlySpan<byte> payloadBytes, string webhookSecret)
    {
        var secretBytes = Encoding.UTF8.GetBytes(webhookSecret);
        var hash = HMACSHA256.HashData(secretBytes, payloadBytes);
        return Sha256Prefix + Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static bool TryExtractBranchName(string? gitRef, out string branchName)
    {
        branchName = string.Empty;
        if (string.IsNullOrWhiteSpace(gitRef))
            return false;

        if (!gitRef.StartsWith(HeadsPrefix, StringComparison.Ordinal) || gitRef.Length <= HeadsPrefix.Length)
            return false;

        var candidate = gitRef[HeadsPrefix.Length..];
        if (string.IsNullOrWhiteSpace(candidate))
            return false;

        branchName = candidate;
        return true;
    }

    public static ParsedGitHubPushEvent ParsePushPayload(string deliveryId, ReadOnlySpan<byte> payloadBytes)
    {
        GitHubPushWebhookPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize(payloadBytes, GitHubJsonSerializerContext.Default.GitHubPushWebhookPayload);
        }
        catch (JsonException error)
        {
            throw new GitHubOperationException(400, "Invalid GitHub push webhook payload.", error);
        }

        if (payload is null || payload.Repository is null || payload.Repository.Id <= 0 ||
            string.IsNullOrWhiteSpace(payload.Repository.FullName) || string.IsNullOrWhiteSpace(payload.Ref))
        {
            throw new GitHubOperationException(400, "GitHub push webhook payload is missing required repository or ref fields.");
        }

        var commitSha = (payload.After ?? string.Empty).Trim().ToLowerInvariant();
        var isDeleted = payload.Deleted || string.Equals(commitSha, GitHubConstants.ZeroCommitSha, StringComparison.Ordinal);
        TryExtractBranchName(payload.Ref, out var branchName);

        var pusher = !string.IsNullOrWhiteSpace(payload.Sender?.Login)
            ? payload.Sender.Login.Trim()
            : (!string.IsNullOrWhiteSpace(payload.Pusher?.Name) ? payload.Pusher.Name.Trim() : null);

        var commitMessage = FirstLine(payload.HeadCommit?.Message);

        return new ParsedGitHubPushEvent(
            DeliveryId: deliveryId,
            RepositoryId: payload.Repository.Id,
            RepositoryFullName: payload.Repository.FullName.Trim(),
            CloneUrl: string.IsNullOrWhiteSpace(payload.Repository.CloneUrl) ? null : payload.Repository.CloneUrl.Trim(),
            Ref: payload.Ref.Trim(),
            BranchName: string.IsNullOrEmpty(branchName) ? null : branchName,
            CommitSha: commitSha,
            IsDeleted: isDeleted,
            PusherName: pusher,
            CommitMessage: commitMessage,
            InstallationId: payload.Installation?.Id);
    }

    public static GitHubInstallationWebhookPayload? TryParseInstallationPayload(ReadOnlySpan<byte> payloadBytes)
    {
        try
        {
            return JsonSerializer.Deserialize(payloadBytes, GitHubJsonSerializerContext.Default.GitHubInstallationWebhookPayload);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var newline = text.IndexOfAny(['\r', '\n']);
        var line = (newline >= 0 ? text[..newline] : text).Trim();
        if (line.Length == 0)
            return null;
        return line.Length <= 140 ? line : line[..137] + "...";
    }
}
