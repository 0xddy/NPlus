using Microsoft.EntityFrameworkCore;
using NetPress.Media;
using NetPress.Plugins.CloudMedia.Data;
using NetPress.Plugins.CloudMedia.S3;
using NetPress.Plugins.CloudMedia.Settings;
using NetPress.Plugins.CloudMedia.Storage;

namespace NetPress.Plugins.CloudMedia.Sync;

internal sealed record BucketObjectView(
    string Key,
    string FileName,
    long SizeBytes,
    string ETag,
    DateTimeOffset LastModified,
    bool IsTracked,
    long? MediaId,
    bool CanImport,
    string? IneligibleReason,
    string PublicUrl);

internal sealed record BucketBrowseResult(
    string Prefix,
    IReadOnlyList<string> Folders,
    IReadOnlyList<BucketObjectView> Objects,
    string? NextContinuationToken,
    bool IsTruncated,
    long SiteMaxSizeBytes);

/// <summary>S3 桶分层浏览与单对象零拷贝登记入媒体库执行器。</summary>
internal sealed class CloudBucketBrowser(
    CloudMediaRuntimeState runtime,
    CloudObjectIndex index,
    IS3ClientFactory s3Factory,
    CloudMediaDbContext db,
    IMediaLibrary mediaLibrary)
{
    public async Task<BucketBrowseResult> ListAsync(
        string? rawPrefix,
        string? continuationToken,
        bool untrackedOnly,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var settings = runtime.Current;
        if (!settings.HasConnectionConfigured)
        {
            throw new InvalidOperationException("云存储连接尚未配置完成，无法浏览存储桶。");
        }

        var prefix = NormalizeBrowsePrefix(rawPrefix);
        var limit = Math.Clamp(pageSize, 1, 100);
        var client = s3Factory.GetActiveClient(settings);

        var folders = new List<string>();
        var folderSet = new HashSet<string>(StringComparer.Ordinal);
        var objects = new List<BucketObjectView>(limit);
        var token = string.IsNullOrWhiteSpace(continuationToken) ? null : continuationToken;
        var truncated = false;

        var maxRounds = untrackedOnly ? 3 : 1;
        for (var round = 0; round < maxRounds; round++)
        {
            var page = await client.ListAsync(prefix, token, limit, cancellationToken).ConfigureAwait(false);
            foreach (var f in page.Prefixes)
            {
                if (folderSet.Add(f))
                {
                    folders.Add(f);
                }
            }

            foreach (var obj in page.Objects)
            {
                var tracked = index.TryGetLocalPathByRemoteKey(obj.Key, out var localPath);
                long? mediaId = null;
                if (tracked && index.TryGetByLocalPath(localPath, out var entry))
                {
                    mediaId = entry.MediaId;
                }

                if (untrackedOnly && tracked)
                {
                    continue;
                }

                var (canImport, reason) = EvaluateImportEligibility(obj, tracked, runtime.MediaMaxSize, settings.IsActiveDelivery);
                var fileName = ExtractFileName(obj.Key);
                objects.Add(new BucketObjectView(
                    obj.Key,
                    fileName,
                    obj.SizeBytes,
                    obj.ETag,
                    obj.LastModified,
                    tracked,
                    mediaId,
                    canImport,
                    reason,
                    CloudKeyBuilder.BuildPublicUrl(settings.PublicBaseUrl, obj.Key)));
            }

            token = page.NextContinuationToken;
            truncated = page.IsTruncated;
            if (!truncated || objects.Count >= limit)
            {
                break;
            }
        }

        return new BucketBrowseResult(prefix, folders, objects, token, truncated, runtime.MediaMaxSize);
    }

    /// <summary>执行单个外部对象的零拷贝登记导入（直接传入远端流，避免整文件二次缓冲）。</summary>
    public async Task<MediaItem> ImportSingleAsync(
        string remoteKey,
        long? authorId,
        CancellationToken cancellationToken = default)
    {
        var key = ValidateRemoteKey(remoteKey);
        var settings = runtime.Current;
        if (!settings.IsActiveDelivery)
        {
            throw new InvalidOperationException("请先在「存储与交付设置」中启用云存储交付，再执行零拷贝导入（避免产生无法访问的仅云端媒体）。");
        }

        if (key.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("v1.0 暂不支持 SVG 文件的云端零拷贝导入。");
        }

        var keyHash = CloudKeyBuilder.ComputeRemoteKeyHash(key);
        if (index.ContainsRemoteKey(key)
            || await db.Objects.AsNoTracking().AnyAsync(x => x.RemoteKeyHash == keyHash, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"云端对象「{key}」已登记在媒体库中，无需重复导入。");
        }

        var client = s3Factory.GetActiveClient(settings);
        var head = await client.HeadAsync(key, cancellationToken).ConfigureAwait(false);
        if (!head.Exists)
        {
            throw new InvalidOperationException($"云端对象「{key}」不存在。");
        }

        if (head.SizeBytes <= 0)
        {
            throw new InvalidOperationException($"云端对象「{key}」为空文件，无法导入。");
        }

        if (head.SizeBytes > runtime.MediaMaxSize)
        {
            var limitMb = Math.Round(runtime.MediaMaxSize / (1024d * 1024d), 1);
            throw new InvalidOperationException($"云端对象「{key}」超过站点上传上限（{limitMb} MB），请先调大宿主 Media:MaxSize 配置。");
        }

        // 直接将远端流交由宿主 UploadAsync 限长缓冲（避免整文件在插件与宿主之间缓冲两次）。
        await using var remoteStream = await client.OpenReadAsync(key, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"无法读取云端对象「{key}」。");

        var fileName = ExtractFileName(key);
        var importCtx = new BucketImportContext(key, head.SizeBytes, head.ETag, head.ContentType);

        MediaSaveResult saveResult;
        using (BucketImportScope.Begin(importCtx))
        {
            saveResult = await mediaLibrary.UploadAsync(
                new MediaUpload
                {
                    FileName = fileName,
                    Content = remoteStream,
                    ContentType = head.ContentType,
                    AuthorId = authorId,
                    ExtractEmbeddedArtwork = true,
                },
                cancellationToken).ConfigureAwait(false);
        }

        if (saveResult.Vetoed || saveResult.Item is null)
        {
            var reason = saveResult.Messages.Count > 0 ? string.Join("；", saveResult.Messages) : "上传被站点策略拒绝";
            throw new InvalidOperationException($"导入「{key}」失败：{reason}");
        }

        return saveResult.Item;
    }

    public static string NormalizeBrowsePrefix(string? rawPrefix)
    {
        if (string.IsNullOrWhiteSpace(rawPrefix))
        {
            return "";
        }

        var normalized = rawPrefix.Replace('\\', '/').Trim().TrimStart('/');
        if (normalized.Length == 0)
        {
            return "";
        }

        var parts = normalized.TrimEnd('/').Split('/');
        foreach (var part in parts)
        {
            if (part.Length == 0 || part is "." or ".." || part.Any(char.IsControl))
            {
                throw new ArgumentException($"浏览前缀「{rawPrefix}」包含非法路径段。");
            }
        }

        return normalized;
    }

    private static string ValidateRemoteKey(string rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            throw new ArgumentException("RemoteKey 不能为空。");
        }

        var key = rawKey.Trim();
        if (key.StartsWith('/') || key.EndsWith('/') || key.Contains('\0') || key.Length > 1024)
        {
            throw new ArgumentException($"云端对象 Key「{rawKey}」不合法。");
        }

        foreach (var seg in key.Split('/'))
        {
            if (seg is "." or "..")
            {
                throw new ArgumentException($"云端对象 Key「{rawKey}」包含非法路径段。");
            }
        }

        return key;
    }

    private static (bool CanImport, string? Reason) EvaluateImportEligibility(S3ListedObject obj, bool tracked, long maxSize, bool activeDelivery)
    {
        if (tracked)
        {
            return (false, "已入库");
        }

        if (!activeDelivery)
        {
            return (false, "请先启用云存储总开关");
        }

        if (obj.SizeBytes <= 0)
        {
            return (false, "空文件");
        }

        if (obj.Key.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "SVG 文件暂不支持零拷贝导入");
        }

        if (obj.SizeBytes > maxSize)
        {
            var mb = Math.Round(maxSize / (1024d * 1024d), 1);
            return (false, $"超过站点上传上限（{mb} MB）");
        }

        return (true, null);
    }

    private static string ExtractFileName(string remoteKey)
    {
        var slash = remoteKey.LastIndexOf('/');
        var name = slash < 0 ? remoteKey : remoteKey[(slash + 1)..];
        return string.IsNullOrWhiteSpace(name) ? "file" : name;
    }
}
