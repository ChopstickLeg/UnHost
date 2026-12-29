using System.Collections.Concurrent;
using Google.Protobuf;
using Unhost.Agent.V1;
using Unhost.Application;
using Unhost.Application.Models.Database;

namespace Unhost.API.Agents;

public sealed record AgentPkiAgentStatus(
    string ClusterId,
    string? Label,
    string Hostname,
    bool Connected,
    bool SupportsTrustBundleSync,
    bool HasStagedCa,
    bool UsingActiveCa,
    DateTimeOffset CertificateExpiresAt,
    string? CertificateIssuerFingerprintSha256,
    IReadOnlyList<string> TrustedCaFingerprints);

public sealed record AgentPkiOverview(
    AgentPkiSnapshot Snapshot,
    IReadOnlyList<AgentPkiAgentStatus> Agents,
    bool ReadyToPromote,
    bool ReadyToRetire);

public sealed class AgentPkiCoordinator(
    AgentCertificateAuthority ca,
    AgentSessionRegistry sessions,
    IServiceScopeFactory scopeFactory,
    ILogger<AgentPkiCoordinator> logger,
    ApplicationMutationGate? mutationGate = null)
{
    private static readonly TimeSpan PushTimeout = TimeSpan.FromSeconds(10);
    private readonly SemaphoreSlim _fallbackGate = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sessionPushLocks = new(StringComparer.Ordinal);
    private SemaphoreSlim RotationGate => mutationGate?.AgentPkiGate ?? _fallbackGate;

    public async Task<AgentPkiOverview> GetOverviewAsync(CancellationToken cancellationToken)
    {
        var snapshot = ca.GetSnapshot();
        var connected = sessions.ListConnected().ToDictionary(s => s.ClusterId, StringComparer.Ordinal);

        IReadOnlyList<RemoteAgent> enrolled;
        using (var scope = scopeFactory.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
            enrolled = await store.ListEnrolledAsync(cancellationToken);
        }

        var activeAgents = enrolled.Where(a => a.RevokedAt is null).ToList();
        var statuses = new List<AgentPkiAgentStatus>(activeAgents.Count);

        foreach (var record in activeAgents)
        {
            connected.TryGetValue(record.ClusterId, out var session);
            var persistedFingerprints = ParseFingerprintList(record.TrustedCaFingerprints);

            // If a connected agent has sent Hello, its live session report is authoritative:
            // a downgraded/legacy agent reporting an empty list must never inherit stale persisted fingerprints.
            var sessionConfirmedLegacy = session is not null && session.HelloReceived && !session.SupportsTrustBundleSync;
            IReadOnlyList<string> effectiveFingerprints = sessionConfirmedLegacy
                ? []
                : session is not null && session.TrustedCaFingerprints.Count > 0
                    ? session.TrustedCaFingerprints
                    : persistedFingerprints;

            var supportsTrustBundleSync = session is not null && session.HelloReceived
                ? session.SupportsTrustBundleSync
                : persistedFingerprints.Count > 0;

            var effectiveIssuer = !string.IsNullOrWhiteSpace(session?.ClientCertIssuerFingerprint)
                ? session.ClientCertIssuerFingerprint
                : record.CertificateIssuerFingerprint;

            var hasStagedCa = supportsTrustBundleSync &&
                              snapshot.NextCaFingerprintSha256 is not null &&
                              effectiveFingerprints.Contains(snapshot.NextCaFingerprintSha256, StringComparer.Ordinal);
            var usingActiveCa = string.Equals(effectiveIssuer, snapshot.ActiveCaFingerprintSha256, StringComparison.Ordinal);

            statuses.Add(new AgentPkiAgentStatus(
                ClusterId: record.ClusterId,
                Label: record.Label,
                Hostname: !string.IsNullOrWhiteSpace(session?.Hostname) ? session.Hostname : record.Hostname,
                Connected: session is not null,
                SupportsTrustBundleSync: supportsTrustBundleSync,
                HasStagedCa: hasStagedCa,
                UsingActiveCa: usingActiveCa,
                CertificateExpiresAt: DateTimeOffset.FromUnixTimeMilliseconds(record.CertificateExpiresAt),
                CertificateIssuerFingerprintSha256: effectiveIssuer,
                TrustedCaFingerprints: effectiveFingerprints));
        }

        var readyToPromote = snapshot.RotationPhase == AgentCaRotationPhase.Staged &&
                             statuses.All(a => a.HasStagedCa);
        var readyToRetire = snapshot.RotationPhase == AgentCaRotationPhase.Transitioning &&
                            statuses.All(a => a.UsingActiveCa);

        return new AgentPkiOverview(snapshot, statuses, readyToPromote, readyToRetire);
    }

    public async Task<AgentPkiOverview> RenewServerCertificateAsync(bool force, CancellationToken cancellationToken)
    {
        await RotationGate.WaitAsync(cancellationToken);
        try
        {
            if (ca.RenewServerCertificateIfNeeded(force))
            {
                var snap = ca.GetSnapshot();
                logger.LogInformation(
                    "Rotated control-plane gRPC server TLS certificate (serial={Serial}, expires={ExpiresAt:O}).",
                    snap.ServerCertificateSerial,
                    snap.ServerCertificateExpiresAt);
            }
        }
        finally
        {
            RotationGate.Release();
        }

        return await GetOverviewAsync(cancellationToken);
    }

    public async Task<AgentPkiOverview> StageNextCaAsync(CancellationToken cancellationToken)
    {
        await RotationGate.WaitAsync(cancellationToken);
        try
        {
            var staged = ca.StageNextCa();
            var snap = ca.GetSnapshot();
            if (staged)
            {
                logger.LogInformation(
                    "Staged next root CA {NextFingerprint} alongside active CA {ActiveFingerprint}.",
                    snap.NextCaFingerprintSha256,
                    snap.ActiveCaFingerprintSha256);
            }
        }
        finally
        {
            RotationGate.Release();
        }

        await PushTrustBundleToConnectedAgentsAsync(requestRenewalWhenNeeded: false, cancellationToken);
        return await GetOverviewAsync(cancellationToken);
    }

    public async Task<AgentPkiOverview> PromoteNextCaAsync(bool force, CancellationToken cancellationToken)
    {
        // Give any connected agents that haven't synced yet a chance to acknowledge outside the rotation gate.
        if (!force && ca.RotationPhase == AgentCaRotationPhase.Staged)
        {
            await PushTrustBundleToConnectedAgentsAsync(requestRenewalWhenNeeded: false, cancellationToken);
        }

        await RotationGate.WaitAsync(cancellationToken);
        try
        {
            if (ca.RotationPhase != AgentCaRotationPhase.Staged)
            {
                throw new InvalidOperationException("No staged next CA is present. Stage a new CA before promoting.");
            }

            if (!force)
            {
                var overview = await GetOverviewAsync(cancellationToken);
                var unsynced = overview.Agents.Where(a => !a.HasStagedCa).Select(a => a.Label ?? a.ClusterId).ToArray();
                if (unsynced.Length > 0)
                {
                    throw new AgentPkiRotationBlockedException(
                        $"Cannot promote the staged CA yet because {unsynced.Length} active agent(s) have not confirmed the dual-CA trust bundle: {string.Join(", ", unsynced)}. Wait for them to connect/upgrade or pass force=true.");
                }
            }

            ca.PromoteNextCa();
            var snap = ca.GetSnapshot();
            logger.LogInformation(
                "Promoted new active root CA {ActiveFingerprint} (previous CA {PreviousFingerprint} retained for transition) and rotated server certificate {ServerSerial}.",
                snap.ActiveCaFingerprintSha256,
                snap.PreviousCaFingerprintSha256,
                snap.ServerCertificateSerial);
        }
        finally
        {
            RotationGate.Release();
        }

        await PushTrustBundleToConnectedAgentsAsync(requestRenewalWhenNeeded: true, cancellationToken);
        return await GetOverviewAsync(cancellationToken);
    }

    public async Task<AgentPkiOverview> RetirePreviousCaAsync(bool force, CancellationToken cancellationToken)
    {
        await RotationGate.WaitAsync(cancellationToken);
        try
        {
            if (ca.RotationPhase != AgentCaRotationPhase.Transitioning)
            {
                throw new InvalidOperationException("No previous CA is active in a transition phase.");
            }

            if (!force)
            {
                var overview = await GetOverviewAsync(cancellationToken);
                var unrenewed = overview.Agents.Where(a => !a.UsingActiveCa).Select(a => a.Label ?? a.ClusterId).ToArray();
                if (unrenewed.Length > 0)
                {
                    throw new AgentPkiRotationBlockedException(
                        $"Cannot retire the previous CA yet because {unrenewed.Length} active agent(s) still authenticate with the previous CA: {string.Join(", ", unrenewed)}. Wait for them to renew or pass force=true.");
                }
            }

            ca.RetirePreviousCa();
            var snap = ca.GetSnapshot();
            logger.LogInformation(
                "Retired previous root CA; control plane now trusts only active CA {ActiveFingerprint}.",
                snap.ActiveCaFingerprintSha256);
        }
        finally
        {
            RotationGate.Release();
        }

        await PushTrustBundleToConnectedAgentsAsync(requestRenewalWhenNeeded: false, cancellationToken);
        return await GetOverviewAsync(cancellationToken);
    }

    public async Task SyncSessionAsync(AgentSession session, CancellationToken cancellationToken)
    {
        // Do not block for 10s sending UpdateTrustBundle to a legacy agent that reported no CA fingerprints in Hello.
        if (session.HelloReceived && !session.SupportsTrustBundleSync)
        {
            var snapshot = ca.GetSnapshot();
            if (!SessionBundleMatches(session, snapshot) || NeedsClientCertRenewal(session, snapshot))
            {
                logger.LogWarning(
                    "Connected agent {ClusterId} did not report trusted CA fingerprints in Hello; upgrade the agent before rotating the root CA.",
                    session.ClusterId);
            }
            return;
        }

        await PushTrustBundleToSessionAsync(session, requestRenewalWhenNeeded: true, cancellationToken);
    }

    public async Task RunMaintenanceTickAsync(CancellationToken cancellationToken)
    {
        // 1. Renew server TLS certificate if within the 30-day renewal window (or issuer mismatch).
        //    Isolate failures so a near-expiry CA never blocks Phase 2 (CA rotation) from progressing.
        if (ca.NeedsServerCertificateRenewal())
        {
            try
            {
                await RenewServerCertificateAsync(force: false, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Server TLS certificate renewal did not complete; continuing with CA rotation checks.");
            }
        }

        // 2. Drive automatic root CA rotation when the active CA enters its renewal window,
        //    or continue converging any in-progress rotation phase.
        var phase = ca.RotationPhase;
        if (phase == AgentCaRotationPhase.Steady)
        {
            if (ca.NeedsCaRotation())
            {
                await StageNextCaAsync(cancellationToken);
                phase = ca.RotationPhase;
            }
            else
            {
                // Prune any connected agent that still holds a stale multi-CA bundle (no-op for converged agents).
                await PushTrustBundleToConnectedAgentsAsync(requestRenewalWhenNeeded: false, cancellationToken);
                return;
            }
        }

        if (phase == AgentCaRotationPhase.Staged)
        {
            await PushTrustBundleToConnectedAgentsAsync(requestRenewalWhenNeeded: false, cancellationToken);

            // Auto-promote only when the active CA is actually due for rotation (manual staging stays under operator control).
            if (ca.NeedsCaRotation())
            {
                var overview = await GetOverviewAsync(cancellationToken);
                if (overview.ReadyToPromote)
                {
                    await PromoteNextCaAsync(force: false, cancellationToken);
                    phase = ca.RotationPhase;
                }
            }
        }

        if (phase == AgentCaRotationPhase.Transitioning)
        {
            await PushTrustBundleToConnectedAgentsAsync(requestRenewalWhenNeeded: true, cancellationToken);

            // Auto-retire when the previous CA is within its renewal window and every active agent has renewed onto the new active CA.
            if (ca.NeedsPreviousCaRetirement())
            {
                var overview = await GetOverviewAsync(cancellationToken);
                if (overview.ReadyToRetire)
                {
                    await RetirePreviousCaAsync(force: false, cancellationToken);
                }
            }
        }
    }

    private async Task PushTrustBundleToConnectedAgentsAsync(
        bool requestRenewalWhenNeeded,
        CancellationToken cancellationToken)
    {
        var connectedSessions = sessions.ListConnected();
        if (connectedSessions.Count == 0)
        {
            return;
        }

        var tasks = new List<Task>(connectedSessions.Count);
        foreach (var session in connectedSessions)
        {
            // Skip legacy agents that sent Hello without trust-bundle capability.
            if (session.HelloReceived && !session.SupportsTrustBundleSync)
            {
                continue;
            }

            tasks.Add(PushTrustBundleToSessionAsync(session, requestRenewalWhenNeeded, cancellationToken));
        }

        if (tasks.Count > 0)
        {
            await Task.WhenAll(tasks);
        }
    }

    private async Task PushTrustBundleToSessionAsync(
        AgentSession session,
        bool requestRenewalWhenNeeded,
        CancellationToken cancellationToken)
    {
        var pushLock = _sessionPushLocks.GetOrAdd(session.ClusterId, static _ => new SemaphoreSlim(1, 1));
        await pushLock.WaitAsync(cancellationToken);
        try
        {
            // Re-read the latest PKI snapshot inside the per-cluster push lock so concurrent
            // reconnect syncs, maintenance prunes, and CA phase transitions never send a stale
            // bundle out of order or overwrite newly staged trust on the agent.
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (session.DisconnectedToken.IsCancellationRequested || !sessions.IsCurrent(session.ClusterId, session))
                {
                    return;
                }

                if (session.HelloReceived && !session.SupportsTrustBundleSync)
                {
                    return;
                }

                var snapshot = ca.GetSnapshot();
                var needsRenewal = requestRenewalWhenNeeded && NeedsClientCertRenewal(session, snapshot);
                if (SessionBundleMatches(session, snapshot) && !needsRenewal)
                {
                    return;
                }

                var reply = await session.SendCommandAsync(new ControlMessage
                {
                    UpdateTrustBundle = new UpdateTrustBundleRequest
                    {
                        CaBundlePem = ByteString.CopyFromUtf8(snapshot.TrustBundlePem),
                        RenewClientCertificate = needsRenewal
                    }
                }, PushTimeout, cancellationToken);

                if (reply.PayloadCase == AgentMessage.PayloadOneofCase.TrustBundleAck)
                {
                    var ack = reply.TrustBundleAck;
                    if (ack.TrustedCaFingerprints.Count > 0)
                    {
                        var clusterLock = sessions.GetClusterLock(session.ClusterId);
                        await clusterLock.WaitAsync(CancellationToken.None);
                        try
                        {
                            if (sessions.IsCurrent(session.ClusterId, session))
                            {
                                session.UpdateTrustedCaFingerprints(ack.TrustedCaFingerprints);
                                using var scope = scopeFactory.CreateScope();
                                var store = scope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
                                await store.UpdateTrustedCaFingerprintsAsync(
                                    session.ClusterId,
                                    ack.TrustedCaFingerprints,
                                    CancellationToken.None);
                            }
                        }
                        finally
                        {
                            clusterLock.Release();
                        }
                    }

                    logger.LogInformation(
                        "Synchronized CA trust bundle with agent {ClusterId} (generation={Generation}, fingerprints={Count}, renewalScheduled={RenewalScheduled}).",
                        session.ClusterId,
                        snapshot.TrustBundleGeneration,
                        ack.TrustedCaFingerprints.Count,
                        ack.RenewalScheduled);

                    // If a CA phase change advanced the trust bundle generation while this RPC was in flight,
                    // immediately converge the agent to the newer generation before releasing pushLock.
                    if (ca.TrustBundleGeneration == snapshot.TrustBundleGeneration || ack.RenewalScheduled)
                    {
                        return;
                    }
                }
                else if (reply.PayloadCase == AgentMessage.PayloadOneofCase.Error)
                {
                    logger.LogWarning(
                        "Agent {ClusterId} rejected trust bundle update ({Code}): {Message}",
                        session.ClusterId,
                        reply.Error.Code,
                        reply.Error.Message);
                    return;
                }
                else
                {
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or ObjectDisposedException)
        {
            logger.LogDebug(
                "Could not push CA trust bundle to agent {ClusterId} right now ({ExceptionType}: {Message}).",
                session.ClusterId,
                ex.GetType().Name,
                ex.Message);
        }
        finally
        {
            pushLock.Release();
        }
    }

    private static bool NeedsClientCertRenewal(AgentSession session, AgentPkiSnapshot snapshot) =>
        !string.IsNullOrWhiteSpace(session.ClientCertIssuerFingerprint) &&
        !string.Equals(session.ClientCertIssuerFingerprint, snapshot.ActiveCaFingerprintSha256, StringComparison.Ordinal);

    private static bool SessionBundleMatches(AgentSession session, AgentPkiSnapshot snapshot)
    {
        var sessionFingerprints = session.TrustedCaFingerprints;
        var expectedFingerprints = snapshot.TrustedCaFingerprints
            .OrderBy(static f => f, StringComparer.Ordinal)
            .ToArray();
        return sessionFingerprints.Count == expectedFingerprints.Length &&
               sessionFingerprints.SequenceEqual(expectedFingerprints, StringComparer.Ordinal);
    }

    private static IReadOnlyList<string> ParseFingerprintList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}

public sealed class AgentPkiRotationBlockedException(string message) : InvalidOperationException(message);
