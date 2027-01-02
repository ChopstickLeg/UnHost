using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Unhost.Application.Models.Database;
using Unhost.Database;

namespace Unhost.Tests.Integration;

[Trait("Category", "Integration")]
public sealed class DatabaseTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "unhost-database-tests", Guid.NewGuid().ToString("N"));
    private string ConnectionString => new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "state.db"), Pooling = false }.ToString();

    public DatabaseTests() => Directory.CreateDirectory(directory);

    private UnhostDbContext NewContext() => new(new DbContextOptionsBuilder<UnhostDbContext>().UseSqlite(ConnectionString).Options);

    [Fact]
    public async Task Migrations_UpgradeFromIdentitySchemaWithoutLosingOperatorData()
    {
        using (var legacyConnection = new SqliteConnection(ConnectionString))
        {
            legacyConnection.Open();
            using var initializeSchema = legacyConnection.CreateCommand();
            using var originalSchema = typeof(SqliteMigrations).Assembly.GetManifestResourceStream(
                "Unhost.Database.Migrations.Sql.20261118021924_InitialCreate.sql")!;
            using var reader = new StreamReader(originalSchema);
            initializeSchema.CommandText = await reader.ReadToEndAsync();
            await initializeSchema.ExecuteNonQueryAsync();
        }
        await using (var context = NewContext())
        {
            context.Operators.Add(new OperatorUser { Id = "retained", Email = "retained@example.com" });
            await context.SaveChangesAsync();
        }

        SqliteMigrations.Apply(ConnectionString);
        SqliteMigrations.Apply(ConnectionString);

        await using var reopened = NewContext();
        Assert.Equal("retained@example.com", (await reopened.Operators.SingleAsync()).Email);
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM __EFMigrationsHistory";
        Assert.Equal(15L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'InternalRegistrySettings'";
        Assert.Equal(1L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'SwarmVolumes'";
        Assert.Equal(1L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'BackupLocations'";
        Assert.Equal(1L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'OperatorUserApiKeys'";
        Assert.Equal(1L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'GitHubApps'";
        Assert.Equal(1L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'GitHubAppInstallations'";
        Assert.Equal(1L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'GitHubManifestSessions'";
        Assert.Equal(1L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'GitHubWebhookDeliveries'";
        Assert.Equal(1L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'GitHubWebhookDeliveryDispatches'";
        Assert.Equal(1L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'IX_OperatorUserApiKeys_KeyHash'";
        Assert.Equal(1L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'IX_SwarmApplications_SwarmId_IntentId'";
        Assert.Equal(1L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'IX_SwarmApplications_SwarmId_ServiceId'";
        Assert.Equal(1L, command.ExecuteScalar());
        command.CommandText = "PRAGMA journal_mode";
        Assert.Equal("wal", Convert.ToString(command.ExecuteScalar())?.ToLowerInvariant());
    }

    [Fact]
    public void Migrations_RejectUnknownHistoryWithoutChangingIt()
    {
        SqliteMigrations.Apply(ConnectionString);
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE __EFMigrationsHistory SET MigrationId = '20990101000000_Unknown'
            WHERE MigrationId = (SELECT MAX(MigrationId) FROM __EFMigrationsHistory)
            """;
        command.ExecuteNonQuery();

        Assert.Throws<InvalidOperationException>(() => SqliteMigrations.Apply(ConnectionString));

        command.CommandText = "SELECT COUNT(*) FROM __EFMigrationsHistory WHERE MigrationId = '20990101000000_Unknown'";
        Assert.Equal(1L, command.ExecuteScalar());
    }

    [Fact]
    public async Task Store_StaleUpdateAndDeleteCannotOverwriteANewerPassword()
    {
        SqliteMigrations.Apply(ConnectionString);
        await using var first = NewContext();
        var store = new EfOperatorStore(first, new IdentityErrorDescriber());
        Assert.True((await store.CreateAsync(new OperatorUser
        {
            Id = "operator",
            NormalizedUserName = "OPERATOR",
            NormalizedEmail = "OPERATOR@EXAMPLE.COM",
            PasswordHash = "old-hash",
            ConcurrencyStamp = "initial"
        }, default)).Succeeded);
        await using var second = NewContext();
        var staleStore = new EfOperatorStore(second, new IdentityErrorDescriber());
        var stale = (await staleStore.FindByEmailAsync("OPERATOR@EXAMPLE.COM", default))!;
        var current = (await store.FindByNameAsync("OPERATOR", default))!;
        current.PasswordHash = "new-hash";
        Assert.True((await store.UpdateAsync(current, default)).Succeeded);

        stale.PasswordHash = "stale-hash";
        Assert.False((await staleStore.UpdateAsync(stale, default)).Succeeded);
        Assert.False((await staleStore.DeleteAsync(stale, default)).Succeeded);

        await using var verification = NewContext();
        Assert.Equal("new-hash", (await verification.Operators.SingleAsync()).PasswordHash);
        Assert.True((await store.DeleteAsync(current, default)).Succeeded);
        Assert.False(await store.Any(default));
    }

    [Fact]
    public async Task AgentEnrollmentStore_PersistsTokensEnrollmentsAndRevocation()
    {
        SqliteMigrations.Apply(ConnectionString);

        string tokenValue;
        string clusterId;
        await using (var context = NewContext())
        {
            var store = new AgentEnrollmentStore(context);
            var issued = await store.CreateTokenAsync(label: "prod-eu");
            tokenValue = issued.Token;
            clusterId = issued.ClusterId;

            var expired = await store.CreateTokenAsync(label: "expired", ttl: TimeSpan.FromSeconds(-5));
            var expiredResult = await store.TryConsumeTokenAsync(expired.Token);
            Assert.False(expiredResult.Succeeded);
            Assert.Contains("expired", expiredResult.FailureReason, StringComparison.OrdinalIgnoreCase);
        }

        await using (var context = NewContext())
        {
            var store = new AgentEnrollmentStore(context);
            var consumed = await store.TryConsumeTokenAsync(tokenValue);
            Assert.True(consumed.Succeeded);
            Assert.Equal(clusterId, consumed.ClusterId);
            Assert.Equal("prod-eu", consumed.Label);

            var reused = await store.TryConsumeTokenAsync(tokenValue);
            Assert.False(reused.Succeeded);
            Assert.Contains("already been used", reused.FailureReason, StringComparison.OrdinalIgnoreCase);

            await store.RecordEnrollmentAsync(
                clusterId,
                "eu-node-1",
                "0.1.0",
                "SERIAL123",
                DateTimeOffset.UtcNow.AddDays(90),
                consumed.Label);
            await store.UpdateMetadataAsync(clusterId, "eu-node-1", "0.2.0", "sha256:abc", swarmId: "swarm-eu-1");
        }

        await using (var reopened = NewContext())
        {
            var store = new AgentEnrollmentStore(reopened);
            var agents = await store.ListEnrolledAsync();
            var agent = Assert.Single(agents);
            Assert.Equal(clusterId, agent.ClusterId);
            Assert.Equal("prod-eu", agent.Label);
            Assert.Equal("swarm-eu-1", agent.SwarmId);
            Assert.Equal("0.2.0", agent.AgentVersion);
            Assert.Equal("sha256:abc", agent.ImageDigest);
            Assert.False(await store.IsRevokedAsync(clusterId));
            Assert.True(await store.IsActiveCertificateAsync(clusterId, "SERIAL123"));
            Assert.False(await store.IsActiveCertificateAsync(clusterId, "WRONG-SERIAL"));
            Assert.False(await store.IsActiveCertificateAsync("missing-cluster", "SERIAL123"));

            // Swarm ownership binding: once claimed by this agent, another cluster cannot steal it.
            Assert.True(await store.ClaimSwarmAsync(clusterId, "swarm-eu-1"));
            Assert.True(await store.IsSwarmOwnedByRemoteAsync("swarm-eu-1"));

            // Seed an active deployment under the initial enrollment, then verify reclaiming the Swarm under
            // a replacement agent rebinds monitoring to the new ClusterId.
            var deploymentStore = new ApplicationDeploymentStore(reopened);
            deploymentStore.Add(new Unhost.Application.Models.Database.ApplicationDeployment
            {
                Id = "dep-rebind-1",
                SwarmId = "swarm-eu-1",
                ApplicationName = "web",
                IntentId = "intent-rebind",
                ClusterId = clusterId,
                ConfigVersion = 1,
                Trigger = "deploy",
                Status = "deploying",
                RecoveryStatus = "none",
                SpecSnapshotJson = "{}",
                DesiredReplicas = 1,
                CreatedAt = 1700000000000
            });
            await deploymentStore.SaveAsync(CancellationToken.None);

            Assert.True(await store.RevokeClusterAsync(clusterId));
            Assert.True(await store.IsRevokedAsync(clusterId));
            Assert.False(await store.IsActiveCertificateAsync(clusterId, "SERIAL123"));
            Assert.True(await store.RevokeClusterAsync(clusterId)); // Idempotent revoke.
            Assert.True(await store.DeleteRevokedAsync(clusterId));
            Assert.Empty(await store.ListEnrolledAsync());

            // A replacement agent can reclaim a previously remote-owned Swarm after revoke + delete.
            var replacement = await store.CreateTokenAsync("prod-eu-replacement");
            var consumedReplacement = await store.TryConsumeTokenAsync(replacement.Token);
            Assert.True(consumedReplacement.Succeeded);
            await store.RecordEnrollmentAsync(
                replacement.ClusterId,
                "eu-node-2",
                "0.2.1",
                "SERIAL456",
                DateTimeOffset.UtcNow.AddDays(90),
                consumedReplacement.Label);
            Assert.True(await store.ClaimSwarmAsync(replacement.ClusterId, "swarm-eu-1"));
            var activeClusters = await deploymentStore.ListActiveClusterIdsAsync(CancellationToken.None);
            Assert.Contains(replacement.ClusterId, activeClusters);
            reopened.ChangeTracker.Clear();
            var rebound = await deploymentStore.FindAsync("dep-rebind-1", CancellationToken.None);
            Assert.Equal(replacement.ClusterId, rebound!.ClusterId);

            // A second active remote agent cannot steal an actively owned Swarm.
            var competing = await store.CreateTokenAsync("competing");
            await store.TryConsumeTokenAsync(competing.Token);
            await store.RecordEnrollmentAsync(
                competing.ClusterId,
                "eu-node-3",
                "0.2.1",
                "SERIAL789",
                DateTimeOffset.UtcNow.AddDays(90));
            Assert.False(await store.ClaimSwarmAsync(competing.ClusterId, "swarm-eu-1"));

            // A local control-plane Swarm cannot be claimed by a remote agent, and local queries exclude remote swarms.
            var localStore = new LocalSwarmStore(reopened);
            Assert.False(await localStore.ContainsAsync("swarm-eu-1", CancellationToken.None, isRemote: false));
            Assert.True(await localStore.ContainsAsync("swarm-eu-1", CancellationToken.None, isRemote: true));
            await localStore.RegisterAsync("swarm-local-1", CancellationToken.None);
            Assert.True(await localStore.ContainsAsync("swarm-local-1", CancellationToken.None, isRemote: false));
            Assert.False(await store.ClaimSwarmAsync(competing.ClusterId, "swarm-local-1"));

            // Recoverable renewal keeps the old serial valid until the new serial authenticates.
            Assert.True(await store.RenewCertificateAsync(
                replacement.ClusterId,
                "SERIAL456",
                "SERIAL456-NEW",
                DateTimeOffset.UtcNow.AddDays(90)));
            Assert.True(await store.IsActiveCertificateAsync(replacement.ClusterId, "SERIAL456"));
            Assert.True(await store.IsActiveCertificateAsync(replacement.ClusterId, "SERIAL456-NEW"));

            await store.ActivateCertificateAsync(replacement.ClusterId, "SERIAL456-NEW");
            Assert.False(await store.IsActiveCertificateAsync(replacement.ClusterId, "SERIAL456"));
            Assert.True(await store.IsActiveCertificateAsync(replacement.ClusterId, "SERIAL456-NEW"));

            // Concurrent polling calls to ClaimSwarmAsync must not fail with SQLITE_BUSY.
            var concurrentResults = await Task.WhenAll(Enumerable.Range(0, 16).Select(async _ =>
            {
                await using var ctx = NewContext();
                var concurrentStore = new AgentEnrollmentStore(ctx);
                return await concurrentStore.ClaimSwarmAsync(replacement.ClusterId, "swarm-eu-1");
            }));
            Assert.All(concurrentResults, Assert.True);

            // Contested first-claim write path: 16 parallel claims for the same agent on a fresh unclaimed swarm.
            var sameAgentBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sameAgentTasks = Enumerable.Range(0, 16).Select(async _ =>
            {
                await sameAgentBarrier.Task;
                await using var ctx = NewContext();
                var concurrentStore = new AgentEnrollmentStore(ctx);
                return await concurrentStore.ClaimSwarmAsync(competing.ClusterId, "swarm-race-same");
            }).ToArray();
            sameAgentBarrier.SetResult();
            Assert.All(await Task.WhenAll(sameAgentTasks), Assert.True);

            // Contested competing-agent race on a fresh unclaimed swarm: exactly one agent must win.
            var racers = new List<string>();
            for (var i = 0; i < 4; i++)
            {
                var racerToken = await store.CreateTokenAsync($"racer-{i}");
                await store.TryConsumeTokenAsync(racerToken.Token);
                await store.RecordEnrollmentAsync(
                    racerToken.ClusterId,
                    $"racer-node-{i}",
                    "0.2.1",
                    $"RACER-SERIAL-{i}",
                    DateTimeOffset.UtcNow.AddDays(90));
                racers.Add(racerToken.ClusterId);
            }

            var competeBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var competeTasks = racers.Select(async racerId =>
            {
                await competeBarrier.Task;
                await using var ctx = NewContext();
                var concurrentStore = new AgentEnrollmentStore(ctx);
                return await concurrentStore.ClaimSwarmAsync(racerId, "swarm-race-compete");
            }).ToArray();
            competeBarrier.SetResult();
            var competeResults = await Task.WhenAll(competeTasks);
            Assert.Single(competeResults, won => won);
        }
    }

    [Fact]
    public async Task OperatorApiKeyStore_PersistsRevokesTouchesAndCascadesOnUserDelete()
    {
        SqliteMigrations.Apply(ConnectionString);
        await using (var context = NewContext())
        {
            context.Operators.Add(new OperatorUser
            {
                Id = "op-1",
                UserName = "op@example.com",
                Email = "op@example.com"
            });
            await context.SaveChangesAsync();
        }

        string keyId;
        string rawToken;
        await using (var context = NewContext())
        {
            var keys = new Unhost.Application.OperatorApiKeys(new OperatorApiKeyStore(context));
            var created = await keys.CreateAsync("op-1", new("CI Reader", "read", 30));
            keyId = created.Key.Id;
            rawToken = created.Token;
            Assert.StartsWith("unhost_", rawToken, StringComparison.Ordinal);
            Assert.Equal("active", created.Key.Status);
            Assert.Equal("read", created.Key.Scope);
            Assert.NotNull(created.Key.ExpiresAt);

            var validated = await keys.ValidateTokenAsync(rawToken);
            Assert.NotNull(validated);
            Assert.Equal(keyId, validated.KeyId);
            Assert.Equal("op@example.com", validated.UserEmail);

            // Active key cannot be deleted until revoked.
            await Assert.ThrowsAsync<Unhost.Application.ApplicationProblem>(() => keys.DeleteAsync("op-1", keyId));

            await keys.TouchLastUsedAsync(keyId, force: true);
            var listed = await keys.ListAsync("op-1");
            Assert.Single(listed);
            Assert.NotNull(listed[0].LastUsedAt);

            // Monotonic guard: an older timestamp must not move LastUsedAt backward.
            var recordedMs = listed[0].LastUsedAt!.Value.ToUnixTimeMilliseconds();
            await new OperatorApiKeyStore(context).TouchLastUsedAsync(keyId, recordedMs - 10_000, minIntervalMs: 0);
            var afterOlderTouch = await keys.ListAsync("op-1");
            Assert.Equal(recordedMs, afterOlderTouch[0].LastUsedAt!.Value.ToUnixTimeMilliseconds());

            var revoked = await keys.RevokeAsync("op-1", keyId);
            Assert.Equal("revoked", revoked.Status);
            Assert.NotNull(revoked.RevokedAt);
            Assert.Null(await keys.ValidateTokenAsync(rawToken));

            await keys.DeleteAsync("op-1", keyId);
            Assert.Empty(await keys.ListAsync("op-1"));
        }
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
