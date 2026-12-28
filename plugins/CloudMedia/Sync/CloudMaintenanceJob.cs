using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NetPress.Jobs;
using NetPress.Media;
using NetPress.Plugins.CloudMedia.Data;
using NetPress.Plugins.CloudMedia.Storage;

namespace NetPress.Plugins.CloudMedia.Sync;

/// <summary>每日维护任务：对账清理孤儿追踪记录、过期已解决错误与历史完成批次。</summary>
internal sealed class CloudMaintenanceJob : IJob
{
    public async Task RunAsync(JobContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var ct = context.CancellationToken;
        var locks = context.Services.GetRequiredService<IDistributedLock>();
        await using var lease = await locks.AcquireAsync(CloudMediaIds.MaintenanceLock, ct).ConfigureAwait(false);

        var db = context.Services.GetRequiredService<CloudMediaDbContext>();
        var index = context.Services.GetRequiredService<CloudObjectIndex>();
        var media = context.Services.GetRequiredService<IMediaLibrary>();
        var clock = context.Services.GetRequiredService<TimeProvider>();
        var logger = context.Services.GetRequiredService<ILogger<CloudMaintenanceJob>>();

        var now = clock.GetUtcNow().UtcDateTime;

        // 1. 清理已删除媒体残留的对象追踪记录（分批核对 IMediaLibrary.ForIdsAsync）。
        var mediaIds = await db.Objects.AsNoTracking()
            .Where(x => x.MediaId != null)
            .Select(static x => x.MediaId!.Value)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var orphanMediaIds = new List<long>();
        foreach (var batch in mediaIds.Chunk(100))
        {
            var found = await media.ForIdsAsync(batch, ct).ConfigureAwait(false);
            foreach (var id in batch)
            {
                if (!found.ContainsKey(id))
                {
                    orphanMediaIds.Add(id);
                }
            }
        }

        if (orphanMediaIds.Count > 0)
        {
            var orphanRows = await db.Objects
                .Where(x => x.MediaId != null && orphanMediaIds.Contains(x.MediaId.Value))
                .ToListAsync(ct)
                .ConfigureAwait(false);
            if (orphanRows.Count > 0)
            {
                db.Objects.RemoveRange(orphanRows);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                foreach (var row in orphanRows)
                {
                    index.Remove(row.LocalPath);
                }

                logger.LogInformation("维护任务已清理 {Count} 条已删媒体的残留追踪记录。", orphanRows.Count);
            }
        }

        // 2. 清理 30 天前已解决的失败明细。
        var errorCutoff = now.AddDays(-30);
        var oldErrors = await db.SyncErrors
            .Where(e => e.Resolved && e.CreatedAt < errorCutoff)
            .Take(500)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (oldErrors.Count > 0)
        {
            db.SyncErrors.RemoveRange(oldErrors);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        // 3. 保留最近 50 条终态批处理历史，清理更早记录。
        var oldRunIds = await db.SyncRuns.AsNoTracking()
            .Where(r => r.Status == CloudMediaIds.RunStatuses.Completed
                || r.Status == CloudMediaIds.RunStatuses.Cancelled
                || r.Status == CloudMediaIds.RunStatuses.Failed)
            .OrderByDescending(r => r.Id)
            .Skip(50)
            .Select(static r => r.Id)
            .Take(200)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (oldRunIds.Count > 0)
        {
            var oldRuns = await db.SyncRuns.Where(r => oldRunIds.Contains(r.Id)).ToListAsync(ct).ConfigureAwait(false);
            db.SyncRuns.RemoveRange(oldRuns);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
    }
}
