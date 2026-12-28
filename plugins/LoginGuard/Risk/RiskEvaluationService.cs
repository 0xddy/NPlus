using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetPress.Plugins.LoginGuard.Data;
using NetPress.Plugins.LoginGuard.Settings;
using NetPress.Plugins.LoginGuard.Tracking;

namespace NetPress.Plugins.LoginGuard.Risk;

/// <summary>
/// 统一风险画像重算服务：
/// 仅基于 events 表落库快照重算，并使用 profiles.version 乐观并发防覆盖管理员核查/白名单操作。
/// </summary>
internal sealed class RiskEvaluationService(
    LoginGuardDbContext db,
    LoginGuardSettingsCache settingsCache,
    ProxyHealthDetector proxyHealth,
    TimeProvider clock)
{
    public async Task<RiskProfileRow?> EvaluateUserAsync(long userId, CancellationToken cancellationToken = default)
    {
        var nowUtc = clock.GetUtcNow().UtcDateTime;
        var settings = settingsCache.Current;
        var healthy = proxyHealth.GetStatus().Healthy;

        var existing = await db.Profiles.AsNoTracking()
            .SingleOrDefaultAsync(p => p.UserId == userId, cancellationToken);

        var historyCutoff = nowUtc.AddDays(-31);
        var events = await db.Events.AsNoTracking()
            .Where(e => e.UserId == userId && e.OccurredAt >= historyCutoff)
            .OrderBy(static e => e.OccurredAt)
            .ThenBy(static e => e.Id)
            .ToListAsync(cancellationToken);

        if (events.Count == 0 && existing is null)
        {
            return null;
        }

        var output = RiskScoringEngine.Evaluate(events, nowUtc, existing?.RiskResetAt, settings, healthy);
        var evidenceJson = JsonSerializer.Serialize(output.Evidence, LoginGuardJsonContext.Relaxed.RiskEvidenceDocument);

        if (existing is null)
        {
            var created = new RiskProfileRow
            {
                UserId = userId,
                Version = 1,
                RiskScore = output.Score,
                RiskLevel = output.Level,
                SummaryReason = output.SummaryReason,
                EvidenceJson = evidenceJson,
                HomeRegion = output.HomeRegion,
                RecentRegions = output.RecentRegions,
                RecentProvinces = output.RecentProvinces,
                RecentDevices = output.RecentDevices,
                RecentConcurrentHits = output.RecentConcurrentHits,
                LastIp = output.LastIp,
                LastRegion = output.LastRegion,
                LastActiveAt = output.LastActiveAt,
                IsWhitelisted = false,
                ReviewNote = "",
                UpdatedAt = nowUtc,
            };

            db.Profiles.Add(created);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return created;
            }
            catch (DbUpdateException)
            {
                db.ChangeTracker.Clear();
                var concurrent = await db.Profiles.AsNoTracking().SingleOrDefaultAsync(p => p.UserId == userId, cancellationToken);
                if (concurrent is not null)
                {
                    return concurrent;
                }

                throw;
            }
        }

        // 条件更新仅写评分与活跃统计列，不触碰人工核查水位线、白名单与备注；版本不匹配说明期间发生人工操作，直接放弃本次旧计算。
        var expectedVersion = existing.Version;
        var nextVersion = expectedVersion + 1;
        var affected = await db.Profiles
            .Where(p => p.UserId == userId && p.Version == expectedVersion)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(static p => p.Version, nextVersion)
                    .SetProperty(static p => p.RiskScore, output.Score)
                    .SetProperty(static p => p.RiskLevel, output.Level)
                    .SetProperty(static p => p.SummaryReason, output.SummaryReason)
                    .SetProperty(static p => p.EvidenceJson, evidenceJson)
                    .SetProperty(static p => p.HomeRegion, output.HomeRegion)
                    .SetProperty(static p => p.RecentRegions, output.RecentRegions)
                    .SetProperty(static p => p.RecentProvinces, output.RecentProvinces)
                    .SetProperty(static p => p.RecentDevices, output.RecentDevices)
                    .SetProperty(static p => p.RecentConcurrentHits, output.RecentConcurrentHits)
                    .SetProperty(static p => p.LastIp, output.LastIp)
                    .SetProperty(static p => p.LastRegion, output.LastRegion)
                    .SetProperty(static p => p.LastActiveAt, output.LastActiveAt)
                    .SetProperty(static p => p.UpdatedAt, nowUtc),
                cancellationToken);

        if (affected == 0)
        {
            return await db.Profiles.AsNoTracking().SingleOrDefaultAsync(p => p.UserId == userId, cancellationToken);
        }

        return await db.Profiles.AsNoTracking().SingleOrDefaultAsync(p => p.UserId == userId, cancellationToken);
    }

    /// <summary>从 events 实时聚合单用户设备矩阵（无需独立 devices 表）。</summary>
    public static List<DeviceMatrixItem> BuildDeviceMatrix(IReadOnlyList<LoginEventRow> events)
    {
        return
        [
            .. events
                .GroupBy(static e => string.IsNullOrEmpty(e.DeviceId) ? "(unknown)" : e.DeviceId, StringComparer.Ordinal)
                .Select(g =>
                {
                    var ordered = g.OrderBy(static e => e.OccurredAt).ToList();
                    var latest = ordered[^1];
                    return new DeviceMatrixItem
                    {
                        DeviceId = g.Key,
                        AuthMethod = latest.AuthMethod,
                        UaFamily = latest.UaFamily,
                        FirstSeenAt = ordered[0].OccurredAt,
                        LastSeenAt = latest.OccurredAt,
                        LastIp = latest.Ip,
                        LastRegion = RiskScoringEngine.FormatEventRegion(latest),
                        Regions = [.. ordered.Select(RiskScoringEngine.FormatEventRegion).Distinct(StringComparer.Ordinal).Take(10)],
                        DistinctIpCount = ordered.Select(static e => e.Ip).Distinct(StringComparer.Ordinal).Count(),
                        HasHostingIp = ordered.Any(static e => e.NetworkType == LoginGuardIds.NetworkTypes.Hosting),
                        EventCount = ordered.Count,
                    };
                })
                .OrderByDescending(static d => d.LastSeenAt),
        ];
    }

    /// <summary>从 events 实时聚合单用户地域与网络属性分布。</summary>
    public static List<RegionBreakdownItem> BuildRegionBreakdown(IReadOnlyList<LoginEventRow> events)
    {
        return
        [
            .. events
                .GroupBy(RiskScoringEngine.FormatEventRegion, StringComparer.Ordinal)
                .Select(g => new RegionBreakdownItem
                {
                    Region = g.Key,
                    ProvinceKey = g.Select(static e => e.ProvinceKey).FirstOrDefault(static k => !string.IsNullOrEmpty(k)) ?? "",
                    EventCount = g.Count(),
                    LoginCount = g.Count(static e => e.EventType == LoginGuardIds.EventTypes.Login),
                    DeviceCount = g.Select(static e => e.DeviceId).Where(static d => !string.IsNullOrEmpty(d)).Distinct(StringComparer.Ordinal).Count(),
                    HasHosting = g.Any(static e => e.NetworkType == LoginGuardIds.NetworkTypes.Hosting),
                    HasMobile = g.Any(static e => e.NetworkType == LoginGuardIds.NetworkTypes.Mobile),
                    LastSeenAt = g.Max(static e => e.OccurredAt),
                })
                .OrderByDescending(static r => r.EventCount)
                .ThenByDescending(static r => r.LastSeenAt),
        ];
    }
}
