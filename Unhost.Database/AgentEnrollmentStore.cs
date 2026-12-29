using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Unhost.Application;
using Unhost.Application.Models.Database;

namespace Unhost.Database;

public sealed class AgentEnrollmentStore(UnhostDbContext context) : IAgentEnrollmentStore
{
    private const int MaxMetadataLength = 128;
    private const long TokenPruneGraceMs = 300_000;

    public async Task<IssuedJoinToken> CreateTokenAsync(
        string? label = null,
        TimeSpan? ttl = null,
        CancellationToken cancellationToken = default)
    {
        var pruneCutoffMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - TokenPruneGraceMs;
        // Opportunistically prune old expired or consumed tokens with a grace window
        // so pruning can never race with an in-flight TryConsumeTokenAsync call.
        await context.Database.ExecuteSqlAsync(
            $"DELETE FROM AgentJoinTokens WHERE (ConsumedAt IS NOT NULL AND ConsumedAt < {pruneCutoffMs}) OR ExpiresAt < {pruneCutoffMs}",
            cancellationToken);

        var rawToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

        var hash = HashToken(rawToken);
        var clusterId = Guid.NewGuid().ToString("N");
        var expiresAt = DateTimeOffset.UtcNow.Add(ttl ?? TimeSpan.FromMinutes(15));

        context.AgentJoinTokens.Add(new AgentJoinToken
        {
            TokenHash = hash,
            ClusterId = clusterId,
            Label = Truncate(label),
            ExpiresAt = expiresAt.ToUnixTimeMilliseconds()
        });
        await context.SaveChangesAsync(cancellationToken);

        return new IssuedJoinToken(rawToken, clusterId, expiresAt);
    }

    public async Task<TokenConsumptionResult> TryConsumeTokenAsync(
        string? rawToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return new TokenConsumptionResult(false, string.Empty, null, "Join token is required.");
        }

        var hash = HashToken(rawToken.Trim());
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        // Atomic conditional update prevents concurrent enrollment races with the same single-use token.
        var consumedRows = await context.Database.ExecuteSqlAsync(
            $"UPDATE AgentJoinTokens SET ConsumedAt = {nowMs} WHERE TokenHash = {hash} AND ConsumedAt IS NULL AND ExpiresAt >= {nowMs}",
            cancellationToken);

        var database = context;
        var tokenHash = hash;
        var cancellation = cancellationToken;
        var entry = await database.AgentJoinTokens
            .AsNoTracking()
            .FirstOrDefaultAsync(token => token.TokenHash == tokenHash, cancellation);

        await transaction.CommitAsync(cancellationToken);

        if (consumedRows == 1 && entry is not null)
        {
            return new TokenConsumptionResult(true, entry.ClusterId, entry.Label, string.Empty);
        }

        if (entry is null)
        {
            return new TokenConsumptionResult(false, string.Empty, null, "Join token is invalid.");
        }

        if (entry.ConsumedAt is not null)
        {
            return new TokenConsumptionResult(false, string.Empty, null, "Join token has already been used.");
        }

        return new TokenConsumptionResult(false, string.Empty, null, "Join token has expired.");
    }

    public async Task RecordEnrollmentAsync(
        string clusterId,
        string hostname,
        string agentVersion,
        string certificateSerial,
        DateTimeOffset certificateExpiresAt,
        string? label = null,
        CancellationToken cancellationToken = default,
        string? certificateIssuerFingerprint = null,
        IEnumerable<string>? trustedCaFingerprints = null)
    {
        context.RemoteAgents.Add(new RemoteAgent
        {
            ClusterId = clusterId,
            Label = Truncate(label),
            Hostname = Truncate(hostname) ?? string.Empty,
            AgentVersion = Truncate(agentVersion) ?? string.Empty,
            ImageDigest = string.Empty,
            CertificateSerial = certificateSerial,
            CertificateExpiresAt = certificateExpiresAt.ToUnixTimeMilliseconds(),
            CertificateIssuerFingerprint = NormalizeFingerprint(certificateIssuerFingerprint),
            TrustedCaFingerprints = FormatFingerprintList(trustedCaFingerprints),
            EnrolledAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });

        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> RenewCertificateAsync(
        string clusterId,
        string currentSerial,
        string newSerial,
        DateTimeOffset newExpiresAt,
        CancellationToken cancellationToken = default,
        string? newIssuerFingerprint = null)
    {
        var newExpiresMs = newExpiresAt.ToUnixTimeMilliseconds();
        var normalizedIssuer = NormalizeFingerprint(newIssuerFingerprint);
        // Keep the active CertificateSerial valid until the agent authenticates with the renewed
        // certificate, so a dropped Renew response or crash before saving never locks the agent out.
        var updated = await context.Database.ExecuteSqlAsync(
            $"UPDATE RemoteAgents SET PendingCertificateSerial = {newSerial}, PendingCertificateExpiresAt = {newExpiresMs}, PendingCertificateIssuerFingerprint = {normalizedIssuer} WHERE ClusterId = {clusterId} AND RevokedAt IS NULL AND (CertificateSerial = {currentSerial} OR PendingCertificateSerial = {currentSerial})",
            cancellationToken);
        return updated == 1;
    }

    public async Task<bool> ActivateCertificateAsync(
        string clusterId,
        string certificateSerial,
        CancellationToken cancellationToken = default,
        string? certificateIssuerFingerprint = null)
    {
        var normalizedIssuer = NormalizeFingerprint(certificateIssuerFingerprint);
        var connection = context.Database.GetDbConnection();
        var openedHere = connection.State != ConnectionState.Open;
        if (openedHere)
        {
            await context.Database.OpenConnectionAsync(cancellationToken);
        }

        try
        {
            await using var sqliteTx = connection is SqliteConnection sqliteConnection
                ? sqliteConnection.BeginTransaction(deferred: false)
                : null;
            await using var efTx = sqliteTx is not null
                ? await context.Database.UseTransactionAsync(sqliteTx, cancellationToken)
                : await context.Database.BeginTransactionAsync(cancellationToken);

            // Atomically promote the pending renewed certificate if it matches, then verify
            // that certificateSerial is the currently active serial for a non-revoked agent.
            await context.Database.ExecuteSqlAsync(
                $"UPDATE RemoteAgents SET CertificateSerial = PendingCertificateSerial, CertificateExpiresAt = COALESCE(PendingCertificateExpiresAt, CertificateExpiresAt), CertificateIssuerFingerprint = COALESCE(PendingCertificateIssuerFingerprint, {normalizedIssuer}, CertificateIssuerFingerprint), PendingCertificateSerial = NULL, PendingCertificateExpiresAt = NULL, PendingCertificateIssuerFingerprint = NULL WHERE ClusterId = {clusterId} AND RevokedAt IS NULL AND PendingCertificateSerial = {certificateSerial}",
                cancellationToken);

            if (normalizedIssuer is not null)
            {
                await context.Database.ExecuteSqlAsync(
                    $"UPDATE RemoteAgents SET CertificateIssuerFingerprint = {normalizedIssuer} WHERE ClusterId = {clusterId} AND RevokedAt IS NULL AND CertificateSerial = {certificateSerial} AND (CertificateIssuerFingerprint IS NULL OR CertificateIssuerFingerprint <> {normalizedIssuer})",
                    cancellationToken);
            }

            var database = context;
            var id = clusterId;
            var serial = certificateSerial;
            var cancellation = cancellationToken;
            var active = await database.RemoteAgents
                .AsNoTracking()
                .AnyAsync(a => a.ClusterId == id && a.RevokedAt == null && a.CertificateSerial == serial, cancellation);

            if (sqliteTx is not null) await sqliteTx.CommitAsync(cancellationToken);
            else if (efTx is not null) await efTx.CommitAsync(cancellationToken);
            return active;
        }
        finally
        {
            if (openedHere)
            {
                await context.Database.CloseConnectionAsync();
            }
        }
    }

    public async Task UpdateTrustedCaFingerprintsAsync(
        string clusterId,
        IEnumerable<string> trustedCaFingerprints,
        CancellationToken cancellationToken = default)
    {
        var formatted = FormatFingerprintList(trustedCaFingerprints);
        if (formatted is null)
        {
            return;
        }

        await context.Database.ExecuteSqlAsync(
            $"UPDATE RemoteAgents SET TrustedCaFingerprints = {formatted} WHERE ClusterId = {clusterId} AND RevokedAt IS NULL",
            cancellationToken);
    }

    public async Task ClearTrustedCaFingerprintsAsync(
        string clusterId,
        CancellationToken cancellationToken = default)
    {
        await context.Database.ExecuteSqlAsync(
            $"UPDATE RemoteAgents SET TrustedCaFingerprints = NULL WHERE ClusterId = {clusterId} AND RevokedAt IS NULL",
            cancellationToken);
    }

    public async Task UpdateMetadataAsync(
        string clusterId,
        string hostname,
        string agentVersion,
        string imageDigest,
        string? swarmId = null,
        CancellationToken cancellationToken = default)
    {
        var database = context;
        var id = clusterId;
        var cancellation = cancellationToken;
        var existing = await database.RemoteAgents
            .FirstOrDefaultAsync(agent => agent.ClusterId == id, cancellation);

        if (existing is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(hostname))
        {
            existing.Hostname = Truncate(hostname)!;
        }

        if (!string.IsNullOrWhiteSpace(agentVersion))
        {
            existing.AgentVersion = Truncate(agentVersion)!;
        }

        if (!string.IsNullOrWhiteSpace(imageDigest))
        {
            existing.ImageDigest = Truncate(imageDigest)!;
        }

        if (!string.IsNullOrWhiteSpace(swarmId))
        {
            existing.SwarmId = swarmId;
        }

        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> OwnsSwarmAsync(string clusterId, string swarmId, CancellationToken cancellationToken = default)
    {
        var database = context;
        var id = clusterId;
        var targetSwarm = swarmId;
        var cancellation = cancellationToken;
        return await database.RemoteAgents
            .AsNoTracking()
            .AnyAsync(a => a.ClusterId == id && a.RevokedAt == null && a.SwarmId == targetSwarm, cancellation)
            && await database.LocalSwarms
                .AsNoTracking()
                .AnyAsync(s => s.Id == targetSwarm && s.IsRemote, cancellation);
    }

    public async Task<bool> ClaimSwarmAsync(string clusterId, string swarmId, CancellationToken cancellationToken = default, bool allowLocalHandover = false)
    {
        var database = context;
        var id = clusterId;
        var targetSwarm = swarmId;
        var cancellation = cancellationToken;

        // Read-only fast path: concurrent UI polling hits this without acquiring a SQLite write lock.
        if (await OwnsSwarmAsync(id, targetSwarm, cancellation))
        {
            return true;
        }

        // Use BEGIN IMMEDIATE on SQLite so concurrent writers wait on busy_timeout instead of
        // failing immediately with SQLITE_BUSY during a deferred read-to-write lock upgrade.
        var connection = context.Database.GetDbConnection();
        var openedHere = connection.State != ConnectionState.Open;
        if (openedHere)
        {
            await context.Database.OpenConnectionAsync(cancellationToken);
        }

        try
        {
            await using var sqliteTx = connection is SqliteConnection sqliteConnection
                ? sqliteConnection.BeginTransaction(deferred: false)
                : null;
            await using var efTx = sqliteTx is not null
                ? await context.Database.UseTransactionAsync(sqliteTx, cancellationToken)
                : await context.Database.BeginTransactionAsync(cancellationToken);

            var agent = await database.RemoteAgents
                .FirstOrDefaultAsync(a => a.ClusterId == id && a.RevokedAt == null, cancellation);
            if (agent is null)
            {
                return false;
            }

            if (string.Equals(agent.SwarmId, targetSwarm, StringComparison.Ordinal))
            {
                await context.Database.ExecuteSqlAsync(
                    $"INSERT INTO LocalSwarms (Id, IsRemote) VALUES ({targetSwarm}, 1) ON CONFLICT (Id) DO NOTHING",
                    cancellationToken);
                await context.Database.ExecuteSqlAsync(
                    $"UPDATE ApplicationDeployments SET ClusterId = {id} WHERE SwarmId = {targetSwarm} AND (Status = 'deploying' OR RecoveryStatus = 'recovering') AND (ClusterId IS NULL OR ClusterId <> {id})",
                    cancellationToken);
                if (sqliteTx is not null) await sqliteTx.CommitAsync(cancellationToken);
                else if (efTx is not null) await efTx.CommitAsync(cancellationToken);
                return true;
            }

            var claimedByOtherActiveRemote = await database.RemoteAgents
                .AsNoTracking()
                .AnyAsync(a => a.ClusterId != id && a.SwarmId == targetSwarm && a.RevokedAt == null, cancellation);
            if (claimedByOtherActiveRemote)
            {
                return false;
            }

            // Block claiming a Swarm marked as local unless an explicit replacement-host handover was verified.
            // Previously remote-owned Swarms whose agent was revoked/removed can always be reclaimed by a new agent.
            var ownedByLocalCluster = await database.LocalSwarms
                .AsNoTracking()
                .AnyAsync(s => s.Id == targetSwarm && !s.IsRemote, cancellation);
            if (ownedByLocalCluster && !allowLocalHandover)
            {
                return false;
            }

            try
            {
                agent.SwarmId = targetSwarm;
                await context.SaveChangesAsync(cancellationToken);
                await context.Database.ExecuteSqlAsync(
                    $"INSERT INTO LocalSwarms (Id, IsRemote) VALUES ({targetSwarm}, 1) ON CONFLICT (Id) DO UPDATE SET IsRemote = 1",
                    cancellationToken);
                await context.Database.ExecuteSqlAsync(
                    $"UPDATE ApplicationDeployments SET ClusterId = {id} WHERE SwarmId = {targetSwarm} AND (Status = 'deploying' OR RecoveryStatus = 'recovering') AND (ClusterId IS NULL OR ClusterId <> {id})",
                    cancellationToken);
                if (sqliteTx is not null) await sqliteTx.CommitAsync(cancellationToken);
                else if (efTx is not null) await efTx.CommitAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqliteException { SqliteErrorCode: 19 })
            {
                if (sqliteTx is not null) await sqliteTx.RollbackAsync(cancellationToken);
                else if (efTx is not null) await efTx.RollbackAsync(cancellationToken);
                return false;
            }
        }
        finally
        {
            if (openedHere)
            {
                await context.Database.CloseConnectionAsync();
            }
        }
    }

    public async Task<bool> IsSwarmOwnedByRemoteAsync(string swarmId, CancellationToken cancellationToken = default)
    {
        var database = context;
        var targetSwarm = swarmId;
        var cancellation = cancellationToken;
        return await database.LocalSwarms
            .AsNoTracking()
            .AnyAsync(s => s.Id == targetSwarm && s.IsRemote, cancellation);
    }

    public async Task<bool> RevokeClusterAsync(string clusterId, CancellationToken cancellationToken = default)
    {
        var database = context;
        var id = clusterId;
        var cancellation = cancellationToken;
        var exists = await database.RemoteAgents
            .AsNoTracking()
            .AnyAsync(agent => agent.ClusterId == id, cancellation);
        if (!exists)
        {
            return false;
        }

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await context.Database.ExecuteSqlAsync(
            $"UPDATE RemoteAgents SET RevokedAt = {nowMs} WHERE ClusterId = {clusterId} AND RevokedAt IS NULL",
            cancellationToken);
        return true;
    }

    public async Task<bool> DeleteRevokedAsync(string clusterId, CancellationToken cancellationToken = default)
    {
        var deleted = await context.Database.ExecuteSqlAsync(
            $"DELETE FROM RemoteAgents WHERE ClusterId = {clusterId} AND RevokedAt IS NOT NULL",
            cancellationToken);
        return deleted > 0;
    }

    public async Task<bool> IsActiveCertificateAsync(
        string clusterId,
        string certificateSerial,
        CancellationToken cancellationToken = default)
    {
        var database = context;
        var id = clusterId;
        var serial = certificateSerial;
        var cancellation = cancellationToken;
        return await database.RemoteAgents
            .AsNoTracking()
            .AnyAsync(agent =>
                agent.ClusterId == id &&
                agent.RevokedAt == null &&
                (agent.CertificateSerial == serial || agent.PendingCertificateSerial == serial),
                cancellation);
    }

    public async Task<bool> IsRevokedAsync(string clusterId, CancellationToken cancellationToken = default)
    {
        var database = context;
        var id = clusterId;
        var cancellation = cancellationToken;
        return await database.RemoteAgents
            .AsNoTracking()
            .AnyAsync(agent => agent.ClusterId == id && agent.RevokedAt != null, cancellation);
    }

    public async Task<IReadOnlyList<RemoteAgent>> ListEnrolledAsync(CancellationToken cancellationToken = default)
    {
        var database = context;
        var cancellation = cancellationToken;
        return await database.RemoteAgents
            .AsNoTracking()
            .OrderBy(agent => agent.EnrolledAt)
            .ToListAsync(cancellation);
    }

    private static string? NormalizeFingerprint(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Replace(":", string.Empty, StringComparison.Ordinal).Trim().ToLowerInvariant();
        if (normalized.Length != 64 || !normalized.All(Uri.IsHexDigit))
        {
            return null;
        }

        return normalized;
    }

    private static string? FormatFingerprintList(IEnumerable<string>? values)
    {
        if (values is null)
        {
            return null;
        }

        var normalized = values
            .Select(NormalizeFingerprint)
            .Where(static fp => fp is not null)
            .Select(static fp => fp!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static fp => fp, StringComparer.Ordinal)
            .Take(8)
            .ToArray();

        return normalized.Length == 0 ? null : string.Join(",", normalized);
    }

    private static string? Truncate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= MaxMetadataLength ? trimmed : trimmed[..MaxMetadataLength];
    }

    private static string HashToken(string rawToken) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));
}
