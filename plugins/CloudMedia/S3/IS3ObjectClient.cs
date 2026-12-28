namespace NetPress.Plugins.CloudMedia.S3;

/// <summary>单次上传元数据。</summary>
internal sealed record S3PutOptions(
    string ContentType,
    string? CacheControl,
    string? ContentDisposition,
    bool ConditionalCreate);

/// <summary>上传结果。</summary>
internal sealed record S3PutResult(bool Created, string ETag, long SizeBytes);

/// <summary>对象头信息。</summary>
internal sealed record S3HeadResult(bool Exists, long SizeBytes, string ETag, string ContentType, DateTimeOffset? LastModified);

/// <summary>单次 GET 读取结果（含对象总体积与基础元数据，避免预览时先 HEAD 再 GET 的双倍往返）。</summary>
internal sealed record S3ReadResult(
    Stream Content,
    long TotalSizeBytes,
    string ContentType,
    string ETag,
    DateTimeOffset? LastModified);

/// <summary>桶内单个对象条目。</summary>
internal sealed record S3ListedObject(string Key, long SizeBytes, string ETag, DateTimeOffset LastModified);

/// <summary>分层列出桶内对象分页结果。</summary>
internal sealed record S3ListPage(
    IReadOnlyList<string> Prefixes,
    IReadOnlyList<S3ListedObject> Objects,
    string? NextContinuationToken,
    bool IsTruncated);

/// <summary>可测试的 S3 协议操作接口。</summary>
internal interface IS3ObjectClient : IDisposable
{
    Task<S3PutResult> PutAsync(string remoteKey, Stream content, S3PutOptions options, CancellationToken cancellationToken = default);

    Task<S3HeadResult> HeadAsync(string remoteKey, CancellationToken cancellationToken = default);

    Task<Stream?> OpenReadAsync(string remoteKey, CancellationToken cancellationToken = default);

    Task<S3ReadResult?> OpenReadWithMetaAsync(string remoteKey, long? maxByteEndInclusive = null, CancellationToken cancellationToken = default);

    Task DeleteAsync(string remoteKey, CancellationToken cancellationToken = default);

    Task<S3ListPage> ListAsync(string? prefix, string? continuationToken, int maxKeys, CancellationToken cancellationToken = default);
}
