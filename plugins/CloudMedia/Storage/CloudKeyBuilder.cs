using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.StaticFiles;
using NetPress.Plugins.CloudMedia.Settings;

namespace NetPress.Plugins.CloudMedia.Storage;

/// <summary>路径规范化、版本化 Key 构造、PublicUrl 拼接与反解及安全响应头工具。</summary>
internal static class CloudKeyBuilder
{
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    private static readonly HashSet<string> DownloadOnlyTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "text/html",
        "application/xhtml+xml",
        "application/javascript",
        "text/javascript",
        "application/ecmascript",
        "image/svg+xml",
    };

    /// <summary>规范化 NetPress 存储内相对路径（拒绝越权段、前导斜杠与控制字符）。</summary>
    public static string NormalizeLocalPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var normalized = path.Replace('\\', '/').Trim();
        if (normalized.StartsWith('/') || normalized.EndsWith('/'))
        {
            throw new ArgumentException($"存储路径「{path}」不合法。", nameof(path));
        }

        var segments = normalized.Split('/');
        foreach (var seg in segments)
        {
            if (seg.Length == 0 || seg is "." or ".." || seg.Any(char.IsControl))
            {
                throw new ArgumentException($"存储路径「{path}」包含非法路径段。", nameof(path));
            }
        }

        return normalized;
    }

    public static bool TryNormalizeLocalPath(string? path, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            normalized = NormalizeLocalPath(path);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>判断是否为 v1.0 严格本地直通路径（主题字体 site-fonts/ 与 .svg 文件）。</summary>
    public static bool IsLocalOnlyPath(string normalizedLocalPath) =>
        normalizedLocalPath.StartsWith("site-fonts/", StringComparison.OrdinalIgnoreCase)
        || normalizedLocalPath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);

    /// <summary>为单个本地路径构造 S3 RemoteKey（独立版本段 yyMMddHHmmss-{4hex}）。</summary>
    public static string BuildRemoteKey(string normalizedLocalPath, CloudMediaSettings settings, TimeProvider? clock = null)
    {
        var path = NormalizeLocalPath(normalizedLocalPath);
        if (settings.EnableObjectVersioning)
        {
            var now = (clock ?? TimeProvider.System).GetUtcNow();
            var suffix = RandomNumberGenerator.GetInt32(0, 0x10000);
            var version = string.Create(CultureInfo.InvariantCulture, $"{now:yyMMddHHmmss}-{suffix:x4}");
            var slash = path.LastIndexOf('/');
            path = slash < 0
                ? $"{version}/{path}"
                : $"{path[..(slash + 1)]}{version}/{path[(slash + 1)..]}";
        }

        return string.IsNullOrEmpty(settings.KeyPrefix) ? path : $"{settings.KeyPrefix}/{path}";
    }

    /// <summary>计算 RemoteKey 的精确 UTF-8 SHA-256（小写 64 位十六进制），用于三库大小写敏感唯一索引。</summary>
    public static string ComputeRemoteKeyHash(string remoteKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteKey);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(remoteKey)));
    }

    /// <summary>拼接公开交付 URL（按路径段进行 RFC3986 编码）。</summary>
    public static string BuildPublicUrl(string publicBaseUrl, string remoteKey)
    {
        if (string.IsNullOrWhiteSpace(publicBaseUrl))
        {
            return "/" + EncodePathSegments(remoteKey);
        }

        return publicBaseUrl.TrimEnd('/') + "/" + EncodePathSegments(remoteKey);
    }

    /// <summary>拼接标准站内本地媒体路径（相对路径或绝对地址）。</summary>
    public static string BuildCanonicalLocalUrl(string mediaPublicPath, string normalizedLocalPath, string? siteBaseUrl = null)
    {
        var relative = mediaPublicPath.TrimEnd('/') + "/" + EncodePathSegments(normalizedLocalPath);
        if (string.IsNullOrWhiteSpace(siteBaseUrl))
        {
            return relative;
        }

        return siteBaseUrl.TrimEnd('/') + relative;
    }

    /// <summary>尝试从公开交付 URL 反解出原始 S3 RemoteKey（按最长基址优先匹配）。</summary>
    public static bool TryExtractRemoteKey(string url, CloudMediaSettings settings, out string remoteKey)
    {
        remoteKey = "";
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var trimmed = url.Trim();
        var bases = new List<string>(1 + settings.KnownBaseUrls.Count);
        if (!string.IsNullOrWhiteSpace(settings.PublicBaseUrl))
        {
            bases.Add(settings.PublicBaseUrl.TrimEnd('/'));
        }

        foreach (var known in settings.KnownBaseUrls)
        {
            if (!string.IsNullOrWhiteSpace(known))
            {
                bases.Add(known.TrimEnd('/'));
            }
        }

        bases.Sort(static (a, b) => b.Length.CompareTo(a.Length));

        foreach (var baseUrl in bases)
        {
            if (!trimmed.StartsWith(baseUrl + "/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rest = trimmed[(baseUrl.Length + 1)..];
            var cut = rest.IndexOfAny(['?', '#']);
            if (cut >= 0)
            {
                rest = rest[..cut];
            }

            if (rest.Length == 0)
            {
                continue;
            }

            if (!TryDecodeSegments(rest, out var decoded))
            {
                continue;
            }

            remoteKey = decoded;
            return true;
        }

        return false;
    }

    /// <summary>尝试从站内相对路径或本站绝对 URL 中提取规范化本地媒体路径。</summary>
    public static bool TryExtractLocalPath(string url, string mediaPublicPath, string? siteBaseUrl, out string localPath)
    {
        localPath = "";
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var trimmed = url.Trim();
        var prefix = mediaPublicPath.TrimEnd('/') + "/";
        string? remainder = null;

        if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            remainder = trimmed[prefix.Length..];
        }
        else if (!string.IsNullOrWhiteSpace(siteBaseUrl))
        {
            var absPrefix = siteBaseUrl.TrimEnd('/') + prefix;
            if (trimmed.StartsWith(absPrefix, StringComparison.OrdinalIgnoreCase))
            {
                remainder = trimmed[absPrefix.Length..];
            }
        }

        if (string.IsNullOrEmpty(remainder))
        {
            return false;
        }

        var cut = remainder.IndexOfAny(['?', '#']);
        if (cut >= 0)
        {
            remainder = remainder[..cut];
        }

        if (!TryDecodeSegments(remainder, out var decoded))
        {
            return false;
        }

        return TryNormalizeLocalPath(decoded, out localPath);
    }

    public static (string ContentType, string? ContentDisposition) ResolveContentHeaders(string path)
    {
        var mime = ContentTypes.TryGetContentType(path, out var detected) ? detected : "application/octet-stream";
        var disposition = DownloadOnlyTypes.Contains(mime) ? "attachment" : null;
        return (mime, disposition);
    }

    public static string EncodePathSegments(string path) =>
        string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    private static bool TryDecodeSegments(string rawPath, out string decoded)
    {
        decoded = "";
        var parts = rawPath.Split('/');
        var output = new string[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length == 0)
            {
                return false;
            }

            try
            {
                output[i] = Uri.UnescapeDataString(parts[i]);
            }
            catch (UriFormatException)
            {
                return false;
            }

            if (output[i] is "." or ".." || output[i].Contains('/') || output[i].Contains('\\') || output[i].Any(char.IsControl))
            {
                return false;
            }
        }

        decoded = string.Join('/', output);
        return true;
    }
}
