using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NetPress.Plugins.Dbo.Cleanup;
using NetPress.Plugins.Dbo.Engine;
using NetPress.Plugins.Dbo.Settings;

namespace NetPress.Plugins.Dbo.Admin;

internal sealed record MaintenanceExecuteRequest(string Action, string? TableName = null);
internal sealed record SearchRebuildDto(string Provider, int Indexed, int Skipped, int ElapsedMs);
internal sealed record CacheInvalidateResponse(bool Succeeded, IReadOnlyList<string> Warnings);

internal static partial class DboApi
{
    private static Task GetOverviewAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var (allowed, canManage) = await CheckCleanupOrManageAsync(http).ConfigureAwait(false);
        if (!allowed)
        {
            await WriteErrorAsync(http, StatusCodes.Status403Forbidden, "forbidden", "缺少访问 DBO 的权限。").ConfigureAwait(false);
            return;
        }

        var cleanup = http.RequestServices.GetRequiredService<CleanupService>();
        var res = await cleanup.GetOverviewAsync(canManage, http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, res, DboJsonContext.Default.OverviewResponse).ConfigureAwait(false);
    });

    private static Task ScanCleanupAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var (allowed, canManage) = await CheckCleanupOrManageAsync(http).ConfigureAwait(false);
        if (!allowed)
        {
            await WriteErrorAsync(http, StatusCodes.Status403Forbidden, "forbidden", "缺少扫描清理项的权限。").ConfigureAwait(false);
            return;
        }

        var cleanup = http.RequestServices.GetRequiredService<CleanupService>();
        var report = await cleanup.ScanAsync(includeCautionAndOrphans: canManage, http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, report, DboJsonContext.Default.CleanupScanReport).ConfigureAwait(false);
    });

    private static Task PreviewStaleDraftsAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var cleanup = http.RequestServices.GetRequiredService<CleanupService>();
        var list = await cleanup.PreviewStaleDraftsAsync(http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, list, DboJsonContext.Default.IReadOnlyListStaleDraftPreviewItem).ConfigureAwait(false);
    });

    private static Task ExecuteCleanupAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var (allowed, canManage) = await CheckCleanupOrManageAsync(http).ConfigureAwait(false);
        if (!allowed)
        {
            await WriteErrorAsync(http, StatusCodes.Status403Forbidden, "forbidden", "缺少执行清理的权限。").ConfigureAwait(false);
            return;
        }

        var req = await ReadJsonAsync(http, DboJsonContext.Default.CleanupExecuteRequest).ConfigureAwait(false);
        if (req is null) return;

        var cleanup = http.RequestServices.GetRequiredService<CleanupService>();
        var result = await cleanup.ExecuteCleanupAsync(req.Items ?? [], canManage, DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, result, DboJsonContext.Default.CleanupExecuteResult).ConfigureAwait(false);
    });

    private static Task CleanOrphanPluginAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var req = await ReadJsonAsync(http, DboJsonContext.Default.OrphanPluginCleanupRequest).ConfigureAwait(false);
        if (req is null) return;

        var cleanup = http.RequestServices.GetRequiredService<CleanupService>();
        var result = await cleanup.CleanSuspectedOrphanAsync(req, DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, result, DboJsonContext.Default.OrphanPluginCleanupResult).ConfigureAwait(false);
    });

    private static Task ExecuteMaintenanceAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var (allowed, canManage) = await CheckCleanupOrManageAsync(http).ConfigureAwait(false);
        if (!allowed)
        {
            await WriteErrorAsync(http, StatusCodes.Status403Forbidden, "forbidden", "缺少执行维护操作的权限。").ConfigureAwait(false);
            return;
        }

        var req = await ReadJsonAsync(http, DboJsonContext.Default.MaintenanceExecuteRequest).ConfigureAwait(false);
        if (req is null) return;

        var cleanup = http.RequestServices.GetRequiredService<CleanupService>();
        var result = await cleanup.ExecuteMaintenanceAsync(req.Action, req.TableName, canManage, DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, result, DboJsonContext.Default.MaintenanceExecutionResult).ConfigureAwait(false);
    });

    private static Task RebuildSearchIndexAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var cleanup = http.RequestServices.GetRequiredService<CleanupService>();
        var res = await cleanup.RebuildSearchIndexAsync(DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(
            http,
            new SearchRebuildDto(res.Provider, res.Indexed, res.Skipped, (int)res.Elapsed.TotalMilliseconds),
            DboJsonContext.Default.SearchRebuildDto).ConfigureAwait(false);
    });

    private static Task InvalidateCacheAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var (allowed, _) = await CheckCleanupOrManageAsync(http).ConfigureAwait(false);
        if (!allowed)
        {
            await WriteErrorAsync(http, StatusCodes.Status403Forbidden, "forbidden", "缺少刷新缓存的权限。").ConfigureAwait(false);
            return;
        }

        var sync = http.RequestServices.GetRequiredService<DboCacheSynchronizer>();
        var res = await sync.SyncAfterWriteAsync(http.RequestAborted).ConfigureAwait(false);
        await sync.WriteAuditAsync(DboAuditActor.FromHttp(http), "dbo.cache-invalidate", "dbo:cache", null, "手动刷新站点缓存", "在 DBO 中手动刷新了站点对象与公开页面缓存。", null, http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, new CacheInvalidateResponse(res.Succeeded, res.Warnings), DboJsonContext.Default.CacheInvalidateResponse).ConfigureAwait(false);
    });

    private static Task GetRecentRunsAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var (allowed, canManage) = await CheckCleanupOrManageAsync(http).ConfigureAwait(false);
        if (!allowed)
        {
            await WriteErrorAsync(http, StatusCodes.Status403Forbidden, "forbidden", "缺少查看执行记录的权限。").ConfigureAwait(false);
            return;
        }

        var limit = int.TryParse(http.Request.Query["limit"], CultureInfo.InvariantCulture, out var parsed) ? parsed : 20;
        var cleanup = http.RequestServices.GetRequiredService<CleanupService>();
        var list = await cleanup.GetRecentRunsAsync(limit, canManage, http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, list, DboJsonContext.Default.IReadOnlyListCleanupRunSummaryDto).ConfigureAwait(false);
    });

    private static Task GetSettingsAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var store = http.RequestServices.GetRequiredService<DboSettingsStore>();
        var settings = await store.ReadAsync(http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, settings, DboJsonContext.Default.DboSettings).ConfigureAwait(false);
    });

    private static Task SaveSettingsAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var req = await ReadJsonAsync(http, DboJsonContext.Default.DboSettings).ConfigureAwait(false);
        if (req is null) return;

        var store = http.RequestServices.GetRequiredService<DboSettingsStore>();
        var saved = await store.SaveAsync(req, http.RequestAborted).ConfigureAwait(false);
        var sync = http.RequestServices.GetRequiredService<DboCacheSynchronizer>();
        await sync.WriteAuditAsync(DboAuditActor.FromHttp(http), "dbo.settings", "dbo:settings", DboIds.SettingsKey, "DBO 设置", "更新 DBO 清理保留策略与工具偏好设置。", null, http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, saved, DboJsonContext.Default.DboSettings).ConfigureAwait(false);
    });
}
