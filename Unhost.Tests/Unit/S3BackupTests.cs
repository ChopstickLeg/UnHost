using System.Net;
using System.Net.Sockets;
using System.Text;
using Unhost.S3;

namespace Unhost.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class S3BackupTests
{
    [Theory]
    [InlineData("unhost-backups", "unhost-backups")]
    [InlineData("  my.bucket-123  ", "my.bucket-123")]
    [InlineData("ab", null)]
    [InlineData("MyBucket", null)]
    [InlineData("-bad-start", null)]
    [InlineData("bad..dots", null)]
    [InlineData("", null)]
    public void NormalizeBucket_EnforcesS3BucketRules(string input, string? expected)
    {
        Assert.Equal(expected, S3Validation.NormalizeBucket(input));
    }

    [Theory]
    [InlineData("US-EAST-1", "us-east-1")]
    [InlineData("auto", "auto")]
    [InlineData("eu-central-1", "eu-central-1")]
    [InlineData("", null)]
    [InlineData("bad region", null)]
    [InlineData("-leading", null)]
    public void NormalizeRegion_ValidatesRegionNames(string input, string? expected)
    {
        Assert.Equal(expected, S3Validation.NormalizeRegion(input));
    }

    [Theory]
    [InlineData(null, true, null)]
    [InlineData("", true, null)]
    [InlineData("https://s3.example.com/", true, "https://s3.example.com")]
    [InlineData("http://127.0.0.1:9000", true, "http://127.0.0.1:9000")]
    [InlineData("https://user:pass@s3.example.com", false, null)]
    [InlineData("https://s3.example.com/extra/path", false, null)]
    [InlineData("https://s3.example.com?query=1", false, null)]
    [InlineData("ftp://s3.example.com", false, null)]
    public void NormalizeEndpointUrl_RejectsUnsafeOrigins(string? input, bool expectedValid, string? expectedNormalized)
    {
        var normalized = S3Validation.NormalizeEndpointUrl(input, out var valid);
        Assert.Equal(expectedValid, valid);
        Assert.Equal(expectedNormalized, normalized);
    }

    [Theory]
    [InlineData(null, true, null)]
    [InlineData("  /prod/control-plane/ ", true, "prod/control-plane")]
    [InlineData("../escape", false, null)]
    [InlineData("prod/../other", false, null)]
    [InlineData("prod\\windows", false, null)]
    [InlineData("prod//double", false, null)]
    public void NormalizePrefix_RejectsTraversalAndNormalizesSlashes(string? input, bool expectedValid, string? expectedNormalized)
    {
        var normalized = S3Validation.NormalizePrefix(input, out var valid);
        Assert.Equal(expectedValid, valid);
        Assert.Equal(expectedNormalized, normalized);
    }

    [Fact]
    public void BackupArchiveCrypto_RoundTripsAndRejectsWrongPassphraseOrTampering()
    {
        const string passphrase = "correct-horse-battery-staple";
        var plaintext = Encoding.UTF8.GetBytes("UnHost control plane payload " + new string('x', 4096));

        var encrypted = BackupArchiveCrypto.Encrypt(plaintext, passphrase, iterations: BackupArchiveCrypto.MinIterations);
        Assert.NotEqual(plaintext, encrypted);
        Assert.Equal("UHBK", Encoding.ASCII.GetString(encrypted, 0, 4));

        var decrypted = BackupArchiveCrypto.Decrypt(encrypted, passphrase);
        Assert.Equal(plaintext, decrypted);

        // Wrong passphrase -> 422
        var wrongPass = Assert.Throws<S3OperationException>(() =>
            BackupArchiveCrypto.Decrypt(encrypted, "wrong-passphrase-value"));
        Assert.Equal(422, wrongPass.StatusCode);

        // Tampered header (iterations byte) -> AAD verification fails -> 422
        var tamperedHeader = encrypted.ToArray();
        tamperedHeader[8] ^= 0x01;
        Assert.Equal(422, Assert.Throws<S3OperationException>(() =>
            BackupArchiveCrypto.Decrypt(tamperedHeader, passphrase)).StatusCode);

        // Tampered ciphertext -> tag mismatch -> 422
        var tamperedBody = encrypted.ToArray();
        tamperedBody[^1] ^= 0xFF;
        Assert.Equal(422, Assert.Throws<S3OperationException>(() =>
            BackupArchiveCrypto.Decrypt(tamperedBody, passphrase)).StatusCode);

        // Short passphrase rejected -> 400
        Assert.Equal(400, Assert.Throws<S3OperationException>(() =>
            BackupArchiveCrypto.Encrypt(plaintext, "too-short")).StatusCode);
    }

    [Fact]
    public void ConnectionSettingsToString_NeverExposesSecretAccessKey()
    {
        var settings = new S3ConnectionSettings(
            "my-bucket",
            "us-east-1",
            "https://s3.example.com",
            "prod",
            "AKIA12345",
            "TOP_SECRET_KEY_VALUE_999",
            ForcePathStyle: true);

        Assert.DoesNotContain("TOP_SECRET_KEY_VALUE_999", settings.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListBackupsAsync_RejectsAlternatingContinuationTokenCycleWith502()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serverTask = Task.Run(async () =>
        {
            var nextTokens = new[] { "token-A", "token-B", "token-A" };
            for (var i = 0; i < nextTokens.Length; i++)
            {
                using var client = await listener.AcceptTcpClientAsync(cts.Token);
                using var stream = client.GetStream();
                var buffer = new byte[4096];
                _ = await stream.ReadAsync(buffer, cts.Token);

                var xml = $"""
                    <?xml version="1.0" encoding="UTF-8"?>
                    <ListBucketResult xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
                      <Name>cycle-bucket</Name>
                      <IsTruncated>true</IsTruncated>
                      <NextContinuationToken>{nextTokens[i]}</NextContinuationToken>
                    </ListBucketResult>
                    """;
                var body = Encoding.UTF8.GetBytes(xml);
                var header = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/xml\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header, cts.Token);
                await stream.WriteAsync(body, cts.Token);
                await stream.FlushAsync(cts.Token);
            }
        }, cts.Token);

        var storage = new AwsS3BackupStorage();
        var settings = new S3ConnectionSettings(
            "cycle-bucket",
            "us-east-1",
            $"http://127.0.0.1:{port}",
            null,
            "test-access",
            "test-secret",
            ForcePathStyle: true);

        var ex = await Assert.ThrowsAsync<S3OperationException>(() => storage.ListBackupsAsync(settings, cts.Token));
        Assert.Equal(502, ex.StatusCode);
        Assert.Contains("repeating", ex.Message, StringComparison.OrdinalIgnoreCase);

        await serverTask;
    }
}
