using System.Text.RegularExpressions;
using NetPress.Plugins.CloudMedia.Contracts;
using NetPress.Plugins.CloudMedia.S3;
using NetPress.Plugins.CloudMedia.Settings;

namespace NetPress.Plugins.CloudMedia.Storage;

/// <summary>对外导出的 <see cref="ICloudMediaStorage"/> 宿主实现：实时复用当前热配置与 S3 客户端池，绝不暴露密钥或底层 SDK。</summary>
internal sealed partial class CloudMediaStorage(
    CloudMediaRuntimeState runtime,
    IS3ClientFactory s3Factory) : ICloudMediaStorage
{
    private const string ExternalRootSegment = "ext";

    public bool IsAvailable => runtime.Current.IsActiveDelivery;

    public string Provider => runtime.Current.Provider;

    public string PublicBaseUrl => runtime.Current.PublicBaseUrl;

    public ICloudObjectScope GetScope(string scopeName)
    {
        var normalized = ValidateScopeName(scopeName);
        return new CloudObjectScope(runtime, s3Factory, normalized);
    }

    internal static string ValidateScopeName(string scopeName)
    {
        var trimmed = (scopeName ?? "").Trim();
        if (!ScopeNameRegex().IsMatch(trimmed))
        {
            throw new ArgumentException("作用域名称须为 1–64 位小写字母、数字、连字符或下划线，且以字母或数字开头。", nameof(scopeName));
        }

        return trimmed;
    }

    internal static string NormalizeRelativePath(string relativePath)
    {
        var raw = (relativePath ?? "").Replace('\\', '/').Trim().TrimStart('/');
        if (raw.Length == 0 || raw.EndsWith('/'))
        {
            throw new ArgumentException("对象相对路径不能为空，也不能以斜杠结尾。", nameof(relativePath));
        }

        foreach (var seg in raw.Split('/'))
        {
            if (seg.Length == 0 || seg is "." or ".." || seg.Any(char.IsControl))
            {
                throw new ArgumentException($"对象相对路径「{relativePath}」包含非法路径段。", nameof(relativePath));
            }
        }

        return raw;
    }

    internal static string NormalizeListPrefix(string? prefix)
    {
        var raw = (prefix ?? "").Replace('\\', '/').Trim().TrimStart('/');
        if (raw.Length == 0)
        {
            return "";
        }

        var trailingSlash = raw.EndsWith('/');
        var trimmed = raw.TrimEnd('/');
        if (trimmed.Length == 0)
        {
            return "";
        }

        foreach (var seg in trimmed.Split('/'))
        {
            if (seg.Length == 0 || seg is "." or ".." || seg.Any(char.IsControl))
            {
                throw new ArgumentException($"列举前缀「{prefix}」包含非法路径段。", nameof(prefix));
            }
        }

        return trailingSlash ? trimmed + "/" : trimmed;
    }

    internal static string BuildScopePrefix(CloudMediaSettings settings, string scopeName) =>
        string.IsNullOrEmpty(settings.KeyPrefix)
            ? $"{ExternalRootSegment}/{scopeName}/"
            : $"{settings.KeyPrefix}/{ExternalRootSegment}/{scopeName}/";

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex ScopeNameRegex();

    private sealed class CloudObjectScope(
        CloudMediaRuntimeState runtime,
        IS3ClientFactory s3Factory,
        string scopeName) : ICloudObjectScope
    {
        public string ScopeName => scopeName;

        public async Task<CloudObjectResult> UploadAsync(
            string relativePath,
            Stream content,
            CloudUploadOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(content);
            var normalizedPath = NormalizeRelativePath(relativePath);
            var (settings, client) = ResolveActive();
            var remoteKey = BuildScopePrefix(settings, scopeName) + normalizedPath;

            var overwrite = options?.Overwrite ?? true;
            var (inferredMime, safeDisposition) = CloudKeyBuilder.ResolveContentHeaders(normalizedPath);
            var contentType = SanitizeHeader(options?.ContentType, 160);
            if (contentType.Length == 0)
            {
                contentType = inferredMime;
            }

            var cacheControl = SanitizeHeader(options?.CacheControl, 180);
            if (cacheControl.Length == 0)
            {
                cacheControl = CloudMediaSettings.DefaultPlainCacheControl;
            }

            var contentDisposition = SanitizeHeader(options?.ContentDisposition, 256);
            if (contentDisposition.Length == 0 && safeDisposition is not null)
            {
                contentDisposition = safeDisposition;
            }

            var putResult = await client.PutAsync(
                remoteKey,
                content,
                new S3PutOptions(
                    ContentType: contentType,
                    CacheControl: cacheControl,
                    ContentDisposition: contentDisposition.Length > 0 ? contentDisposition : null,
                    ConditionalCreate: !overwrite),
                cancellationToken).ConfigureAwait(false);

            if (!overwrite && !putResult.Created)
            {
                throw new IOException($"云端对象「{normalizedPath}」已存在且禁止覆盖。");
            }

            return new CloudObjectResult(
                normalizedPath,
                remoteKey,
                CloudKeyBuilder.BuildPublicUrl(settings.PublicBaseUrl, remoteKey),
                putResult.SizeBytes,
                putResult.ETag);
        }

        public async Task<Stream?> OpenReadAsync(string relativePath, CancellationToken cancellationToken = default)
        {
            var normalizedPath = NormalizeRelativePath(relativePath);
            var (settings, client) = ResolveActive();
            var remoteKey = BuildScopePrefix(settings, scopeName) + normalizedPath;
            return await client.OpenReadAsync(remoteKey, cancellationToken).ConfigureAwait(false);
        }

        public async Task<bool> ExistsAsync(string relativePath, CancellationToken cancellationToken = default)
        {
            var normalizedPath = NormalizeRelativePath(relativePath);
            var (settings, client) = ResolveActive();
            var remoteKey = BuildScopePrefix(settings, scopeName) + normalizedPath;
            var head = await client.HeadAsync(remoteKey, cancellationToken).ConfigureAwait(false);
            return head.Exists;
        }

        public async Task<CloudObjectInfo?> HeadAsync(string relativePath, CancellationToken cancellationToken = default)
        {
            var normalizedPath = NormalizeRelativePath(relativePath);
            var (settings, client) = ResolveActive();
            var remoteKey = BuildScopePrefix(settings, scopeName) + normalizedPath;
            var head = await client.HeadAsync(remoteKey, cancellationToken).ConfigureAwait(false);
            if (!head.Exists)
            {
                return null;
            }

            return new CloudObjectInfo(
                normalizedPath,
                remoteKey,
                CloudKeyBuilder.BuildPublicUrl(settings.PublicBaseUrl, remoteKey),
                head.SizeBytes,
                head.ContentType,
                head.ETag,
                head.LastModified);
        }

        public async Task DeleteAsync(string relativePath, CancellationToken cancellationToken = default)
        {
            var normalizedPath = NormalizeRelativePath(relativePath);
            var (settings, client) = ResolveActive();
            var remoteKey = BuildScopePrefix(settings, scopeName) + normalizedPath;
            await client.DeleteAsync(remoteKey, cancellationToken).ConfigureAwait(false);
        }

        public async Task<CloudObjectListPage> ListAsync(
            string? prefix = null,
            string? continuationToken = null,
            int maxKeys = 50,
            CancellationToken cancellationToken = default)
        {
            var normalizedPrefix = NormalizeListPrefix(prefix);
            var (settings, client) = ResolveActive();
            var scopePrefix = BuildScopePrefix(settings, scopeName);
            var fullPrefix = scopePrefix + normalizedPrefix;

            var page = await client.ListAsync(
                fullPrefix,
                string.IsNullOrWhiteSpace(continuationToken) ? null : continuationToken,
                Math.Clamp(maxKeys, 1, 1000),
                cancellationToken).ConfigureAwait(false);

            var prefixes = new List<string>(page.Prefixes.Count);
            foreach (var p in page.Prefixes)
            {
                if (p.StartsWith(scopePrefix, StringComparison.Ordinal))
                {
                    var rel = p[scopePrefix.Length..];
                    if (rel.Length > 0)
                    {
                        prefixes.Add(rel);
                    }
                }
            }

            var items = new List<CloudObjectItem>(page.Objects.Count);
            foreach (var obj in page.Objects)
            {
                if (!obj.Key.StartsWith(scopePrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                var rel = obj.Key[scopePrefix.Length..];
                if (rel.Length == 0 || rel.EndsWith('/'))
                {
                    continue;
                }

                items.Add(new CloudObjectItem(
                    rel,
                    obj.Key,
                    CloudKeyBuilder.BuildPublicUrl(settings.PublicBaseUrl, obj.Key),
                    obj.SizeBytes,
                    obj.ETag,
                    obj.LastModified));
            }

            return new CloudObjectListPage(prefixes, items, page.NextContinuationToken, page.IsTruncated);
        }

        public string GetPublicUrl(string relativePath)
        {
            var normalizedPath = NormalizeRelativePath(relativePath);
            var settings = runtime.Current;
            if (string.IsNullOrWhiteSpace(settings.PublicBaseUrl))
            {
                throw new InvalidOperationException("云存储公开访问域名尚未配置。");
            }

            var remoteKey = BuildScopePrefix(settings, scopeName) + normalizedPath;
            return CloudKeyBuilder.BuildPublicUrl(settings.PublicBaseUrl, remoteKey);
        }

        private (CloudMediaSettings Settings, IS3ObjectClient Client) ResolveActive()
        {
            var settings = runtime.Current;
            if (!settings.IsActiveDelivery)
            {
                throw new InvalidOperationException("Cloud Media 尚未启用或云存储连接配置不完整。");
            }

            return (settings, s3Factory.GetActiveClient(settings));
        }

        private static string SanitizeHeader(string? raw, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return "";
            }

            var cleaned = raw.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal).Trim();
            return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength];
        }
    }
}
