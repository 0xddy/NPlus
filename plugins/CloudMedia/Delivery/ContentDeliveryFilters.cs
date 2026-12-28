using NetPress.Contents;
using NetPress.Plugins.CloudMedia.Settings;
using NetPress.Plugins.CloudMedia.Storage;
using NetPress.Sites;

namespace NetPress.Plugins.CloudMedia.Delivery;

/// <summary>ContentHooks.FeaturedImage 输出期正向重写器。</summary>
internal sealed class ContentDeliveryFilters(
    CloudMediaRuntimeState runtime,
    CloudObjectIndex index,
    ISiteInfo siteInfo)
{
    public FeaturedImage? RewriteFeaturedImage(FeaturedImage? image)
    {
        if (image is null)
        {
            return null;
        }

        var settings = runtime.Current;
        if (!settings.IsActiveDelivery || !settings.RewriteDeliveryUrls || index.Count == 0)
        {
            return image;
        }

        var siteUrl = siteInfo.Current.PublicUrl;
        var rewrittenUrl = MediaUrlRewriter.RewriteSingleUrlToCloud(
            image.Url,
            runtime.MediaPublicPath,
            siteUrl,
            settings,
            index);
        var changed = !string.Equals(rewrittenUrl, image.Url, StringComparison.Ordinal);

        IReadOnlyDictionary<string, string>? sizes = image.Sizes;
        if (sizes is { Count: > 0 })
        {
            Dictionary<string, string>? updatedSizes = null;
            foreach (var (key, val) in sizes)
            {
                var nextVal = MediaUrlRewriter.RewriteSingleUrlToCloud(
                    val,
                    runtime.MediaPublicPath,
                    siteUrl,
                    settings,
                    index);
                if (!string.Equals(nextVal, val, StringComparison.Ordinal))
                {
                    updatedSizes ??= sizes.ToDictionary(StringComparer.Ordinal);
                    updatedSizes[key] = nextVal;
                    changed = true;
                }
            }

            if (updatedSizes is not null)
            {
                sizes = updatedSizes;
            }
        }

        return changed ? image with { Url = rewrittenUrl, Sizes = sizes } : image;
    }
}
