using NetPress.Plugins.LoginGuard.Data;
using NetPress.Plugins.LoginGuard.Settings;

namespace NetPress.Plugins.LoginGuard.Risk;

/// <summary>
/// 五维封顶风险评分纯函数引擎：
/// - D1 并发多活（封顶 55，含跨设备并发与疑似复制 Cookie 复用双分支）
/// - D2 多设备膨胀（封顶 25，含同城同终端无痕半权修正）
/// - D3 跨区高速跳变（封顶 25，排除 D1 已计分并发对，支持机房/代理降权）
/// - D4 多地乒乓交替（封顶 20，近 7 天任意 24h 窗口最大跨省切换数）
/// - D5 非常驻地高频登录（封顶 15，基线严格排除近 24h 观察段）
/// </summary>
internal static class RiskScoringEngine
{
    private const int MaxEvidencePairsPerDimension = 5;
    private static readonly HashSet<string> CommonProxyRegions = new(StringComparer.OrdinalIgnoreCase)
    {
        "HK", "JP", "SG", "US", "TW",
    };

    public static RiskEvaluationOutput Evaluate(
        IReadOnlyList<LoginEventRow> historyEvents,
        DateTime evaluationTimeUtc,
        DateTime? riskResetAtUtc,
        LoginGuardSettings settings,
        bool proxyHealthy)
    {
        var ordered = historyEvents
            .Where(e => e.OccurredAt <= evaluationTimeUtc)
            .OrderBy(static e => e.OccurredAt)
            .ThenBy(static e => e.Id)
            .ToList();

        var latest = ordered.Count > 0 ? ordered[^1] : null;
        var window7Start = evaluationTimeUtc.AddDays(-7);
        var effectiveWindowStart = riskResetAtUtc is { } reset && reset > window7Start ? reset : window7Start;

        // 30 天历史常驻地基线严格排除最近 24 小时观察段，按独立活跃日统计。
        var baselineStart = evaluationTimeUtc.AddDays(-31);
        var baselineEnd = evaluationTimeUtc.AddHours(-24);
        var baselineEvents = ordered
            .Where(e => e.OccurredAt >= baselineStart && e.OccurredAt < baselineEnd && IsHumanEvent(e, settings))
            .ToList();
        var (homeProvinces, homeRegionDisplay, baselineActiveDays) = ComputeHomeBaseline(baselineEvents);

        var recentAll = ordered
            .Where(e => e.OccurredAt > effectiveWindowStart)
            .ToList();

        var recentHuman = recentAll
            .Where(e => IsHumanEvent(e, settings))
            .ToList();

        var recentRegions = recentHuman
            .Where(static e => !IsHosting(e) && !string.IsNullOrEmpty(e.RegionKey))
            .Select(static e => e.RegionKey)
            .Distinct(StringComparer.Ordinal)
            .Count();

        var recentProvinces = recentHuman
            .Where(static e => !IsHosting(e) && !string.IsNullOrEmpty(e.ProvinceKey))
            .Select(static e => e.ProvinceKey)
            .Distinct(StringComparer.Ordinal)
            .Count();

        var recentDevices = recentHuman
            .Where(static e => !string.IsNullOrEmpty(e.DeviceId))
            .Select(static e => e.DeviceId)
            .Distinct(StringComparer.Ordinal)
            .Count();

        var dimensions = new List<RiskDimensionEvidence>(5);
        var consumedPairs = new HashSet<(long, long)>();
        var concurrentHits = 0;

        if (proxyHealthy)
        {
            var d1 = ScoreConcurrentActive(recentHuman, settings, consumedPairs, out concurrentHits);
            dimensions.Add(d1);
        }

        var d2 = ScoreDeviceSpread(recentHuman, settings);
        dimensions.Add(d2);

        if (proxyHealthy)
        {
            var d3 = ScoreImpossibleTravel(recentHuman, settings, consumedPairs);
            dimensions.Add(d3);

            var d4 = ScoreRegionPingPong(recentHuman);
            dimensions.Add(d4);

            var d5 = ScoreNovelLoginRegions(recentHuman, evaluationTimeUtc, effectiveWindowStart, homeProvinces, baselineActiveDays);
            dimensions.Add(d5);
        }

        var totalScore = Math.Min(100, dimensions.Sum(static d => d.Score));
        var level = ClassifyLevel(totalScore);
        var summary = BuildSummaryReason(dimensions, proxyHealthy);

        var evidence = new RiskEvidenceDocument
        {
            EvaluatedAt = evaluationTimeUtc,
            WindowStart = effectiveWindowStart,
            WindowEnd = evaluationTimeUtc,
            TotalScore = totalScore,
            GeoSuspendedByProxyWarning = !proxyHealthy,
            Dimensions = [.. dimensions.Where(static d => d.Score > 0 || d.EvidencePairs.Count > 0)],
        };

        return new RiskEvaluationOutput(
            Score: totalScore,
            Level: level,
            SummaryReason: summary,
            Evidence: evidence,
            HomeRegion: Truncate(homeRegionDisplay, 128),
            RecentRegions: recentRegions,
            RecentProvinces: recentProvinces,
            RecentDevices: recentDevices,
            RecentConcurrentHits: concurrentHits,
            LastIp: Truncate(latest?.Ip ?? "", 45),
            LastRegion: Truncate(latest is null ? "" : FormatEventRegion(latest), 128),
            LastActiveAt: latest?.OccurredAt);
    }

    public static string ClassifyLevel(int score) => score switch
    {
        >= 85 => LoginGuardIds.RiskLevels.High,
        >= 65 => LoginGuardIds.RiskLevels.Medium,
        >= 40 => LoginGuardIds.RiskLevels.Watch,
        _ => LoginGuardIds.RiskLevels.Normal,
    };

    private static RiskDimensionEvidence ScoreConcurrentActive(
        List<LoginEventRow> events,
        LoginGuardSettings settings,
        HashSet<(long, long)> consumedPairs,
        out int independentWindows)
    {
        var window = TimeSpan.FromMinutes(Math.Clamp(settings.ConcurrentWindowMinutes, 5, 120));
        var geoEvents = events
            .Where(static e => !IsHosting(e) && !string.IsNullOrEmpty(e.ProvinceKey))
            .ToList();

        // 分支 A：跨设备 + 跨省非机房并发，相互重叠的时间窗合并为一个独立并发窗口。
        var crossDeviceWindows = 0;
        var maxProvincesInWindow = 0;
        var crossDeviceDays = new HashSet<DateOnly>();
        var crossDevicePairs = new List<RiskEvidencePair>();
        var crossDeviceRawPairs = new List<(long, long)>();
        var provincesInvolved = new HashSet<string>(StringComparer.Ordinal);
        DateTime? lastWindowEnd = null;

        for (var i = 0; i < geoEvents.Count; i++)
        {
            var left = geoEvents[i];
            if (lastWindowEnd is { } end && left.OccurredAt <= end)
            {
                continue;
            }

            LoginEventRow? bestRight = null;
            var windowProvs = new HashSet<string>(StringComparer.Ordinal) { left.ProvinceKey };
            var windowDevs = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(left.DeviceId)) windowDevs.Add(left.DeviceId);

            for (var j = i + 1; j < geoEvents.Count; j++)
            {
                var right = geoEvents[j];
                if (right.OccurredAt - left.OccurredAt > window)
                {
                    break;
                }

                if (!string.Equals(left.ProvinceKey, right.ProvinceKey, StringComparison.Ordinal)
                    && !string.IsNullOrEmpty(left.DeviceId)
                    && !string.IsNullOrEmpty(right.DeviceId)
                    && !string.Equals(left.DeviceId, right.DeviceId, StringComparison.Ordinal))
                {
                    bestRight ??= right;
                    windowProvs.Add(right.ProvinceKey);
                    windowDevs.Add(right.DeviceId);
                }
            }

            if (bestRight is not null)
            {
                crossDeviceWindows++;
                lastWindowEnd = bestRight.OccurredAt + window;
                maxProvincesInWindow = Math.Max(maxProvincesInWindow, Math.Min(windowProvs.Count, windowDevs.Count));
                crossDeviceDays.Add(DateOnly.FromDateTime(left.OccurredAt));
                provincesInvolved.Add(FormatShortProvince(left));
                provincesInvolved.Add(FormatShortProvince(bestRight));

                crossDeviceRawPairs.Add((left.Id, bestRight.Id));
                if (crossDevicePairs.Count < MaxEvidencePairsPerDimension)
                {
                    crossDevicePairs.Add(BuildEvidencePair(left, bestRight));
                }
            }
        }

        var hasConsecutiveCrossDays = HasAdjacentDay(crossDeviceDays);
        var scoreA = 0;
        if (crossDeviceWindows >= 3 || hasConsecutiveCrossDays)
        {
            scoreA = 55;
        }
        else if (crossDeviceWindows == 2 || maxProvincesInWindow >= 3)
        {
            scoreA = 42;
        }
        else if (crossDeviceWindows == 1)
        {
            scoreA = 28;
        }

        // 分支 B：按单个 DeviceId 独立统计疑似完整复制 Cookie 共享（避免不同设备混合计数）。
        var scoreB = 0;
        var bestCookieHits = 0;
        var bestCookieDays = 0;
        var bestCookieHasDiffUa = false;
        var bestCookiePairs = new List<RiskEvidencePair>();
        var bestCookieRawPairs = new List<(long, long)>();

        foreach (var devGroup in geoEvents.Where(static e => !string.IsNullOrEmpty(e.DeviceId)).GroupBy(static e => e.DeviceId, StringComparer.Ordinal))
        {
            var devEvents = devGroup.ToList();
            var devDays = new HashSet<DateOnly>();
            var devHits = 0;
            var devHasDiffUa = false;
            var devPairs = new List<RiskEvidencePair>();
            var devRawPairs = new List<(long, long)>();
            DateTime? devWindowEnd = null;

            for (var i = 0; i < devEvents.Count; i++)
            {
                var left = devEvents[i];
                if (devWindowEnd is { } end && left.OccurredAt <= end) continue;

                for (var j = i + 1; j < devEvents.Count; j++)
                {
                    var right = devEvents[j];
                    if (right.OccurredAt - left.OccurredAt > window) break;
                    if (string.Equals(left.ProvinceKey, right.ProvinceKey, StringComparison.Ordinal)) continue;

                    var diffUa = !string.IsNullOrEmpty(left.UaFamily)
                        && !string.IsNullOrEmpty(right.UaFamily)
                        && !string.Equals(left.UaFamily, right.UaFamily, StringComparison.OrdinalIgnoreCase);

                    if (diffUa || !IsProxyCountryJump(left, right))
                    {
                        devHits++;
                        if (diffUa) devHasDiffUa = true;
                        devDays.Add(DateOnly.FromDateTime(left.OccurredAt));
                        devWindowEnd = right.OccurredAt + window;
                        devRawPairs.Add((left.Id, right.Id));
                        if (devPairs.Count < MaxEvidencePairsPerDimension)
                        {
                            devPairs.Add(BuildEvidencePair(left, right));
                        }

                        break;
                    }
                }
            }

            var devScore = 0;
            if ((devHasDiffUa && (devDays.Count >= 2 || devHits >= 3))
                || (devDays.Count >= 3 && devHits >= 4))
            {
                devScore = 50;
            }
            else if (devHasDiffUa || (devDays.Count >= 2 && devHits >= 3))
            {
                devScore = 35;
            }

            if (devScore > scoreB)
            {
                scoreB = devScore;
                bestCookieHits = devHits;
                bestCookieDays = devDays.Count;
                bestCookieHasDiffUa = devHasDiffUa;
                bestCookiePairs = devPairs;
                bestCookieRawPairs = devRawPairs;
            }
        }

        var finalScore = Math.Min(55, Math.Max(scoreA, scoreB));
        independentWindows = Math.Max(crossDeviceWindows, scoreB > 0 ? bestCookieHits : 0);

        string summary;
        List<RiskEvidencePair> pairs;
        if (scoreA >= scoreB && scoreA > 0)
        {
            foreach (var p in crossDeviceRawPairs) consumedPairs.Add(p);
            var places = string.Join(" / ", provincesInvolved.Take(4));
            summary = hasConsecutiveCrossDays
                ? $"近 7 天连续多日检测到 {crossDeviceWindows} 次跨省多设备并发活跃（{places}）"
                : $"{settings.ConcurrentWindowMinutes} 分钟内检测到 {crossDeviceWindows} 次跨省多设备并发活跃（{places}）";
            pairs = crossDevicePairs;
        }
        else if (scoreB > 0)
        {
            foreach (var p in bestCookieRawPairs) consumedPairs.Add(p);
            summary = bestCookieHasDiffUa
                ? $"同一浏览器标识在短时间内跨省出现不同终端并发活跃（疑似复制 Cookie 共享，命中 {bestCookieHits} 次）"
                : $"同一浏览器标识在 {bestCookieDays} 个自然日内持续跨省非机房交错活跃 {bestCookieHits} 次（疑似复制 Cookie 共享）";
            pairs = bestCookiePairs;
        }
        else
        {
            summary = "";
            pairs = [];
        }

        return new RiskDimensionEvidence
        {
            Key = LoginGuardIds.Dimensions.ConcurrentActive,
            Title = "并发多活",
            Score = finalScore,
            MaxScore = 55,
            Summary = summary,
            EvidencePairs = pairs,
        };
    }

    private static RiskDimensionEvidence ScoreDeviceSpread(List<LoginEventRow> events, LoginGuardSettings settings)
    {
        var cookieEvents = events
            .Where(static e => e.AuthMethod == LoginGuardIds.AuthMethods.Cookie && !string.IsNullOrEmpty(e.DeviceId))
            .ToList();

        var distinctDevices = cookieEvents.Select(static e => e.DeviceId).Distinct(StringComparer.Ordinal).Count();
        var baseScore = 0;
        if (distinctDevices >= settings.DeviceThresholdHigh) baseScore = 25;
        else if (distinctDevices >= settings.DeviceThresholdMedium) baseScore = 16;
        else if (distinctDevices >= settings.DeviceThresholdWatch) baseScore = 8;

        if (baseScore == 0)
        {
            return new RiskDimensionEvidence
            {
                Key = LoginGuardIds.Dimensions.DeviceSpread,
                Title = "多设备膨胀",
                Score = 0,
                MaxScore = 25,
            };
        }

        var allHaveProvince = cookieEvents.All(static e => !string.IsNullOrEmpty(e.ProvinceKey));
        var allHaveUa = cookieEvents.All(static e => !string.IsNullOrEmpty(e.UaFamily));
        var distinctProvinces = cookieEvents
            .Where(static e => !string.IsNullOrEmpty(e.ProvinceKey))
            .Select(static e => e.ProvinceKey)
            .Distinct(StringComparer.Ordinal)
            .Count();
        var distinctUas = cookieEvents
            .Where(static e => !string.IsNullOrEmpty(e.UaFamily))
            .Select(static e => e.UaFamily)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        var samePlaceSameUa = allHaveProvince && allHaveUa && distinctProvinces == 1 && distinctUas == 1;
        var finalScore = samePlaceSameUa ? (int)Math.Ceiling(baseScore * 0.5) : baseScore;
        var summary = samePlaceSameUa
            ? $"近 7 天出现 {distinctDevices} 个浏览器标识（集中在单一地域且终端一致，已按半权折算）"
            : distinctProvinces > 0
                ? $"近 7 天共出现 {distinctDevices} 台不同设备活跃（横跨 {distinctProvinces} 个省/地区）"
                : $"近 7 天共出现 {distinctDevices} 台不同设备活跃";

        return new RiskDimensionEvidence
        {
            Key = LoginGuardIds.Dimensions.DeviceSpread,
            Title = "多设备膨胀",
            Score = finalScore,
            MaxScore = 25,
            Summary = summary,
        };
    }

    private static RiskDimensionEvidence ScoreImpossibleTravel(
        List<LoginEventRow> events,
        LoginGuardSettings settings,
        HashSet<(long, long)> consumedPairs)
    {
        var geoEvents = events
            .Where(static e => !string.IsNullOrEmpty(e.ProvinceKey) && e.Latitude is not null && e.Longitude is not null)
            .ToList();

        double rawScore = 0;
        var pairs = new List<RiskEvidencePair>();
        var jumpCount = 0;

        for (var i = 1; i < geoEvents.Count; i++)
        {
            var prev = geoEvents[i - 1];
            var curr = geoEvents[i];

            if (string.Equals(prev.ProvinceKey, curr.ProvinceKey, StringComparison.Ordinal))
            {
                continue;
            }

            if (consumedPairs.Contains((prev.Id, curr.Id)))
            {
                continue;
            }

            var gap = curr.OccurredAt - prev.OccurredAt;
            if (gap.TotalHours >= 12.0)
            {
                continue;
            }

            var distanceKm = GeoDistance.Kilometers(prev.Latitude, prev.Longitude, curr.Latitude, curr.Longitude);
            if (distanceKm is null || distanceKm.Value < 500.0)
            {
                continue;
            }

            // 防止同秒或零时间差除零。
            var effectiveHours = Math.Max(1.0 / 60.0, gap.TotalHours);
            var speedKmh = distanceKm.Value / effectiveHours;
            if (speedKmh <= 800.0)
            {
                continue;
            }

            var isHostingOrProxy = IsHosting(prev) || IsHosting(curr) || IsProxyCountryJump(prev, curr);
            var sameDevice = !string.IsNullOrEmpty(prev.DeviceId)
                && string.Equals(prev.DeviceId, curr.DeviceId, StringComparison.Ordinal)
                && string.Equals(prev.UaFamily, curr.UaFamily, StringComparison.OrdinalIgnoreCase);

            double delta;
            if (isHostingOrProxy)
            {
                delta = 15.0 * settings.ProxyJumpWeight;
            }
            else if (sameDevice)
            {
                delta = 6.0;
            }
            else
            {
                delta = 15.0;
            }

            if (delta <= 0)
            {
                continue;
            }

            rawScore += delta;
            jumpCount++;
            if (pairs.Count < MaxEvidencePairsPerDimension)
            {
                pairs.Add(BuildEvidencePair(prev, curr, (int)Math.Round(distanceKm.Value)));
            }
        }

        var finalScore = Math.Min(25, (int)Math.Round(rawScore));
        return new RiskDimensionEvidence
        {
            Key = LoginGuardIds.Dimensions.ImpossibleTravel,
            Title = "跨区高速跳变",
            Score = finalScore,
            MaxScore = 25,
            Summary = finalScore > 0 ? $"检测到 {jumpCount} 次跨区超常规移动（均大于 500 km 且推算时速超过 800 km/h）" : "",
            EvidencePairs = pairs,
        };
    }

    private static RiskDimensionEvidence ScoreRegionPingPong(List<LoginEventRow> events)
    {
        var nonHosting = events
            .Where(static e => !IsHosting(e) && !string.IsNullOrEmpty(e.ProvinceKey))
            .ToList();

        if (nonHosting.Count < 4)
        {
            return new RiskDimensionEvidence
            {
                Key = LoginGuardIds.Dimensions.RegionPingPong,
                Title = "多地乒乓交替",
                Score = 0,
                MaxScore = 20,
            };
        }

        var maxSwitches = 0;
        var bestProvinces = new List<string>();
        var window = TimeSpan.FromHours(24);

        for (var start = 0; start < nonHosting.Count; start++)
        {
            var endLimit = nonHosting[start].OccurredAt + window;
            var collapsed = new List<LoginEventRow>();
            var devs = new HashSet<string>(StringComparer.Ordinal);
            var uas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var j = start; j < nonHosting.Count && nonHosting[j].OccurredAt <= endLimit; j++)
            {
                var ev = nonHosting[j];
                if (!string.IsNullOrEmpty(ev.DeviceId)) devs.Add(ev.DeviceId);
                if (!string.IsNullOrEmpty(ev.UaFamily)) uas.Add(ev.UaFamily);

                if (collapsed.Count == 0 || !string.Equals(collapsed[^1].ProvinceKey, ev.ProvinceKey, StringComparison.Ordinal))
                {
                    collapsed.Add(ev);
                }
            }

            var switches = collapsed.Count - 1;
            if (switches > maxSwitches && (devs.Count >= 2 || uas.Count >= 2))
            {
                // 确认至少存在往返（同一省在序列中重复出现）而非单程途经多省。
                var distinctProvs = collapsed.Select(static e => e.ProvinceKey).Distinct(StringComparer.Ordinal).Count();
                if (distinctProvs < collapsed.Count)
                {
                    maxSwitches = switches;
                    bestProvinces = [.. collapsed.Select(FormatShortProvince).Distinct(StringComparer.Ordinal).Take(4)];
                }
            }
        }

        var score = maxSwitches switch
        {
            >= 6 => 20,
            >= 4 => 12,
            _ => 0,
        };

        return new RiskDimensionEvidence
        {
            Key = LoginGuardIds.Dimensions.RegionPingPong,
            Title = "多地乒乓交替",
            Score = score,
            MaxScore = 20,
            Summary = score > 0
                ? $"24 小时内在多地（{string.Join(" ↔ ", bestProvinces)}）之间交替切换 {maxSwitches} 次"
                : "",
        };
    }

    private static RiskDimensionEvidence ScoreNovelLoginRegions(
        List<LoginEventRow> recentHuman,
        DateTime evaluationTimeUtc,
        DateTime effectiveWindowStart,
        HashSet<string> homeProvinces,
        int baselineActiveDays)
    {
        if (baselineActiveDays < 3 || homeProvinces.Count == 0)
        {
            return new RiskDimensionEvidence
            {
                Key = LoginGuardIds.Dimensions.NovelLoginRegions,
                Title = "非常驻地高频登录",
                Score = 0,
                MaxScore = 15,
            };
        }

        var cutoff24h = evaluationTimeUtc.AddHours(-24);
        var since = effectiveWindowStart > cutoff24h ? effectiveWindowStart : cutoff24h;

        var novelRegions = recentHuman
            .Where(e => e.OccurredAt > since
                && e.EventType == LoginGuardIds.EventTypes.Login
                && !IsHosting(e)
                && !string.IsNullOrEmpty(e.ProvinceKey)
                && !homeProvinces.Contains(e.ProvinceKey))
            .Select(static e => (e.ProvinceKey, Label: FormatShortProvince(e)))
            .DistinctBy(static x => x.ProvinceKey, StringComparer.Ordinal)
            .ToList();

        var score = novelRegions.Count switch
        {
            >= 3 => 15,
            2 => 8,
            _ => 0,
        };

        return new RiskDimensionEvidence
        {
            Key = LoginGuardIds.Dimensions.NovelLoginRegions,
            Title = "非常驻地高频登录",
            Score = score,
            MaxScore = 15,
            Summary = score > 0
                ? $"近 24 小时在常驻地之外的 {novelRegions.Count} 个省/地区登录（{string.Join("、", novelRegions.Select(static x => x.Label).Take(4))}）"
                : "",
        };
    }

    private static (HashSet<string> HomeProvinces, string HomeRegionDisplay, int ActiveDays) ComputeHomeBaseline(List<LoginEventRow> baselineEvents)
    {
        var valid = baselineEvents
            .Where(static e => !IsHosting(e) && !string.IsNullOrEmpty(e.ProvinceKey))
            .ToList();

        if (valid.Count == 0)
        {
            return ([], "", 0);
        }

        var activeDays = valid.Select(static e => DateOnly.FromDateTime(e.OccurredAt)).Distinct().Count();
        var byProvinceDays = valid
            .GroupBy(static e => e.ProvinceKey, StringComparer.Ordinal)
            .Select(g => new
            {
                ProvinceKey = g.Key,
                Days = g.Select(static e => DateOnly.FromDateTime(e.OccurredAt)).Distinct().Count(),
                Count = g.Count(),
                TopDisplay = g.GroupBy(FormatEventRegion, StringComparer.Ordinal)
                    .OrderByDescending(static x => x.Count())
                    .First().Key,
            })
            .OrderByDescending(static x => x.Days)
            .ThenByDescending(static x => x.Count)
            .ToList();

        var top2 = byProvinceDays.Take(2).Select(static x => x.ProvinceKey).ToHashSet(StringComparer.Ordinal);
        var display = byProvinceDays.Count > 0 ? byProvinceDays[0].TopDisplay : "";
        return (top2, display, activeDays);
    }

    private static bool HasAdjacentDay(HashSet<DateOnly> days)
    {
        if (days.Count < 2) return false;
        foreach (var day in days)
        {
            if (days.Contains(day.AddDays(1)))
            {
                return true;
            }
        }

        return false;
    }

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen];

    private static bool IsHumanEvent(LoginEventRow e, LoginGuardSettings settings) =>
        !settings.ExcludeTokenTraffic || e.AuthMethod != LoginGuardIds.AuthMethods.Token;

    private static bool IsHosting(LoginEventRow e) =>
        string.Equals(e.NetworkType, LoginGuardIds.NetworkTypes.Hosting, StringComparison.Ordinal);

    private static bool IsProxyCountryJump(LoginEventRow a, LoginEventRow b)
    {
        var aCn = string.Equals(a.CountryCode, "CN", StringComparison.OrdinalIgnoreCase);
        var bCn = string.Equals(b.CountryCode, "CN", StringComparison.OrdinalIgnoreCase);
        if (aCn == bCn) return false;

        var otherCc = aCn ? b.CountryCode : a.CountryCode;
        return CommonProxyRegions.Contains(otherCc);
    }

    private static string BuildSummaryReason(List<RiskDimensionEvidence> dimensions, bool proxyHealthy)
    {
        if (!proxyHealthy)
        {
            var deviceDim = dimensions.FirstOrDefault(static d => d.Key == LoginGuardIds.Dimensions.DeviceSpread && d.Score > 0);
            return deviceDim is not null
                ? $"反代异常已暂停地域评分 · {deviceDim.Summary}"
                : "反代异常已暂停地域类评分";
        }

        var active = dimensions
            .Where(static d => d.Score > 0 && !string.IsNullOrEmpty(d.Summary))
            .OrderByDescending(static d => d.Score)
            .Take(2)
            .Select(static d => d.Summary)
            .ToList();

        var joined = active.Count == 0 ? "" : string.Join("；", active);
        return joined.Length <= 260 ? joined : joined[..260];
    }

    private static RiskEvidencePair BuildEvidencePair(LoginEventRow left, LoginEventRow right, int? distanceKm = null)
    {
        var gapMinutes = Math.Max(0, (int)Math.Round((right.OccurredAt - left.OccurredAt).TotalMinutes));
        var dist = distanceKm ?? (GeoDistance.Kilometers(left.Latitude, left.Longitude, right.Latitude, right.Longitude) is { } d
            ? (int)Math.Round(d)
            : (int?)null);

        return new RiskEvidencePair
        {
            LeftEventId = left.Id,
            RightEventId = right.Id,
            GapMinutes = gapMinutes,
            DistanceKm = dist,
            LeftLabel = FormatEvidenceLabel(left),
            RightLabel = FormatEvidenceLabel(right),
        };
    }

    private static string FormatEvidenceLabel(LoginEventRow e)
    {
        var region = FormatEventRegion(e);
        var shortDev = string.IsNullOrEmpty(e.DeviceId)
            ? "无设备标"
            : (e.DeviceId.Length > 8 ? e.DeviceId[..8] : e.DeviceId);
        var ispPart = string.IsNullOrEmpty(e.Isp) ? "" : $"/{e.Isp}";
        return $"{region}{ispPart} · {e.UaFamily} · {shortDev} ({e.OccurredAt:MM-dd HH:mm} UTC)";
    }

    internal static string FormatEventRegion(LoginEventRow e)
    {
        if (string.Equals(e.CountryCode, "CN", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(e.Province) && !string.IsNullOrEmpty(e.City) && !string.Equals(e.Province, e.City, StringComparison.Ordinal))
            {
                return $"{e.Province}·{e.City}";
            }

            return !string.IsNullOrEmpty(e.Province) ? e.Province : "中国";
        }

        if (!string.IsNullOrEmpty(e.CountryName) && !string.IsNullOrEmpty(e.City))
        {
            return $"{e.CountryName}·{e.City}";
        }

        if (!string.IsNullOrEmpty(e.CountryName)) return e.CountryName;
        if (!string.IsNullOrEmpty(e.CountryCode)) return e.CountryCode;
        return "未知";
    }

    private static string FormatShortProvince(LoginEventRow e)
    {
        if (string.Equals(e.CountryCode, "CN", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(e.Province))
        {
            return e.Province;
        }

        return !string.IsNullOrEmpty(e.CountryName) ? e.CountryName : e.CountryCode;
    }
}
