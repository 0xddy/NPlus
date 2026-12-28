using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NetPress.Caching;
using NetPress.Contents;
using NetPress.Jobs;
using NetPress.Media;
using NetPress.Plugins.CloudMedia.Data;
using NetPress.Plugins.CloudMedia.S3;
using NetPress.Plugins.CloudMedia.Settings;
using NetPress.Plugins.CloudMedia.Storage;
using NetPress.Sites;

namespace NetPress.Plugins.CloudMedia.Sync;

internal sealed record SyncBatchJobPayload(long RunId);

internal sealed record SyncRunPayload(IReadOnlyList<string>? BucketKeys = null, long? OperatorId = null);

/// <summary>
/// 存量双向同步、单条同步、失败重试、切桶重置、索引预热与 MediaHooks 关联回填服务。
/// </summary>
internal sealed class CloudSyncService(
    CloudMediaDbContext db,
    CloudMediaRuntimeState runtime,
    CloudObjectIndex index,
    CloudHybridFileStore hybridStore,
    IS3ClientFactory s3Factory,
    IMediaLibrary mediaLibrary,
    IContentStore contentStore,
    IJobQueue jobQueue,
    IDistributedLock locks,
    ISiteInfo siteInfo,
    TimeProvider clock,
    ILogger<CloudSyncService> logger,
    IPublicPageCacheInvalidator? cacheInvalidator = null)
{
    /// <summary>Shell 启动就绪后预热内存索引，并将无心跳僵死任务标记为 paused 供人工继续。</summary>
    public async Task WarmupAsync(CancellationToken cancellationToken = default)
    {
        var rows = await db.Objects.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        index.LoadSnapshot(rows.Select(CloudHybridFileStore.ToEntry));

        var staleCutoff = clock.GetUtcNow().UtcDateTime.AddMinutes(-6);
        var staleRuns = await db.SyncRuns
            .Where(r => r.Status == CloudMediaIds.RunStatuses.Running && r.UpdatedAt < staleCutoff)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (staleRuns.Count > 0)
        {
            var now = clock.GetUtcNow().UtcDateTime;
            foreach (var run in staleRuns)
            {
                run.Status = CloudMediaIds.RunStatuses.Paused;
                run.SummaryMessage = "上次执行因进程重启中断，已自动暂停，可点击继续。";
                run.UpdatedAt = now;
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>响应 MediaHooks.Uploaded / Updated：回填对象表中的 media_id 与文件角色。</summary>
    public async Task BackfillMediaAssociationAsync(MediaItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        var collected = MediaPathCollector.Collect(
            item,
            runtime.MediaPublicPath,
            siteInfo.Current.Url,
            runtime.Current,
            index);
        if (collected.Count == 0)
        {
            return;
        }

        var pathSet = collected.Select(static c => c.LocalPath).ToArray();
        var roleByPath = collected.ToDictionary(static c => c.LocalPath, static c => c.Role, StringComparer.Ordinal);
        var rows = await db.Objects
            .Where(x => pathSet.Contains(x.LocalPath))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return;
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var changed = false;
        foreach (var row in rows)
        {
            var expectedRole = roleByPath.GetValueOrDefault(row.LocalPath, CloudMediaIds.Roles.Unknown);
            if (row.MediaId != item.Id || !string.Equals(row.Role, expectedRole, StringComparison.Ordinal))
            {
                row.MediaId = item.Id;
                row.Role = expectedRole;
                row.UpdatedAt = now;
                changed = true;
            }
        }

        if (changed)
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            foreach (var row in rows)
            {
                index.Upsert(CloudHybridFileStore.ToEntry(row));
            }
        }
    }

    public Task<bool> HasCloudOnlyObjectsAsync(CancellationToken cancellationToken = default) =>
        db.Objects.AsNoTracking().AnyAsync(
            x => x.SyncState == CloudMediaIds.SyncStates.Synced && !x.LocalExists,
            cancellationToken);

    public Task<bool> HasActiveRunAsync(CancellationToken cancellationToken = default) =>
        db.SyncRuns.AsNoTracking().AnyAsync(
            r => r.Status == CloudMediaIds.RunStatuses.Running
                || r.Status == CloudMediaIds.RunStatuses.Paused
                || r.Status == CloudMediaIds.RunStatuses.Cancelling,
            cancellationToken);

    /// <summary>
    /// 切换 Bucket 或 Endpoint 后清空旧桶对象映射与内存索引，并关闭旧桶遗留的远端删除失败记录，
    /// 防止旧映射继续指向新桶导致 404 或误删新桶同名对象。
    /// </summary>
    public async Task ResetMappingsForBucketSwitchAsync(CancellationToken cancellationToken = default)
    {
        await using var lease = await locks.AcquireAsync(CloudMediaIds.SyncRunLock, cancellationToken).ConfigureAwait(false);

        var oldObjects = await db.Objects.ToListAsync(cancellationToken).ConfigureAwait(false);
        if (oldObjects.Count > 0)
        {
            db.Objects.RemoveRange(oldObjects);
        }

        var oldDeleteErrors = await db.SyncErrors
            .Where(e => !e.Resolved && e.ErrorCode == "remote_delete_failed")
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        foreach (var err in oldDeleteErrors)
        {
            err.Resolved = true;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        index.Clear();
    }

    public async Task<SyncRunRow> StartRunAsync(
        string runType,
        IReadOnlyList<string>? bucketKeys,
        long? operatorId,
        CancellationToken cancellationToken = default)
    {
        if (!CloudMediaIds.RunTypes.IsKnown(runType))
        {
            throw new ArgumentException($"不支持的任务类型「{runType}」。");
        }

        var settings = runtime.Current;
        ValidateRunPreconditions(runType, settings);

        List<string>? normalizedKeys = null;
        if (string.Equals(runType, CloudMediaIds.RunTypes.BucketImport, StringComparison.Ordinal))
        {
            normalizedKeys = (bucketKeys ?? [])
                .Where(static k => !string.IsNullOrWhiteSpace(k))
                .Select(static k => k.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (normalizedKeys.Count == 0)
            {
                throw new ArgumentException("请至少选择 1 个要导入的云端对象。");
            }
        }

        await using var lease = await locks.AcquireAsync(CloudMediaIds.SyncRunLock, cancellationToken).ConfigureAwait(false);

        var active = await db.SyncRuns.AsNoTracking()
            .FirstOrDefaultAsync(
                r => r.Status == CloudMediaIds.RunStatuses.Running
                    || r.Status == CloudMediaIds.RunStatuses.Paused
                    || r.Status == CloudMediaIds.RunStatuses.Cancelling,
                cancellationToken)
            .ConfigureAwait(false);
        if (active is not null)
        {
            throw new InvalidOperationException($"已有进行中或已暂停的批次任务（#{active.Id} {active.RunType}），请先完成或取消后再发起新任务。");
        }

        var estimatedTotal = await EstimateTotalAsync(runType, normalizedKeys, cancellationToken).ConfigureAwait(false);
        var now = clock.GetUtcNow().UtcDateTime;
        var payloadJson = JsonSerializer.Serialize(
            new SyncRunPayload(normalizedKeys, operatorId),
            CloudMediaJsonContext.Relaxed.SyncRunPayload);

        var run = new SyncRunRow
        {
            RunType = runType,
            Status = CloudMediaIds.RunStatuses.Running,
            CursorTime = null,
            CursorId = 0,
            PayloadJson = payloadJson,
            TotalItems = estimatedTotal,
            SummaryMessage = "任务已入队，等待后台执行。",
            OperatorId = operatorId,
            StartedAt = now,
            UpdatedAt = now,
        };

        db.SyncRuns.Add(run);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await EnqueueSliceAsync(run.Id, 0, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            run.Status = CloudMediaIds.RunStatuses.Failed;
            run.FinishedAt = clock.GetUtcNow().UtcDateTime;
            run.UpdatedAt = run.FinishedAt.Value;
            run.SummaryMessage = "任务入队失败：" + Truncate(ex.Message, 420);
            await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        return run;
    }

    public async Task<SyncRunRow?> PauseRunAsync(long runId, CancellationToken cancellationToken = default)
    {
        var run = await db.SyncRuns.SingleOrDefaultAsync(r => r.Id == runId, cancellationToken).ConfigureAwait(false);
        if (run is null || run.Status != CloudMediaIds.RunStatuses.Running)
        {
            return run;
        }

        run.Status = CloudMediaIds.RunStatuses.Paused;
        run.SummaryMessage = "任务已暂停。";
        run.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return run;
    }

    public async Task<SyncRunRow?> ResumeRunAsync(long runId, CancellationToken cancellationToken = default)
    {
        var run = await db.SyncRuns.SingleOrDefaultAsync(r => r.Id == runId, cancellationToken).ConfigureAwait(false);
        if (run is null || run.Status != CloudMediaIds.RunStatuses.Paused)
        {
            return run;
        }

        ValidateRunPreconditions(run.RunType, runtime.Current);

        run.Status = CloudMediaIds.RunStatuses.Running;
        run.SummaryMessage = "任务已恢复执行。";
        run.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await EnqueueSliceAsync(run.Id, run.CursorId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            run.Status = CloudMediaIds.RunStatuses.Paused;
            run.UpdatedAt = clock.GetUtcNow().UtcDateTime;
            run.SummaryMessage = "恢复入队失败，已保持暂停：" + Truncate(ex.Message, 400);
            await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        return run;
    }

    public async Task<SyncRunRow?> CancelRunAsync(long runId, CancellationToken cancellationToken = default)
    {
        var run = await db.SyncRuns.SingleOrDefaultAsync(r => r.Id == runId, cancellationToken).ConfigureAwait(false);
        if (run is null || CloudMediaIds.RunStatuses.IsTerminal(run.Status))
        {
            return run;
        }

        var now = clock.GetUtcNow().UtcDateTime;
        if (run.Status == CloudMediaIds.RunStatuses.Paused)
        {
            run.Status = CloudMediaIds.RunStatuses.Cancelled;
            run.FinishedAt = now;
            run.SummaryMessage = "任务已取消。";
        }
        else
        {
            run.Status = CloudMediaIds.RunStatuses.Cancelling;
            run.SummaryMessage = "正在取消任务，当前条目完成后停止。";
        }

        run.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return run;
    }

    /// <summary>执行一个分片（受条数 20 与耗时软预算 90 秒双重约束，远低于宿主 5 分钟租约）。</summary>
    public async Task ExecuteSliceAsync(long runId, CloudBucketBrowser bucketBrowser, CancellationToken cancellationToken = default)
    {
        await using var lease = await locks.AcquireAsync(CloudMediaIds.SyncRunLock, cancellationToken).ConfigureAwait(false);

        var run = await db.SyncRuns.SingleOrDefaultAsync(r => r.Id == runId, cancellationToken).ConfigureAwait(false);
        if (run is null)
        {
            return;
        }

        if (run.Status == CloudMediaIds.RunStatuses.Cancelling)
        {
            run.Status = CloudMediaIds.RunStatuses.Cancelled;
            run.FinishedAt = clock.GetUtcNow().UtcDateTime;
            run.SummaryMessage = "任务已取消。";
            run.UpdatedAt = run.FinishedAt.Value;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (run.Status != CloudMediaIds.RunStatuses.Running)
        {
            return;
        }

        var sw = Stopwatch.StartNew();
        var hasMore = false;
        try
        {
            ValidateRunPreconditions(run.RunType, runtime.Current);
            hasMore = run.RunType switch
            {
                CloudMediaIds.RunTypes.Offload => await RunOffloadSliceAsync(run, sw, cancellationToken).ConfigureAwait(false),
                CloudMediaIds.RunTypes.RemoveLocal => await RunRemoveLocalSliceAsync(run, sw, cancellationToken).ConfigureAwait(false),
                CloudMediaIds.RunTypes.Recall => await RunRecallSliceAsync(run, sw, cancellationToken).ConfigureAwait(false),
                CloudMediaIds.RunTypes.Verify => await RunVerifySliceAsync(run, sw, cancellationToken).ConfigureAwait(false),
                CloudMediaIds.RunTypes.BucketImport => await RunBucketImportSliceAsync(run, bucketBrowser, sw, cancellationToken).ConfigureAwait(false),
                _ => false,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "批处理任务 #{RunId}（{RunType}）分片执行异常。", run.Id, run.RunType);
            run.Status = CloudMediaIds.RunStatuses.Failed;
            run.FinishedAt = clock.GetUtcNow().UtcDateTime;
            run.SummaryMessage = "任务执行异常：" + Truncate(ex.Message, 420);
            run.UpdatedAt = run.FinishedAt.Value;
            await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            return;
        }

        await db.Entry(run).ReloadAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.GetUtcNow().UtcDateTime;

        if (run.Status == CloudMediaIds.RunStatuses.Cancelling)
        {
            run.Status = CloudMediaIds.RunStatuses.Cancelled;
            run.FinishedAt = now;
            run.SummaryMessage = $"任务已取消（已处理 {run.ProcessedItems} 项，成功 {run.SucceededItems}，失败 {run.FailedItems}）。";
            run.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (run.Status == CloudMediaIds.RunStatuses.Paused)
        {
            return;
        }

        if (hasMore)
        {
            run.SummaryMessage = $"进行中：已处理 {run.ProcessedItems}/{Math.Max(run.TotalItems, run.ProcessedItems)}（成功 {run.SucceededItems}，跳过 {run.SkippedItems}，失败 {run.FailedItems}）。";
            run.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                await EnqueueSliceAsync(run.Id, run.CursorId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                run.Status = CloudMediaIds.RunStatuses.Paused;
                run.UpdatedAt = clock.GetUtcNow().UtcDateTime;
                run.SummaryMessage = "投递下一分片失败，任务已自动暂停，可点击继续：" + Truncate(ex.Message, 380);
                await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }

            return;
        }

        run.Status = CloudMediaIds.RunStatuses.Completed;
        run.FinishedAt = now;
        run.UpdatedAt = now;
        run.SummaryMessage = $"已完成：共处理 {run.ProcessedItems} 项（成功 {run.SucceededItems}，跳过 {run.SkippedItems}，失败 {run.FailedItems}）。";
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        if ((run.RunType is CloudMediaIds.RunTypes.Offload or CloudMediaIds.RunTypes.Recall) && run.SucceededItems > 0)
        {
            await InvalidateContentsCacheAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>单条媒体立即同步上云。</summary>
    public async Task<(int UploadedFiles, long BytesTransferred)> OffloadSingleMediaAsync(long mediaId, CancellationToken cancellationToken = default)
    {
        var settings = runtime.Current;
        ValidateRunPreconditions(CloudMediaIds.RunTypes.Offload, settings);

        var item = await mediaLibrary.GetAsync(mediaId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"媒体 #{mediaId} 不存在。");

        var (uploaded, bytes) = await OffloadMediaItemCoreAsync(item, settings, cancellationToken).ConfigureAwait(false);
        if (uploaded > 0 && cacheInvalidator is not null)
        {
            await cacheInvalidator.InvalidateByTagAsync($"media:{mediaId}", cancellationToken).ConfigureAwait(false);
        }

        return (uploaded, bytes);
    }

    /// <summary>单条媒体全部云端文件拉回本地（复用宿主 LocalFileStore 原子写）。</summary>
    public async Task<(int RecalledFiles, long BytesTransferred)> RecallSingleMediaAsync(long mediaId, CancellationToken cancellationToken = default)
    {
        var settings = runtime.Current;
        if (!settings.HasConnectionConfigured)
        {
            throw new InvalidOperationException("云存储连接尚未配置完成。");
        }

        var rows = await db.Objects
            .Where(x => x.MediaId == mediaId && !x.LocalExists)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return (0, 0);
        }

        var client = s3Factory.GetActiveClient(settings);
        var recalled = 0;
        long bytes = 0;
        foreach (var row in rows)
        {
            bytes += await RecallSingleObjectCoreAsync(row, client, cancellationToken).ConfigureAwait(false);
            recalled++;
        }

        if (recalled > 0 && cacheInvalidator is not null)
        {
            await cacheInvalidator.InvalidateByTagAsync($"media:{mediaId}", cancellationToken).ConfigureAwait(false);
        }

        return (recalled, bytes);
    }

    /// <summary>精准重试未解决的失败记录（严格按 ErrorCode 分派原操作）。</summary>
    public async Task<(int Retried, int Succeeded, int Failed)> RetryErrorsAsync(
        IReadOnlyList<long>? errorIds,
        CloudBucketBrowser bucketBrowser,
        long? operatorId,
        CancellationToken cancellationToken = default)
    {
        var settings = runtime.Current;
        if (!settings.HasConnectionConfigured)
        {
            throw new InvalidOperationException("云存储连接尚未配置完成。");
        }

        IQueryable<SyncErrorRow> query = db.SyncErrors.Where(e => !e.Resolved);
        if (errorIds is { Count: > 0 })
        {
            query = query.Where(e => errorIds.Contains(e.Id));
        }

        var errors = await query.OrderBy(e => e.Id).Take(50).ToListAsync(cancellationToken).ConfigureAwait(false);
        var succeeded = 0;
        var failed = 0;
        var client = s3Factory.GetActiveClient(settings);

        foreach (var err in errors)
        {
            err.RetryCount++;
            try
            {
                switch (err.ErrorCode)
                {
                    case "remote_delete_failed":
                        await client.DeleteAsync(err.TargetPath, cancellationToken).ConfigureAwait(false);
                        break;

                    case "bucket_import_failed":
                        ValidateRunPreconditions(CloudMediaIds.RunTypes.BucketImport, settings);
                        var imported = await bucketBrowser.ImportSingleAsync(err.TargetPath, operatorId, cancellationToken).ConfigureAwait(false);
                        err.MediaId = imported.Id;
                        break;

                    case "offload_failed":
                        ValidateRunPreconditions(CloudMediaIds.RunTypes.Offload, settings);
                        if (err.MediaId is not { } mid)
                        {
                            throw new InvalidOperationException("缺少关联媒体 ID，无法重试上云。");
                        }

                        var item = await mediaLibrary.GetAsync(mid, cancellationToken).ConfigureAwait(false)
                            ?? throw new InvalidOperationException($"媒体 #{mid} 已不存在。");
                        await OffloadMediaItemCoreAsync(item, settings, cancellationToken).ConfigureAwait(false);
                        break;

                    case "recall_failed":
                    {
                        var row = await db.Objects.SingleOrDefaultAsync(x => x.LocalPath == err.TargetPath, cancellationToken).ConfigureAwait(false)
                            ?? throw new InvalidOperationException($"对象映射「{err.TargetPath}」已不存在。");
                        if (!row.LocalExists)
                        {
                            await RecallSingleObjectCoreAsync(row, client, cancellationToken).ConfigureAwait(false);
                        }

                        break;
                    }

                    case "remove_local_failed":
                    {
                        ValidateRunPreconditions(CloudMediaIds.RunTypes.RemoveLocal, settings);
                        var row = await db.Objects.SingleOrDefaultAsync(x => x.LocalPath == err.TargetPath, cancellationToken).ConfigureAwait(false)
                            ?? throw new InvalidOperationException($"对象映射「{err.TargetPath}」已不存在。");
                        if (row.LocalExists)
                        {
                            await RemoveLocalSingleObjectCoreAsync(row, client, cancellationToken).ConfigureAwait(false);
                        }

                        break;
                    }

                    case "verify_missing_remote":
                    case "verify_failed":
                    {
                        var row = await db.Objects.SingleOrDefaultAsync(x => x.LocalPath == err.TargetPath, cancellationToken).ConfigureAwait(false)
                            ?? throw new InvalidOperationException($"对象映射「{err.TargetPath}」已不存在。");
                        var head = await client.HeadAsync(row.RemoteKey, cancellationToken).ConfigureAwait(false);
                        if (!head.Exists)
                        {
                            throw new InvalidOperationException($"云端对象「{row.RemoteKey}」依然缺失，如本地尚有副本请重新上云。");
                        }

                        var now = clock.GetUtcNow().UtcDateTime;
                        row.SyncState = CloudMediaIds.SyncStates.Synced;
                        row.LocalExists = await hybridStore.InnerLocal.ExistsAsync(row.LocalPath, cancellationToken).ConfigureAwait(false);
                        row.VerifiedAt = now;
                        row.UpdatedAt = now;
                        index.Upsert(CloudHybridFileStore.ToEntry(row));
                        break;
                    }

                    default:
                        throw new InvalidOperationException($"不支持自动重试错误类型「{err.ErrorCode}」。");
                }

                err.Resolved = true;
                succeeded++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                err.ErrorMessage = Truncate(ex.Message, 500);
                failed++;
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return (errors.Count, succeeded, failed);
    }

    private async Task<bool> RunOffloadSliceAsync(SyncRunRow run, Stopwatch sw, CancellationToken cancellationToken)
    {
        var settings = runtime.Current;
        ContentCursor? cursor = run.CursorTime is { } ct && run.CursorId > 0
            ? new ContentCursor(new DateTimeOffset(ct, TimeSpan.Zero), run.CursorId)
            : null;

        var page = await contentStore.QueryAsync(
            new ContentQuery
            {
                Types = [MediaContentType.Name],
                Order = ContentOrder.PublishedAscending,
                PublishedAfterCursor = cursor,
                PageSize = CloudMediaIds.DefaultBatchSize,
                NoCache = true,
            },
            cancellationToken).ConfigureAwait(false);

        if (page.Items.Count == 0)
        {
            return false;
        }

        var ids = page.Items.Select(static c => c.Id).ToArray();
        var mediaById = await mediaLibrary.ForIdsAsync(ids, cancellationToken).ConfigureAwait(false);

        foreach (var content in page.Items)
        {
            if (await ShouldStopSliceAsync(run, sw, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }

            if (!mediaById.TryGetValue(content.Id, out var item))
            {
                run.CursorTime = (content.PublishedAt ?? content.CreatedAt).UtcDateTime;
                run.CursorId = content.Id;
                run.ProcessedItems++;
                run.SkippedItems++;
                await SaveProgressAsync(run, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var uploaded = 0;
            long bytes = 0;
            Exception? itemError = null;
            try
            {
                (uploaded, bytes) = await OffloadMediaItemCoreAsync(item, settings, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                itemError = ex;
            }

            // 仅在整条媒体（原件+全部派生图）处理完毕后再推进游标，防止中途 SaveChanges 提前提交游标漏掉缩略图。
            run.CursorTime = (content.PublishedAt ?? content.CreatedAt).UtcDateTime;
            run.CursorId = content.Id;
            run.ProcessedItems++;
            if (itemError is not null)
            {
                run.FailedItems++;
                await RecordSyncErrorAsync(run.Id, item.Id, item.Path, "offload_failed", itemError, cancellationToken).ConfigureAwait(false);
            }
            else if (uploaded > 0)
            {
                run.SucceededItems++;
                run.BytesTransferred += bytes;
            }
            else
            {
                run.SkippedItems++;
            }

            await SaveProgressAsync(run, cancellationToken).ConfigureAwait(false);
        }

        return page.Items.Count >= CloudMediaIds.DefaultBatchSize;
    }

    private async Task<bool> RunRemoveLocalSliceAsync(SyncRunRow run, Stopwatch sw, CancellationToken cancellationToken)
    {
        var settings = runtime.Current;
        var client = s3Factory.GetActiveClient(settings);

        var rows = await db.Objects
            .Where(x => x.Id > run.CursorId && x.SyncState == CloudMediaIds.SyncStates.Synced && x.LocalExists)
            .OrderBy(x => x.Id)
            .Take(CloudMediaIds.DefaultBatchSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (rows.Count == 0)
        {
            return false;
        }

        foreach (var row in rows)
        {
            if (await ShouldStopSliceAsync(run, sw, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }

            Exception? itemError = null;
            try
            {
                await RemoveLocalSingleObjectCoreAsync(row, client, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                itemError = ex;
            }

            run.CursorId = row.Id;
            run.ProcessedItems++;
            if (itemError is not null)
            {
                run.FailedItems++;
                await RecordSyncErrorAsync(run.Id, row.MediaId, row.LocalPath, "remove_local_failed", itemError, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                run.SucceededItems++;
            }

            await SaveProgressAsync(run, cancellationToken).ConfigureAwait(false);
        }

        return rows.Count >= CloudMediaIds.DefaultBatchSize;
    }

    private async Task<bool> RunRecallSliceAsync(SyncRunRow run, Stopwatch sw, CancellationToken cancellationToken)
    {
        var settings = runtime.Current;
        var client = s3Factory.GetActiveClient(settings);

        var rows = await db.Objects
            .Where(x => x.Id > run.CursorId && !x.LocalExists)
            .OrderBy(x => x.Id)
            .Take(CloudMediaIds.DefaultBatchSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (rows.Count == 0)
        {
            return false;
        }

        foreach (var row in rows)
        {
            if (await ShouldStopSliceAsync(run, sw, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }

            long bytes = 0;
            Exception? itemError = null;
            try
            {
                bytes = await RecallSingleObjectCoreAsync(row, client, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                itemError = ex;
            }

            run.CursorId = row.Id;
            run.ProcessedItems++;
            if (itemError is not null)
            {
                run.FailedItems++;
                await RecordSyncErrorAsync(run.Id, row.MediaId, row.LocalPath, "recall_failed", itemError, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                run.SucceededItems++;
                run.BytesTransferred += bytes;
            }

            await SaveProgressAsync(run, cancellationToken).ConfigureAwait(false);
        }

        return rows.Count >= CloudMediaIds.DefaultBatchSize;
    }

    private async Task<bool> RunVerifySliceAsync(SyncRunRow run, Stopwatch sw, CancellationToken cancellationToken)
    {
        var settings = runtime.Current;
        var client = settings.HasConnectionConfigured ? s3Factory.GetActiveClient(settings) : null;

        var rows = await db.Objects
            .Where(x => x.Id > run.CursorId)
            .OrderBy(x => x.Id)
            .Take(CloudMediaIds.DefaultBatchSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (rows.Count == 0)
        {
            return false;
        }

        foreach (var row in rows)
        {
            if (await ShouldStopSliceAsync(run, sw, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }

            Exception? itemError = null;
            var missingRemote = false;
            try
            {
                var now = clock.GetUtcNow().UtcDateTime;
                row.LocalExists = await hybridStore.InnerLocal.ExistsAsync(row.LocalPath, cancellationToken).ConfigureAwait(false);

                if (client is not null)
                {
                    var head = await client.HeadAsync(row.RemoteKey, cancellationToken).ConfigureAwait(false);
                    if (!head.Exists)
                    {
                        row.SyncState = CloudMediaIds.SyncStates.Failed;
                        missingRemote = true;
                    }
                    else
                    {
                        row.SyncState = CloudMediaIds.SyncStates.Synced;
                        row.VerifiedAt = now;
                    }
                }

                row.UpdatedAt = now;
                index.Upsert(CloudHybridFileStore.ToEntry(row));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                itemError = ex;
            }

            run.CursorId = row.Id;
            run.ProcessedItems++;
            if (itemError is not null)
            {
                run.FailedItems++;
                await RecordSyncErrorAsync(run.Id, row.MediaId, row.LocalPath, "verify_failed", itemError, cancellationToken).ConfigureAwait(false);
            }
            else if (missingRemote)
            {
                run.FailedItems++;
                await RecordSyncErrorAsync(
                    run.Id,
                    row.MediaId,
                    row.LocalPath,
                    "verify_missing_remote",
                    new InvalidOperationException($"云端对象「{row.RemoteKey}」已丢失。"),
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                run.SucceededItems++;
            }

            await SaveProgressAsync(run, cancellationToken).ConfigureAwait(false);
        }

        return rows.Count >= CloudMediaIds.DefaultBatchSize;
    }

    private async Task<bool> RunBucketImportSliceAsync(
        SyncRunRow run,
        CloudBucketBrowser bucketBrowser,
        Stopwatch sw,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Deserialize(run.PayloadJson, CloudMediaJsonContext.Default.SyncRunPayload);
        var keys = payload?.BucketKeys ?? [];
        var startIdx = (int)Math.Clamp(run.CursorId, 0, keys.Count);
        if (startIdx >= keys.Count)
        {
            return false;
        }

        var endIdx = Math.Min(keys.Count, startIdx + CloudMediaIds.DefaultBatchSize);
        for (var i = startIdx; i < endIdx; i++)
        {
            if (await ShouldStopSliceAsync(run, sw, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }

            var key = keys[i];
            MediaItem? imported = null;
            Exception? itemError = null;
            try
            {
                imported = await bucketBrowser.ImportSingleAsync(key, payload?.OperatorId, cancellationToken).ConfigureAwait(false);
                await BackfillMediaAssociationAsync(imported, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                itemError = ex;
            }

            run.CursorId = i + 1;
            run.ProcessedItems++;
            if (itemError is not null)
            {
                run.FailedItems++;
                await RecordSyncErrorAsync(run.Id, null, key, "bucket_import_failed", itemError, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                run.SucceededItems++;
                run.BytesTransferred += imported?.Size ?? 0L;
            }

            await SaveProgressAsync(run, cancellationToken).ConfigureAwait(false);
        }

        return run.CursorId < keys.Count;
    }

    private async Task<(int UploadedFiles, long BytesTransferred)> OffloadMediaItemCoreAsync(
        MediaItem item,
        CloudMediaSettings settings,
        CancellationToken cancellationToken)
    {
        var collected = MediaPathCollector.Collect(item, runtime.MediaPublicPath, siteInfo.Current.Url, settings, index);
        if (collected.Count == 0)
        {
            return (0, 0);
        }

        var client = s3Factory.GetActiveClient(settings);
        var uploaded = 0;
        long totalBytes = 0;

        foreach (var entry in collected)
        {
            var existing = await db.Objects.SingleOrDefaultAsync(x => x.LocalPath == entry.LocalPath, cancellationToken).ConfigureAwait(false);
            if (existing is not null && string.Equals(existing.SyncState, CloudMediaIds.SyncStates.Synced, StringComparison.Ordinal))
            {
                if (existing.MediaId != item.Id || !string.Equals(existing.Role, entry.Role, StringComparison.Ordinal))
                {
                    existing.MediaId = item.Id;
                    existing.Role = entry.Role;
                    existing.UpdatedAt = clock.GetUtcNow().UtcDateTime;
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    index.Upsert(CloudHybridFileStore.ToEntry(existing));
                }

                continue;
            }

            await using var localStream = await hybridStore.InnerLocal.OpenReadAsync(entry.LocalPath, cancellationToken).ConfigureAwait(false);
            if (localStream is null)
            {
                continue;
            }

            // 首次建立映射必须使用 ConditionalCreate=true，防止关闭版本化时静默覆盖共享桶中已有文件。
            var isFirstMapping = existing is null;
            var remoteKey = CloudKeyBuilder.BuildRemoteKey(entry.LocalPath, settings, clock);
            var (mimeType, disposition) = CloudKeyBuilder.ResolveContentHeaders(entry.LocalPath);
            var effectiveMime = string.IsNullOrWhiteSpace(entry.MimeType) ? mimeType : entry.MimeType;

            var putResult = await client.PutAsync(
                remoteKey,
                localStream,
                new S3PutOptions(effectiveMime, settings.CacheControl, disposition, ConditionalCreate: isFirstMapping),
                cancellationToken).ConfigureAwait(false);
            if (!putResult.Created)
            {
                throw new InvalidOperationException($"云端已存在同名对象「{remoteKey}」，为防覆盖已有文件已跳过上传（请开启对象路径版本化或调整前缀）。");
            }

            var size = putResult.SizeBytes > 0 ? putResult.SizeBytes : (localStream.CanSeek ? localStream.Length : 0L);
            var now = clock.GetUtcNow().UtcDateTime;

            // 先以 LocalExists=true 持久化映射并刷新索引，确保落库成功后再删除本地副本，绝不先删本地再落库。
            if (existing is null)
            {
                existing = new CloudObjectRow
                {
                    LocalPath = entry.LocalPath,
                    MediaId = item.Id,
                    Role = entry.Role,
                    Provider = settings.Provider,
                    Bucket = settings.Bucket,
                    RemoteKey = remoteKey,
                    RemoteKeyHash = CloudKeyBuilder.ComputeRemoteKeyHash(remoteKey),
                    ETag = putResult.ETag,
                    SizeBytes = size,
                    MimeType = effectiveMime,
                    SyncState = CloudMediaIds.SyncStates.Synced,
                    LocalExists = true,
                    IsExternalImport = false,
                    SyncedAt = now,
                    VerifiedAt = now,
                    UpdatedAt = now,
                };
                db.Objects.Add(existing);
            }
            else
            {
                existing.MediaId = item.Id;
                existing.Role = entry.Role;
                existing.Provider = settings.Provider;
                existing.Bucket = settings.Bucket;
                existing.RemoteKey = remoteKey;
                existing.RemoteKeyHash = CloudKeyBuilder.ComputeRemoteKeyHash(remoteKey);
                existing.ETag = putResult.ETag;
                existing.SizeBytes = size;
                existing.MimeType = effectiveMime;
                existing.SyncState = CloudMediaIds.SyncStates.Synced;
                existing.LocalExists = true;
                existing.SyncedAt = now;
                existing.VerifiedAt = now;
                existing.UpdatedAt = now;
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            index.Upsert(CloudHybridFileStore.ToEntry(existing));

            if (!settings.KeepLocalCopy && settings.IsActiveDelivery)
            {
                await hybridStore.InnerLocal.DeleteAsync(entry.LocalPath, cancellationToken).ConfigureAwait(false);
                existing.LocalExists = false;
                existing.UpdatedAt = clock.GetUtcNow().UtcDateTime;
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                index.Upsert(CloudHybridFileStore.ToEntry(existing));
            }

            uploaded++;
            totalBytes += size;
        }

        return (uploaded, totalBytes);
    }

    private async Task RemoveLocalSingleObjectCoreAsync(CloudObjectRow row, IS3ObjectClient client, CancellationToken cancellationToken)
    {
        var head = await client.HeadAsync(row.RemoteKey, cancellationToken).ConfigureAwait(false);
        if (!head.Exists || (row.SizeBytes > 0 && head.SizeBytes != row.SizeBytes))
        {
            throw new InvalidOperationException($"云端对象校验未通过（Exists={head.Exists}, RemoteSize={head.SizeBytes}, Expected={row.SizeBytes}），已中止删除本地副本。");
        }

        await hybridStore.InnerLocal.DeleteAsync(row.LocalPath, cancellationToken).ConfigureAwait(false);
        var now = clock.GetUtcNow().UtcDateTime;
        row.LocalExists = false;
        row.VerifiedAt = now;
        row.UpdatedAt = now;
        index.Upsert(CloudHybridFileStore.ToEntry(row));
    }

    private async Task<long> RecallSingleObjectCoreAsync(CloudObjectRow row, IS3ObjectClient client, CancellationToken cancellationToken)
    {
        await using var stream = await client.OpenReadAsync(row.RemoteKey, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"云端对象「{row.RemoteKey}」不存在，无法拉回本地。");

        await hybridStore.InnerLocal.SaveAsync(row.LocalPath, stream, cancellationToken).ConfigureAwait(false);

        var now = clock.GetUtcNow().UtcDateTime;
        row.LocalExists = true;
        row.VerifiedAt = now;
        row.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        index.Upsert(CloudHybridFileStore.ToEntry(row));
        return row.SizeBytes;
    }

    private static void ValidateRunPreconditions(string runType, CloudMediaSettings settings)
    {
        if (string.Equals(runType, CloudMediaIds.RunTypes.Verify, StringComparison.Ordinal))
        {
            return;
        }

        if (!settings.HasConnectionConfigured)
        {
            throw new InvalidOperationException("云存储连接尚未配置完成，无法执行同步任务。");
        }

        // 任何会产生「仅云端对象」的操作必须要求已开启云存储交付，否则会立刻产生断链。
        var createsCloudOnly = runType is CloudMediaIds.RunTypes.RemoveLocal or CloudMediaIds.RunTypes.BucketImport
            || (string.Equals(runType, CloudMediaIds.RunTypes.Offload, StringComparison.Ordinal) && !settings.KeepLocalCopy);
        if (createsCloudOnly && !settings.IsActiveDelivery)
        {
            throw new InvalidOperationException("请先在「存储与交付设置」中开启「启用云存储」总开关，再执行释放本地、零拷贝导入或不保留本地副本的上云任务。");
        }
    }

    private async Task<bool> ShouldStopSliceAsync(SyncRunRow run, Stopwatch sw, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || sw.Elapsed.TotalSeconds >= CloudMediaIds.SliceSoftBudgetSeconds)
        {
            return true;
        }

        var currentStatus = await db.SyncRuns.AsNoTracking()
            .Where(r => r.Id == run.Id)
            .Select(static r => r.Status)
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        return currentStatus != CloudMediaIds.RunStatuses.Running;
    }

    private async Task SaveProgressAsync(SyncRunRow run, CancellationToken cancellationToken)
    {
        run.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RecordSyncErrorAsync(long runId, long? mediaId, string targetPath, string code, Exception ex, CancellationToken cancellationToken)
    {
        db.SyncErrors.Add(new SyncErrorRow
        {
            RunId = runId,
            MediaId = mediaId,
            TargetPath = Truncate(targetPath, 1024),
            ErrorCode = Truncate(code, 64),
            ErrorMessage = Truncate(ex.Message, 500),
            RetryCount = 0,
            Resolved = false,
            CreatedAt = clock.GetUtcNow().UtcDateTime,
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> EstimateTotalAsync(string runType, List<string>? bucketKeys, CancellationToken cancellationToken) =>
        runType switch
        {
            CloudMediaIds.RunTypes.Offload => (await mediaLibrary.QueryAsync(new MediaQuery { Page = 1, PageSize = 1 }, cancellationToken).ConfigureAwait(false)).Total,
            CloudMediaIds.RunTypes.RemoveLocal => await db.Objects.AsNoTracking().CountAsync(x => x.SyncState == CloudMediaIds.SyncStates.Synced && x.LocalExists, cancellationToken).ConfigureAwait(false),
            CloudMediaIds.RunTypes.Recall => await db.Objects.AsNoTracking().CountAsync(x => !x.LocalExists, cancellationToken).ConfigureAwait(false),
            CloudMediaIds.RunTypes.Verify => await db.Objects.AsNoTracking().CountAsync(cancellationToken).ConfigureAwait(false),
            CloudMediaIds.RunTypes.BucketImport => bucketKeys?.Count ?? 0,
            _ => 0,
        };

    private Task EnqueueSliceAsync(long runId, long cursorId, CancellationToken cancellationToken) =>
        jobQueue.EnqueueAsync(
            CloudMediaIds.SyncBatchJob,
            new SyncBatchJobPayload(runId),
            new JobEnqueueOptions
            {
                UniqueKey = $"cloud-media:run:{runId}:{cursorId}",
            },
            cancellationToken);

    private async Task InvalidateContentsCacheAsync(CancellationToken cancellationToken)
    {
        if (cacheInvalidator is null)
        {
            return;
        }

        try
        {
            await cacheInvalidator.InvalidateByTagAsync("contents", cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "批处理完成后驱逐公开页面缓存失败。");
        }
    }

    private static string Truncate(string value, int maxLen) =>
        string.IsNullOrEmpty(value) ? "" : (value.Length <= maxLen ? value : value[..maxLen]);
}
