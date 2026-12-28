using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using MaxMind.Db;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NetPress.Plugins;
using NetPress.Plugins.LoginGuard.Geo;
using NetPress.Plugins.LoginGuard.Jobs;
using NetPress.Plugins.LoginGuard.Settings;
using NetPress.Settings;
using Xunit;

namespace NetPress.Plugins.LoginGuard.Tests;

public sealed class MmdbGeoTests : IDisposable
{
    private readonly List<string> _tempFiles = [];
    private readonly string _tempDir;

    public MmdbGeoTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"lg-managed-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        foreach (var file in _tempFiles)
        {
            try { if (File.Exists(file)) File.Delete(file); } catch { }
        }

        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void GeoCn_SupportsBothUint32AndStringDivisionCodes_AndIpv6Type()
    {
        var path = Track(new TestMmdbBuilder("GeoCN", ipVersion: 6)
            .AddCidr("114.114.114.0", 24, new Dictionary<string, object>
            {
                ["division_code"] = 440305u, // uint32: 广东·深圳·南山区
                ["isp"] = "电信",
            })
            .AddCidr("223.5.5.0", 24, new Dictionary<string, object>
            {
                ["division_code"] = "330106", // string: 浙江·杭州·西湖区
                ["isp"] = "联通宽带",
            })
            .AddCidr("240e:3b7::", 32, new Dictionary<string, object>
            {
                ["division_code"] = 510107u, // 四川·成都·武侯区
                ["isp"] = "电信",
                ["type"] = "移动基站",
            })
            .WriteToTempFile());

        using var resolver = CreateResolver();
        resolver.CnPrecisionSlot.LoadFromFile(path, LoginGuardIds.MmdbFormats.GeoCn, FileAccessMode.MemoryMapped, TimeProvider.System);

        var sz = resolver.Resolve("114.114.114.114");
        Assert.Equal("CN", sz.CountryCode);
        Assert.Equal("广东", sz.Province);
        Assert.Equal("深圳", sz.City);
        Assert.Equal("南山区", sz.District);
        Assert.Equal("CN:广东", sz.ProvinceKey);
        Assert.Equal("CN:广东:深圳", sz.RegionKey);
        Assert.NotNull(sz.Latitude);

        var hz = resolver.Resolve("223.5.5.5");
        Assert.Equal("浙江", hz.Province);
        Assert.Equal("杭州", hz.City);
        Assert.Equal("西湖区", hz.District);
        Assert.Equal(LoginGuardIds.NetworkTypes.Residential, hz.NetworkType);

        var cdV6 = resolver.Resolve("240e:3b7::1");
        Assert.Equal("四川", cdV6.Province);
        Assert.Equal("成都", cdV6.City);
        Assert.Equal(LoginGuardIds.NetworkTypes.Mobile, cdV6.NetworkType);
    }

    [Fact]
    public void CascadeFusion_UsesCnCentroidWhenGlobalCityDisagrees_AndPreservesOverseasFromFlatCn()
    {
        var globalPath = Track(new TestMmdbBuilder("GeoLite2-City", ipVersion: 6)
            .AddCidr("114.114.114.0", 24, new Dictionary<string, object>
            {
                ["country"] = new Dictionary<string, object>
                {
                    ["iso_code"] = "CN",
                    ["names"] = new Dictionary<string, object> { ["zh-CN"] = "中国" },
                },
                ["subdivisions"] = new List<object>
                {
                    new Dictionary<string, object> { ["names"] = new Dictionary<string, object> { ["zh-CN"] = "北京市" } },
                },
                ["city"] = new Dictionary<string, object> { ["names"] = new Dictionary<string, object> { ["zh-CN"] = "北京" } },
                ["location"] = new Dictionary<string, object> { ["latitude"] = 39.9042, ["longitude"] = 116.4074 },
            })
            .AddCidr("8.8.8.0", 24, new Dictionary<string, object>
            {
                ["country"] = new Dictionary<string, object>
                {
                    ["iso_code"] = "US",
                    ["names"] = new Dictionary<string, object> { ["zh-CN"] = "美国" },
                },
                ["city"] = new Dictionary<string, object> { ["names"] = new Dictionary<string, object> { ["en"] = "Los Angeles" } },
                ["location"] = new Dictionary<string, object> { ["latitude"] = 34.0522, ["longitude"] = -118.2437 },
            })
            .WriteToTempFile());

        var flatCnPath = Track(new TestMmdbBuilder("Czdb-Flat-CN", ipVersion: 6)
            .AddCidr("114.114.114.0", 24, new Dictionary<string, object>
            {
                ["country"] = "中国",
                ["country_code"] = "CN",
                ["province"] = "广东省",
                ["city"] = "深圳市",
                ["district"] = "南山区",
                ["isp"] = "电信",
            })
            .AddCidr("8.8.8.0", 24, new Dictionary<string, object>
            {
                ["country"] = "美国",
                ["country_code"] = "US",
                ["province"] = "California",
                ["isp"] = "Google",
            })
            .WriteToTempFile());

        var asnPath = Track(new TestMmdbBuilder("GeoLite2-ASN", ipVersion: 6)
            .AddCidr("8.8.8.0", 24, new Dictionary<string, object>
            {
                ["autonomous_system_number"] = 15169u,
                ["autonomous_system_organization"] = "GOOGLE",
            })
            .WriteToTempFile());

        using var resolver = CreateResolver();
        resolver.GlobalCitySlot.LoadFromFile(globalPath, LoginGuardIds.MmdbFormats.GeoIp2City, FileAccessMode.MemoryMapped, TimeProvider.System);
        resolver.CnPrecisionSlot.LoadFromFile(flatCnPath, LoginGuardIds.MmdbFormats.FlatCn, FileAccessMode.MemoryMapped, TimeProvider.System);
        resolver.AsnSlot.LoadFromFile(asnPath, LoginGuardIds.MmdbFormats.GeoIp2Asn, FileAccessMode.MemoryMapped, TimeProvider.System);

        // 槽位 1 说北京 (39.9)，槽位 2 说深圳 (22.5) → 必须采用深圳坐标，不能“显示深圳、坐标北京”。
        var sz = resolver.Resolve("114.114.114.114");
        Assert.Equal("广东", sz.Province);
        Assert.Equal("深圳", sz.City);
        Assert.NotNull(sz.Latitude);
        Assert.InRange(sz.Latitude!.Value, 22.0, 23.5);

        // 槽位 2 含海外 US 记录，不得被强制覆写成 CN；同时槽位 3 ASN 识别为机房。
        var us = resolver.Resolve("8.8.8.8");
        Assert.Equal("US", us.CountryCode);
        Assert.Equal("US", us.ProvinceKey);
        Assert.Equal(15169, us.Asn);
        Assert.Equal(LoginGuardIds.NetworkTypes.Hosting, us.NetworkType);
    }

    [Fact]
    public async Task UploadManaged_KeepsPreviousReaderAliveWhenCorruptFileUploaded()
    {
        var validPath = Track(new TestMmdbBuilder("GeoCN", ipVersion: 6)
            .AddCidr("114.114.114.0", 24, new Dictionary<string, object> { ["division_code"] = 440100u, ["isp"] = "电信" })
            .WriteToTempFile());

        var cache = CreateSettingsCache();
        using var resolver = new IpGeoResolver(cache);
        using var downloader = new MmdbRemoteDownloader(TimeProvider.System);
        var manager = new MmdbFileManager(resolver, cache, downloader, new NoopDistributedLock(), TimeProvider.System, NullLogger<MmdbFileManager>.Instance);

        var settings = LoginGuardSettings.CreateDefault(_tempDir);
        await using (var fs = File.OpenRead(validPath))
        {
            var status = await manager.UploadManagedAsync(
                LoginGuardIds.MmdbSlots.CnPrecision,
                LoginGuardIds.MmdbFormats.GeoCn,
                fs,
                settings,
                (fileName, fmt) =>
                {
                    settings.CnPrecision.ManagedFileName = fileName;
                    settings.CnPrecision.Format = fmt;
                    return Task.FromResult(settings);
                },
                CancellationToken.None);
            Assert.True(status.Loaded);
        }

        var oldManagedPath = Path.Combine(_tempDir, settings.CnPrecision.ManagedFileName);
        Assert.True(File.Exists(oldManagedPath));
        Assert.Equal("广州", resolver.Resolve("114.114.114.114").City);

        // 上传损坏的伪 .mmdb，必须抛出明确的 InvalidDataException 且旧文件与旧 Reader 均完整保留。
        await using var corrupt = new MemoryStream(new byte[128]);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            manager.UploadManagedAsync(
                LoginGuardIds.MmdbSlots.CnPrecision,
                LoginGuardIds.MmdbFormats.GeoCn,
                corrupt,
                settings,
                (_, _) => Task.FromResult(settings),
                CancellationToken.None));

        Assert.True(File.Exists(oldManagedPath));
        Assert.Equal("广州", resolver.Resolve("114.114.114.114").City);
        using var reopened = new Reader(oldManagedPath, FileAccessMode.MemoryMapped);
        Assert.NotNull(reopened.Find<Dictionary<string, object>>(IPAddress.Parse("114.114.114.114")));
    }

    [Fact]
    public void RemoteDownloader_RejectsUnsafeOrMalformedUrls()
    {
        Assert.Throws<InvalidDataException>(() => MmdbRemoteDownloader.ValidateUrl(""));
        Assert.Throws<InvalidDataException>(() => MmdbRemoteDownloader.ValidateUrl("file:///etc/passwd"));
        Assert.Throws<InvalidDataException>(() => MmdbRemoteDownloader.ValidateUrl("ftp://example.com/db.mmdb"));
        Assert.Throws<InvalidDataException>(() => MmdbRemoteDownloader.ValidateUrl("https://user:pass@example.com/db.mmdb"));
        Assert.Throws<InvalidDataException>(() => MmdbRemoteDownloader.ValidateUrl("http://169.254.169.254/latest/meta-data/"));
        Assert.Throws<InvalidDataException>(() => MmdbRemoteDownloader.ValidateUrl("http://127.0.0.1/db.mmdb"));
        Assert.Throws<InvalidDataException>(() => MmdbRemoteDownloader.ValidateUrl("https://[::1]/db.mmdb"));
        Assert.Throws<InvalidDataException>(() => MmdbRemoteDownloader.ValidateUrl("https://[::ffff:127.0.0.1]/db.mmdb"));
        Assert.Throws<InvalidDataException>(() => MmdbRemoteDownloader.ValidateUrl("http://10.0.0.1/db.mmdb"));
        Assert.Throws<InvalidDataException>(() => MmdbRemoteDownloader.ValidateUrl("http://172.16.5.1/db.mmdb"));
        Assert.Throws<InvalidDataException>(() => MmdbRemoteDownloader.ValidateUrl("http://192.168.1.1/db.mmdb"));
        Assert.Throws<InvalidDataException>(() => MmdbRemoteDownloader.ValidateUrl("http://100.64.0.1/db.mmdb"));
        Assert.Throws<InvalidDataException>(() => MmdbRemoteDownloader.ValidateUrl("https://[fd00::1]/db.mmdb"));
        Assert.Throws<InvalidDataException>(() => MmdbRemoteDownloader.ValidateUrl("https://localhost/db.mmdb"));
        Assert.Throws<InvalidDataException>(() => MmdbRemoteDownloader.ValidateUrl("https://mirror.local/db.mmdb"));
        Assert.Throws<InvalidDataException>(() => MmdbRemoteDownloader.ValidateUrl("https://geo.internal/db.mmdb"));
        Assert.Throws<InvalidDataException>(() => MmdbRemoteDownloader.ValidateUrl("https://nas.home.arpa/db.mmdb"));

        Assert.True(MmdbRemoteDownloader.IsPublicUnicastAddress(IPAddress.Parse("1.1.1.1")));
        Assert.True(MmdbRemoteDownloader.IsPublicUnicastAddress(IPAddress.Parse("2606:4700:4700::1111")));
        Assert.False(MmdbRemoteDownloader.IsPublicUnicastAddress(IPAddress.Parse("10.20.30.40")));
        Assert.False(MmdbRemoteDownloader.IsPublicUnicastAddress(IPAddress.Parse("fe80::1")));

        var valid = MmdbRemoteDownloader.ValidateUrl(LoginGuardIds.DefaultMmdbUrls.GlobalCity);
        Assert.Equal("https", valid.Scheme);
    }

    [Fact]
    public async Task SyncRemoteSlot_FollowsRedirect_Honors304_AndKeepsOldDbOnCorruptPayload()
    {
        var validPath = Track(new TestMmdbBuilder("GeoCN", ipVersion: 6)
            .AddCidr("114.114.114.0", 24, new Dictionary<string, object> { ["division_code"] = 440305u, ["isp"] = "电信" })
            .WriteToTempFile());
        var validBytes = await File.ReadAllBytesAsync(validPath);

        var serveCorrupt = false;
        var seenIfNoneMatch = new List<string?>();
        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsoluteUri == "https://github.com/ljxi/GeoCN/releases/latest/download/GeoCN.mmdb")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://release-assets.githubusercontent.com/geocn/v1/GeoCN.mmdb");
                return Task.FromResult(redirect);
            }

            var inm = req.Headers.TryGetValues("If-None-Match", out var vals) ? vals.FirstOrDefault() : null;
            seenIfNoneMatch.Add(inm);

            if (serveCorrupt)
            {
                var bad = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html>rate limited</html>"),
                };
                return Task.FromResult(bad);
            }

            if (string.Equals(inm, "\"etag-v1\"", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
            }

            var ok = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(validBytes),
            };
            ok.Headers.ETag = new EntityTagHeaderValue("\"etag-v1\"");
            return Task.FromResult(ok);
        });

        var cache = CreateSettingsCache();
        var lockProvider = new NoopDistributedLock();
        var store = new LoginGuardSettingsStore(new InMemorySettingStore(), lockProvider, cache);
        using var resolver = new IpGeoResolver(cache);
        using var downloader = new MmdbRemoteDownloader(handler, TimeProvider.System);
        var manager = new MmdbFileManager(resolver, cache, downloader, lockProvider, TimeProvider.System, NullLogger<MmdbFileManager>.Instance);

        // 1. 首次拉取：经过 302 重定向下载并校验热重载。
        var first = await manager.SyncRemoteSlotAsync(LoginGuardIds.MmdbSlots.CnPrecision, store);
        Assert.True(first.Changed);
        Assert.True(first.Status.Loaded);
        Assert.Equal(LoginGuardIds.MmdbSyncStatuses.Ok, first.Status.LastSyncStatus);
        Assert.Equal("深圳", resolver.Resolve("114.114.114.114").City);

        // 2. 二次拉取：携带 If-None-Match 命中 304，不重复下载且保持已加载。
        var second = await manager.SyncRemoteSlotAsync(LoginGuardIds.MmdbSlots.CnPrecision, store);
        Assert.False(second.Changed);
        Assert.True(second.Status.Loaded);
        Assert.Equal(LoginGuardIds.MmdbSyncStatuses.Unchanged, second.Status.LastSyncStatus);
        Assert.Contains("\"etag-v1\"", seenIfNoneMatch);

        // 3. 远端异常返回 HTML 200（force 强制拉取）：校验拒绝、记录失败态，旧库仍正常提供服务。
        serveCorrupt = true;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            manager.SyncRemoteSlotAsync(LoginGuardIds.MmdbSlots.CnPrecision, store, force: true));
        Assert.Equal("深圳", resolver.Resolve("114.114.114.114").City);
        var afterFail = await store.ReadAsync();
        Assert.Equal(LoginGuardIds.MmdbSyncStatuses.Failed, afterFail.CnPrecision.LastSyncStatus);
    }

    [Fact]
    public void MmdbSyncJob_IsSyncDue_RespectsIntervalAndFailureRetry()
    {
        var now = new DateTimeOffset(2026, 12, 25, 20, 15, 0, TimeSpan.Zero);
        var settings = LoginGuardSettings.CreateDefault(_tempDir);
        var existingFile = Path.Combine(_tempDir, "global-city.test.mmdb");
        File.WriteAllBytes(existingFile, [1, 2, 3]);
        settings.GlobalCity.ManagedFileName = "global-city.test.mmdb";
        settings.GlobalCity.UpdateIntervalDays = 7;

        // 尚未同步过 → 到期。
        Assert.True(MmdbSyncJob.IsSyncDue(settings, settings.GlobalCity, now));

        // 3 天前成功同步过 → 未到期。
        settings.GlobalCity.LastSyncAt = now.AddDays(-3);
        settings.GlobalCity.LastSyncStatus = LoginGuardIds.MmdbSyncStatuses.Ok;
        Assert.False(MmdbSyncJob.IsSyncDue(settings, settings.GlobalCity, now));

        // 6 天 23 小时 40 分钟前同步过（30 分钟容差内） → 到期。
        settings.GlobalCity.LastSyncAt = now.AddDays(-7).AddMinutes(20);
        Assert.True(MmdbSyncJob.IsSyncDue(settings, settings.GlobalCity, now));

        // 上次失败 → 即使未满 7 天也次日重试。
        settings.GlobalCity.LastSyncAt = now.AddHours(-12);
        settings.GlobalCity.LastSyncStatus = LoginGuardIds.MmdbSyncStatuses.Failed;
        Assert.True(MmdbSyncJob.IsSyncDue(settings, settings.GlobalCity, now));

        // 关闭自动更新 → 不到期。
        settings.GlobalCity.AutoUpdate = false;
        Assert.False(MmdbSyncJob.IsSyncDue(settings, settings.GlobalCity, now));
    }

    [Fact]
    public async Task SyncRemoteSlot_PathModeBackToRemote_DoesNotReuseStale304AndSwapsReader()
    {
        var remoteV1Path = Track(new TestMmdbBuilder("GeoCN", ipVersion: 6)
            .AddCidr("114.114.114.0", 24, new Dictionary<string, object> { ["division_code"] = 440305u, ["isp"] = "电信" }) // 深圳
            .WriteToTempFile());
        var externalPath = Track(new TestMmdbBuilder("GeoCN", ipVersion: 6)
            .AddCidr("114.114.114.0", 24, new Dictionary<string, object> { ["division_code"] = 440100u, ["isp"] = "电信" }) // 广州
            .WriteToTempFile());
        var remoteV2Path = Track(new TestMmdbBuilder("GeoCN", ipVersion: 6)
            .AddCidr("114.114.114.0", 24, new Dictionary<string, object> { ["division_code"] = 330106u, ["isp"] = "电信" }) // 杭州
            .WriteToTempFile());

        var remoteV1Bytes = await File.ReadAllBytesAsync(remoteV1Path);
        var remoteV2Bytes = await File.ReadAllBytesAsync(remoteV2Path);
        var serveV2 = false;
        var seenConditionalHeaders = new List<string?>();

        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            var inm = req.Headers.TryGetValues("If-None-Match", out var vals) ? vals.FirstOrDefault() : null;
            seenConditionalHeaders.Add(inm);
            if (string.Equals(inm, "\"etag-v1\"", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
            }

            var ok = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(serveV2 ? remoteV2Bytes : remoteV1Bytes),
            };
            ok.Headers.ETag = new EntityTagHeaderValue(serveV2 ? "\"etag-v2\"" : "\"etag-v1\"");
            return Task.FromResult(ok);
        });

        var cache = CreateSettingsCache();
        var lockProvider = new NoopDistributedLock();
        var store = new LoginGuardSettingsStore(new InMemorySettingStore(), lockProvider, cache);
        using var resolver = new IpGeoResolver(cache);
        using var downloader = new MmdbRemoteDownloader(handler, TimeProvider.System);
        var manager = new MmdbFileManager(resolver, cache, downloader, lockProvider, TimeProvider.System, NullLogger<MmdbFileManager>.Instance);

        var remoteUrl = LoginGuardIds.DefaultMmdbUrls.CnPrecision;
        var first = await manager.SyncRemoteSlotAsync(LoginGuardIds.MmdbSlots.CnPrecision, store);
        Assert.True(first.Changed);
        Assert.Equal("深圳", resolver.Resolve("114.114.114.114").City);

        // 切到本地路径模式（保留原远程地址），同步状态必须被重置且 Reader 切到外部文件。
        await manager.UpdateSlotAsync(
            LoginGuardIds.MmdbSlots.CnPrecision,
            enabled: true,
            mode: LoginGuardIds.MmdbModes.Path,
            format: LoginGuardIds.MmdbFormats.GeoCn,
            externalPath: externalPath,
            remoteUrl: remoteUrl,
            autoUpdate: true,
            updateIntervalDays: 7,
            store,
            CancellationToken.None);
        Assert.Equal("广州", resolver.Resolve("114.114.114.114").City);
        var afterPathSwitch = await store.ReadAsync();
        Assert.Equal("", afterPathSwitch.CnPrecision.RemoteETag);
        Assert.Null(afterPathSwitch.CnPrecision.LastSyncAt);

        // 切回同一远程 URL 并拉取：不得复用旧 304，必须完整拉取并切入新托管 Reader。
        serveV2 = true;
        var back = await manager.SyncRemoteSlotAsync(LoginGuardIds.MmdbSlots.CnPrecision, store, overrideUrl: remoteUrl);
        Assert.True(back.Changed);
        Assert.Null(seenConditionalHeaders[^1]);
        Assert.Equal("杭州", resolver.Resolve("114.114.114.114").City);
    }

    [Fact]
    public async Task SyncRemoteSlot_OnlyIfAutoUpdateDue_SkipsWhenSlotDisabled_AndRedactsViewOnlyStatus()
    {
        var requests = 0;
        using var handler = new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        });

        var cache = CreateSettingsCache();
        var lockProvider = new NoopDistributedLock();
        var store = new LoginGuardSettingsStore(new InMemorySettingStore(), lockProvider, cache);
        using var resolver = new IpGeoResolver(cache);
        using var downloader = new MmdbRemoteDownloader(handler, TimeProvider.System);
        var manager = new MmdbFileManager(resolver, cache, downloader, lockProvider, TimeProvider.System, NullLogger<MmdbFileManager>.Instance);

        await manager.UpdateSlotAsync(
            LoginGuardIds.MmdbSlots.Asn,
            enabled: false,
            mode: LoginGuardIds.MmdbModes.Remote,
            format: LoginGuardIds.MmdbFormats.GeoIp2Asn,
            externalPath: "",
            remoteUrl: "https://mirror.example.com/GeoLite2-ASN.mmdb?token=supersecret",
            autoUpdate: true,
            updateIntervalDays: 7,
            store,
            CancellationToken.None);

        var res = await manager.SyncRemoteSlotAsync(
            LoginGuardIds.MmdbSlots.Asn,
            store,
            onlyIfAutoUpdateDue: true);
        Assert.True(res.Skipped);
        Assert.Equal(0, requests);

        var settings = await store.ReadAsync();
        var redacted = manager.GetAllStatuses(settings, redactSensitive: true)
            .Single(static s => s.Slot == LoginGuardIds.MmdbSlots.Asn);
        Assert.Equal("https://mirror.example.com/GeoLite2-ASN.mmdb", redacted.RemoteUrl);
        Assert.DoesNotContain("supersecret", redacted.RemoteUrl, StringComparison.Ordinal);
        Assert.Equal("", redacted.EffectivePath);
        Assert.Equal("", redacted.ManagedFileName);
    }

    private IpGeoResolver CreateResolver() => new(CreateSettingsCache());

    private LoginGuardSettingsCache CreateSettingsCache()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataDirectory"] = _tempDir,
        }).Build();
        return new LoginGuardSettingsCache(config, new FakeHostEnvironment(_tempDir));
    }

    private string Track(string path)
    {
        _tempFiles.Add(path);
        return path;
    }

    private sealed class FakeHostEnvironment(string contentRoot) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "LoginGuard.Tests";
        public string ContentRootPath { get; set; } = contentRoot;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class NoopDistributedLock : IDistributedLock
    {
        private sealed class Lease : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        public Task<IAsyncDisposable> AcquireAsync(string name, CancellationToken cancellationToken = default) =>
            Task.FromResult<IAsyncDisposable>(new Lease());
    }

    private sealed class InMemorySettingStore : ISettingStore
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

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
