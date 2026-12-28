using NetPress.Plugins.LoginGuard.Data;
using NetPress.Plugins.LoginGuard.Risk;
using NetPress.Plugins.LoginGuard.Settings;
using Xunit;

namespace NetPress.Plugins.LoginGuard.Tests;

public sealed class RiskScoringTests
{
    private static readonly DateTime Now = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);
    private static readonly LoginGuardSettings Balanced = LoginGuardSettings.CreateDefault("/tmp/lg");

    [Fact]
    public void SingleUser_SwitchingVpnNodes_RemainsNormal()
    {
        // 单人一台设备：深圳家宽 → 香港机房 → 日本机房 → 新加坡机房 → 深圳家宽
        var events = new List<LoginEventRow>
        {
            Ev(1, Now.AddHours(-5), "dev_same", "Windows / Chrome", "CN", "广东", "深圳", 22.54, 114.06, LoginGuardIds.NetworkTypes.Residential),
            Ev(2, Now.AddHours(-4.8), "dev_same", "Windows / Chrome", "HK", "Hong Kong", "Hong Kong", 22.31, 114.17, LoginGuardIds.NetworkTypes.Hosting),
            Ev(3, Now.AddHours(-4.5), "dev_same", "Windows / Chrome", "JP", "Tokyo", "Tokyo", 35.68, 139.69, LoginGuardIds.NetworkTypes.Hosting),
            Ev(4, Now.AddHours(-4.2), "dev_same", "Windows / Chrome", "SG", "Singapore", "Singapore", 1.35, 103.82, LoginGuardIds.NetworkTypes.Hosting),
            Ev(5, Now.AddHours(-3.9), "dev_same", "Windows / Chrome", "CN", "广东", "深圳", 22.54, 114.06, LoginGuardIds.NetworkTypes.Residential),
        };

        var result = RiskScoringEngine.Evaluate(events, Now, null, Balanced, proxyHealthy: true);

        Assert.True(result.Score < 40, $"单人切梯子应保持正常，实际得分 {result.Score}（{result.SummaryReason}）");
        Assert.Equal(LoginGuardIds.RiskLevels.Normal, result.Level);
    }

    [Fact]
    public void TwoPersonLongTermSharing_ReachesHighRisk()
    {
        // 经典两人长期共享：A 在深圳(Win/Chrome)，B 在成都(iOS/Safari)，连续 3 天同时在线并发 + 交错活跃
        var events = new List<LoginEventRow>
        {
            // Day 1
            Ev(1, Now.AddDays(-2).AddHours(-3), "dev_a", "Windows / Chrome", "CN", "广东", "深圳", 22.54, 114.06),
            Ev(2, Now.AddDays(-2).AddHours(-2.8), "dev_b", "iOS / Safari", "CN", "四川", "成都", 30.57, 104.07),
            // Day 2
            Ev(3, Now.AddDays(-1).AddHours(-5), "dev_a", "Windows / Chrome", "CN", "广东", "深圳", 22.54, 114.06),
            Ev(4, Now.AddDays(-1).AddHours(-4.9), "dev_b", "iOS / Safari", "CN", "四川", "成都", 30.57, 104.07),
            // Day 3 (24h 内多次往返切换)
            Ev(5, Now.AddHours(-8), "dev_a", "Windows / Chrome", "CN", "广东", "深圳", 22.54, 114.06),
            Ev(6, Now.AddHours(-7.9), "dev_b", "iOS / Safari", "CN", "四川", "成都", 30.57, 104.07),
            Ev(7, Now.AddHours(-6), "dev_a", "Windows / Chrome", "CN", "广东", "深圳", 22.54, 114.06),
            Ev(8, Now.AddHours(-5.2), "dev_b", "iOS / Safari", "CN", "四川", "成都", 30.57, 104.07),
            Ev(9, Now.AddHours(-4), "dev_a", "Windows / Chrome", "CN", "广东", "深圳", 22.54, 114.06),
            Ev(10, Now.AddHours(-3.1), "dev_b", "iOS / Safari", "CN", "四川", "成都", 30.57, 104.07),
            Ev(11, Now.AddHours(-2), "dev_a", "Windows / Chrome", "CN", "广东", "深圳", 22.54, 114.06),
        };

        var result = RiskScoringEngine.Evaluate(events, Now, null, Balanced, proxyHealthy: true);

        Assert.True(result.Score >= 85, $"两人跨省长期共享应触发高风险，实际得分 {result.Score}（{result.SummaryReason}）");
        Assert.Equal(LoginGuardIds.RiskLevels.High, result.Level);
    }

    [Fact]
    public void FullCookieCopySharing_DifferentUaAcrossProvinces_IsDetected()
    {
        // 完整复制含 np_lg_did 的 Cookie：DeviceId 相同，但终端不同且跨省持续并发交替
        var events = new List<LoginEventRow>
        {
            Ev(1, Now.AddDays(-2).AddHours(-2), "copied_did", "Windows / Chrome", "CN", "广东", "广州", 23.13, 113.26),
            Ev(2, Now.AddDays(-2).AddHours(-1.9), "copied_did", "macOS / Safari", "CN", "四川", "成都", 30.57, 104.07),
            Ev(3, Now.AddDays(-1).AddHours(-2), "copied_did", "Windows / Chrome", "CN", "广东", "广州", 23.13, 113.26),
            Ev(4, Now.AddDays(-1).AddHours(-1.9), "copied_did", "macOS / Safari", "CN", "四川", "成都", 30.57, 104.07),
            Ev(5, Now.AddHours(-5), "copied_did", "Windows / Chrome", "CN", "广东", "广州", 23.13, 113.26),
            Ev(6, Now.AddHours(-4.9), "copied_did", "macOS / Safari", "CN", "四川", "成都", 30.57, 104.07),
            Ev(7, Now.AddHours(-3), "copied_did", "Windows / Chrome", "CN", "广东", "广州", 23.13, 113.26),
            Ev(8, Now.AddHours(-2.1), "copied_did", "macOS / Safari", "CN", "四川", "成都", 30.57, 104.07),
            Ev(9, Now.AddHours(-1), "copied_did", "Windows / Chrome", "CN", "广东", "广州", 23.13, 113.26),
        };

        var result = RiskScoringEngine.Evaluate(events, Now, null, Balanced, proxyHealthy: true);

        Assert.True(result.Score >= 65, $"复制全套 Cookie 跨省不同终端共享应至少达到中风险，实际得分 {result.Score}");
        Assert.Contains(result.Evidence.Dimensions, static d => d.Key == LoginGuardIds.Dimensions.ConcurrentActive && d.Score >= 35);
    }

    [Fact]
    public void RiskResetWatermark_ExcludesPriorEvents()
    {
        var events = new List<LoginEventRow>
        {
            Ev(1, Now.AddHours(-10), "dev_a", "Windows / Chrome", "CN", "广东", "深圳", 22.54, 114.06),
            Ev(2, Now.AddHours(-9.9), "dev_b", "iOS / Safari", "CN", "黑龙江", "哈尔滨", 45.80, 126.53),
            Ev(3, Now.AddHours(-1), "dev_a", "Windows / Chrome", "CN", "广东", "深圳", 22.54, 114.06),
        };

        var resetAt = Now.AddHours(-5);
        var result = RiskScoringEngine.Evaluate(events, Now, resetAt, Balanced, proxyHealthy: true);

        Assert.Equal(0, result.Score);
        Assert.Equal(LoginGuardIds.RiskLevels.Normal, result.Level);
    }

    [Fact]
    public void ZeroTimeGap_DoesNotDivideByZero_AndTokenTrafficIsExcluded()
    {
        var sameInstant = Now.AddMinutes(-15);
        var events = new List<LoginEventRow>
        {
            Ev(1, sameInstant, "dev_a", "Windows / Chrome", "CN", "广东", "深圳", 22.54, 114.06),
            Ev(2, sameInstant, "dev_a", "Windows / Chrome", "CN", "北京", "北京", 39.90, 116.41),
            Ev(3, sameInstant, "api:1", "HTTP Client", "CN", "上海", "上海", 31.23, 121.47, authMethod: LoginGuardIds.AuthMethods.Token),
            Ev(4, sameInstant, "api:2", "HTTP Client", "CN", "四川", "成都", 30.57, 104.07, authMethod: LoginGuardIds.AuthMethods.Token),
            Ev(5, sameInstant, "api:3", "HTTP Client", "CN", "湖北", "武汉", 30.59, 114.31, authMethod: LoginGuardIds.AuthMethods.Token),
            Ev(6, sameInstant, "api:4", "HTTP Client", "CN", "陕西", "西安", 34.34, 108.94, authMethod: LoginGuardIds.AuthMethods.Token),
        };

        var result = RiskScoringEngine.Evaluate(events, Now, null, Balanced, proxyHealthy: true);

        Assert.Equal(1, result.RecentDevices); // 仅统计人类 cookie 设备
        Assert.True(result.Score <= 10); // 不发生除零异常，且令牌请求未推高设备膨胀分
    }

    [Fact]
    public void NovelLoginRegions_ExcludesLast24hFrom30dBaseline()
    {
        var events = new List<LoginEventRow>
        {
            // 30 天基线：稳定在广东 4 个独立日
            Ev(1, Now.AddDays(-20), "dev_a", "Windows / Chrome", "CN", "广东", "广州", 23.13, 113.26, eventType: LoginGuardIds.EventTypes.Login),
            Ev(2, Now.AddDays(-15), "dev_a", "Windows / Chrome", "CN", "广东", "广州", 23.13, 113.26, eventType: LoginGuardIds.EventTypes.Login),
            Ev(3, Now.AddDays(-10), "dev_a", "Windows / Chrome", "CN", "广东", "广州", 23.13, 113.26, eventType: LoginGuardIds.EventTypes.Login),
            Ev(4, Now.AddDays(-5), "dev_a", "Windows / Chrome", "CN", "广东", "广州", 23.13, 113.26, eventType: LoginGuardIds.EventTypes.Login),
            // 最近 24 小时突然在 3 个非常驻省高频登录
            Ev(5, Now.AddHours(-18), "dev_x", "Windows / Chrome", "CN", "浙江", "杭州", 30.27, 120.16, eventType: LoginGuardIds.EventTypes.Login),
            Ev(6, Now.AddHours(-12), "dev_y", "Windows / Chrome", "CN", "四川", "成都", 30.57, 104.07, eventType: LoginGuardIds.EventTypes.Login),
            Ev(7, Now.AddHours(-6), "dev_z", "Windows / Chrome", "CN", "辽宁", "沈阳", 41.81, 123.43, eventType: LoginGuardIds.EventTypes.Login),
        };

        var result = RiskScoringEngine.Evaluate(events, Now, null, Balanced, proxyHealthy: true);
        var d5 = result.Evidence.Dimensions.SingleOrDefault(static d => d.Key == LoginGuardIds.Dimensions.NovelLoginRegions);

        Assert.NotNull(d5);
        Assert.Equal(15, d5!.Score);
    }

    [Fact]
    public void NonAdjacentDays_AndMissingMmdb_ScoreAccurately()
    {
        // 非连续两天（周一与周四各 1 次跨省并发）应得 42 分而非连续多日 55 分。
        var nonAdjacent = new List<LoginEventRow>
        {
            Ev(1, Now.AddDays(-5), "dev_a", "Windows / Chrome", "CN", "广东", "深圳", 22.54, 114.06),
            Ev(2, Now.AddDays(-5).AddMinutes(5), "dev_b", "iOS / Safari", "CN", "江苏", "南京", 32.06, 118.80),
            Ev(3, Now.AddDays(-1), "dev_a", "Windows / Chrome", "CN", "广东", "深圳", 22.54, 114.06),
            Ev(4, Now.AddDays(-1).AddMinutes(5), "dev_b", "iOS / Safari", "CN", "江苏", "南京", 32.06, 118.80),
        };
        var nonAdjRes = RiskScoringEngine.Evaluate(nonAdjacent, Now, null, Balanced, proxyHealthy: true);
        var d1 = nonAdjRes.Evidence.Dimensions.Single(static d => d.Key == LoginGuardIds.Dimensions.ConcurrentActive);
        Assert.Equal(42, d1.Score);

        // 尚未配置 MMDB（省份全部为空）时，4 台同 UA 设备不应被错判“集中在单一地域”折半。
        var noGeo = new List<LoginEventRow>
        {
            new() { Id = 1, UserId = 200, EventType = LoginGuardIds.EventTypes.Sample, AuthMethod = LoginGuardIds.AuthMethods.Cookie, DeviceId = "d1", UaFamily = "Windows / Chrome", OccurredAt = Now.AddHours(-4) },
            new() { Id = 2, UserId = 200, EventType = LoginGuardIds.EventTypes.Sample, AuthMethod = LoginGuardIds.AuthMethods.Cookie, DeviceId = "d2", UaFamily = "Windows / Chrome", OccurredAt = Now.AddHours(-3) },
            new() { Id = 3, UserId = 200, EventType = LoginGuardIds.EventTypes.Sample, AuthMethod = LoginGuardIds.AuthMethods.Cookie, DeviceId = "d3", UaFamily = "Windows / Chrome", OccurredAt = Now.AddHours(-2) },
            new() { Id = 4, UserId = 200, EventType = LoginGuardIds.EventTypes.Sample, AuthMethod = LoginGuardIds.AuthMethods.Cookie, DeviceId = "d4", UaFamily = "Windows / Chrome", OccurredAt = Now.AddHours(-1) },
        };
        var noGeoRes = RiskScoringEngine.Evaluate(noGeo, Now, null, Balanced, proxyHealthy: true);
        var d2 = noGeoRes.Evidence.Dimensions.Single(static d => d.Key == LoginGuardIds.Dimensions.DeviceSpread);
        Assert.Equal(8, d2.Score);
    }

    private static LoginEventRow Ev(
        long id,
        DateTime at,
        string deviceId,
        string ua,
        string cc,
        string prov,
        string city,
        double lat,
        double lon,
        string netType = LoginGuardIds.NetworkTypes.Residential,
        string eventType = LoginGuardIds.EventTypes.Sample,
        string authMethod = LoginGuardIds.AuthMethods.Cookie)
    {
        var provKey = cc == "CN" ? $"CN:{prov}" : cc;
        var regKey = cc == "CN" ? $"CN:{prov}:{city}" : $"{cc}:{city}";
        return new LoginEventRow
        {
            Id = id,
            UserId = 100,
            EventType = eventType,
            AuthMethod = authMethod,
            Ip = $"198.51.100.{id % 250}",
            DeviceId = deviceId,
            UaFamily = ua,
            CountryCode = cc,
            CountryName = cc == "CN" ? "中国" : cc,
            Province = prov,
            City = city,
            NetworkType = netType,
            ProvinceKey = provKey,
            RegionKey = regKey,
            Latitude = lat,
            Longitude = lon,
            OccurredAt = at,
        };
    }
}
