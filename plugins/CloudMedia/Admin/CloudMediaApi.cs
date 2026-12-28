using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetPress.Api;
using NetPress.Caching;
using NetPress.Media;
using NetPress.Plugins.CloudMedia.Data;
using NetPress.Plugins.CloudMedia.S3;
using NetPress.Plugins.CloudMedia.Settings;
using NetPress.Plugins.CloudMedia.Storage;
using NetPress.Plugins.CloudMedia.Sync;
using NetPress.Users;

namespace NetPress.Plugins.CloudMedia.Admin;

/// <summary>
/// Cloud Media 后台 REST API：
/// 全部使用原生 RequestDelegate 与 System.Text.Json 源生成，确保动态插件 ALC 安全卸载。
/// </summary>
internal static class CloudMediaApi
{
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/overview", GetOverviewAsync).RequireCapability();
        endpoints.MapGet("/settings", GetSettingsAsync).RequireCapability();
        endpoints.MapPut("/settings", SaveSettingsAsync).RequireCapability(CloudMediaIds.Manage);
        endpoints.MapPost("/connection/test", TestConnectionAsync).RequireCapability(CloudMediaIds.Manage);

        endpoints.MapGet("/sync/runs", GetSyncRunsAsync).RequireCapability();
        endpoints.MapPost("/sync/start", StartSyncAsync).RequireCapability(CloudMediaIds.Manage);
        endpoints.MapPost("/sync/runs/{id:long}/pause", PauseSyncAsync).RequireCapability(CloudMediaIds.Manage);
        endpoints.MapPost("/sync/runs/{id:long}/resume", ResumeSyncAsync).RequireCapability(CloudMediaIds.Manage);
        endpoints.MapPost("/sync/runs/{id:long}/cancel", CancelSyncAsync).RequireCapability(CloudMediaIds.Manage);

        endpoints.MapGet("/sync/errors", GetSyncErrorsAsync).RequireCapability();
        endpoints.MapPost("/sync/errors/retry", RetrySyncErrorsAsync).RequireCapability(CloudMediaIds.Manage);

        endpoints.MapGet("/objects", GetObjectsAsync).RequireCapability();
        endpoints.MapPost("/objects/{mediaId:long}/offload", OffloadSingleMediaAsync).RequireCapability(CloudMediaIds.Manage);
        endpoints.MapPost("/objects/{mediaId:long}/recall", RecallSingleMediaAsync).RequireCapability(CloudMediaIds.Manage);

        endpoints.MapGet("/bucket/objects", ListBucketObjectsAsync).RequireCapability();
        endpoints.MapGet("/bucket/preview/text", PreviewTextObjectAsync).RequireCapability();
        endpoints.MapGet("/bucket/preview/raw", PreviewRawObjectAsync).RequireCapability();
        endpoints.MapPost("/bucket/import", StartBucketImportAsync).RequireCapability(CloudMediaIds.Manage);
    }

    private static async Task GetOverviewAsync(HttpContext http)
    {
        NoStore(http);
        if (!await CanViewAsync(http))
        {
            await WriteErrorAsync(http, StatusCodes.Status403Forbidden, "forbidden", "缺少查看云存储状态的权限。");
            return;
        }

        var ct = http.RequestAborted;
        var db = http.RequestServices.GetRequiredService<CloudMediaDbContext>();
        var settingsStore = http.RequestServices.GetRequiredService<CloudMediaSettingsStore>();
        var media = http.RequestServices.GetRequiredService<IMediaLibrary>();

        var settings = await settingsStore.ReadAsync(ct);
        var totalMedia = (await media.QueryAsync(new MediaQuery { Page = 1, PageSize = 1 }, ct)).Total;

        var trackedObjects = await db.Objects.AsNoTracking().CountAsync(ct);
        var syncedMedia = await db.Objects.AsNoTracking()
            .Where(x => x.SyncState == CloudMediaIds.SyncStates.Synced && x.MediaId != null && x.Role == CloudMediaIds.Roles.Original)
            .Select(static x => x.MediaId!.Value)
            .Distinct()
            .CountAsync(ct);
        var cloudOnly = await db.Objects.AsNoTracking()
            .CountAsync(x => x.SyncState == CloudMediaIds.SyncStates.Synced && !x.LocalExists, ct);
        var dualCopy = await db.Objects.AsNoTracking()
            .CountAsync(x => x.SyncState == CloudMediaIds.SyncStates.Synced && x.LocalExists, ct);
        var externalCount = await db.Objects.AsNoTracking()
            .CountAsync(x => x.IsExternalImport, ct);
        var totalBytes = await db.Objects.AsNoTracking()
            .Where(x => x.SyncState == CloudMediaIds.SyncStates.Synced)
            .SumAsync(static x => (long?)x.SizeBytes, ct) ?? 0L;
        var unresolvedErrors = await db.SyncErrors.AsNoTracking().CountAsync(e => !e.Resolved, ct);

        var recentRows = await db.SyncRuns.AsNoTracking()
            .OrderByDescending(r => r.Id)
            .Take(10)
            .ToListAsync(ct);
        var recentDtos = recentRows.Select(MapRun).ToList();
        var active = recentDtos.FirstOrDefault(static r => CloudMediaIds.RunStatuses.IsActive(r.Status));

        var pendingMedia = Math.Max(0, totalMedia - syncedMedia);
        var response = new OverviewResponse(
            settings.Enabled,
            settings.HasConnectionConfigured,
            settings.Provider,
            settings.Bucket,
            settings.PublicBaseUrl,
            totalMedia,
            syncedMedia,
            pendingMedia,
            trackedObjects,
            cloudOnly,
            dualCopy,
            externalCount,
            totalBytes,
            unresolvedErrors,
            active,
            recentDtos);

        await WriteJsonAsync(http, response, CloudMediaJsonContext.Default.OverviewResponse);
    }

    private static async Task GetSettingsAsync(HttpContext http)
    {
        NoStore(http);
        if (!await CanViewAsync(http))
        {
            await WriteErrorAsync(http, StatusCodes.Status403Forbidden, "forbidden", "缺少查看云存储设置的权限。");
            return;
        }

        var ct = http.RequestAborted;
        var settingsStore = http.RequestServices.GetRequiredService<CloudMediaSettingsStore>();
        var runtime = http.RequestServices.GetRequiredService<CloudMediaRuntimeState>();
        var sync = http.RequestServices.GetRequiredService<CloudSyncService>();

        var settings = await settingsStore.ReadAsync(ct);
        var hasCloudOnly = await sync.HasCloudOnlyObjectsAsync(ct);
        var canManage = await HasManageAsync(http);

        var response = MapSettings(settings, hasCloudOnly, runtime, redactCredentials: !canManage);
        await WriteJsonAsync(http, response, CloudMediaJsonContext.Default.SettingsResponse);
    }

    private static async Task SaveSettingsAsync(HttpContext http)
    {
        NoStore(http);
        var ct = http.RequestAborted;
        var update = await ReadJsonAsync(http, CloudMediaJsonContext.Default.CloudMediaSettingsUpdate, ct);
        if (update is null)
        {
            return;
        }

        var settingsStore = http.RequestServices.GetRequiredService<CloudMediaSettingsStore>();
        var runtime = http.RequestServices.GetRequiredService<CloudMediaRuntimeState>();
        var sync = http.RequestServices.GetRequiredService<CloudSyncService>();
        var s3Factory = http.RequestServices.GetRequiredService<IS3ClientFactory>();
        var invalidator = http.RequestServices.GetService<IPublicPageCacheInvalidator>();

        var previous = runtime.Current;
        var bucketSwitched = false;
        CloudMediaSettings saved;
        try
        {
            saved = await settingsStore.SaveAsync(
                update,
                validateTransition: async (current, next, token) =>
                {
                    var hasCloudOnly = await sync.HasCloudOnlyObjectsAsync(token);
                    if (current.Enabled && !next.Enabled && hasCloudOnly)
                    {
                        throw new ArgumentException("当前仍有仅云端对象（未保留本地副本），直接关闭云存储总开关会导致媒体断链；请先执行「云端拉回本地（Recall）」后再关闭。");
                    }

                    var bucketChanged = !string.IsNullOrWhiteSpace(current.Bucket)
                        && (!string.Equals(current.Bucket, next.Bucket, StringComparison.Ordinal)
                            || !string.Equals(current.Endpoint, next.Endpoint, StringComparison.OrdinalIgnoreCase));
                    if (bucketChanged)
                    {
                        if (await sync.HasActiveRunAsync(token))
                        {
                            throw new ArgumentException("当前有进行中或已暂停的同步任务，请先完成或取消任务后再更换 Bucket 或 Endpoint。");
                        }

                        if (hasCloudOnly)
                        {
                            throw new ArgumentException("当前仍有仅云端对象（未保留本地副本），禁止直接更换 Bucket 或 Endpoint；请先执行「云端拉回本地（Recall）」后再切换存储桶。");
                        }

                        bucketSwitched = true;
                    }
                },
                cancellationToken: ct);
        }
        catch (CloudMediaConflictException ex)
        {
            await WriteErrorAsync(http, StatusCodes.Status409Conflict, "version_conflict", ex.Message);
            return;
        }
        catch (ArgumentException ex)
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "invalid_settings", ex.Message);
            return;
        }

        if (bucketSwitched)
        {
            await sync.ResetMappingsForBucketSwitchAsync(ct);
        }

        s3Factory.Invalidate();

        var deliveryChanged = bucketSwitched
            || previous.Enabled != saved.Enabled
            || !string.Equals(previous.PublicBaseUrl, saved.PublicBaseUrl, StringComparison.OrdinalIgnoreCase)
            || previous.RewriteDeliveryUrls != saved.RewriteDeliveryUrls;
        if (deliveryChanged && invalidator is not null)
        {
            try
            {
                await invalidator.InvalidateByTagAsync("contents", ct);
            }
            catch
            {
                // 缓存驱逐失败不阻断设置保存。
            }
        }

        var hasCloudOnly = await sync.HasCloudOnlyObjectsAsync(ct);
        await WriteJsonAsync(http, MapSettings(saved, hasCloudOnly, runtime, redactCredentials: false), CloudMediaJsonContext.Default.SettingsResponse);
    }

    private static async Task TestConnectionAsync(HttpContext http)
    {
        NoStore(http);
        var ct = http.RequestAborted;
        CloudMediaSettingsUpdate? draft = null;
        if (http.Request.ContentLength is > 0)
        {
            draft = await ReadJsonAsync(http, CloudMediaJsonContext.Default.CloudMediaSettingsUpdate, ct);
            if (draft is null)
            {
                return;
            }
        }

        var settingsStore = http.RequestServices.GetRequiredService<CloudMediaSettingsStore>();
        var tester = http.RequestServices.GetRequiredService<S3ConnectionTester>();

        CloudMediaSettings candidate;
        try
        {
            candidate = await settingsStore.BuildTestSettingsAsync(draft, ct);
        }
        catch (ArgumentException ex)
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "invalid_settings", ex.Message);
            return;
        }

        var result = await tester.RunAsync(candidate, ct);
        await WriteJsonAsync(http, result, CloudMediaJsonContext.Default.ConnectionTestResult);
    }

    private static async Task GetSyncRunsAsync(HttpContext http)
    {
        NoStore(http);
        if (!await CanViewAsync(http))
        {
            await WriteErrorAsync(http, StatusCodes.Status403Forbidden, "forbidden", "缺少查看任务进度的权限。");
            return;
        }

        var ct = http.RequestAborted;
        var db = http.RequestServices.GetRequiredService<CloudMediaDbContext>();
        var rows = await db.SyncRuns.AsNoTracking().OrderByDescending(r => r.Id).Take(20).ToListAsync(ct);
        var dtos = rows.Select(MapRun).ToList();
        var active = dtos.FirstOrDefault(static r => CloudMediaIds.RunStatuses.IsActive(r.Status));
        await WriteJsonAsync(http, new SyncRunsResponse(active, dtos), CloudMediaJsonContext.Default.SyncRunsResponse);
    }

    private static async Task StartSyncAsync(HttpContext http)
    {
        NoStore(http);
        var ct = http.RequestAborted;
        var req = await ReadJsonAsync(http, CloudMediaJsonContext.Default.StartSyncRequest, ct);
        if (req is null)
        {
            return;
        }

        if (string.Equals(req.RunType, CloudMediaIds.RunTypes.BucketImport, StringComparison.Ordinal))
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "invalid_run_type", "桶导入请使用 /bucket/import 接口。");
            return;
        }

        var sync = http.RequestServices.GetRequiredService<CloudSyncService>();
        var operatorId = http.User.GetUserId();
        try
        {
            var run = await sync.StartRunAsync(req.RunType, null, operatorId, ct);
            await WriteJsonAsync(http, MapRun(run), CloudMediaJsonContext.Default.SyncRunDto);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "sync_start_failed", ex.Message);
        }
    }

    private static async Task PauseSyncAsync(HttpContext http)
    {
        NoStore(http);
        if (!TryGetRouteLong(http, "id", out var id))
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "invalid_id", "无效的任务 ID。");
            return;
        }

        var sync = http.RequestServices.GetRequiredService<CloudSyncService>();
        var run = await sync.PauseRunAsync(id, http.RequestAborted);
        if (run is null)
        {
            await WriteErrorAsync(http, StatusCodes.Status404NotFound, "not_found", "任务不存在。");
            return;
        }

        await WriteJsonAsync(http, MapRun(run), CloudMediaJsonContext.Default.SyncRunDto);
    }

    private static async Task ResumeSyncAsync(HttpContext http)
    {
        NoStore(http);
        if (!TryGetRouteLong(http, "id", out var id))
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "invalid_id", "无效的任务 ID。");
            return;
        }

        var sync = http.RequestServices.GetRequiredService<CloudSyncService>();
        var run = await sync.ResumeRunAsync(id, http.RequestAborted);
        if (run is null)
        {
            await WriteErrorAsync(http, StatusCodes.Status404NotFound, "not_found", "任务不存在。");
            return;
        }

        await WriteJsonAsync(http, MapRun(run), CloudMediaJsonContext.Default.SyncRunDto);
    }

    private static async Task CancelSyncAsync(HttpContext http)
    {
        NoStore(http);
        if (!TryGetRouteLong(http, "id", out var id))
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "invalid_id", "无效的任务 ID。");
            return;
        }

        var sync = http.RequestServices.GetRequiredService<CloudSyncService>();
        var run = await sync.CancelRunAsync(id, http.RequestAborted);
        if (run is null)
        {
            await WriteErrorAsync(http, StatusCodes.Status404NotFound, "not_found", "任务不存在。");
            return;
        }

        await WriteJsonAsync(http, MapRun(run), CloudMediaJsonContext.Default.SyncRunDto);
    }

    private static async Task GetSyncErrorsAsync(HttpContext http)
    {
        NoStore(http);
        if (!await CanViewAsync(http))
        {
            await WriteErrorAsync(http, StatusCodes.Status403Forbidden, "forbidden", "缺少查看失败明细的权限。");
            return;
        }

        var ct = http.RequestAborted;
        var db = http.RequestServices.GetRequiredService<CloudMediaDbContext>();
        var page = ParseInt(http.Request.Query["page"], 1, 1, 10_000);
        var pageSize = ParseInt(http.Request.Query["pageSize"], 20, 1, 100);
        var includeResolved = string.Equals(http.Request.Query["resolved"].ToString(), "all", StringComparison.OrdinalIgnoreCase);

        IQueryable<SyncErrorRow> query = db.SyncErrors.AsNoTracking();
        if (!includeResolved)
        {
            query = query.Where(static e => !e.Resolved);
        }

        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderByDescending(static e => e.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);
        var dtos = rows.Select(static e => new SyncErrorDto(
            e.Id, e.RunId, e.MediaId, e.TargetPath, e.ErrorCode, e.ErrorMessage, e.RetryCount, e.Resolved, e.CreatedAt)).ToList();

        await WriteJsonAsync(http, new PagedResult<SyncErrorDto>(dtos, page, pageSize, total), CloudMediaJsonContext.Default.PagedResultSyncErrorDto);
    }

    private static async Task RetrySyncErrorsAsync(HttpContext http)
    {
        NoStore(http);
        var ct = http.RequestAborted;
        RetryErrorsRequest? req = null;
        if (http.Request.ContentLength is > 0)
        {
            req = await ReadJsonAsync(http, CloudMediaJsonContext.Default.RetryErrorsRequest, ct);
            if (req is null)
            {
                return;
            }
        }

        var sync = http.RequestServices.GetRequiredService<CloudSyncService>();
        var browser = http.RequestServices.GetRequiredService<CloudBucketBrowser>();
        try
        {
            var (retried, succeeded, failed) = await sync.RetryErrorsAsync(req?.ErrorIds, browser, http.User.GetUserId(), ct);
            await WriteJsonAsync(http, new RetryErrorsResponse(retried, succeeded, failed), CloudMediaJsonContext.Default.RetryErrorsResponse);
        }
        catch (InvalidOperationException ex)
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "retry_failed", ex.Message);
        }
    }

    private static async Task GetObjectsAsync(HttpContext http)
    {
        NoStore(http);
        if (!await CanViewAsync(http))
        {
            await WriteErrorAsync(http, StatusCodes.Status403Forbidden, "forbidden", "缺少查看对象台账的权限。");
            return;
        }

        var ct = http.RequestAborted;
        var db = http.RequestServices.GetRequiredService<CloudMediaDbContext>();
        var runtime = http.RequestServices.GetRequiredService<CloudMediaRuntimeState>();
        var settings = runtime.Current;

        var filter = http.Request.Query["filter"].ToString().Trim();
        var search = http.Request.Query["search"].ToString().Trim();
        var page = ParseInt(http.Request.Query["page"], 1, 1, 10_000);
        var pageSize = ParseInt(http.Request.Query["pageSize"], 20, 1, 100);

        IQueryable<CloudObjectRow> query = db.Objects.AsNoTracking();
        query = filter switch
        {
            "cloud-only" => query.Where(static x => !x.LocalExists),
            "dual" => query.Where(static x => x.LocalExists),
            "external" => query.Where(static x => x.IsExternalImport),
            "failed" => query.Where(static x => x.SyncState == CloudMediaIds.SyncStates.Failed),
            _ => query,
        };

        if (search.Length > 0)
        {
            var term = search;
            query = query.Where(x => x.LocalPath.Contains(term) || x.RemoteKey.Contains(term));
        }

        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderByDescending(static x => x.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        var dtos = rows.Select(x => new CloudObjectDto(
            x.Id,
            x.LocalPath,
            x.MediaId,
            x.Role,
            x.Provider,
            x.Bucket,
            x.RemoteKey,
            x.SizeBytes,
            x.MimeType,
            x.SyncState,
            x.LocalExists,
            x.IsExternalImport,
            string.IsNullOrWhiteSpace(settings.PublicBaseUrl)
                ? runtime.MediaPublicPath + "/" + x.LocalPath
                : CloudKeyBuilder.BuildPublicUrl(settings.PublicBaseUrl, x.RemoteKey),
            x.SyncedAt,
            x.VerifiedAt)).ToList();

        await WriteJsonAsync(http, new PagedResult<CloudObjectDto>(dtos, page, pageSize, total), CloudMediaJsonContext.Default.PagedResultCloudObjectDto);
    }

    private static async Task OffloadSingleMediaAsync(HttpContext http)
    {
        NoStore(http);
        if (!TryGetRouteLong(http, "mediaId", out var mediaId))
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "invalid_id", "无效的媒体 ID。");
            return;
        }

        var sync = http.RequestServices.GetRequiredService<CloudSyncService>();
        try
        {
            var (files, bytes) = await sync.OffloadSingleMediaAsync(mediaId, http.RequestAborted);
            await WriteJsonAsync(http, new SingleMediaActionResponse(mediaId, files, bytes), CloudMediaJsonContext.Default.SingleMediaActionResponse);
        }
        catch (KeyNotFoundException ex)
        {
            await WriteErrorAsync(http, StatusCodes.Status404NotFound, "not_found", ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "offload_failed", ex.Message);
        }
    }

    private static async Task RecallSingleMediaAsync(HttpContext http)
    {
        NoStore(http);
        if (!TryGetRouteLong(http, "mediaId", out var mediaId))
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "invalid_id", "无效的媒体 ID。");
            return;
        }

        var sync = http.RequestServices.GetRequiredService<CloudSyncService>();
        try
        {
            var (files, bytes) = await sync.RecallSingleMediaAsync(mediaId, http.RequestAborted);
            await WriteJsonAsync(http, new SingleMediaActionResponse(mediaId, files, bytes), CloudMediaJsonContext.Default.SingleMediaActionResponse);
        }
        catch (InvalidOperationException ex)
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "recall_failed", ex.Message);
        }
    }

    private static async Task ListBucketObjectsAsync(HttpContext http)
    {
        NoStore(http);
        if (!await CanViewAsync(http))
        {
            await WriteErrorAsync(http, StatusCodes.Status403Forbidden, "forbidden", "缺少浏览云端桶的权限。");
            return;
        }

        var ct = http.RequestAborted;
        var browser = http.RequestServices.GetRequiredService<CloudBucketBrowser>();
        var prefix = http.Request.Query["prefix"].ToString();
        var token = http.Request.Query["continuationToken"].ToString();
        var untrackedOnly = string.Equals(http.Request.Query["untrackedOnly"].ToString(), "true", StringComparison.OrdinalIgnoreCase);
        var pageSize = ParseInt(http.Request.Query["pageSize"], 50, 1, 100);

        try
        {
            var page = await browser.ListAsync(prefix, token, untrackedOnly, pageSize, ct);
            var response = new BucketBrowseResponse(
                page.Prefix,
                page.Folders,
                page.Objects,
                page.NextContinuationToken,
                page.IsTruncated,
                page.SiteMaxSizeBytes);
            await WriteJsonAsync(http, response, CloudMediaJsonContext.Default.BucketBrowseResponse);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "bucket_list_failed", ex.Message);
        }
    }

    private static async Task PreviewTextObjectAsync(HttpContext http)
    {
        NoStore(http);
        if (!await CanViewAsync(http))
        {
            await WriteErrorAsync(http, StatusCodes.Status403Forbidden, "forbidden", "缺少预览云端文件的权限。");
            return;
        }

        var key = http.Request.Query["key"].ToString();
        var previewer = http.RequestServices.GetRequiredService<CloudObjectPreviewer>();
        try
        {
            var dto = await previewer.ReadTextAsync(key, http.RequestAborted);
            await WriteJsonAsync(http, dto, CloudMediaJsonContext.Default.ObjectTextPreviewDto);
        }
        catch (KeyNotFoundException ex)
        {
            await WriteErrorAsync(http, StatusCodes.Status404NotFound, "not_found", ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "preview_failed", ex.Message);
        }
    }

    private static async Task PreviewRawObjectAsync(HttpContext http)
    {
        NoStore(http);
        if (!await CanViewAsync(http))
        {
            await WriteErrorAsync(http, StatusCodes.Status403Forbidden, "forbidden", "缺少预览云端文件的权限。");
            return;
        }

        var key = http.Request.Query["key"].ToString();
        var previewer = http.RequestServices.GetRequiredService<CloudObjectPreviewer>();
        try
        {
            var binary = await previewer.OpenBinaryAsync(key, http.RequestAborted);
            await using var stream = binary.Content;

            http.Response.StatusCode = StatusCodes.Status200OK;
            http.Response.ContentType = binary.ContentType;
            if (binary.SizeBytes > 0)
            {
                http.Response.ContentLength = binary.SizeBytes;
            }
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            http.Response.Headers["Content-Security-Policy"] = "sandbox";
            http.Response.Headers["Content-Disposition"] = "inline";

            await stream.CopyToAsync(http.Response.Body, http.RequestAborted);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            // 浏览器提前关闭预览弹窗取消流传输，属正常行为。
        }
        catch (KeyNotFoundException ex)
        {
            await WriteErrorAsync(http, StatusCodes.Status404NotFound, "not_found", ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "preview_failed", ex.Message);
        }
    }

    private static async Task StartBucketImportAsync(HttpContext http)
    {
        NoStore(http);
        var ct = http.RequestAborted;
        var req = await ReadJsonAsync(http, CloudMediaJsonContext.Default.BucketImportRequest, ct);
        if (req is null)
        {
            return;
        }

        var sync = http.RequestServices.GetRequiredService<CloudSyncService>();
        try
        {
            var run = await sync.StartRunAsync(CloudMediaIds.RunTypes.BucketImport, req.Keys, http.User.GetUserId(), ct);
            await WriteJsonAsync(http, MapRun(run), CloudMediaJsonContext.Default.SyncRunDto);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "bucket_import_failed", ex.Message);
        }
    }

    private static SyncRunDto MapRun(SyncRunRow r) => new(
        r.Id,
        r.RunType,
        r.Status,
        r.TotalItems,
        r.ProcessedItems,
        r.SucceededItems,
        r.SkippedItems,
        r.FailedItems,
        r.BytesTransferred,
        r.SummaryMessage,
        r.StartedAt,
        r.FinishedAt,
        r.UpdatedAt);

    private static SettingsResponse MapSettings(
        CloudMediaSettings s,
        bool hasCloudOnly,
        CloudMediaRuntimeState runtime,
        bool redactCredentials) => new(
        s.Version,
        s.Enabled,
        s.Provider,
        s.Endpoint,
        s.Region,
        s.Bucket,
        redactCredentials ? CloudMediaSettings.MaskSecret(s.AccessKeyId) : s.AccessKeyId,
        redactCredentials ? CloudMediaSettings.MaskSecret(s.ResolvedSecretAccessKey) : s.ResolvedSecretAccessKey,
        s.EnvOverrides,
        s.KeyPrefix,
        s.PublicBaseUrl,
        s.KnownBaseUrls,
        s.ForcePathStyle,
        s.UseChunkEncoding,
        s.DisablePayloadSigning,
        s.DisableDefaultChecksumValidation,
        s.SupportsConditionalPut,
        s.ObjectAcl,
        s.AutoOffloadNewUploads,
        s.KeepLocalCopy,
        s.FallbackToLocalOnError,
        s.EnableObjectVersioning,
        s.CacheControl,
        s.NormalizeUrlsOnSave,
        s.RewriteDeliveryUrls,
        s.RedirectMissingLocal,
        s.DeleteRemoteOnMediaDelete,
        s.ProtectExternalObjectsOnDelete,
        hasCloudOnly,
        runtime.MediaMaxSize,
        runtime.MediaPublicPath,
        S3ProviderPresets.All);

    private static async Task<bool> CanViewAsync(HttpContext http)
    {
        var checker = http.RequestServices.GetRequiredService<ICapabilityChecker>();
        return await checker.HasAsync(http.User, CloudMediaIds.View, http.RequestAborted)
            || await checker.HasAsync(http.User, CloudMediaIds.Manage, http.RequestAborted);
    }

    private static async Task<bool> HasManageAsync(HttpContext http)
    {
        var checker = http.RequestServices.GetRequiredService<ICapabilityChecker>();
        return await checker.HasAsync(http.User, CloudMediaIds.Manage, http.RequestAborted);
    }

    private static void NoStore(HttpContext http) =>
        http.Response.Headers.CacheControl = "no-store";

    private static bool TryGetRouteLong(HttpContext http, string name, out long value)
    {
        value = 0;
        var raw = http.Request.RouteValues[name]?.ToString();
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value > 0;
    }

    private static int ParseInt(string? raw, int fallback, int min, int max) =>
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, min, max)
            : fallback;

    private static async Task<T?> ReadJsonAsync<T>(HttpContext http, JsonTypeInfo<T> typeInfo, CancellationToken ct)
        where T : class
    {
        try
        {
            var value = await JsonSerializer.DeserializeAsync(http.Request.Body, typeInfo, ct);
            if (value is null)
            {
                await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "empty_body", "请求体不能为空。");
                return null;
            }

            return value;
        }
        catch (JsonException ex)
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "invalid_json", $"JSON 格式错误：{ex.Message}");
            return null;
        }
    }

    private static async Task WriteJsonAsync<T>(HttpContext http, T value, JsonTypeInfo<T> typeInfo)
    {
        http.Response.ContentType = "application/json; charset=utf-8";
        var relaxed = (JsonTypeInfo<T>)(CloudMediaJsonContext.Relaxed.GetTypeInfo(typeof(T)) ?? typeInfo);
        await JsonSerializer.SerializeAsync(http.Response.Body, value, relaxed, http.RequestAborted);
    }

    private static async Task WriteErrorAsync(HttpContext http, int statusCode, string code, string message)
    {
        http.Response.StatusCode = statusCode;
        http.Response.ContentType = "application/problem+json; charset=utf-8";
        await JsonSerializer.SerializeAsync(
            http.Response.Body,
            new ApiErrorResponse(message, message, code),
            CloudMediaJsonContext.Relaxed.ApiErrorResponse,
            http.RequestAborted);
    }
}
