using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NetPress.Jobs;
using NetPress.Plugins.LoginGuard.Data;
using NetPress.Plugins.LoginGuard.Risk;
using NetPress.Plugins.LoginGuard.Settings;
using NetPress.Plugins.LoginGuard.Tracking;
using NetPress.Plugins;
using NetPress.Users;

namespace NetPress.Plugins.LoginGuard.Jobs;

/// <summary>
/// 每日定时维护任务（UTC 19:30，对应北京时间 03:30）：
/// 1. 按 RetentionDays 分批清理过期 events 流水；
/// 2. 通过 IUserDirectory.ForIdsAsync 对账清理已删除用户的孤儿记录；
/// 3. 重新评估 7 天窗口已自然过期但仍滞留在风险队列中的陈旧画像。
/// </summary>
internal sealed class PruneActivityJob(
    LoginGuardDbContext db,
    LoginGuardSettingsStore settingsStore,
    RiskEvaluationService evaluationService,
    IUserDirectory users,
    IDistributedLock locks,
    TimeProvider clock,
    ILogger<PruneActivityJob> logger) : IJob
{
    private const int BatchSize = 500;

    public async Task RunAsync(JobContext context)
    {
        var ct = context.CancellationToken;
        await using var lease = await locks.AcquireAsync(LoginGuardIds.PruneLock, ct);

        var settings = await settingsStore.ReadAsync(ct);
        var nowUtc = clock.GetUtcNow().UtcDateTime;
        var retentionDays = Math.Clamp(settings.RetentionDays, LoginGuardIds.MinRetentionDays, LoginGuardIds.MaxRetentionDays);
        var cutoff = nowUtc.AddDays(-retentionDays);

        // 1. 分批清理过期 events。
        var deletedEvents = 0;
        while (!ct.IsCancellationRequested)
        {
            var ids = await db.Events.AsNoTracking()
                .Where(e => e.OccurredAt < cutoff)
                .OrderBy(static e => e.Id)
                .Select(static e => e.Id)
                .Take(BatchSize)
                .ToListAsync(ct);

            if (ids.Count == 0) break;

            deletedEvents += await db.Events
                .Where(e => ids.Contains(e.Id))
                .ExecuteDeleteAsync(ct);

            if (ids.Count < BatchSize) break;
        }

        // 2. 分批对账已删除用户的孤儿数据。
        var orphanProfiles = 0;
        long cursorUserId = 0;
        while (!ct.IsCancellationRequested)
        {
            var profileUserIds = await db.Profiles.AsNoTracking()
                .Where(p => p.UserId > cursorUserId)
                .OrderBy(static p => p.UserId)
                .Select(static p => p.UserId)
                .Take(200)
                .ToListAsync(ct);

            if (profileUserIds.Count == 0) break;
            cursorUserId = profileUserIds[^1];

            var existing = await users.ForIdsAsync(profileUserIds, ct);
            var missingIds = profileUserIds.Where(id => !existing.ContainsKey(id)).ToList();
            if (missingIds.Count > 0)
            {
                await db.Events.Where(e => missingIds.Contains(e.UserId)).ExecuteDeleteAsync(ct);
                orphanProfiles += await db.Profiles.Where(p => missingIds.Contains(p.UserId)).ExecuteDeleteAsync(ct);
            }
        }

        // 3. 重新评估 7 天窗口已自然过期的陈旧风险画像。
        var decayCutoff = nowUtc.AddDays(-7);
        var staleRiskUsers = await db.Profiles.AsNoTracking()
            .Where(p => p.RiskScore > 0 && (p.LastActiveAt == null || p.LastActiveAt < decayCutoff))
            .OrderBy(static p => p.UpdatedAt)
            .Select(static p => p.UserId)
            .Take(200)
            .ToListAsync(ct);

        var decayedCount = 0;
        foreach (var userId in staleRiskUsers)
        {
            await evaluationService.EvaluateUserAsync(userId, ct);
            decayedCount++;
        }

        logger.LogInformation(
            "Login Guard 每日维护完成：清理过期流水 {Events} 条，清理已删用户画像 {Orphans} 条，衰减重算陈旧风险画像 {Decayed} 条。",
            deletedEvents,
            orphanProfiles,
            decayedCount);
    }
}
