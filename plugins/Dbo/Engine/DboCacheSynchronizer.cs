using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using NetPress.Audit;
using NetPress.Caching;

namespace NetPress.Plugins.Dbo.Engine;

internal sealed record CacheSyncResult(bool Succeeded, IReadOnlyList<string> Warnings);

internal sealed record DboAuditActor(long? UserId, string UserName, string? Ip)
{
    public static DboAuditActor FromHttp(HttpContext http)
    {
        var user = http.User;
        long? userId = null;
        var idClaim = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (long.TryParse(idClaim, out var parsed))
        {
            userId = parsed;
        }

        var name = user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name) ?? "admin";
        var ip = http.Connection.RemoteIpAddress?.ToString();
        return new DboAuditActor(userId, name, ip);
    }
}

/// <summary>
/// 写库后缓存同步（IObjectCache + ISharedObjectCacheControl + IPublicPageCacheInvalidator）与宿主审计日志写入封装。
/// </summary>
internal sealed class DboCacheSynchronizer(
    ILogger<DboCacheSynchronizer> logger,
    IObjectCache? objectCache = null,
    ISharedObjectCacheControl? sharedObjectCache = null,
    IPublicPageCacheInvalidator? publicInvalidator = null,
    IAuditLog? auditLog = null)
{
    private static readonly string[] PublicTags =
    [
        CacheTags.Contents,
        CacheTags.Comments,
        CacheTags.Terms,
        CacheTags.Theme,
        CacheTags.Shell,
    ];

    public async Task<CacheSyncResult> SyncAfterWriteAsync(CancellationToken ct)
    {
        var warnings = new List<string>();

        if (objectCache is not null)
        {
            try
            {
                objectCache.Clear();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "清理进程内对象缓存失败");
                warnings.Add($"对象缓存清理失败：{ex.Message}");
            }
        }

        if (sharedObjectCache is not null)
        {
            try
            {
                await sharedObjectCache.InvalidateAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "清理共享对象缓存失败");
                warnings.Add($"共享对象缓存失效失败：{ex.Message}");
            }
        }

        if (publicInvalidator is not null)
        {
            foreach (var tag in PublicTags)
            {
                try
                {
                    await publicInvalidator.InvalidateByTagAsync(tag, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "公开页面缓存标签 {Tag} 驱逐失败", tag);
                    warnings.Add($"公开缓存（{tag}）刷新失败：{ex.Message}");
                }
            }
        }

        return new CacheSyncResult(warnings.Count == 0, warnings);
    }

    public async Task WriteAuditAsync(
        DboAuditActor actor,
        string action,
        string objectType,
        string? objectId,
        string? objectTitle,
        string summary,
        JsonElement? details = null,
        CancellationToken ct = default)
    {
        if (auditLog is null)
        {
            return;
        }

        try
        {
            await auditLog.AppendAsync(
                new AuditEntryDraft
                {
                    Action = action,
                    ObjectType = objectType,
                    ObjectId = objectId,
                    ObjectTitle = objectTitle,
                    Summary = summary.Length > 980 ? summary[..980] + "…" : summary,
                    Details = details,
                    UserId = actor.UserId,
                    UserName = actor.UserName,
                    Ip = actor.Ip,
                },
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "写入 DBO 审计日志失败：{Action} {ObjectType}", action, objectType);
        }
    }
}
