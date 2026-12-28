using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NetPress.Data;
using NetPress.Plugins;
using NetPress.Plugins.LoginGuard.Data;
using NetPress.Plugins.LoginGuard.Geo;
using NetPress.Plugins.LoginGuard.Risk;
using NetPress.Plugins.LoginGuard.Settings;
using NetPress.Plugins.LoginGuard.Tracking;
using NetPress.Settings;
using NetPress.Users;
using Xunit;

namespace NetPress.Plugins.LoginGuard.Tests;

public sealed class PipelineAndPersistenceTests
{
    [Fact]
    public void Deduplicator_UsesFixedWindow_NotSlidingRenewal()
    {
        var dedup = new ActivityDeduplicator();
        var t0 = new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc);
        var window = TimeSpan.FromMinutes(10);

        Assert.True(dedup.TryAcquire(1, "dev1", "1.2.3.4", t0, window));
        Assert.False(dedup.TryAcquire(1, "dev1", "1.2.3.4", t0.AddMinutes(5), window));
        Assert.False(dedup.TryAcquire(1, "dev1", "1.2.3.4", t0.AddMinutes(9.9), window));
        // 到达固定 10 分钟后必须重新放行，不因中间 5/9.9 分钟的访问而被滑动续期推迟。
        Assert.True(dedup.TryAcquire(1, "dev1", "1.2.3.4", t0.AddMinutes(10), window));
    }

    [Fact]
    public void BoundedQueue_NeverBlocksWhenFull_AndCountsDroppedAccurately()
    {
        var queue = new ActivityIngestionQueue(capacity: 64);
        var now = DateTime.UtcNow;
        for (var i = 0; i < 100; i++)
        {
            var item = new CapturedActivity(1, LoginGuardIds.EventTypes.Sample, LoginGuardIds.AuthMethods.Cookie, "1.2.3.4", "dev", "ua", now);
            Assert.True(queue.TryEnqueue(in item));
        }

        Assert.Equal(100, queue.EnqueuedCount);
        Assert.Equal(36, queue.DroppedCount);
    }

    [Fact]
    public void DeviceCookieHelper_ReusesSingleGeneratedIdWithinSameRequest()
    {
        var http = new DefaultHttpContext();
        var first = DeviceCookieHelper.GetOrIssue(http, issueIfMissing: true);
        var second = DeviceCookieHelper.GetOrIssue(http, issueIfMissing: true);

        Assert.Equal(first, second);
        Assert.True(DeviceCookieHelper.IsValidDeviceId(first));
    }

    [Fact]
    public void ProxyHealthDetector_FlagsLoopbackAndSingleSharedPublicIp()
    {
        var detector = new ProxyHealthDetector();
        for (var i = 0; i < 15; i++)
        {
            detector.Observe(i + 1, "127.0.0.1");
        }

        var loopbackStatus = detector.GetStatus();
        Assert.False(loopbackStatus.Healthy);
        Assert.Contains("私网", loopbackStatus.Warning);

        var sharedDetector = new ProxyHealthDetector();
        for (var i = 1; i <= 10; i++)
        {
            sharedDetector.Observe(i, "203.0.113.10");
        }

        var sharedStatus = sharedDetector.GetStatus();
        Assert.False(sharedStatus.Healthy);
        Assert.Contains("203.0.113.10", sharedStatus.Warning);
    }

    [Fact]
    public async Task EvaluationService_OptimisticVersion_NeverOverwritesManualDismiss()
    {
        Assert.Equal(LoginGuardIds.TablePrefix, PluginDbContext.TablePrefixOf(LoginGuardIds.Plugin));
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = CreatePluginDbOptions(conn);

        await using var db = new LoginGuardDbContext(options);
        await db.Database.MigrateAsync();

        var now = DateTime.UtcNow;
        db.Events.AddRange(
            new LoginEventRow
            {
                UserId = 42,
                EventType = LoginGuardIds.EventTypes.Login,
                AuthMethod = LoginGuardIds.AuthMethods.Cookie,
                Ip = "198.51.100.1",
                DeviceId = "dev_a",
                UaFamily = "Windows / Chrome",
                CountryCode = "CN",
                CountryName = "中国",
                Province = "广东",
                City = "深圳",
                NetworkType = LoginGuardIds.NetworkTypes.Residential,
                ProvinceKey = "CN:广东",
                RegionKey = "CN:广东:深圳",
                Latitude = 22.54,
                Longitude = 114.06,
                OccurredAt = now.AddMinutes(-10),
            },
            new LoginEventRow
            {
                UserId = 42,
                EventType = LoginGuardIds.EventTypes.Sample,
                AuthMethod = LoginGuardIds.AuthMethods.Cookie,
                Ip = "198.51.100.2",
                DeviceId = "dev_b",
                UaFamily = "iOS / Safari",
                CountryCode = "CN",
                CountryName = "中国",
                Province = "四川",
                City = "成都",
                NetworkType = LoginGuardIds.NetworkTypes.Residential,
                ProvinceKey = "CN:四川",
                RegionKey = "CN:四川:成都",
                Latitude = 30.57,
                Longitude = 104.07,
                OccurredAt = now.AddMinutes(-5),
            });
        await db.SaveChangesAsync();

        var cfg = new ConfigurationBuilder().Build();
        var cache = new LoginGuardSettingsCache(cfg, new StubEnv());
        var svc = new RiskEvaluationService(db, cache, new ProxyHealthDetector(), TimeProvider.System);

        var initial = await svc.EvaluateUserAsync(42);
        Assert.NotNull(initial);
        Assert.True(initial!.RiskScore > 0);
        Assert.Equal(DateTimeKind.Utc, initial.UpdatedAt.Kind);
        Assert.Contains("广东", initial.EvidenceJson, StringComparison.Ordinal);
        Assert.Contains("四川", initial.EvidenceJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u5E7F", initial.EvidenceJson, StringComparison.OrdinalIgnoreCase);

        // 模拟真实竞态：读取旧版本后，另一上下文执行人工标记正常递增 version，旧版本条件更新必须影响 0 行、不覆盖人工核查。
        var staleVersion = initial.Version;
        await using (var adminDb = new LoginGuardDbContext(options))
        {
            await adminDb.Profiles
                .Where(p => p.UserId == 42)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(static p => p.Version, static p => p.Version + 1)
                    .SetProperty(static p => p.RiskScore, 0)
                    .SetProperty(static p => p.RiskLevel, LoginGuardIds.RiskLevels.Normal)
                    .SetProperty(static p => p.RiskResetAt, now.AddMinutes(-1)));
        }

        var staleAffected = await db.Profiles
            .Where(p => p.UserId == 42 && p.Version == staleVersion)
            .ExecuteUpdateAsync(s => s.SetProperty(static p => p.RiskScore, 99));
        Assert.Equal(0, staleAffected);

        var afterDismiss = await svc.EvaluateUserAsync(42);
        Assert.NotNull(afterDismiss);
        Assert.Equal(0, afterDismiss!.RiskScore);

        // 验证 SQLite 读出的事件时间恢复为 DateTimeKind.Utc，以及设备矩阵直接从 events 实时聚合出 2 台设备。
        var allEvents = await db.Events.AsNoTracking().Where(e => e.UserId == 42).ToListAsync();
        Assert.All(allEvents, static e => Assert.Equal(DateTimeKind.Utc, e.OccurredAt.Kind));
        var matrix = RiskEvaluationService.BuildDeviceMatrix(allEvents);
        Assert.Equal(2, matrix.Count);
    }

    [Fact]
    public void Deduplicator_EnforcesHardCapacityCeiling()
    {
        var dedup = new ActivityDeduplicator(maxEntries: 512);
        var now = new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc);
        var window = TimeSpan.FromMinutes(10);

        for (var i = 0; i < 700; i++)
        {
            Assert.True(dedup.TryAcquire(i + 1, $"dev-{i}", "198.51.100.1", now, window));
        }

        Assert.True(dedup.ApproxCount <= 512);
    }

    [Fact]
    public void ActivityCollector_SkipsCaptureBeforeSettingsWarmup_AndHonorsDisabledFlag()
    {
        var queue = new ActivityIngestionQueue();
        var dedup = new ActivityDeduplicator();
        var cache = new LoginGuardSettingsCache(new ConfigurationBuilder().Build(), new StubEnv());
        var accessor = new HttpContextAccessor
        {
            HttpContext = CreateAuthenticatedHttpContext(userId: 7, ip: "198.51.100.7"),
        };
        var collector = new ActivityCollector(queue, dedup, cache, accessor, TimeProvider.System, NullLogger<ActivityCollector>.Instance);

        // 启动预热完成前不得采集。
        Assert.False(cache.IsInitialized);
        collector.CaptureSignIn(new UserSignedIn(7, "alice", SignInMethods.Cookie, "198.51.100.7"));
        collector.CaptureAuthenticatedRequest(accessor.HttpContext!);
        Assert.Equal(0, queue.EnqueuedCount);

        // 明确关闭监测后仍不得采集。
        var disabled = LoginGuardSettings.CreateDefault(cache.DefaultManagedDirectory);
        disabled.Enabled = false;
        cache.Update(disabled);
        collector.CaptureSignIn(new UserSignedIn(7, "alice", SignInMethods.Cookie, "198.51.100.7"));
        Assert.Equal(0, queue.EnqueuedCount);

        // 启用后正常入队。
        var enabled = LoginGuardSettings.CreateDefault(cache.DefaultManagedDirectory);
        enabled.Enabled = true;
        cache.Update(enabled);
        collector.CaptureSignIn(new UserSignedIn(7, "alice", SignInMethods.Cookie, "198.51.100.7"));
        Assert.Equal(1, queue.EnqueuedCount);
    }

    [Fact]
    public async Task IngestionWorker_ShutdownDrainsBacklogBeyondSingleBatch()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();

        var services = new ServiceCollection();
        var cfg = new ConfigurationBuilder().Build();
        var env = new StubEnv();
        var cache = new LoginGuardSettingsCache(cfg, env);
        var queue = new ActivityIngestionQueue(capacity: 512);
        var dedup = new ActivityDeduplicator();
        var proxyHealth = new ProxyHealthDetector();

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(cache);
        services.AddSingleton<IDistributedLock>(new NoopLock());
        services.AddSingleton<ISettingStore>(new MemorySettingStore());
        services.AddScoped<LoginGuardSettingsStore>();
        services.AddDbContext<LoginGuardDbContext>(o => ConfigurePluginDbOptions(o, conn));
        services.AddScoped<RiskEvaluationService>();
        services.AddSingleton(proxyHealth);

        await using var sp = services.BuildServiceProvider();
        await using (var initScope = sp.CreateAsyncScope())
        {
            var initDb = initScope.ServiceProvider.GetRequiredService<LoginGuardDbContext>();
            await initDb.Database.MigrateAsync();
        }

        using var geoResolver = new IpGeoResolver(cache);
        using var downloader = new MmdbRemoteDownloader(TimeProvider.System);
        var mmdbManager = new MmdbFileManager(geoResolver, cache, downloader, new NoopLock(), TimeProvider.System, NullLogger<MmdbFileManager>.Instance);

        var now = DateTime.UtcNow;
        for (var i = 0; i < 120; i++)
        {
            var item = new CapturedActivity(
                100 + (i % 5),
                LoginGuardIds.EventTypes.Sample,
                LoginGuardIds.AuthMethods.Cookie,
                $"198.51.100.{(i % 200) + 1}",
                $"dev-{i % 4}",
                "Mozilla/5.0",
                now.AddSeconds(-120 + i));
            Assert.True(queue.TryEnqueue(in item));
        }

        var worker = new ActivityIngestionWorker(
            queue,
            dedup,
            cache,
            sp.GetRequiredService<IServiceScopeFactory>(),
            geoResolver,
            mmdbManager,
            proxyHealth,
            TimeProvider.System,
            NullLogger<ActivityIngestionWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        await Task.Delay(50);
        await worker.StopAsync(CancellationToken.None);

        await using var verifyScope = sp.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<LoginGuardDbContext>();
        var persisted = await verifyDb.Events.CountAsync();
        Assert.Equal(120, persisted);
        Assert.True(cache.IsInitialized);
    }

    private static DbContextOptions<LoginGuardDbContext> CreatePluginDbOptions(SqliteConnection conn)
    {
        var builder = new DbContextOptionsBuilder<LoginGuardDbContext>();
        ConfigurePluginDbOptions(builder, conn);
        return builder.Options;
    }

    private static void ConfigurePluginDbOptions(DbContextOptionsBuilder builder, SqliteConnection conn)
    {
        builder.UseSqlite(conn, static s =>
            s.MigrationsHistoryTable(PluginDbContext.MigrationsHistoryTableOf(LoginGuardIds.Plugin)));
        ((IDbContextOptionsBuilderInfrastructure)builder).AddOrUpdateExtension(
            new PluginDbContextOptionsExtension(LoginGuardIds.Plugin));
    }

    private static DefaultHttpContext CreateAuthenticatedHttpContext(long userId, string ip)
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        http.Request.Path = "/posts/1";
        http.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
        ], authenticationType: "Cookie"));
        return http;
    }

    private sealed class NoopLock : IDistributedLock
    {
        private sealed class Lease : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        public Task<IAsyncDisposable> AcquireAsync(string name, CancellationToken cancellationToken = default) =>
            Task.FromResult<IAsyncDisposable>(new Lease());
    }

    private sealed class MemorySettingStore : ISettingStore
    {
        private readonly Dictionary<string, JsonElement> _items = new(StringComparer.Ordinal);

        public Task<JsonElement?> GetAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(_items.TryGetValue(key, out var val) ? (JsonElement?)val.Clone() : null);

        public Task<T?> GetAsync<T>(string key, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken = default)
            where T : class =>
            Task.FromResult(_items.TryGetValue(key, out var val) ? JsonSerializer.Deserialize(val, typeInfo) : null);

        public Task SaveAsync(string key, JsonElement value, string? owner = null, CancellationToken cancellationToken = default)
        {
            _items[key] = value.Clone();
            return Task.CompletedTask;
        }

        public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(_items.Remove(key));
    }

    private sealed class StubEnv : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
