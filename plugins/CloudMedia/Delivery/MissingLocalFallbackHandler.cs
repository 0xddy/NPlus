using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using NetPress.Hooks;
using NetPress.Plugins.CloudMedia.Settings;
using NetPress.Plugins.CloudMedia.Storage;

namespace NetPress.Plugins.CloudMedia.Delivery;

/// <summary>
/// RequestHooks.Starting（Takeover）：本地副本释放后，对直连 /media/...（非 .svg）的 GET/HEAD 请求
/// 固定返回 302 跳转至云端/CDN 地址，保障外链与回迁兼容性。
/// </summary>
internal sealed class MissingLocalFallbackHandler(
    CloudMediaRuntimeState runtime,
    CloudObjectIndex index)
{
    public ValueTask<Takeover<IResult>> HandleAsync(HttpContext http)
    {
        var method = http.Request.Method;
        if (!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method))
        {
            return ValueTask.FromResult(Takeover.Unhandled<IResult>());
        }

        var settings = runtime.Current;
        if (!settings.IsActiveDelivery || !settings.RedirectMissingLocal || index.Count == 0)
        {
            return ValueTask.FromResult(Takeover.Unhandled<IResult>());
        }

        var publicPath = new PathString(runtime.MediaPublicPath);
        if (!http.Request.Path.StartsWithSegments(publicPath, out var remaining) || !remaining.HasValue)
        {
            return ValueTask.FromResult(Takeover.Unhandled<IResult>());
        }

        var rawRelative = remaining.Value.TrimStart('/');
        if (rawRelative.Length == 0)
        {
            return ValueTask.FromResult(Takeover.Unhandled<IResult>());
        }

        if (!CloudKeyBuilder.TryNormalizeLocalPath(rawRelative, out var localPath)
            || CloudKeyBuilder.IsLocalOnlyPath(localPath))
        {
            return ValueTask.FromResult(Takeover.Unhandled<IResult>());
        }

        if (!index.TryGetByLocalPath(localPath, out var entry) || !entry.IsSynced)
        {
            return ValueTask.FromResult(Takeover.Unhandled<IResult>());
        }

        var targetUrl = CloudKeyBuilder.BuildPublicUrl(settings.PublicBaseUrl, entry.RemoteKey);
        http.Response.Headers[HeaderNames.CacheControl] = "public, max-age=3600";
        return ValueTask.FromResult(Takeover.Handled(Results.Redirect(targetUrl, permanent: false)));
    }
}
