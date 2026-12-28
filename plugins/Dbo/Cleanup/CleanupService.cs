using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NetPress.Comments;
using NetPress.Contents;
using NetPress.Data;
using NetPress.Jobs;
using NetPress.Plugins;
using NetPress.Plugins.Dbo.Data;
using NetPress.Plugins.Dbo.Engine;
using NetPress.Plugins.Dbo.Settings;
using NetPress.Search;

namespace NetPress.Plugins.Dbo.Cleanup;

/// <summary>NetPress 智能清理、疑似插件残留清理与三库引擎维护服务（纯手动触发，基于宿主安全契约）。</summary>
internal sealed class CleanupService(
    DboConnectionAccessor accessor,
    DboSettingsStore settingsStore,
    TableOwnershipClassifier ownershipClassifier,
    DboCacheSynchronizer cacheSync,
    IDistributedLock distributedLock,
    TimeProvider timeProvider,
    ILogger<CleanupService> logger,
    IContentStore? contentStore = null,
    ICommentStore? commentStore = null,
    IJobRegistry? jobRegistry = null,
    IJobQueue? jobQueue = null,
    ISearchIndexManager? searchIndex = null)
{
    private const int BatchSize = 500;
    private const int MaxBatchesPerItem = 40;
    private const int MaxStoredRuns = 100;

    public async Task<OverviewResponse> GetOverviewAsync(bool canManage, CancellationToken ct)
    {
        await using var borrowed = await accessor.BorrowAsync(ct).ConfigureAwait(false);
        var conn = borrowed.Connection;
        var dialect = accessor.Dialect;

        var stats = await dialect.GetStatsAsync(conn, ct).ConfigureAwait(false);
        var rawTables = await dialect.ListRawTablesAsync(conn, ct).ConfigureAwait(false);
        var views = await dialect.ListViewsAsync(conn, ct).ConfigureAwait(false);
        var ownerCtx = await ownershipClassifier.LoadContextAsync(conn, dialect, rawTables, ct).ConfigureAwait(false);

        int core = 0, plugin = 0, orphan = 0;
        long totalRows = 0;
        foreach (var t in rawTables)
        {
            var (own, _, _) = ownershipClassifier.Classify(t.Name, t.Kind, ownerCtx);
            switch (own)
            {
                case "core": core++; break;
                case "plugin_active":
                case "plugin_disabled": plugin++; break;
                case "plugin_suspected_orphan": orphan++; break;
            }

            if (t.RowCount.HasValue && !string.Equals(t.Kind, "shadow", StringComparison.OrdinalIgnoreCase))
            {
                totalRows += t.RowCount.Value;
            }
        }

        var lastRunRow = await accessor.DbContext.CleanupRuns
            .AsNoTracking()
            .OrderByDescending(static r => r.Id)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var lastRun = lastRunRow is null ? null : MapRun(lastRunRow, canManage);
        var actions = dialect.GetMaintenanceActions()
            .Where(a => canManage || a.AllowCleanupRole)
            .ToList();

        return new OverviewResponse(
            Stats: stats,
            TotalTables: rawTables.Count(static t => !string.Equals(t.Kind, "shadow", StringComparison.OrdinalIgnoreCase)),
            CoreTables: core,
            PluginTables: plugin,
            SuspectedOrphanTables: orphan,
            ViewCount: views.Count,
            EstimatedTotalRows: totalRows,
            LastRun: lastRun,
            MaintenanceActions: actions,
            CanManage: canManage,
            HasSearchRebuild: canManage && searchIndex is not null);
    }

    public async Task<CleanupScanReport> ScanAsync(bool includeCautionAndOrphans, CancellationToken ct)
    {
        var settings = await settingsStore.ReadAsync(ct).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();
        var items = new List<CleanupItemScan>();

        await using var borrowed = await accessor.BorrowAsync(ct).ConfigureAwait(false);
        var conn = borrowed.Connection;
        var dialect = accessor.Dialect;
        var rawTables = await dialect.ListRawTablesAsync(conn, ct).ConfigureAwait(false);
        var existingTables = new HashSet<string>(rawTables.Select(static t => t.Name), StringComparer.OrdinalIgnoreCase);

        // A-1: 文章历史修订
        if (existingTables.Contains("content_revisions"))
        {
            var revCutoff = now.AddDays(-settings.RevisionRetentionDays).UtcDateTime;
            var (revCount, revBytes) = await ScanRevisionsAsync(conn, dialect, settings.KeepRevisionsPerContent, revCutoff, ct).ConfigureAwait(false);
            items.Add(new CleanupItemScan(
                "revisions", "safe", "文章历史修订",
                "仅删历史手动与发布快照，不影响当前正文与草稿。",
                "content_revisions", revCount, revBytes, true,
                $"每篇保留最新 {settings.KeepRevisionsPerContent} 版，清理 {settings.RevisionRetentionDays} 天前"));

            // A-2: 过期自动保存
            var autoCutoff = now.AddDays(-settings.AutosaveRetentionDays).UtcDateTime;
            var (autoCount, autoBytes) = await QueryCountAndBytesAsync(
                conn, dialect,
                $"SELECT COUNT(*), {dialect.ColumnByteLengthExpression(dialect.QuoteIdentifier("body"))} FROM {dialect.QuoteTable("content_revisions")} WHERE {dialect.QuoteIdentifier("kind")} = 'autosave' AND {dialect.QuoteIdentifier("created_at")} < @cutoff",
                [("@cutoff", autoCutoff)], ct).ConfigureAwait(false);
            items.Add(new CleanupItemScan(
                "autosaves", "safe", "过期自动保存",
                "清理长期遗留的编辑器自动保存副本，保留近期记录。",
                "content_revisions", autoCount, autoBytes, true,
                $"清理 {settings.AutosaveRetentionDays} 天前"));
        }

        // A-3 & A-4: 垃圾与回收站评论（强制排除 is_editor_note）
        if (existingTables.Contains("comments"))
        {
            var (spamCount, spamBytes) = await ScanCommentsAsync(conn, dialect, CommentStatus.Spam, settings.SpamCommentRetentionDays, now, ct).ConfigureAwait(false);
            items.Add(new CleanupItemScan(
                "spam_comments", "safe", "垃圾评论",
                "自动跳过含正常回复的父评论与编辑器批注。",
                "comments", spamCount, spamBytes, true,
                settings.SpamCommentRetentionDays == 0 ? "清理全部" : $"清理 {settings.SpamCommentRetentionDays} 天前"));

            var (trashCount, trashBytes) = await ScanCommentsAsync(conn, dialect, CommentStatus.Trashed, settings.TrashedCommentRetentionDays, now, ct).ConfigureAwait(false);
            items.Add(new CleanupItemScan(
                "trashed_comments", "safe", "回收站评论",
                "自动跳过含正常回复的父评论与编辑器批注。",
                "comments", trashCount, trashBytes, true,
                settings.TrashedCommentRetentionDays == 0 ? "清理全部" : $"清理 {settings.TrashedCommentRetentionDays} 天前"));
        }

        // A-5: 已完成与死信后台任务（含周期任务 1 天保护窗）
        if (existingTables.Contains("jobs"))
        {
            var succCutoff = now.AddDays(-settings.SucceededJobRetentionDays).UtcDateTime;
            var deadCutoff = now.AddDays(-settings.DeadJobRetentionDays).UtcDateTime;
            var schedGuard = now.AddDays(-1).UtcDateTime;
            var (jobCount, jobBytes) = await QueryCountAndBytesAsync(
                conn, dialect,
                $"""
                SELECT COUNT(*), {dialect.ColumnByteLengthExpression(dialect.QuoteIdentifier("payload"))}
                FROM {dialect.QuoteTable("jobs")}
                WHERE (({dialect.QuoteIdentifier("status")} = 'succeeded' AND COALESCE({dialect.QuoteIdentifier("completed_at")}, {dialect.QuoteIdentifier("run_at")}) < @succCutoff)
                    OR ({dialect.QuoteIdentifier("status")} = 'dead' AND COALESCE({dialect.QuoteIdentifier("completed_at")}, {dialect.QuoteIdentifier("run_at")}) < @deadCutoff))
                  AND ({dialect.QuoteIdentifier("schedule_key")} IS NULL OR COALESCE({dialect.QuoteIdentifier("completed_at")}, {dialect.QuoteIdentifier("run_at")}) < @schedGuard)
                """,
                [("@succCutoff", succCutoff), ("@deadCutoff", deadCutoff), ("@schedGuard", schedGuard)],
                ct).ConfigureAwait(false);
            items.Add(new CleanupItemScan(
                "jobs", "safe", "历史后台任务",
                "不触碰待执行、运行中或重试任务，周期任务保留 1 天保护期。",
                "jobs", jobCount, jobBytes, true,
                $"已完成 > {settings.SucceededJobRetentionDays} 天，死信 > {settings.DeadJobRetentionDays} 天"));
        }

        // A-6: 过期与已吊销个人访问令牌
        if (existingTables.Contains("access_tokens"))
        {
            var tokenCutoff = now.AddDays(-settings.ExpiredTokenGraceDays).UtcDateTime;
            var (tokCount, tokBytes) = await QueryCountAndBytesAsync(
                conn, dialect,
                $"""
                SELECT COUNT(*), {dialect.ColumnByteLengthExpression(dialect.QuoteIdentifier("name"))}
                FROM {dialect.QuoteTable("access_tokens")}
                WHERE ({dialect.QuoteIdentifier("revoked_at")} IS NOT NULL AND {dialect.QuoteIdentifier("revoked_at")} < @cutoff)
                   OR ({dialect.QuoteIdentifier("expires_at")} IS NOT NULL AND {dialect.QuoteIdentifier("expires_at")} < @cutoff)
                """,
                [("@cutoff", tokenCutoff)], ct).ConfigureAwait(false);
            items.Add(new CleanupItemScan(
                "expired_tokens", "safe", "过期与已吊销访问令牌",
                "仅清理超过宽限期的失效个人访问令牌，不影响有效凭据。",
                "access_tokens", tokCount, tokBytes, true,
                $"失效超过 {settings.ExpiredTokenGraceDays} 天"));
        }

        // A-7: 宿主 OAuth 令牌清理任务（复用宿主 oauth.prune）
        if (existingTables.Contains("oauth_tokens") && jobRegistry?.Find(DboIds.OAuthPruneJob) is not null)
        {
            var oauthCutoff = now.AddDays(-14).UtcDateTime;
            var (oauthCount, oauthBytes) = await QueryCountAndBytesAsync(
                conn, dialect,
                $"""
                SELECT COUNT(*), {dialect.ColumnByteLengthExpression(dialect.QuoteIdentifier("payload"))}
                FROM {dialect.QuoteTable("oauth_tokens")}
                WHERE {dialect.QuoteIdentifier("expiration_date")} IS NOT NULL AND {dialect.QuoteIdentifier("expiration_date")} < @cutoff
                """,
                [("@cutoff", oauthCutoff)], ct).ConfigureAwait(false);
            items.Add(new CleanupItemScan(
                "oauth_prune", "safe", "OAuth 过期令牌与授权",
                "触发后台安全修剪任务，不误伤有效登录与刷新令牌链。",
                "oauth_tokens", oauthCount, oauthBytes, false,
                "按保留期（≥14 天）安全修剪"));
        }

        // B 组：谨慎清理项（仅 dbo:manage）
        var orphans = new List<SuspectedOrphanPlugin>();
        if (includeCautionAndOrphans)
        {
            if (existingTables.Contains("contents"))
            {
                var (tcCount, tcBytes) = await QueryCountAndBytesAsync(
                    conn, dialect,
                    $"SELECT COUNT(*), {dialect.ColumnByteLengthExpression(dialect.QuoteIdentifier("body"))} FROM {dialect.QuoteTable("contents")} WHERE {dialect.QuoteIdentifier("status")} = 'trashed'",
                    [], ct).ConfigureAwait(false);
                items.Add(new CleanupItemScan(
                    "trashed_contents", "caution", "立即清空内容回收站",
                    "彻底删除回收站中的文章、页面与媒体附件，并同步更新搜索索引。",
                    "contents", tcCount, tcBytes, false,
                    "清空全部（默认 30 天自动清理）",
                    "删除后不可恢复"));

                var draftCutoff = now.AddDays(-settings.StaleDraftRetentionDays).UtcDateTime;
                var hasRevisionsTable = existingTables.Contains("content_revisions");
                var recentAutosaveGuard = hasRevisionsTable
                    ? $" AND NOT EXISTS (SELECT 1 FROM {dialect.QuoteTable("content_revisions")} ar WHERE ar.{dialect.QuoteIdentifier("content_id")} = c.{dialect.QuoteIdentifier("id")} AND ar.{dialect.QuoteIdentifier("kind")} = 'autosave' AND ar.{dialect.QuoteIdentifier("created_at")} >= @cutoff)"
                    : "";
                var (draftCount, draftBytes) = await QueryCountAndBytesAsync(
                    conn, dialect,
                    $"SELECT COUNT(*), {dialect.ColumnByteLengthExpression("c." + dialect.QuoteIdentifier("body"))} FROM {dialect.QuoteTable("contents")} c WHERE c.{dialect.QuoteIdentifier("status")} = 'draft' AND c.{dialect.QuoteIdentifier("type")} <> 'media' AND c.{dialect.QuoteIdentifier("updated_at")} < @cutoff{recentAutosaveGuard}",
                    [("@cutoff", draftCutoff)], ct).ConfigureAwait(false);
                items.Add(new CleanupItemScan(
                    "stale_drafts", "caution", "长期废弃草稿",
                    "不含媒体附件及近期仍有自动保存的草稿，执行前可先预览。",
                    "contents", draftCount, draftBytes, false,
                    $"超过 {settings.StaleDraftRetentionDays} 天未编辑",
                    "同步删除评论与修订",
                    CanPreview: draftCount > 0));
            }

            if (existingTables.Contains("comments"))
            {
                var (pendCount, pendBytes) = await ScanCommentsAsync(conn, dialect, CommentStatus.Pending, settings.PendingCommentRetentionDays, now, ct).ConfigureAwait(false);
                items.Add(new CleanupItemScan(
                    "pending_comments", "caution", "长期未审核评论",
                    "自动跳过含正常回复的父评论与编辑器批注。",
                    "comments", pendCount, pendBytes, false,
                    $"超过 {settings.PendingCommentRetentionDays} 天未审核",
                    "可能含未审读者留言"));
            }

            if (existingTables.Contains("content_slug_history"))
            {
                var slugCutoff = now.AddDays(-settings.SlugHistoryRetentionDays).UtcDateTime;
                var (slugCount, slugBytes) = await QueryCountAndBytesAsync(
                    conn, dialect,
                    $"SELECT COUNT(*), {dialect.ColumnByteLengthExpression(dialect.QuoteIdentifier("slug"))} FROM {dialect.QuoteTable("content_slug_history")} WHERE {dialect.QuoteIdentifier("changed_at")} < @cutoff",
                    [("@cutoff", slugCutoff)], ct).ConfigureAwait(false);
                items.Add(new CleanupItemScan(
                    "slug_history", "caution", "旧 Slug 跳转历史",
                    "清理文章或页面改名留下的旧链接映射记录。",
                    "content_slug_history", slugCount, slugBytes, false,
                    $"变更超过 {settings.SlugHistoryRetentionDays} 天",
                    "旧链接不再 301 跳转"));
            }

            if (existingTables.Contains("audit_log"))
            {
                var auditCutoff = now.AddDays(-settings.AuditLogRetentionDays).UtcDateTime;
                var (auditCount, auditBytes) = await QueryCountAndBytesAsync(
                    conn, dialect,
                    $"SELECT COUNT(*), {dialect.ColumnByteLengthExpression(dialect.QuoteIdentifier("details"))} FROM {dialect.QuoteTable("audit_log")} WHERE {dialect.QuoteIdentifier("at")} < @cutoff",
                    [("@cutoff", auditCutoff)], ct).ConfigureAwait(false);
                items.Add(new CleanupItemScan(
                    "audit_log", "caution", "历史审计日志瘦身",
                    "按保留期裁剪早期管理操作记录，控制日志表体积。",
                    "audit_log", auditCount, auditBytes, false,
                    $"早于 {settings.AuditLogRetentionDays} 天",
                    "用于安全回溯，按需裁剪"));
            }

            orphans = await ScanSuspectedOrphansAsync(conn, dialect, rawTables, existingTables, ct).ConfigureAwait(false);
        }

        return new CleanupScanReport(now, items, orphans);
    }

    public async Task<IReadOnlyList<StaleDraftPreviewItem>> PreviewStaleDraftsAsync(CancellationToken ct)
    {
        var settings = await settingsStore.ReadAsync(ct).ConfigureAwait(false);
        var cutoff = timeProvider.GetUtcNow().AddDays(-settings.StaleDraftRetentionDays).UtcDateTime;
        var list = new List<StaleDraftPreviewItem>();

        await using var borrowed = await accessor.BorrowAsync(ct).ConfigureAwait(false);
        var conn = borrowed.Connection;
        var dialect = accessor.Dialect;
        await using var cmd = borrowed.CreateCommand($"""
            SELECT c.id, c.type, c.title, c.updated_at,
                   (SELECT COUNT(*) FROM {dialect.QuoteTable("comments")} cm WHERE cm.content_id = c.id) AS comment_count,
                   (SELECT COUNT(*) FROM {dialect.QuoteTable("content_revisions")} r WHERE r.content_id = c.id) AS rev_count
            FROM {dialect.QuoteTable("contents")} c
            WHERE c.status = 'draft' AND c.type <> 'media' AND c.updated_at < @cutoff
              AND NOT EXISTS (
                  SELECT 1 FROM {dialect.QuoteTable("content_revisions")} ar
                  WHERE ar.content_id = c.id AND ar.kind = 'autosave' AND ar.created_at >= @cutoff
              )
            ORDER BY c.updated_at ASC
            LIMIT 50
            """);
        dialect.AddParameter(cmd, "@cutoff", cutoff);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var updatedRaw = reader.GetValue(3);
            var updatedAt = ParseUtcOffset(updatedRaw);
            list.Add(new StaleDraftPreviewItem(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? "(无标题)" : reader.GetString(2),
                updatedAt,
                reader.GetInt64(4),
                reader.GetInt64(5)));
        }

        return list;
    }

    public async Task<CleanupExecuteResult> ExecuteCleanupAsync(
        IReadOnlyList<string> requestedItems,
        bool canManage,
        DboAuditActor actor,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requestedItems);
        var allowed = requestedItems
            .Where(id => DboIds.SafeCleanupItems.Contains(id) || (canManage && DboIds.CautionCleanupItems.Contains(id)))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (allowed.Count == 0)
        {
            throw new ArgumentException("请至少选择一项有权限执行的清理项。");
        }

        await using var lease = await distributedLock.AcquireAsync(DboIds.MaintenanceLock, ct).ConfigureAwait(false);
        var start = timeProvider.GetUtcNow();
        var settings = await settingsStore.ReadAsync(ct).ConfigureAwait(false);
        long? beforeBytes = null;
        await using (var pre = await accessor.BorrowAsync(ct).ConfigureAwait(false))
        {
            beforeBytes = (await accessor.Dialect.GetStatsAsync(pre.Connection, ct).ConfigureAwait(false)).TotalBytes;
        }

        var results = new List<CleanupItemResult>(allowed.Count);
        var anyModified = false;
        var anyFailed = false;
        long totalDeleted = 0, totalSkipped = 0;

        try
        {
            foreach (var itemId in allowed)
            {
                var progress = new CleanupProgress();
                try
                {
                    var itemResult = await ExecuteSingleCleanupItemAsync(itemId, settings, start, progress, ct).ConfigureAwait(false);
                    results.Add(itemResult);
                    totalDeleted += itemResult.Deleted;
                    totalSkipped += itemResult.Skipped;
                    if (itemResult.Deleted > 0)
                    {
                        anyModified = true;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    anyFailed = true;
                    if (progress.Deleted > 0)
                    {
                        anyModified = true;
                        totalDeleted += progress.Deleted;
                    }

                    logger.LogWarning(ex, "执行清理项 {ItemId} 失败（此前已提交删除 {Partial} 条）", itemId, progress.Deleted);
                    var msg = progress.Deleted > 0
                        ? $"已删除 {progress.Deleted} 条后中止：{ex.Message}"
                        : ex.Message;
                    results.Add(new CleanupItemResult(itemId, itemId, progress.Deleted, 0, "failed", msg));
                }
            }
        }
        finally
        {
            // 若在取消或部分失败前已有实际写库提交，使用独立短超时兜底同步缓存，防止前台读到陈旧数据
            if (anyModified && ct.IsCancellationRequested && settings.AutoInvalidateCacheOnWrite)
            {
                using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    await cacheSync.SyncAfterWriteAsync(cleanupCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    /* 取消收尾最佳努力 */
                }
            }
        }

        long? afterBytes = null;
        await using (var post = await accessor.BorrowAsync(ct).ConfigureAwait(false))
        {
            afterBytes = (await accessor.Dialect.GetStatsAsync(post.Connection, ct).ConfigureAwait(false)).TotalBytes;
        }

        var cacheResult = new CacheSyncResult(true, []);
        if (anyModified && settings.AutoInvalidateCacheOnWrite)
        {
            cacheResult = await cacheSync.SyncAfterWriteAsync(ct).ConfigureAwait(false);
        }

        var durationMs = Math.Max(0, (int)(timeProvider.GetUtcNow() - start).TotalMilliseconds);
        var status = anyFailed ? (totalDeleted > 0 ? "partial" : "failed") : "succeeded";
        var summaryJson = JsonSerializer.Serialize(results, DboJsonContext.Relaxed.ListCleanupItemResult);
        long? reclaimed = beforeBytes.HasValue && afterBytes.HasValue && beforeBytes > afterBytes
            ? beforeBytes.Value - afterBytes.Value
            : 0L;

        await RecordRunAsync(
            actor.UserName,
            "cleanup",
            summaryJson,
            totalDeleted,
            reclaimed,
            durationMs,
            status,
            anyFailed ? string.Join("；", results.Where(static r => r.Status == "failed").Select(static r => $"{r.Id}: {r.Message}")) : null,
            ct).ConfigureAwait(false);

        await cacheSync.WriteAuditAsync(
            actor,
            "dbo.cleanup",
            "dbo:cleanup",
            null,
            "数据库智能清理",
            $"执行 {allowed.Count} 项清理：删除 {totalDeleted} 条，跳过 {totalSkipped} 条，耗时 {durationMs} ms。",
            JsonSerializer.SerializeToElement(results, DboJsonContext.Default.ListCleanupItemResult),
            ct).ConfigureAwait(false);

        return new CleanupExecuteResult(
            Succeeded: !anyFailed,
            TotalDeleted: totalDeleted,
            TotalSkipped: totalSkipped,
            BeforeBytes: beforeBytes,
            AfterBytes: afterBytes,
            DurationMs: durationMs,
            CacheRefreshed: anyModified && settings.AutoInvalidateCacheOnWrite && cacheResult.Succeeded,
            CacheWarnings: cacheResult.Warnings,
            Results: results);
    }

    public async Task<OrphanPluginCleanupResult> CleanSuspectedOrphanAsync(
        OrphanPluginCleanupRequest req,
        DboAuditActor actor,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var candidateId = req.CandidateId.Trim();
        if (string.IsNullOrWhiteSpace(candidateId) || DboIds.CoreSettingOwners.Contains(candidateId))
        {
            throw new ArgumentException("无效或受保护的候选插件标识。");
        }

        await using var lease = await distributedLock.AcquireAsync(DboIds.MaintenanceLock, ct).ConfigureAwait(false);
        var start = timeProvider.GetUtcNow();
        var settings = await settingsStore.ReadAsync(ct).ConfigureAwait(false);

        long deletedDocs = 0, deletedSettings = 0;
        var droppedTables = new List<string>();

        await using (var borrowed = await accessor.BorrowAsync(ct).ConfigureAwait(false))
        {
            var conn = borrowed.Connection;
            var dialect = accessor.Dialect;
            var rawTables = await dialect.ListRawTablesAsync(conn, ct).ConfigureAwait(false);
            var existingTables = new HashSet<string>(rawTables.Select(static t => t.Name), StringComparer.OrdinalIgnoreCase);
            var ownerCtx = await ownershipClassifier.LoadContextAsync(conn, dialect, rawTables, ct).ConfigureAwait(false);

            if (ownerCtx.IsKnownPlugin(candidateId))
            {
                throw new InvalidOperationException($"插件 {candidateId} 当前仍在站点激活/状态/包记录中，禁止作为残留数据清理。");
            }

            // 以最新扫描出的统一候选模型为准，先完成全部目标表与标识前置校验，再执行任何删除
            var orphans = await ScanSuspectedOrphansAsync(conn, dialect, rawTables, existingTables, ct).ConfigureAwait(false);
            var matched = orphans.FirstOrDefault(o => string.Equals(o.CandidateId, candidateId, StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException($"未找到疑似残留插件候选：{candidateId}（请重新扫描确认）。");

            var allowedTables = new HashSet<string>(matched.Tables.Concat(matched.MigrationTables), StringComparer.OrdinalIgnoreCase);
            var validatedDrops = new List<string>();
            foreach (var target in req.DropTables.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!allowedTables.Contains(target))
                {
                    throw new InvalidOperationException($"表 {target} 不属于候选 {matched.CandidateId} 已验证的疑似残留表清单，已中止全部清理操作。");
                }

                validatedDrops.Add(target);
            }

            // 全部前置校验通过后才开始执行清理
            if (req.DeleteDocuments && existingTables.Contains("plugin_documents"))
            {
                var (docsDeleted, _) = await ExecuteBatchDeleteByWhereAsync(
                    conn, dialect, "plugin_documents",
                    $"{dialect.QuoteIdentifier("plugin_id")} = @pid",
                    [("@pid", matched.CandidateId)], null, ct).ConfigureAwait(false);
                deletedDocs = docsDeleted;
            }

            if (req.DeleteSettings && existingTables.Contains("settings"))
            {
                await using var cmd = borrowed.CreateCommand(
                    $"DELETE FROM {dialect.QuoteTable("settings")} WHERE {dialect.QuoteIdentifier("owner")} = @owner");
                dialect.AddParameter(cmd, "@owner", matched.CandidateId);
                deletedSettings = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            foreach (var target in validatedDrops)
            {
                await using var dropCmd = borrowed.CreateCommand(dialect.BuildDropTableSql(target));
                await dropCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                droppedTables.Add(target);
            }
        }

        var cacheResult = new CacheSyncResult(true, []);
        if ((deletedDocs > 0 || deletedSettings > 0 || droppedTables.Count > 0) && settings.AutoInvalidateCacheOnWrite)
        {
            cacheResult = await cacheSync.SyncAfterWriteAsync(ct).ConfigureAwait(false);
        }

        var durationMs = Math.Max(0, (int)(timeProvider.GetUtcNow() - start).TotalMilliseconds);
        var summaryObj = new OrphanPluginCleanupResult(candidateId, deletedDocs, deletedSettings, droppedTables, cacheResult.Succeeded, cacheResult.Warnings);
        await RecordRunAsync(
            actor.UserName,
            "orphan",
            JsonSerializer.Serialize(summaryObj, DboJsonContext.Relaxed.OrphanPluginCleanupResult),
            deletedDocs + deletedSettings + droppedTables.Count,
            null,
            durationMs,
            "succeeded",
            null,
            ct).ConfigureAwait(false);

        await cacheSync.WriteAuditAsync(
            actor,
            "dbo.orphan-cleanup",
            "dbo:orphan",
            candidateId,
            candidateId,
            $"清理疑似残留插件 {candidateId}：文档 {deletedDocs} 条，设置 {deletedSettings} 条，删除数据表 {droppedTables.Count} 张。",
            JsonSerializer.SerializeToElement(summaryObj, DboJsonContext.Default.OrphanPluginCleanupResult),
            ct).ConfigureAwait(false);

        return summaryObj;
    }

    public async Task<MaintenanceExecutionResult> ExecuteMaintenanceAsync(
        string action,
        string? targetTable,
        bool canManage,
        DboAuditActor actor,
        CancellationToken ct)
    {
        var spec = accessor.Dialect.GetMaintenanceActions().FirstOrDefault(a => string.Equals(a.Id, action, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"不支持的维护操作：{action}");

        if (!canManage && !spec.AllowCleanupRole)
        {
            throw new UnauthorizedAccessException("当前权限仅允许执行安全常规维护操作。");
        }

        // 若指定表名，对照实时元数据白名单校验
        string? validatedTable = null;
        if (!string.IsNullOrWhiteSpace(targetTable))
        {
            if (!spec.SupportsTableScope)
            {
                throw new ArgumentException($"维护操作 {action} 仅支持整库执行。");
            }

            await using var check = await accessor.BorrowAsync(ct).ConfigureAwait(false);
            var schema = await accessor.Dialect.GetTableSchemaAsync(check.Connection, targetTable.Trim(), ct).ConfigureAwait(false)
                ?? throw new ArgumentException($"数据表不存在：{targetTable}");
            validatedTable = schema.Name;
        }

        await using var lease = await distributedLock.AcquireAsync(DboIds.MaintenanceLock, ct).ConfigureAwait(false);
        await using var standalone = await accessor.OpenStandaloneAsync(ct).ConfigureAwait(false);
        var result = await accessor.Dialect.ExecuteMaintenanceAsync(standalone, spec.Id, validatedTable, timeProvider, ct).ConfigureAwait(false);

        long? reclaimed = result.BeforeBytes.HasValue && result.AfterBytes.HasValue && result.BeforeBytes > result.AfterBytes
            ? result.BeforeBytes.Value - result.AfterBytes.Value
            : 0L;

        await RecordRunAsync(
            actor.UserName,
            "maintenance",
            JsonSerializer.Serialize(result, DboJsonContext.Relaxed.MaintenanceExecutionResult),
            result.Details.Count,
            reclaimed,
            result.DurationMs,
            result.Succeeded ? "succeeded" : "failed",
            result.Succeeded ? null : result.Summary,
            ct).ConfigureAwait(false);

        await cacheSync.WriteAuditAsync(
            actor,
            "dbo.maintenance",
            "dbo:maintenance",
            validatedTable ?? accessor.Dialect.EngineName,
            spec.Label,
            result.Summary,
            JsonSerializer.SerializeToElement(result, DboJsonContext.Default.MaintenanceExecutionResult),
            ct).ConfigureAwait(false);

        return result;
    }

    public async Task<SearchRebuildResult> RebuildSearchIndexAsync(DboAuditActor actor, CancellationToken ct)
    {
        if (searchIndex is null)
        {
            throw new InvalidOperationException("当前站点未启用全文索引管理器。");
        }

        await using var lease = await distributedLock.AcquireAsync(DboIds.MaintenanceLock, ct).ConfigureAwait(false);
        var result = await searchIndex.RebuildAsync(null, ct).ConfigureAwait(false);
        await cacheSync.WriteAuditAsync(
            actor,
            "dbo.rebuild-search",
            "dbo:search-index",
            null,
            "重建站点全文索引",
            $"触发全量全文索引重建完成（处理 {result.Indexed} 条）。",
            null,
            ct).ConfigureAwait(false);
        return result;
    }

    public async Task<IReadOnlyList<CleanupRunSummaryDto>> GetRecentRunsAsync(int limit, bool canManage, CancellationToken ct)
    {
        var safeLimit = Math.Clamp(limit, 1, 50);
        var rows = await accessor.DbContext.CleanupRuns
            .AsNoTracking()
            .OrderByDescending(static r => r.Id)
            .Take(safeLimit)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. rows.Select(r => MapRun(r, canManage))];
    }

    private sealed class CleanupProgress
    {
        public long Deleted { get; set; }
    }

    private static string WithCapHint(string msg, bool capped) =>
        capped ? msg + "（已达单次安全批处理上限，可再次扫描继续清理）" : msg;

    private async Task<CleanupItemResult> ExecuteSingleCleanupItemAsync(
        string itemId,
        DboSettings settings,
        DateTimeOffset now,
        CleanupProgress progress,
        CancellationToken ct)
    {
        switch (itemId)
        {
            case "revisions":
            {
                var cutoff = now.AddDays(-settings.RevisionRetentionDays).UtcDateTime;
                var deleted = await DeleteRevisionsAsync(settings.KeepRevisionsPerContent, cutoff, progress, ct).ConfigureAwait(false);
                return new(itemId, "文章历史修订", deleted, 0, "succeeded", $"已清理 {deleted} 条历史修订。");
            }
            case "autosaves":
            {
                var cutoff = now.AddDays(-settings.AutosaveRetentionDays).UtcDateTime;
                await using var b = await accessor.BorrowAsync(ct).ConfigureAwait(false);
                var d = accessor.Dialect;
                var (deleted, capped) = await ExecuteBatchDeleteByWhereAsync(
                    b.Connection, d, "content_revisions",
                    $"{d.QuoteIdentifier("kind")} = 'autosave' AND {d.QuoteIdentifier("created_at")} < @cutoff",
                    [("@cutoff", cutoff)], progress, ct).ConfigureAwait(false);
                return new(itemId, "过期自动保存", deleted, 0, "succeeded", WithCapHint($"已清理 {deleted} 条过期自动保存。", capped));
            }
            case "spam_comments":
            {
                var (del, skip, capped) = await DeleteCommentsSafelyAsync(CommentStatus.Spam, settings.SpamCommentRetentionDays, now, progress, ct).ConfigureAwait(false);
                var msg = skip > 0 ? $"已清理 {del} 条垃圾评论，跳过 {skip} 条含回复父评论或并发变更。" : $"已清理 {del} 条垃圾评论。";
                return new(itemId, "垃圾评论", del, skip, "succeeded", WithCapHint(msg, capped));
            }
            case "trashed_comments":
            {
                var (del, skip, capped) = await DeleteCommentsSafelyAsync(CommentStatus.Trashed, settings.TrashedCommentRetentionDays, now, progress, ct).ConfigureAwait(false);
                var msg = skip > 0 ? $"已清理 {del} 条回收站评论，跳过 {skip} 条含回复父评论或并发变更。" : $"已清理 {del} 条回收站评论。";
                return new(itemId, "回收站评论", del, skip, "succeeded", WithCapHint(msg, capped));
            }
            case "pending_comments":
            {
                var (del, skip, capped) = await DeleteCommentsSafelyAsync(CommentStatus.Pending, settings.PendingCommentRetentionDays, now, progress, ct).ConfigureAwait(false);
                var msg = skip > 0 ? $"已清理 {del} 条过期未审评论，跳过 {skip} 条含回复父评论或并发变更。" : $"已清理 {del} 条过期未审评论。";
                return new(itemId, "长期未审核评论", del, skip, "succeeded", WithCapHint(msg, capped));
            }
            case "jobs":
            {
                var succCutoff = now.AddDays(-settings.SucceededJobRetentionDays).UtcDateTime;
                var deadCutoff = now.AddDays(-settings.DeadJobRetentionDays).UtcDateTime;
                var schedGuard = now.AddDays(-1).UtcDateTime;
                await using var b = await accessor.BorrowAsync(ct).ConfigureAwait(false);
                var d = accessor.Dialect;
                var (deleted, capped) = await ExecuteBatchDeleteByWhereAsync(
                    b.Connection, d, "jobs",
                    $"""
                    (({d.QuoteIdentifier("status")} = 'succeeded' AND COALESCE({d.QuoteIdentifier("completed_at")}, {d.QuoteIdentifier("run_at")}) < @succCutoff)
                      OR ({d.QuoteIdentifier("status")} = 'dead' AND COALESCE({d.QuoteIdentifier("completed_at")}, {d.QuoteIdentifier("run_at")}) < @deadCutoff))
                    AND ({d.QuoteIdentifier("schedule_key")} IS NULL OR COALESCE({d.QuoteIdentifier("completed_at")}, {d.QuoteIdentifier("run_at")}) < @schedGuard)
                    """,
                    [("@succCutoff", succCutoff), ("@deadCutoff", deadCutoff), ("@schedGuard", schedGuard)], progress, ct).ConfigureAwait(false);
                return new(itemId, "历史后台任务", deleted, 0, "succeeded", WithCapHint($"已清理 {deleted} 条历史任务记录。", capped));
            }
            case "expired_tokens":
            {
                var cutoff = now.AddDays(-settings.ExpiredTokenGraceDays).UtcDateTime;
                await using var b = await accessor.BorrowAsync(ct).ConfigureAwait(false);
                var d = accessor.Dialect;
                var (deleted, capped) = await ExecuteBatchDeleteByWhereAsync(
                    b.Connection, d, "access_tokens",
                    $"({d.QuoteIdentifier("revoked_at")} IS NOT NULL AND {d.QuoteIdentifier("revoked_at")} < @cutoff) OR ({d.QuoteIdentifier("expires_at")} IS NOT NULL AND {d.QuoteIdentifier("expires_at")} < @cutoff)",
                    [("@cutoff", cutoff)], progress, ct).ConfigureAwait(false);
                return new(itemId, "过期与已吊销访问令牌", deleted, 0, "succeeded", WithCapHint($"已清理 {deleted} 条失效个人令牌。", capped));
            }
            case "oauth_prune":
            {
                if (jobRegistry?.Find(DboIds.OAuthPruneJob) is null || jobQueue is null)
                {
                    return new(itemId, "OAuth 过期令牌与授权", 0, 0, "skipped", "当前站点未注册宿主 oauth.prune 任务。");
                }

                var job = await jobQueue.EnqueueAsync(
                    DboIds.OAuthPruneJob,
                    new JobEnqueueOptions { UniqueKey = "dbo:oauth-prune" },
                    ct).ConfigureAwait(false);
                return new(itemId, "OAuth 过期令牌与授权", 0, 0, "queued", $"已入队宿主 oauth.prune 任务（#{job.Id}，状态：{job.Status}），将按身份认证安全保留期清理。");
            }
            case "trashed_contents":
            {
                var (del, skip, capped) = await DeleteContentsSafelyAsync(ContentStatus.Trashed, null, excludeMedia: false, progress, ct).ConfigureAwait(false);
                var msg = skip > 0 ? $"已彻底删除 {del} 条回收站内容，跳过 {skip} 条并发修改内容。" : $"已彻底删除 {del} 条回收站内容。";
                return new(itemId, "立即清空内容回收站", del, skip, "succeeded", WithCapHint(msg, capped));
            }
            case "stale_drafts":
            {
                var cutoff = now.AddDays(-settings.StaleDraftRetentionDays).UtcDateTime;
                var (del, skip, capped) = await DeleteContentsSafelyAsync(ContentStatus.Draft, cutoff, excludeMedia: true, progress, ct).ConfigureAwait(false);
                var msg = skip > 0 ? $"已清理 {del} 篇废弃草稿，跳过 {skip} 篇已更新、有近期自动保存或已发布的内容。" : $"已清理 {del} 篇废弃草稿。";
                return new(itemId, "长期废弃草稿", del, skip, "succeeded", WithCapHint(msg, capped));
            }
            case "slug_history":
            {
                var cutoff = now.AddDays(-settings.SlugHistoryRetentionDays).UtcDateTime;
                await using var b = await accessor.BorrowAsync(ct).ConfigureAwait(false);
                var d = accessor.Dialect;
                var (deleted, capped) = await ExecuteBatchDeleteByWhereAsync(
                    b.Connection, d, "content_slug_history",
                    $"{d.QuoteIdentifier("changed_at")} < @cutoff",
                    [("@cutoff", cutoff)], progress, ct).ConfigureAwait(false);
                return new(itemId, "旧 Slug 跳转历史", deleted, 0, "succeeded", WithCapHint($"已清理 {deleted} 条旧 Slug 记录。", capped));
            }
            case "audit_log":
            {
                var cutoff = now.AddDays(-settings.AuditLogRetentionDays).UtcDateTime;
                await using var b = await accessor.BorrowAsync(ct).ConfigureAwait(false);
                var d = accessor.Dialect;
                var (deleted, capped) = await ExecuteBatchDeleteByWhereAsync(
                    b.Connection, d, "audit_log",
                    $"{d.QuoteIdentifier("at")} < @cutoff",
                    [("@cutoff", cutoff)], progress, ct).ConfigureAwait(false);
                return new(itemId, "历史审计日志瘦身", deleted, 0, "succeeded", WithCapHint($"已裁剪 {deleted} 条早期审计日志。", capped));
            }
            default:
                throw new ArgumentException($"未知的清理项：{itemId}");
        }
    }

    private async Task<(long Count, long Bytes)> ScanRevisionsAsync(DbConnection conn, IDboDialect d, int keep, DateTime cutoffUtc, CancellationToken ct)
    {
        var sql = $"""
            SELECT COUNT(*), COALESCE(SUM(sub.sz), 0)
            FROM (
                SELECT {d.QuoteIdentifier("id")},
                       ROW_NUMBER() OVER (PARTITION BY {d.QuoteIdentifier("content_id")} ORDER BY {d.QuoteIdentifier("created_at")} DESC, {d.QuoteIdentifier("id")} DESC) AS rn,
                       {d.QuoteIdentifier("created_at")} AS created_at,
                       {(d.Kind switch
                       {
                           DbEngineKind.PostgreSql => $"pg_column_size({d.QuoteIdentifier("body")})",
                           DbEngineKind.MySql => $"OCTET_LENGTH({d.QuoteIdentifier("body")})",
                           _ => $"LENGTH(CAST({d.QuoteIdentifier("body")} AS BLOB))",
                       })} AS sz
                FROM {d.QuoteTable("content_revisions")}
                WHERE {d.QuoteIdentifier("kind")} IN ('manual', 'publish')
            ) sub
            WHERE sub.rn > @keep AND sub.created_at < @cutoff
            """;
        return await QueryCountAndBytesAsync(conn, d, sql, [("@keep", keep), ("@cutoff", cutoffUtc)], ct).ConfigureAwait(false);
    }

    private async Task<long> DeleteRevisionsAsync(int keep, DateTime cutoffUtc, CleanupProgress progress, CancellationToken ct)
    {
        long totalDeleted = 0;
        await using var b = await accessor.BorrowAsync(ct).ConfigureAwait(false);
        var d = accessor.Dialect;

        // 按 content_id 游标分段读取，避免全量加载候选 content_id
        long lastContentId = 0;
        while (true)
        {
            var candidateContentIds = new List<long>(BatchSize);
            await using (var cidCmd = b.CreateCommand($"""
                SELECT {d.QuoteIdentifier("content_id")}
                FROM {d.QuoteTable("content_revisions")}
                WHERE {d.QuoteIdentifier("kind")} IN ('manual', 'publish') AND {d.QuoteIdentifier("content_id")} > @lastCid
                GROUP BY {d.QuoteIdentifier("content_id")}
                HAVING COUNT(*) > @keep
                ORDER BY {d.QuoteIdentifier("content_id")} ASC
                LIMIT {BatchSize}
                """))
            {
                d.AddParameter(cidCmd, "@lastCid", lastContentId);
                d.AddParameter(cidCmd, "@keep", keep);
                await using var reader = await cidCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    candidateContentIds.Add(reader.GetInt64(0));
                }
            }

            if (candidateContentIds.Count == 0)
            {
                break;
            }

            foreach (var contentId in candidateContentIds)
            {
                lastContentId = contentId;
                var idsToDelete = new List<long>();
                await using (var listCmd = b.CreateCommand($"""
                    SELECT {d.QuoteIdentifier("id")}, {d.QuoteIdentifier("created_at")}
                    FROM {d.QuoteTable("content_revisions")}
                    WHERE {d.QuoteIdentifier("content_id")} = @cid AND {d.QuoteIdentifier("kind")} IN ('manual', 'publish')
                    ORDER BY {d.QuoteIdentifier("created_at")} DESC, {d.QuoteIdentifier("id")} DESC
                    """))
                {
                    d.AddParameter(listCmd, "@cid", contentId);
                    await using var reader = await listCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    var index = 0;
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        index++;
                        if (index <= keep)
                        {
                            continue;
                        }

                        var createdAt = ParseUtcOffset(reader.GetValue(1)).UtcDateTime;
                        if (createdAt < cutoffUtc)
                        {
                            idsToDelete.Add(reader.GetInt64(0));
                        }
                    }
                }

                foreach (var chunk in idsToDelete.Chunk(BatchSize))
                {
                    var idParams = string.Join(", ", chunk.Select((_, idx) => $"@p{idx}"));
                    await using var delCmd = b.CreateCommand(
                        $"DELETE FROM {d.QuoteTable("content_revisions")} WHERE {d.QuoteIdentifier("id")} IN ({idParams}) AND {d.QuoteIdentifier("kind")} IN ('manual', 'publish') AND {d.QuoteIdentifier("created_at")} < @cutoff");
                    for (var i = 0; i < chunk.Length; i++)
                    {
                        d.AddParameter(delCmd, $"@p{i}", chunk[i]);
                    }

                    d.AddParameter(delCmd, "@cutoff", cutoffUtc);
                    var affected = await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    totalDeleted += affected;
                    progress.Deleted += affected;
                }
            }

            if (candidateContentIds.Count < BatchSize)
            {
                break;
            }
        }

        return totalDeleted;
    }

    private async Task<(long Count, long Bytes)> ScanCommentsAsync(DbConnection conn, IDboDialect d, string status, int retentionDays, DateTimeOffset now, CancellationToken ct)
    {
        var qComments = d.QuoteTable("comments");
        var where = $"c.{d.QuoteIdentifier("status")} = @status AND c.{d.QuoteIdentifier("is_editor_note")} = {d.FalseLiteral}";
        var args = new List<(string, object?)> { ("@status", status) };
        if (retentionDays > 0)
        {
            where += $" AND c.{d.QuoteIdentifier("created_at")} < @cutoff";
            args.Add(("@cutoff", now.AddDays(-retentionDays).UtcDateTime));
        }

        // 仅统计当前无受保护子回复（非同状态可剥离回复）的候选，或无子评论的叶子节点
        where += $" AND NOT EXISTS (SELECT 1 FROM {qComments} child WHERE child.{d.QuoteIdentifier("parent_id")} = c.{d.QuoteIdentifier("id")} AND (child.{d.QuoteIdentifier("status")} <> @status OR child.{d.QuoteIdentifier("is_editor_note")} <> {d.FalseLiteral}))";

        return await QueryCountAndBytesAsync(
            conn, d,
            $"SELECT COUNT(*), {d.ColumnByteLengthExpression("c." + d.QuoteIdentifier("body"))} FROM {qComments} c WHERE {where}",
            args, ct).ConfigureAwait(false);
    }

    private async Task<(long Deleted, long Skipped, bool ReachedBatchCap)> DeleteCommentsSafelyAsync(
        string status,
        int retentionDays,
        DateTimeOffset now,
        CleanupProgress progress,
        CancellationToken ct)
    {
        if (commentStore is not IVersionedCommentStore versioned)
        {
            throw new InvalidOperationException("当前站点评论存储未实现版本化安全删除接口（IVersionedCommentStore）。");
        }

        long deleted = 0;
        var skippedIds = new HashSet<long>();
        DateTime? cutoff = retentionDays > 0 ? now.AddDays(-retentionDays).UtcDateTime : null;
        var capped = false;

        for (var round = 0; round < MaxBatchesPerItem; round++)
        {
            var batch = new List<(long Id, int Version)>();
            await using (var b = await accessor.BorrowAsync(ct).ConfigureAwait(false))
            {
                var d = accessor.Dialect;
                var qComments = d.QuoteTable("comments");
                // 直接在候选中排除当前仍有任意子评论的父评论，避免固定 500 窗口被含回复父评论阻塞；
                // 删除叶子后再循环自然会向上剥离已清空的同状态父评论，并保留宿主 leafOnly: true 最终防线
                var where = $"c.{d.QuoteIdentifier("status")} = @status AND c.{d.QuoteIdentifier("is_editor_note")} = {d.FalseLiteral}"
                    + $" AND NOT EXISTS (SELECT 1 FROM {qComments} child WHERE child.{d.QuoteIdentifier("parent_id")} = c.{d.QuoteIdentifier("id")})";
                if (cutoff.HasValue)
                {
                    where += $" AND c.{d.QuoteIdentifier("created_at")} < @cutoff";
                }

                await using var cmd = b.CreateCommand(
                    $"SELECT c.{d.QuoteIdentifier("id")}, c.{d.QuoteIdentifier("version")} FROM {qComments} c WHERE {where} ORDER BY c.{d.QuoteIdentifier("id")} DESC LIMIT {BatchSize}");
                d.AddParameter(cmd, "@status", status);
                if (cutoff.HasValue)
                {
                    d.AddParameter(cmd, "@cutoff", cutoff.Value);
                }

                await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var id = reader.GetInt64(0);
                    if (!skippedIds.Contains(id))
                    {
                        batch.Add((id, reader.GetInt32(1)));
                    }
                }
            }

            if (batch.Count == 0)
            {
                break;
            }

            var progressed = false;
            foreach (var (id, version) in batch)
            {
                try
                {
                    var removed = await versioned.DeleteVersionAsync(id, version, expectedStatus: status, leafOnly: true, ct).ConfigureAwait(false);
                    if (removed)
                    {
                        deleted++;
                        progress.Deleted++;
                        progressed = true;
                    }
                    else
                    {
                        skippedIds.Add(id);
                    }
                }
                catch (ContentConflictException)
                {
                    skippedIds.Add(id);
                }
            }

            if (!progressed)
            {
                break;
            }

            if (round == MaxBatchesPerItem - 1)
            {
                capped = true;
            }
        }

        return (deleted, skippedIds.Count, capped);
    }

    private async Task<(long Deleted, long Skipped, bool ReachedBatchCap)> DeleteContentsSafelyAsync(
        string status,
        DateTime? updatedBeforeUtc,
        bool excludeMedia,
        CleanupProgress progress,
        CancellationToken ct)
    {
        if (contentStore is not IVersionedContentDeletion versioned)
        {
            throw new InvalidOperationException("当前站点内容存储未实现版本化安全删除接口（IVersionedContentDeletion），已中止删除以防并发误删。");
        }

        long deleted = 0;
        var skippedIds = new HashSet<long>();
        var capped = false;
        long lastId = 0;

        for (var round = 0; round < MaxBatchesPerItem; round++)
        {
            var batch = new List<(long Id, int Version)>();
            await using (var b = await accessor.BorrowAsync(ct).ConfigureAwait(false))
            {
                var d = accessor.Dialect;
                var where = $"c.{d.QuoteIdentifier("status")} = @status AND c.{d.QuoteIdentifier("id")} > @lastId";
                if (excludeMedia)
                {
                    where += $" AND c.{d.QuoteIdentifier("type")} <> 'media'";
                }

                if (updatedBeforeUtc.HasValue)
                {
                    where += $" AND c.{d.QuoteIdentifier("updated_at")} < @cutoff"
                        + $" AND NOT EXISTS (SELECT 1 FROM {d.QuoteTable("content_revisions")} ar WHERE ar.{d.QuoteIdentifier("content_id")} = c.{d.QuoteIdentifier("id")} AND ar.{d.QuoteIdentifier("kind")} = 'autosave' AND ar.{d.QuoteIdentifier("created_at")} >= @cutoff)";
                }

                await using var cmd = b.CreateCommand(
                    $"SELECT c.{d.QuoteIdentifier("id")}, c.{d.QuoteIdentifier("version")} FROM {d.QuoteTable("contents")} c WHERE {where} ORDER BY c.{d.QuoteIdentifier("id")} ASC LIMIT {BatchSize}");
                d.AddParameter(cmd, "@status", status);
                d.AddParameter(cmd, "@lastId", lastId);
                if (updatedBeforeUtc.HasValue)
                {
                    d.AddParameter(cmd, "@cutoff", updatedBeforeUtc.Value);
                }

                await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var id = reader.GetInt64(0);
                    lastId = id;
                    if (!skippedIds.Contains(id))
                    {
                        batch.Add((id, reader.GetInt32(1)));
                    }
                }
            }

            if (batch.Count == 0)
            {
                break;
            }

            foreach (var (id, version) in batch)
            {
                // 删除草稿前再次复核是否刚产生新的自动保存（自动保存不递增父行 version，必须独立复核）
                if (updatedBeforeUtc.HasValue)
                {
                    await using var checkBorrow = await accessor.BorrowAsync(ct).ConfigureAwait(false);
                    var d = accessor.Dialect;
                    await using var chk = checkBorrow.CreateCommand(
                        $"SELECT 1 FROM {d.QuoteTable("content_revisions")} WHERE {d.QuoteIdentifier("content_id")} = @cid AND {d.QuoteIdentifier("kind")} = 'autosave' AND {d.QuoteIdentifier("created_at")} >= @cutoff LIMIT 1");
                    d.AddParameter(chk, "@cid", id);
                    d.AddParameter(chk, "@cutoff", updatedBeforeUtc.Value);
                    var hasRecent = await chk.ExecuteScalarAsync(ct).ConfigureAwait(false);
                    if (hasRecent is not null and not DBNull)
                    {
                        skippedIds.Add(id);
                        continue;
                    }
                }

                try
                {
                    var removed = await versioned.DeleteVersionAsync(id, version, ct).ConfigureAwait(false);
                    if (removed)
                    {
                        deleted++;
                        progress.Deleted++;
                    }
                    else
                    {
                        skippedIds.Add(id);
                    }
                }
                catch (ContentConflictException)
                {
                    skippedIds.Add(id);
                }
            }

            if (batch.Count < BatchSize)
            {
                break;
            }

            if (round == MaxBatchesPerItem - 1)
            {
                capped = true;
            }
        }

        return (deleted, skippedIds.Count, capped);
    }

    private async Task<(long Deleted, bool ReachedBatchCap)> ExecuteBatchDeleteByWhereAsync(
        DbConnection conn,
        IDboDialect d,
        string tableName,
        string whereClause,
        IReadOnlyList<(string Name, object? Value)> parameters,
        CleanupProgress? progress,
        CancellationToken ct)
    {
        long total = 0;
        var capped = false;
        var qTable = d.QuoteTable(tableName);
        var qId = d.QuoteIdentifier("id");

        for (var i = 0; i < MaxBatchesPerItem; i++)
        {
            var ids = new List<long>(BatchSize);
            await using (var sel = conn.CreateCommand())
            {
                sel.CommandText = $"SELECT {qId} FROM {qTable} WHERE {whereClause} ORDER BY {qId} ASC LIMIT {BatchSize}";
                foreach (var (name, val) in parameters)
                {
                    d.AddParameter(sel, name, val);
                }

                await using var reader = await sel.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    ids.Add(reader.GetInt64(0));
                }
            }

            if (ids.Count == 0)
            {
                break;
            }

            // 最终 DELETE 必须复核原始业务条件，防止并发更新同 ID（如 autosave）被误删
            var placeholders = string.Join(", ", ids.Select((_, idx) => $"@id{idx}"));
            await using var del = conn.CreateCommand();
            del.CommandText = $"DELETE FROM {qTable} WHERE {qId} IN ({placeholders}) AND ({whereClause})";
            for (var idx = 0; idx < ids.Count; idx++)
            {
                d.AddParameter(del, $"@id{idx}", ids[idx]);
            }

            foreach (var (name, val) in parameters)
            {
                d.AddParameter(del, name, val);
            }

            var affected = await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            total += affected;
            if (progress is not null)
            {
                progress.Deleted += affected;
            }

            if (affected == 0 || ids.Count < BatchSize)
            {
                break;
            }

            if (i == MaxBatchesPerItem - 1)
            {
                capped = true;
            }
        }

        return (total, capped);
    }

    private async Task<List<SuspectedOrphanPlugin>> ScanSuspectedOrphansAsync(
        DbConnection conn,
        IDboDialect dialect,
        IReadOnlyList<DbTableSummary> rawTables,
        HashSet<string> existingTables,
        CancellationToken ct)
    {
        var ownerCtx = await ownershipClassifier.LoadContextAsync(conn, dialect, rawTables, ct).ConfigureAwait(false);
        var map = new Dictionary<string, (long Docs, long Settings, List<string> Tables, List<string> Migrations)>(StringComparer.OrdinalIgnoreCase);

        void Ensure(string key)
        {
            if (!map.ContainsKey(key))
            {
                map[key] = (0, 0, [], []);
            }
        }

        if (existingTables.Contains("plugin_documents"))
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT {dialect.QuoteIdentifier("plugin_id")}, COUNT(*) FROM {dialect.QuoteTable("plugin_documents")} GROUP BY {dialect.QuoteIdentifier("plugin_id")}";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var pid = reader.IsDBNull(0) ? "" : reader.GetString(0);
                if (string.IsNullOrWhiteSpace(pid) || DboIds.CoreSettingOwners.Contains(pid) || ownerCtx.IsKnownPlugin(pid))
                {
                    continue;
                }

                Ensure(pid);
                var cur = map[pid];
                map[pid] = (cur.Docs + reader.GetInt64(1), cur.Settings, cur.Tables, cur.Migrations);
            }
        }

        if (existingTables.Contains("settings"))
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT {dialect.QuoteIdentifier("owner")}, COUNT(*) FROM {dialect.QuoteTable("settings")} WHERE {dialect.QuoteIdentifier("owner")} IS NOT NULL AND {dialect.QuoteIdentifier("owner")} <> '' GROUP BY {dialect.QuoteIdentifier("owner")}";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var owner = reader.GetString(0);
                if (DboIds.CoreSettingOwners.Contains(owner) || ownerCtx.IsKnownPlugin(owner))
                {
                    continue;
                }

                Ensure(owner);
                var cur = map[owner];
                map[owner] = (cur.Docs, cur.Settings + reader.GetInt64(1), cur.Tables, cur.Migrations);
            }
        }

        // 将原始插件 ID（如 netpress.old-media）映射为规范表前缀（netpress_old_media），仅在唯一对应时与迁移表/数据表归并
        var prefixToOriginalIds = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawId in map.Keys)
        {
            var slug = PluginDbContext.TablePrefixOf(rawId).TrimEnd('_');
            if (!prefixToOriginalIds.TryGetValue(slug, out var list))
            {
                list = [];
                prefixToOriginalIds[slug] = list;
            }

            list.Add(rawId);
        }

        string ResolveCandidateKey(string prefixSlug) =>
            prefixToOriginalIds.TryGetValue(prefixSlug, out var ids) && ids.Count == 1
                ? ids[0]
                : prefixSlug;

        // 匹配遗留迁移表与疑似残留数据表
        foreach (var t in rawTables)
        {
            var (own, label, _) = ownershipClassifier.Classify(t.Name, t.Kind, ownerCtx);
            if (own == "plugin_suspected_orphan" && !string.IsNullOrWhiteSpace(label))
            {
                var key = ResolveCandidateKey(label);
                Ensure(key);
                map[key].Tables.Add(t.Name);
            }
            else if (t.Name.StartsWith("__efmigrations_", StringComparison.OrdinalIgnoreCase) && t.Name.Length > "__efmigrations_".Length)
            {
                var prefixSlug = t.Name["__efmigrations_".Length..].TrimEnd('_');
                var prefix = prefixSlug + "_";
                if (!ownerCtx.PrefixToPluginIds.ContainsKey(prefix))
                {
                    var key = ResolveCandidateKey(prefixSlug);
                    Ensure(key);
                    map[key].Migrations.Add(t.Name);
                }
            }
        }

        return map.OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new SuspectedOrphanPlugin(
                CandidateId: kv.Key,
                DocumentCount: kv.Value.Docs,
                SettingCount: kv.Value.Settings,
                Tables: kv.Value.Tables,
                MigrationTables: kv.Value.Migrations,
                Notice: "未匹配到已安装插件，可能为已卸载残留。"))
            .ToList();
    }

    private async Task RecordRunAsync(
        string actor,
        string kind,
        string summaryJson,
        long totalAffected,
        long? reclaimedBytes,
        int durationMs,
        string status,
        string? errorMessage,
        CancellationToken ct)
    {
        try
        {
            var db = accessor.DbContext;
            db.CleanupRuns.Add(new CleanupRunRow
            {
                Trigger = "manual",
                Actor = actor,
                Kind = kind,
                SummaryJson = summaryJson,
                TotalAffected = totalAffected,
                ReclaimedBytes = reclaimedBytes,
                DurationMs = durationMs,
                Status = status,
                ErrorMessage = errorMessage is { Length: > 980 } ? errorMessage[..980] : errorMessage,
                CreatedAt = timeProvider.GetUtcNow().UtcDateTime,
            });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            // 滚动仅保留最近 MaxStoredRuns 条
            var cutoffId = await db.CleanupRuns
                .AsNoTracking()
                .OrderByDescending(static r => r.Id)
                .Skip(MaxStoredRuns)
                .Select(static r => (long?)r.Id)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            if (cutoffId.HasValue)
            {
                await db.CleanupRuns.Where(r => r.Id <= cutoffId.Value).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "记录 DBO 清理执行摘要失败");
        }
    }

    private static async Task<(long Count, long Bytes)> QueryCountAndBytesAsync(
        DbConnection conn,
        IDboDialect d,
        string sql,
        IReadOnlyList<(string Name, object? Value)> parameters,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, val) in parameters)
        {
            d.AddParameter(cmd, name, val);
        }

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var count = reader.IsDBNull(0) ? 0L : Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);
            var bytes = reader.FieldCount > 1 && !reader.IsDBNull(1)
                ? Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture)
                : 0L;
            return (count, bytes);
        }

        return (0, 0);
    }

    private static CleanupRunSummaryDto MapRun(CleanupRunRow r, bool includeDetails) => new(
        r.Id,
        r.Trigger,
        r.Actor,
        r.Kind,
        r.SummaryJson,
        r.TotalAffected,
        r.ReclaimedBytes,
        r.DurationMs,
        r.Status,
        includeDetails ? r.ErrorMessage : (r.ErrorMessage is null ? null : "执行存在异常，请联系管理员查看详情。"),
        new DateTimeOffset(DateTime.SpecifyKind(r.CreatedAt, DateTimeKind.Utc)));

    private static DateTimeOffset ParseUtcOffset(object value) => value switch
    {
        DateTimeOffset dto => dto.ToUniversalTime(),
        DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
        string s when DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) => parsed,
        _ => DateTimeOffset.MinValue,
    };
}
