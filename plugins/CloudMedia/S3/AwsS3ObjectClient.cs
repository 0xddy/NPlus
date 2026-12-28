using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging;
using NetPress.Plugins.CloudMedia.Settings;

namespace NetPress.Plugins.CloudMedia.S3;

/// <summary>基于宿主内置 AWSSDK.S3 4.x 的对象存储客户端（含流所有权保护与多云兼容适配）。</summary>
internal sealed class AwsS3ObjectClient : IS3ObjectClient
{
    private readonly IAmazonS3 _s3;
    private readonly CloudMediaSettings _settings;
    private readonly ILogger _logger;
    private bool _disposed;

    public AwsS3ObjectClient(IAmazonS3 s3, CloudMediaSettings settings, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(s3);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);
        _s3 = s3;
        _settings = settings;
        _logger = logger;
    }

    public async Task<S3PutResult> PutAsync(string remoteKey, Stream content, S3PutOptions options, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteKey);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(options);

        var startPos = content.CanSeek ? content.Position : 0L;

        if (options.ConditionalCreate && !_settings.SupportsConditionalPut)
        {
            var head = await HeadAsync(remoteKey, cancellationToken).ConfigureAwait(false);
            if (head.Exists)
            {
                return new S3PutResult(false, "", 0);
            }
        }

        ResetIfSeekable(content, startPos);
        var counting = content.CanSeek ? null : new CountingReadStream(content);
        var uploadStream = counting ?? content;
        var knownSize = content.CanSeek ? content.Length - startPos : 0L;

        var request = BuildPutRequest(remoteKey, uploadStream, options, useIfNoneMatch: options.ConditionalCreate && _settings.SupportsConditionalPut);
        try
        {
            var response = await _s3.PutObjectAsync(request, cancellationToken).ConfigureAwait(false);
            return new S3PutResult(true, CleanETag(response.ETag), counting?.BytesRead ?? knownSize);
        }
        catch (AmazonS3Exception ex) when (options.ConditionalCreate && IsConditionalConflict(ex))
        {
            return new S3PutResult(false, "", 0);
        }
        catch (AmazonS3Exception ex) when (options.ConditionalCreate && _settings.SupportsConditionalPut && ex.StatusCode == HttpStatusCode.NotImplemented)
        {
            if (!content.CanSeek)
            {
                throw new InvalidOperationException("当前 S3 端点不支持条件创建且输入流不可重放，无法降级重试；请在设置中关闭「启用条件创建防覆盖」或传入可寻址流。", ex);
            }

            _logger.LogWarning(ex, "S3 端点不支持 If-None-Match 条件写入，自动降级为 HeadObject 查重后上传：{RemoteKey}", remoteKey);
            var head = await HeadAsync(remoteKey, cancellationToken).ConfigureAwait(false);
            if (head.Exists)
            {
                return new S3PutResult(false, "", 0);
            }

            ResetIfSeekable(content, startPos);
            var fallbackRequest = BuildPutRequest(remoteKey, content, options, useIfNoneMatch: false);
            var fallbackResponse = await _s3.PutObjectAsync(fallbackRequest, cancellationToken).ConfigureAwait(false);
            return new S3PutResult(true, CleanETag(fallbackResponse.ETag), knownSize);
        }
    }

    public async Task<S3HeadResult> HeadAsync(string remoteKey, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteKey);
        try
        {
            var response = await _s3.GetObjectMetadataAsync(_settings.Bucket, remoteKey, cancellationToken).ConfigureAwait(false);
            DateTimeOffset? modified = response.LastModified.HasValue
                ? new DateTimeOffset(DateTime.SpecifyKind(response.LastModified.Value, DateTimeKind.Utc))
                : null;
            return new S3HeadResult(
                Exists: true,
                SizeBytes: response.Headers.ContentLength,
                ETag: CleanETag(response.ETag),
                ContentType: response.Headers.ContentType ?? "application/octet-stream",
                LastModified: modified);
        }
        catch (AmazonS3Exception ex) when (IsMissingObject(ex))
        {
            return new S3HeadResult(false, 0, "", "", null);
        }
    }

    public async Task<Stream?> OpenReadAsync(string remoteKey, CancellationToken cancellationToken = default)
    {
        var result = await OpenReadWithMetaAsync(remoteKey, cancellationToken: cancellationToken).ConfigureAwait(false);
        return result?.Content;
    }

    public async Task<S3ReadResult?> OpenReadWithMetaAsync(
        string remoteKey,
        long? maxByteEndInclusive = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteKey);
        var request = new GetObjectRequest
        {
            BucketName = _settings.Bucket,
            Key = remoteKey,
        };
        if (maxByteEndInclusive.HasValue)
        {
            request.ByteRange = new ByteRange(0, maxByteEndInclusive.Value);
        }

        try
        {
            using var response = await _s3.GetObjectAsync(request, cancellationToken).ConfigureAwait(false);
            var totalSize = maxByteEndInclusive.HasValue && TryParseContentRangeTotal(response.ContentRange, out var rangeTotal)
                ? rangeTotal
                : response.Headers.ContentLength;
            DateTimeOffset? modified = response.LastModified.HasValue
                ? new DateTimeOffset(DateTime.SpecifyKind(response.LastModified.Value, DateTimeKind.Utc))
                : null;
            var stream = response.ResponseStream;
            response.ResponseStream = null;
            return new S3ReadResult(
                stream,
                totalSize,
                response.Headers.ContentType ?? "application/octet-stream",
                CleanETag(response.ETag),
                modified);
        }
        catch (AmazonS3Exception ex) when (IsMissingObject(ex))
        {
            return null;
        }
        catch (AmazonS3Exception ex) when (maxByteEndInclusive.HasValue && ex.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            var head = await HeadAsync(remoteKey, cancellationToken).ConfigureAwait(false);
            if (!head.Exists)
            {
                return null;
            }

            return new S3ReadResult(Stream.Null, head.SizeBytes, head.ContentType, head.ETag, head.LastModified);
        }
    }

    public async Task DeleteAsync(string remoteKey, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteKey);
        try
        {
            await _s3.DeleteObjectAsync(_settings.Bucket, remoteKey, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (IsMissingObject(ex))
        {
            // 对象已不存在视为删除成功。
        }
    }

    public async Task<S3ListPage> ListAsync(string? prefix, string? continuationToken, int maxKeys, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var request = new ListObjectsV2Request
        {
            BucketName = _settings.Bucket,
            Delimiter = "/",
            MaxKeys = Math.Clamp(maxKeys, 1, 200),
            Prefix = string.IsNullOrEmpty(prefix) ? null : prefix,
            ContinuationToken = string.IsNullOrWhiteSpace(continuationToken) ? null : continuationToken,
        };

        var response = await _s3.ListObjectsV2Async(request, cancellationToken).ConfigureAwait(false);
        var prefixes = response.CommonPrefixes ?? [];
        var rawObjects = response.S3Objects ?? [];
        var objects = new List<S3ListedObject>(rawObjects.Count);
        foreach (var obj in rawObjects)
        {
            if (string.IsNullOrEmpty(obj.Key) || obj.Key.EndsWith('/'))
            {
                continue;
            }

            var modified = obj.LastModified.HasValue
                ? new DateTimeOffset(DateTime.SpecifyKind(obj.LastModified.Value, DateTimeKind.Utc))
                : DateTimeOffset.UtcNow;
            objects.Add(new S3ListedObject(
                obj.Key,
                obj.Size ?? 0L,
                CleanETag(obj.ETag),
                modified));
        }

        return new S3ListPage(
            prefixes,
            objects,
            response.IsTruncated == true ? response.NextContinuationToken : null,
            response.IsTruncated == true);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _s3.Dispose();
    }

    private PutObjectRequest BuildPutRequest(string remoteKey, Stream content, S3PutOptions options, bool useIfNoneMatch)
    {
        var request = new PutObjectRequest
        {
            BucketName = _settings.Bucket,
            Key = remoteKey,
            InputStream = content,
            AutoCloseStream = false,
            AutoResetStreamPosition = false,
            ContentType = string.IsNullOrWhiteSpace(options.ContentType) ? "application/octet-stream" : options.ContentType,
            UseChunkEncoding = _settings.UseChunkEncoding,
            DisablePayloadSigning = _settings.DisablePayloadSigning,
            DisableDefaultChecksumValidation = _settings.DisableDefaultChecksumValidation,
        };

        if (useIfNoneMatch)
        {
            request.IfNoneMatch = "*";
        }

        if (!string.IsNullOrWhiteSpace(options.CacheControl))
        {
            request.Headers.CacheControl = options.CacheControl;
        }

        if (!string.IsNullOrWhiteSpace(options.ContentDisposition))
        {
            request.Headers.ContentDisposition = options.ContentDisposition;
        }

        request.CannedACL = _settings.ObjectAcl switch
        {
            CloudMediaIds.Acls.PublicRead => S3CannedACL.PublicRead,
            CloudMediaIds.Acls.Private => S3CannedACL.Private,
            _ => null,
        };

        return request;
    }

    private static void ResetIfSeekable(Stream stream, long position)
    {
        if (stream.CanSeek)
        {
            stream.Position = position;
        }
    }

    private sealed class CountingReadStream(Stream inner) : Stream
    {
        public long BytesRead { get; private set; }

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, count);
            BytesRead += n;
            return n;
        }

        public override int Read(Span<byte> buffer)
        {
            var n = inner.Read(buffer);
            BytesRead += n;
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            BytesRead += n;
            return n;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var n = await inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            BytesRead += n;
            return n;
        }
    }

    private static bool IsConditionalConflict(AmazonS3Exception ex) =>
        ex.StatusCode == HttpStatusCode.PreconditionFailed
        || string.Equals(ex.ErrorCode, "ConditionalRequestConflict", StringComparison.OrdinalIgnoreCase);

    private static bool IsMissingObject(AmazonS3Exception ex) =>
        ex.StatusCode == HttpStatusCode.NotFound
        && !string.Equals(ex.ErrorCode, "NoSuchBucket", StringComparison.OrdinalIgnoreCase);

    internal static bool TryParseContentRangeTotal(string? contentRange, out long totalBytes)
    {
        totalBytes = 0;
        if (string.IsNullOrWhiteSpace(contentRange))
        {
            return false;
        }

        var slash = contentRange.LastIndexOf('/');
        if (slash < 0 || slash == contentRange.Length - 1)
        {
            return false;
        }

        return long.TryParse(contentRange.AsSpan(slash + 1).Trim(), out totalBytes) && totalBytes >= 0;
    }

    private static string CleanETag(string? etag) =>
        string.IsNullOrWhiteSpace(etag) ? "" : etag.Trim().Trim('"');
}
