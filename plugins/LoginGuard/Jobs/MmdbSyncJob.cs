using Microsoft.Extensions.Logging;
using NetPress.Jobs;
using NetPress.Plugins.LoginGuard.Geo;
using NetPress.Plugins.LoginGuard.Settings;

namespace NetPress.Plugins.LoginGuard.Jobs;

/// <summary>
/// 远程 IP 数据库周期自动更新任务（UTC 20:15，对应北京时间 04:15）：
/// 检查所有启用且处于远程模式的 MMDB 槽位，按各自更新周期拉取并热重载（ETag / Last-Modified 304 时跳过重下）。
/// </summary>
internal sealed class MmdbSyncJob(
    LoginGuardSettingsStore settingsStore,
    MmdbFileManager mmdb,
    TimeProvider clock,
    ILogger<MmdbSyncJob> logger) : IJob
{
    private static readonly TimeSpan ScheduleTolerance = TimeSpan.FromMinutes(30);

    public async Task RunAsync(JobContext context)
    {
        var ct = context.CancellationToken;
        var settings = await settingsStore.ReadAsync(ct);
        var now = clock.GetUtcNow();

        var updated = 0;
        var unchanged = 0;
        var failed = 0;

        foreach (var slot in new[]
        {
            LoginGuardIds.MmdbSlots.GlobalCity,
            LoginGuardIds.MmdbSlots.CnPrecision,
            LoginGuardIds.MmdbSlots.Asn,
        })
        {
            ct.ThrowIfCancellationRequested();
            var cfg = settings.SlotOf(slot);
            if (!IsSyncDue(settings, cfg, now))
            {
                continue;
            }

            try
            {
                var result = await mmdb.SyncRemoteSlotAsync(
                    slot,
                    settingsStore,
                    force: false,
                    onlyIfAutoUpdateDue: true,
                    cancellationToken: ct);
                if (result.Skipped) continue;
                if (result.Changed) updated++;
                else unchanged++;
            }
            catch (Exception ex)
            {
                failed++;
                logger.LogWarning(ex, "Login Guard 自动同步远程 MMDB 槽位 {Slot} 失败，将继续保留当前数据库。", slot);
            }
        }

        if (updated + unchanged + failed > 0)
        {
            logger.LogInformation(
                "Login Guard 远程 MMDB 周期更新完成：已更新 {Updated}，已是最新 {Unchanged}，失败 {Failed}。",
                updated,
                unchanged,
                failed);
        }
    }

    internal static bool IsSyncDue(LoginGuardSettings settings, MmdbSlotConfig cfg, DateTimeOffset now)
    {
        if (!cfg.Enabled
            || cfg.Mode != LoginGuardIds.MmdbModes.Remote
            || !cfg.AutoUpdate
            || string.IsNullOrWhiteSpace(cfg.RemoteUrl))
        {
            return false;
        }

        var localPath = MmdbFileManager.ResolveEffectivePath(settings, cfg);
        if (string.IsNullOrEmpty(localPath) || !File.Exists(localPath))
        {
            return true;
        }

        if (cfg.LastSyncAt is null
            || string.Equals(cfg.LastSyncStatus, LoginGuardIds.MmdbSyncStatuses.Failed, StringComparison.Ordinal))
        {
            return true;
        }

        var intervalDays = Math.Clamp(cfg.UpdateIntervalDays, LoginGuardIds.MinUpdateIntervalDays, LoginGuardIds.MaxUpdateIntervalDays);
        var dueThreshold = TimeSpan.FromDays(intervalDays) - ScheduleTolerance;
        return now - cfg.LastSyncAt.Value >= dueThreshold;
    }
}
