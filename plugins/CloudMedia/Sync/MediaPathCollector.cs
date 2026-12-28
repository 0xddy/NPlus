using NetPress.Media;
using NetPress.Plugins.CloudMedia.Settings;
using NetPress.Plugins.CloudMedia.Storage;

namespace NetPress.Plugins.CloudMedia.Sync;

internal sealed record CollectedMediaPath(string LocalPath, string Role, string MimeType);

/// <summary>统一展开一条 MediaItem 对应的全部物理路径（原件、派生图、编辑前原件与 GIF 伴生视频/海报）。</summary>
internal static class MediaPathCollector
{
    public static IReadOnlyList<CollectedMediaPath> Collect(
        MediaItem item,
        string mediaPublicPath,
        string? siteBaseUrl,
        CloudMediaSettings settings,
        CloudObjectIndex index)
    {
        ArgumentNullException.ThrowIfNull(item);
        var list = new List<CollectedMediaPath>(2 + item.Variants.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void TryAdd(string? rawPath, string role, string mimeType)
        {
            if (!CloudKeyBuilder.TryNormalizeLocalPath(rawPath, out var normalized))
            {
                return;
            }

            if (CloudKeyBuilder.IsLocalOnlyPath(normalized) || !seen.Add(normalized))
            {
                return;
            }

            list.Add(new CollectedMediaPath(normalized, role, mimeType));
        }

        TryAdd(item.Path, CloudMediaIds.Roles.Original, item.MimeType);

        foreach (var variant in item.Variants.Values)
        {
            TryAdd(variant.Path, CloudMediaIds.Roles.Variant, variant.MimeType);
        }

        if (!string.IsNullOrWhiteSpace(item.OriginalPath))
        {
            TryAdd(item.OriginalPath, CloudMediaIds.Roles.EditedBackup, item.MimeType);
        }

        TryAddFromUrl(item.AnimatedVideoUrl, "video/mp4");
        TryAddFromUrl(item.AnimatedVideoPosterUrl, "image/jpeg");

        return list;

        void TryAddFromUrl(string? url, string fallbackMime)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return;
            }

            if (CloudKeyBuilder.TryExtractLocalPath(url, mediaPublicPath, siteBaseUrl, out var localPath))
            {
                TryAdd(localPath, CloudMediaIds.Roles.Animation, fallbackMime);
                return;
            }

            if (CloudKeyBuilder.TryExtractRemoteKey(url, settings, out var remoteKey)
                && index.TryGetLocalPathByRemoteKey(remoteKey, out var mappedLocal))
            {
                TryAdd(mappedLocal, CloudMediaIds.Roles.Animation, fallbackMime);
            }
        }
    }
}
