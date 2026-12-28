using System.Text;
using System.Text.RegularExpressions;
using NetPress.Plugins.CloudMedia.Settings;
using NetPress.Plugins.CloudMedia.Storage;

namespace NetPress.Plugins.CloudMedia.Delivery;

/// <summary>
/// 纯内存无 I/O 的 URL 正向重写（/media/ -&gt; CDN）与反向规范化（CDN -&gt; 本地路径/绝对地址）引擎。
/// </summary>
internal static partial class MediaUrlRewriter
{
    // 跳过 <pre>/<code>/<script>/<style> 块，防止误伤正文代码示例。
    [GeneratedRegex(
        @"<(pre|code|script|style)\b[^>]*>[\s\S]*?</\1>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SkipBlocksRegex();

    // 匹配常见媒体 HTML 属性（src / href / poster / data-full-src / srcset）。
    [GeneratedRegex(
        @"(?<prefix>\b(?:src|href|poster|data-full-src|srcset)\s*=\s*)(?<quote>[""'])(?<val>[^""']*)\k<quote>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlAttributeRegex();

    // 匹配内联样式中的 url(...)。
    [GeneratedRegex(
        @"(?<prefix>\burl\(\s*)(?<quote>[""']?)(?<val>[^)""'\s]+)\k<quote>(?<suffix>\s*\))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssUrlRegex();

    public static string RewriteSingleUrlToCloud(
        string url,
        string mediaPublicPath,
        string? siteBaseUrl,
        CloudMediaSettings settings,
        CloudObjectIndex index)
    {
        if (string.IsNullOrWhiteSpace(url) || !settings.IsActiveDelivery || !settings.RewriteDeliveryUrls)
        {
            return url;
        }

        if (!CloudKeyBuilder.TryExtractLocalPath(url, mediaPublicPath, siteBaseUrl, out var localPath))
        {
            return url;
        }

        if (CloudKeyBuilder.IsLocalOnlyPath(localPath))
        {
            return url;
        }

        if (!index.TryGetByLocalPath(localPath, out var entry) || !entry.IsSynced)
        {
            return url;
        }

        var suffix = ExtractQueryAndFragment(url);
        return CloudKeyBuilder.BuildPublicUrl(settings.PublicBaseUrl, entry.RemoteKey) + suffix;
    }

    public static string NormalizeSingleUrlToCanonical(
        string url,
        string mediaPublicPath,
        string? siteBaseUrl,
        bool requireAbsolute,
        CloudMediaSettings settings,
        CloudObjectIndex index)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return url;
        }

        if (!CloudKeyBuilder.TryExtractRemoteKey(url, settings, out var remoteKey))
        {
            return url;
        }

        if (!index.TryGetLocalPathByRemoteKey(remoteKey, out var localPath))
        {
            return url;
        }

        var suffix = ExtractQueryAndFragment(url);
        if (requireAbsolute)
        {
            if (string.IsNullOrWhiteSpace(siteBaseUrl))
            {
                return url;
            }

            return CloudKeyBuilder.BuildCanonicalLocalUrl(mediaPublicPath, localPath, siteBaseUrl) + suffix;
        }

        return CloudKeyBuilder.BuildCanonicalLocalUrl(mediaPublicPath, localPath) + suffix;
    }

    public static string RewriteHtmlToCloud(
        string html,
        string mediaPublicPath,
        string? siteBaseUrl,
        CloudMediaSettings settings,
        CloudObjectIndex index)
    {
        if (string.IsNullOrEmpty(html) || !settings.IsActiveDelivery || !settings.RewriteDeliveryUrls)
        {
            return html;
        }

        var marker = mediaPublicPath.TrimEnd('/') + "/";
        if (!html.Contains(marker, StringComparison.OrdinalIgnoreCase))
        {
            return html;
        }

        return TransformHtmlOutsideCode(
            html,
            segment => RewriteSegment(
                segment,
                u => RewriteSingleUrlToCloud(u, mediaPublicPath, siteBaseUrl, settings, index)));
    }

    public static string NormalizeHtmlToCanonical(
        string html,
        string mediaPublicPath,
        string? siteBaseUrl,
        CloudMediaSettings settings,
        CloudObjectIndex index)
    {
        if (string.IsNullOrEmpty(html) || !HasAnyKnownCloudBase(html, settings))
        {
            return html;
        }

        return TransformHtmlOutsideCode(
            html,
            segment => RewriteSegment(
                segment,
                u => NormalizeSingleUrlToCanonical(u, mediaPublicPath, siteBaseUrl, requireAbsolute: false, settings, index)));
    }

    private static bool HasAnyKnownCloudBase(string text, CloudMediaSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.PublicBaseUrl)
            && text.Contains(settings.PublicBaseUrl, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var known in settings.KnownBaseUrls)
        {
            if (!string.IsNullOrWhiteSpace(known) && text.Contains(known, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string TransformHtmlOutsideCode(string html, Func<string, string> transformSegment)
    {
        var matches = SkipBlocksRegex().Matches(html);
        if (matches.Count == 0)
        {
            return transformSegment(html);
        }

        var sb = new StringBuilder(html.Length);
        var pos = 0;
        foreach (Match m in matches)
        {
            if (m.Index > pos)
            {
                sb.Append(transformSegment(html[pos..m.Index]));
            }

            sb.Append(m.Value);
            pos = m.Index + m.Length;
        }

        if (pos < html.Length)
        {
            sb.Append(transformSegment(html[pos..]));
        }

        return sb.ToString();
    }

    private static string RewriteSegment(string segment, Func<string, string> rewriteUrl)
    {
        var step1 = HtmlAttributeRegex().Replace(segment, m =>
        {
            var prefix = m.Groups["prefix"].Value;
            var quote = m.Groups["quote"].Value;
            var val = m.Groups["val"].Value;

            var isSrcset = prefix.TrimStart().StartsWith("srcset", StringComparison.OrdinalIgnoreCase);
            var replaced = isSrcset ? RewriteSrcset(val, rewriteUrl) : rewriteUrl(val);
            if (string.Equals(replaced, val, StringComparison.Ordinal))
            {
                return m.Value;
            }

            return prefix + quote + replaced + quote;
        });

        return CssUrlRegex().Replace(step1, m =>
        {
            var val = m.Groups["val"].Value;
            var replaced = rewriteUrl(val);
            if (string.Equals(replaced, val, StringComparison.Ordinal))
            {
                return m.Value;
            }

            return m.Groups["prefix"].Value + m.Groups["quote"].Value + replaced + m.Groups["quote"].Value + m.Groups["suffix"].Value;
        });
    }

    private static string RewriteSrcset(string srcset, Func<string, string> rewriteUrl)
    {
        if (string.IsNullOrWhiteSpace(srcset))
        {
            return srcset;
        }

        var items = srcset.Split(',');
        var changed = false;
        for (var i = 0; i < items.Length; i++)
        {
            var part = items[i];
            var trimmed = part.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            var spaceIdx = trimmed.IndexOfAny([' ', '\t', '\r', '\n']);
            var candidateUrl = spaceIdx < 0 ? trimmed : trimmed[..spaceIdx];
            var descriptor = spaceIdx < 0 ? "" : trimmed[spaceIdx..];
            var rewritten = rewriteUrl(candidateUrl);
            if (!string.Equals(rewritten, candidateUrl, StringComparison.Ordinal))
            {
                items[i] = (i > 0 ? " " : "") + rewritten + descriptor;
                changed = true;
            }
        }

        return changed ? string.Join(',', items) : srcset;
    }

    private static string ExtractQueryAndFragment(string url)
    {
        var idx = url.IndexOfAny(['?', '#']);
        return idx < 0 ? "" : url[idx..];
    }
}
