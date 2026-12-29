using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace Unhost.S3;

public sealed class AwsS3BackupStorage : IS3BackupStorage
{
    private const int MaxListedSnapshots = 500;
    private const string ProbePayload = "unhost-s3-connection-probe";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    public async Task<S3ConnectionTestResult> TestConnectionAsync(
        S3ConnectionSettings settings,
        bool requireWrite,
        CancellationToken cancellationToken)
    {
        using var client = CreateClient(settings);
        var listPrefix = string.IsNullOrEmpty(settings.Prefix) ? null : settings.Prefix + "/";

        try
        {
            await client.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = settings.Bucket,
                Prefix = listPrefix,
                Delimiter = "/",
                MaxKeys = 1
            }, cancellationToken);

            if (!requireWrite)
            {
                return new S3ConnectionTestResult(
                    true,
                    $"Connected to S3 bucket '{settings.Bucket}' and verified read access.");
            }

            var probeKey = S3Validation.CombineKey(
                settings.Prefix,
                $"{S3Validation.ProbePrefix}{Guid.NewGuid():N}");

            await client.PutObjectAsync(new PutObjectRequest
            {
                BucketName = settings.Bucket,
                Key = probeKey,
                ContentBody = ProbePayload,
                ContentType = "text/plain"
            }, cancellationToken);

            var cleanedUp = true;
            try
            {
                // Verify read-back (s3:GetObject) so locations saved for backup AND restore can actually be restored.
                using var getResponse = await client.GetObjectAsync(new GetObjectRequest
                {
                    BucketName = settings.Bucket,
                    Key = probeKey
                }, cancellationToken);
                using var reader = new StreamReader(getResponse.ResponseStream);
                var body = await reader.ReadToEndAsync(cancellationToken);
                if (!string.Equals(body, ProbePayload, StringComparison.Ordinal))
                {
                    throw new S3OperationException(502,
                        $"S3 bucket '{settings.Bucket}' returned unexpected probe data during read-back verification.");
                }
            }
            finally
            {
                try
                {
                    await client.DeleteObjectAsync(new DeleteObjectRequest
                    {
                        BucketName = settings.Bucket,
                        Key = probeKey
                    }, CancellationToken.None);
                }
                catch (AmazonS3Exception)
                {
                    cleanedUp = false;
                }
            }

            var message = cleanedUp
                ? $"Connected to S3 bucket '{settings.Bucket}' and verified list, read, and write access."
                : $"Connected to S3 bucket '{settings.Bucket}' and verified list, read, and write access (delete permission was not granted for probe cleanup).";
            return new S3ConnectionTestResult(true, message);
        }
        catch (S3OperationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw MapException(ex, settings, "test connection to");
        }
    }

    public async Task UploadAsync(
        S3ConnectionSettings settings,
        string objectKey,
        Stream content,
        CancellationToken cancellationToken)
    {
        using var client = CreateClient(settings);

        try
        {
            // Atomic conditional create (If-None-Match: *) guarantees an export can never overwrite an existing snapshot.
            await client.PutObjectAsync(new PutObjectRequest
            {
                BucketName = settings.Bucket,
                Key = objectKey,
                InputStream = content,
                AutoCloseStream = false,
                ContentType = "application/octet-stream",
                IfNoneMatch = "*"
            }, cancellationToken);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict ||
            string.Equals(ex.ErrorCode, "PreconditionFailed", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ex.ErrorCode, "ConditionalRequestConflict", StringComparison.OrdinalIgnoreCase))
        {
            throw new S3OperationException(409,
                $"Backup object '{objectKey}' already exists in S3 bucket '{settings.Bucket}'. Retry to generate a new snapshot key.",
                ex);
        }
        catch (S3OperationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw MapException(ex, settings, "upload backup to");
        }
    }

    public async Task<IReadOnlyList<S3BackupObject>> ListBackupsAsync(
        S3ConnectionSettings settings,
        CancellationToken cancellationToken)
    {
        using var client = CreateClient(settings);
        var listPrefix = string.IsNullOrEmpty(settings.Prefix) ? null : settings.Prefix + "/";

        // Maintain a bounded min-heap of the newest MaxListedSnapshots objects while scanning all pages,
        // so ascending timestamp-named S3 keys never hide newer backups when retention exceeds 500 objects.
        var newest = new PriorityQueue<S3BackupObject, (DateTimeOffset LastModifiedUtc, string FileName)>(
            MaxListedSnapshots + 1,
            Comparer<(DateTimeOffset LastModifiedUtc, string FileName)>.Create(static (a, b) =>
            {
                var timeCmp = a.LastModifiedUtc.CompareTo(b.LastModifiedUtc);
                return timeCmp != 0 ? timeCmp : string.CompareOrdinal(a.FileName, b.FileName);
            }));

        string? continuationToken = null;
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            do
            {
                var response = await client.ListObjectsV2Async(new ListObjectsV2Request
                {
                    BucketName = settings.Bucket,
                    Prefix = listPrefix,
                    Delimiter = "/",
                    ContinuationToken = continuationToken,
                    MaxKeys = 1000
                }, cancellationToken);

                if (response.S3Objects is not null)
                {
                    foreach (var obj in response.S3Objects)
                    {
                        var fileName = S3Validation.ExtractBackupFileName(settings.Prefix, obj.Key);
                        if (fileName is null)
                            continue;

                        var lastModified = obj.LastModified is { } dt
                            ? new DateTimeOffset(DateTime.SpecifyKind(dt.ToUniversalTime(), DateTimeKind.Utc))
                            : DateTimeOffset.MinValue;

                        var item = new S3BackupObject(obj.Key, fileName, obj.Size ?? 0L, lastModified);
                        newest.Enqueue(item, (lastModified, fileName));
                        if (newest.Count > MaxListedSnapshots)
                        {
                            newest.Dequeue();
                        }
                    }
                }

                if (response.IsTruncated == true)
                {
                    var nextToken = response.NextContinuationToken;
                    if (string.IsNullOrEmpty(nextToken) || !seenTokens.Add(nextToken))
                    {
                        throw new S3OperationException(502,
                            $"S3 bucket '{settings.Bucket}' returned a repeating or invalid pagination token while listing backups.");
                    }

                    continuationToken = nextToken;
                }
                else
                {
                    continuationToken = null;
                }
            } while (continuationToken is not null);
        }
        catch (S3OperationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw MapException(ex, settings, "list backups in");
        }

        var results = new List<S3BackupObject>(newest.Count);
        while (newest.Count > 0)
        {
            results.Add(newest.Dequeue());
        }

        results.Reverse();
        return results;
    }

    public async Task DownloadToStreamAsync(
        S3ConnectionSettings settings,
        string objectKey,
        Stream destination,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        using var client = CreateClient(settings);

        try
        {
            using var response = await client.GetObjectAsync(new GetObjectRequest
            {
                BucketName = settings.Bucket,
                Key = objectKey
            }, cancellationToken);

            if (response.ContentLength > maxBytes)
            {
                throw new S3OperationException(422,
                    $"Backup object '{objectKey}' ({response.ContentLength} bytes) exceeds the maximum allowed size of {maxBytes} bytes.");
            }

            var buffer = new byte[81920];
            long totalRead = 0;
            int read;
            while ((read = await response.ResponseStream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                totalRead += read;
                if (totalRead > maxBytes)
                {
                    throw new S3OperationException(422,
                        $"Backup object '{objectKey}' exceeds the maximum allowed size of {maxBytes} bytes.");
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
        }
        catch (S3OperationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw MapException(ex, settings, "download backup from");
        }
    }

    private static AmazonS3Client CreateClient(S3ConnectionSettings settings)
    {
        var credentials = new BasicAWSCredentials(settings.AccessKeyId, settings.SecretAccessKey);
        var config = new AmazonS3Config
        {
            ForcePathStyle = settings.ForcePathStyle,
            Timeout = RequestTimeout,
            MaxErrorRetry = 2,
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED
        };

        if (!string.IsNullOrEmpty(settings.EndpointUrl))
        {
            config.ServiceURL = settings.EndpointUrl;
            config.AuthenticationRegion = settings.Region;
        }
        else
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(settings.Region);
        }

        return new AmazonS3Client(credentials, config);
    }

    private static S3OperationException MapException(Exception ex, S3ConnectionSettings settings, string action)
    {
        var target = string.IsNullOrEmpty(settings.EndpointUrl)
            ? $"S3 bucket '{settings.Bucket}' ({settings.Region})"
            : $"S3 bucket '{settings.Bucket}' at '{settings.EndpointUrl}'";

        if (ex is AmazonS3Exception s3Ex)
        {
            var code = s3Ex.ErrorCode ?? string.Empty;
            if (s3Ex.StatusCode == HttpStatusCode.NotFound ||
                string.Equals(code, "NoSuchKey", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(code, "NoSuchBucket", StringComparison.OrdinalIgnoreCase))
                    return new S3OperationException(422, $"S3 bucket '{settings.Bucket}' does not exist.", ex);

                return new S3OperationException(404, $"The requested backup object was not found in {target}.", ex);
            }

            if (s3Ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized ||
                code is "InvalidAccessKeyId" or "SignatureDoesNotMatch" or "AccessDenied" or "ExpiredToken" or "InvalidToken")
            {
                return new S3OperationException(422,
                    $"Authentication or permission check failed for {target} ({(string.IsNullOrEmpty(code) ? (int)s3Ex.StatusCode : code)}). Verify the access key, secret key, region, and bucket policy.",
                    ex);
            }

            if (s3Ex.StatusCode == HttpStatusCode.MovedPermanently ||
                string.Equals(code, "PermanentRedirect", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(code, "AuthorizationHeaderMalformed", StringComparison.OrdinalIgnoreCase))
            {
                return new S3OperationException(422,
                    $"Region or endpoint mismatch for {target}. Verify the configured region and endpoint URL.",
                    ex);
            }

            var detail = SanitizeMessage(s3Ex.Message, settings.SecretAccessKey);
            return new S3OperationException(502,
                $"Could not {action} {target}: {detail}",
                ex);
        }

        if (ex is TaskCanceledException or TimeoutException)
        {
            return new S3OperationException(504,
                $"Timed out trying to {action} {target}. Verify network connectivity and endpoint URL.",
                ex);
        }

        if (ex is HttpRequestException httpEx)
        {
            var detail = SanitizeMessage(httpEx.Message, settings.SecretAccessKey);
            return new S3OperationException(502,
                $"Could not reach {target}: {detail}",
                ex);
        }

        var fallback = SanitizeMessage(ex.Message, settings.SecretAccessKey);
        return new S3OperationException(502, $"Could not {action} {target}: {fallback}", ex);
    }

    private static string SanitizeMessage(string? message, string secretAccessKey)
    {
        if (string.IsNullOrWhiteSpace(message))
            return "Unexpected S3 error.";

        var sanitized = message;
        if (!string.IsNullOrEmpty(secretAccessKey))
            sanitized = sanitized.Replace(secretAccessKey, "[REDACTED]", StringComparison.Ordinal);

        return sanitized.Length > 300 ? sanitized[..300] + "…" : sanitized;
    }
}
