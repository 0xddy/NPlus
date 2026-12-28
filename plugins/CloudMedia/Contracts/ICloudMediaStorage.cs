namespace NetPress.Plugins.CloudMedia.Contracts;

/// <summary>上传独立公开对象时的可选参数。</summary>
/// <param name="ContentType">MIME 类型；留空时按扩展名自动推断，缺省回落 <c>application/octet-stream</c>。</param>
/// <param name="CacheControl">写入对象元数据的 <c>Cache-Control</c>；留空时使用常规缓存头（不默认加 <c>immutable</c>，避免覆盖文件被 CDN 长期钉死）。</param>
/// <param name="ContentDisposition">可选的 <c>Content-Disposition</c> 响应头（例如强制下载文件名）。</param>
/// <param name="Overwrite">是否允许覆盖同名对象，默认为 <see langword="true"/>；设为 <see langword="false"/> 时目标已存在将抛出 <see cref="IOException"/>（支持 <c>If-None-Match</c> 的服务商保证原子创建，其余服务商为尽力查重）。</param>
public sealed record CloudUploadOptions(
    string? ContentType = null,
    string? CacheControl = null,
    string? ContentDisposition = null,
    bool Overwrite = true);

/// <summary>对象上传结果。</summary>
/// <param name="RelativePath">作用域内的规范相对路径。</param>
/// <param name="RemoteKey">云端存储桶内的完整对象键。</param>
/// <param name="PublicUrl">按当前生效公开域名拼出的可访问地址。</param>
/// <param name="SizeBytes">实际写入字节数。</param>
/// <param name="ETag">云端返回的 ETag。</param>
public sealed record CloudObjectResult(
    string RelativePath,
    string RemoteKey,
    string PublicUrl,
    long SizeBytes,
    string ETag);

/// <summary>云端对象元信息。</summary>
/// <param name="RelativePath">作用域内的规范相对路径。</param>
/// <param name="RemoteKey">云端存储桶内的完整对象键。</param>
/// <param name="PublicUrl">按当前生效公开域名拼出的可访问地址。</param>
/// <param name="SizeBytes">对象字节大小。</param>
/// <param name="ContentType">对象 MIME 类型。</param>
/// <param name="ETag">云端 ETag。</param>
/// <param name="LastModified">最后修改时间（UTC）。</param>
public sealed record CloudObjectInfo(
    string RelativePath,
    string RemoteKey,
    string PublicUrl,
    long SizeBytes,
    string ContentType,
    string ETag,
    DateTimeOffset? LastModified);

/// <summary>列举结果中的单个对象摘要。</summary>
/// <param name="RelativePath">作用域内的规范相对路径。</param>
/// <param name="RemoteKey">云端存储桶内的完整对象键。</param>
/// <param name="PublicUrl">按当前生效公开域名拼出的可访问地址。</param>
/// <param name="SizeBytes">对象字节大小。</param>
/// <param name="ETag">云端 ETag。</param>
/// <param name="LastModified">最后修改时间（UTC）。</param>
public sealed record CloudObjectItem(
    string RelativePath,
    string RemoteKey,
    string PublicUrl,
    long SizeBytes,
    string ETag,
    DateTimeOffset LastModified);

/// <summary>分层列举作用域内对象的分页结果。</summary>
/// <param name="Prefixes">当前层级下的子目录相对前缀列表（以 <c>/</c> 结尾）。</param>
/// <param name="Items">当前层级下的对象列表。</param>
/// <param name="NextContinuationToken">下一页游标；无更多数据时为 <see langword="null"/>。</param>
/// <param name="IsTruncated">是否还有后续分页。</param>
public sealed record CloudObjectListPage(
    IReadOnlyList<string> Prefixes,
    IReadOnlyList<CloudObjectItem> Items,
    string? NextContinuationToken,
    bool IsTruncated);

/// <summary>
/// 面向外部插件导出的云存储入口服务（DI 单例）。
/// 消费方插件可在 <c>plugin.json</c> 声明 <c>dependencies</c> 强依赖（直接构造注入）或 <c>optionalDependencies</c> 可选依赖（通过 <c>IServiceProvider.GetService&lt;ICloudMediaStorage&gt;()</c> 可选解析），
/// 无需重复配置 S3/CDN 凭证或引用 AWS SDK。
/// </summary>
public interface ICloudMediaStorage
{
    /// <summary>Cloud Media 是否已启用且云存储与公开域名均已配置就绪。</summary>
    bool IsAvailable { get; }

    /// <summary>当前生效的云存储服务商标识（如 <c>cloudflare-r2</c>、<c>aliyun-oss</c>）。</summary>
    string Provider { get; }

    /// <summary>当前生效的公开访问域名（不含末尾斜杠；未配置时为空字符串）。</summary>
    string PublicBaseUrl { get; }

    /// <summary>
    /// 按调用方名称获取隔离的对象存储作用域客户端，所有读写均限定在 <c>&lt;keyPrefix&gt;/ext/&lt;scopeName&gt;/</c> 下，
    /// 不会与站点媒体库文件或其它插件互相干扰。
    /// </summary>
    /// <param name="scopeName">作用域名称（1–64 位小写字母、数字、连字符或下划线，须以字母或数字开头，例如 <c>downloads</c>）。</param>
    ICloudObjectScope GetScope(string scopeName);
}

/// <summary>作用域隔离的轻量云对象操作客户端（适用于独立公开文件）。</summary>
public interface ICloudObjectScope
{
    /// <summary>当前作用域名称。</summary>
    string ScopeName { get; }

    /// <summary>上传或覆盖指定相对路径的对象。</summary>
    Task<CloudObjectResult> UploadAsync(
        string relativePath,
        Stream content,
        CloudUploadOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>读取指定相对路径的对象流；不存在时返回 <see langword="null"/>。</summary>
    Task<Stream?> OpenReadAsync(string relativePath, CancellationToken cancellationToken = default);

    /// <summary>判断指定相对路径的对象是否存在。</summary>
    Task<bool> ExistsAsync(string relativePath, CancellationToken cancellationToken = default);

    /// <summary>获取指定相对路径的对象元信息；不存在时返回 <see langword="null"/>。</summary>
    Task<CloudObjectInfo?> HeadAsync(string relativePath, CancellationToken cancellationToken = default);

    /// <summary>幂等删除指定相对路径的对象。</summary>
    Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default);

    /// <summary>按目录层级分页列举当前作用域下的对象与子目录。</summary>
    Task<CloudObjectListPage> ListAsync(
        string? prefix = null,
        string? continuationToken = null,
        int maxKeys = 50,
        CancellationToken cancellationToken = default);

    /// <summary>按当前生效的公开访问域名拼接对象 URL（后台更换 CDN 域名后即时反映）。</summary>
    string GetPublicUrl(string relativePath);
}
