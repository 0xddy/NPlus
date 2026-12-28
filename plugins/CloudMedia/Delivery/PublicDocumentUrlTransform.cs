using Microsoft.AspNetCore.Http;
using NetPress.Assets;
using NetPress.Plugins.CloudMedia.Settings;
using NetPress.Plugins.CloudMedia.Storage;
using NetPress.Sites;

namespace NetPress.Plugins.CloudMedia.Delivery;

/// <summary>IPublicDocumentTransform：在公开整页写入输出缓存前兜底重写页眉/Logo/区块中的 /media/... 链接。</summary>
internal sealed class PublicDocumentUrlTransform(
    CloudMediaRuntimeState runtime,
    CloudObjectIndex index,
    ISiteInfo siteInfo) : IPublicDocumentTransform
{
    public ValueTask<string?> TransformAsync(HttpContext http, string html, CancellationToken cancellationToken = default)
    {
        var settings = runtime.Current;
        if (!settings.IsActiveDelivery || !settings.RewriteDeliveryUrls || index.Count == 0)
        {
            return ValueTask.FromResult<string?>(null);
        }

        var rewritten = MediaUrlRewriter.RewriteHtmlToCloud(
            html,
            runtime.MediaPublicPath,
            siteInfo.Current.PublicUrl,
            settings,
            index);
        return ValueTask.FromResult(string.Equals(rewritten, html, StringComparison.Ordinal) ? null : rewritten);
    }
}
