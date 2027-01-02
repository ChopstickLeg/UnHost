using System.Text;
using Unhost.Application;
using Unhost.Docker;
using Unhost.Registry;

namespace Unhost.Tests.Unit;

public sealed class InternalRegistryTests
{
    [Theory]
    // Official OpenBSD / golang.org/x/crypto/bcrypt test vectors
    [InlineData("", "$2a$06$DCq7YPn5Rq63x1Lad4cll.TV4S6ytwjjfv2EYlX8Q1J1P0cG1/7xG", false)]
    [InlineData("a", "$2a$06$m0CrhHm10qJ3lXRY.5zDGO3rS2KdeeWLuGmsfGlMfOxih58VYVfxe", true)]
    [InlineData("abc", "$2a$06$If6bvum7DFjUnE9p2uDeDu0YHzrHM6tf.iqN8.yx.jNN1ILEf7h0i", true)]
    [InlineData("abcdefghijklmnopqrstuvwxyz", "$2a$06$.rCVZVOThsIa97pEDOxvGuRRgzG64bvtJ0938xuqzv18d3ZpQhstC", true)]
    [InlineData("~!@#$%^&*()      ~!@#$%^&*()PNBFRD", "$2a$06$fPIsBO8qRqkjj273rfaOI.HtSV9jLDpTbZn782DC6/t7qT67P6FfO", true)]
    [InlineData("ππππππππ", "$2a$06$./././././././././././uV/k7rL7/C/h1p9M8sC7vN2vK5wL2b2", false)]
    public void BcryptHash_MatchesOfficialOpenBsdVectors(string password, string hash, bool expected)
    {
        Assert.Equal(expected, BcryptHash.Verify(password, hash));
    }

    [Fact]
    public void BcryptHash_RoundTripAndTruncationAndWrongPassword()
    {
        var secret = "unhost_internal_registry_secret_value_12345!";
        var hash = BcryptHash.HashPassword(secret, cost: 6);

        Assert.Equal(60, hash.Length);
        Assert.StartsWith("$2b$06$", hash, StringComparison.Ordinal);
        Assert.True(BcryptHash.Verify(secret, hash));
        Assert.False(BcryptHash.Verify(secret + "x", hash));
        Assert.False(BcryptHash.Verify(string.Empty, hash));
        Assert.False(BcryptHash.Verify(secret, "$2b$06$invalid"));

        // Passwords longer than 72 bytes are truncated at 72 bytes per bcrypt specification.
        var longPrefix = new string('A', 72);
        var longHash = BcryptHash.HashPassword(longPrefix + "tail1", cost: 4);
        Assert.True(BcryptHash.Verify(longPrefix + "tail2", longHash));
    }

    [Fact]
    public void InternalRegistryNaming_NamespacesPerClusterAndMatchesEndpoints()
    {
        var repoA = InternalRegistryNaming.BuildFullRepository("127.0.0.1:5050", "Swarm-Alpha_1", "web");
        var repoB = InternalRegistryNaming.BuildFullRepository("127.0.0.1:5050", "Swarm-Beta_2", "web");

        Assert.Equal("127.0.0.1:5050/unhost/swarm-alpha-1/web", repoA);
        Assert.Equal("127.0.0.1:5050/unhost/swarm-beta-2/web", repoB);
        Assert.NotEqual(repoA, repoB);

        Assert.True(InternalRegistryNaming.MatchesInternalRegistry(repoA, 5050, null));
        Assert.True(InternalRegistryNaming.MatchesInternalRegistry("localhost:5050/unhost/s1/web@sha256:" + new string('a', 64), 5050, null));
        Assert.False(InternalRegistryNaming.MatchesInternalRegistry("127.0.0.1:5051/unhost/s1/web", 5050, null));
        Assert.False(InternalRegistryNaming.MatchesInternalRegistry("ghcr.io/org/web", 5050, "registry.example.com"));
        Assert.True(InternalRegistryNaming.MatchesInternalRegistry("registry.example.com/unhost/s1/web@sha256:" + new string('b', 64), 5050, "registry.example.com"));

        var digest = "sha256:" + new string('c', 64);
        Assert.True(InternalRegistryNaming.TryExtractRepositoryAndDigest(
            $"registry.example.com/unhost/swarm-alpha-1/web@{digest}",
            5050,
            "registry.example.com",
            out var extractedRepo,
            out var extractedDigest));
        Assert.Equal("unhost/swarm-alpha-1/web", extractedRepo);
        Assert.Equal(digest, extractedDigest);
    }

    [Theory]
    [InlineData("/v2/", true)]
    [InlineData("/v2/unhost/swarm-1/web/manifests/sha256:abcdef", true)]
    [InlineData("/v2/unhost/swarm-1/web/blobs/sha256:abcdef?ns=test", true)]
    [InlineData("/v2/unhost/../other", false)]
    [InlineData("/v2/unhost/%2e%2e/other", false)]
    [InlineData("/v2/unhost/%2fother", false)]
    [InlineData("/v2/unhost/%5cother", false)]
    [InlineData("/v2/unhost/%00other", false)]
    [InlineData("//evil.example/v2/", false)]
    [InlineData("/api/status", false)]
    public void InternalRegistryClient_IsSafeV2Path_EnforcesStrictPathValidation(string path, bool expected)
    {
        Assert.Equal(expected, InternalRegistryClient.IsSafeV2Path(path));
    }

    [Fact]
    public void BuildSingleFileTarArchive_CreatesValidUstarArchiveWithDirectoryAndFile()
    {
        var payload = Encoding.UTF8.GetBytes("unhost:$2b$10$examplehash\n");
        using var stream = InternalRegistryManager.BuildSingleFileTarArchive("unhost-registry/htpasswd", payload);
        var bytes = stream.ToArray();

        // Expected: 512 (unhost-registry/) + 512 (file header) + 512 (padded data) + 1024 (EOF)
        // Must NOT contain an "etc/" entry so extracting at "/etc" never modifies /etc permissions.
        Assert.Equal(2560, bytes.Length);
        Assert.Equal("unhost-registry/", ReadTarField(bytes, 0, 100));
        Assert.Equal("0000755", ReadTarField(bytes, 100, 8));
        Assert.Equal((byte)'5', bytes[156]);
        Assert.Equal("unhost-registry/htpasswd", ReadTarField(bytes, 512, 100));
        Assert.Equal("0000644", ReadTarField(bytes, 512 + 100, 8));
        Assert.Equal((byte)'0', bytes[512 + 156]);
        Assert.Equal(payload, bytes[1024..(1024 + payload.Length)]);
    }

    [Fact]
    public async Task Coordinator_AllowsConcurrentPushes_AndSerializesExclusiveGc()
    {
        using var coordinator = new InternalRegistryCoordinator();

        var push1 = await coordinator.AcquirePushLeaseAsync(CancellationToken.None);
        var push2 = await coordinator.AcquirePushLeaseAsync(CancellationToken.None);
        Assert.True(coordinator.HasActivePushes);
        Assert.False(coordinator.TryAcquireGcLease(out var deniedGc));
        Assert.Null(deniedGc);

        push1.Dispose();
        Assert.True(coordinator.HasActivePushes);
        Assert.False(coordinator.TryAcquireGcLease(out _));

        push2.Dispose();
        Assert.False(coordinator.HasActivePushes);

        Assert.True(coordinator.TryAcquireGcLease(out var gcLease));
        Assert.NotNull(gcLease);
        Assert.True(coordinator.IsGcRunning);
        Assert.False(coordinator.TryAcquireGcLease(out _));

        // New pushes block until GC releases its exclusive lease.
        var blockedPushTask = coordinator.AcquirePushLeaseAsync(CancellationToken.None);
        await Task.Delay(30);
        Assert.False(blockedPushTask.IsCompleted);

        gcLease!.Dispose();
        using var unblockedPush = await blockedPushTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(coordinator.HasActivePushes);
    }

    private static string ReadTarField(byte[] archive, int offset, int maxLen)
    {
        var end = Array.IndexOf(archive, (byte)0, offset, maxLen);
        var len = end < 0 ? maxLen : end - offset;
        return Encoding.UTF8.GetString(archive, offset, len);
    }
}
