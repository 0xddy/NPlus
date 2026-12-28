using System.Net;
using System.Text;
using Amazon.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NetPress.Plugins.CloudMedia.S3;
using NetPress.Plugins.CloudMedia.Settings;
using Xunit;

namespace NetPress.Plugins.CloudMedia.Tests;

public sealed class SettingsAndS3Tests
{
    [Fact]
    public void AliyunOssPresetUsesShortRegionAndVirtualHostedStyle()
    {
        var oss = S3ProviderPresets.GetOrDefault(S3ProviderPresets.AliyunOss);
        Assert.Equal("cn-hangzhou", oss.DefaultRegion);
        Assert.Equal("https://oss-<region>.aliyuncs.com", oss.EndpointTemplate);
        Assert.False(oss.ForcePathStyle);
        Assert.False(oss.UseChunkEncoding);
        Assert.True(oss.DisableDefaultChecksumValidation);
        Assert.False(oss.SupportsConditionalPut);
        Assert.Equal("none", oss.DefaultAcl);
    }

    [Fact]
    public void CloudflareR2PresetDisablesChunkEncodingPayloadSigningAndAcl()
    {
        var r2 = S3ProviderPresets.GetOrDefault(S3ProviderPresets.CloudflareR2);
        Assert.Equal("auto", r2.DefaultRegion);
        Assert.True(r2.ForcePathStyle);
        Assert.False(r2.UseChunkEncoding);
        Assert.True(r2.DisablePayloadSigning);
        Assert.True(r2.DisableDefaultChecksumValidation);
        Assert.True(r2.SupportsConditionalPut);
        Assert.Equal("none", r2.DefaultAcl);
    }

    [Fact]
    public void BuildAmazonS3ConfigAppliesV4ChecksumWhenRequiredForNonAws()
    {
        var settings = TestSettingsFactory.CreateActive();
        var config = S3ClientFactory.BuildConfig(settings);
        Assert.Equal(RequestChecksumCalculation.WHEN_REQUIRED, config.RequestChecksumCalculation);
        Assert.Equal(ResponseChecksumValidation.WHEN_REQUIRED, config.ResponseChecksumValidation);
        Assert.True(config.ForcePathStyle);
        Assert.Equal("auto", config.AuthenticationRegion);
    }

    [Fact]
    public async Task SettingsStoreEncryptsSecretEnforcesOptimisticLockAndSupportsEnvOverrides()
    {
        var store = new FakeSettingStore();
        var runtime = new CloudMediaRuntimeState();
        var protector = new FakeDataProtectionProvider();
        var settingsStore = new CloudMediaSettingsStore(
            store,
            new FakeDistributedLock(),
            protector,
            runtime,
            NullLogger<CloudMediaSettingsStore>.Instance);

        var first = await settingsStore.SaveAsync(new CloudMediaSettingsUpdate(
            Version: 1,
            Enabled: true,
            Provider: S3ProviderPresets.CloudflareR2,
            Endpoint: "https://acct.r2.cloudflarestorage.com/",
            Region: "auto",
            Bucket: "my-bucket",
            AccessKeyId: "ak_123",
            SecretAccessKey: "super-secret-value",
            KeyPrefix: "/blog/media/",
            PublicBaseUrl: "https://cdn.example.com/",
            KnownBaseUrls: null,
            ForcePathStyle: true,
            UseChunkEncoding: false,
            DisablePayloadSigning: true,
            DisableDefaultChecksumValidation: true,
            SupportsConditionalPut: true,
            ObjectAcl: "none",
            AutoOffloadNewUploads: true,
            KeepLocalCopy: true,
            FallbackToLocalOnError: false,
            EnableObjectVersioning: true,
            CacheControl: "",
            NormalizeUrlsOnSave: true,
            RewriteDeliveryUrls: true,
            RedirectMissingLocal: true,
            DeleteRemoteOnMediaDelete: true,
            ProtectExternalObjectsOnDelete: true));

        Assert.Equal(2, first.Version);
        Assert.Equal("blog/media", first.KeyPrefix);
        Assert.Equal("https://cdn.example.com", first.PublicBaseUrl);
        Assert.Equal("super-secret-value", first.ResolvedSecretAccessKey);
        Assert.NotEqual("super-secret-value", first.ProtectedSecretAccessKey);

        // 版本冲突必须抛出 CloudMediaConflictException（映射 HTTP 409）。
        await Assert.ThrowsAsync<CloudMediaConflictException>(() =>
            settingsStore.SaveAsync(new CloudMediaSettingsUpdate(
                Version: 1,
                Enabled: true,
                Provider: S3ProviderPresets.CloudflareR2,
                Endpoint: "https://acct.r2.cloudflarestorage.com",
                Region: "auto",
                Bucket: "my-bucket",
                AccessKeyId: "ak_123",
                SecretAccessKey: "super-secret-value",
                KeyPrefix: "blog/media",
                PublicBaseUrl: "https://cdn2.example.com",
                KnownBaseUrls: null,
                ForcePathStyle: true,
                UseChunkEncoding: false,
                DisablePayloadSigning: true,
                DisableDefaultChecksumValidation: true,
                SupportsConditionalPut: true,
                ObjectAcl: "none",
                AutoOffloadNewUploads: true,
                KeepLocalCopy: true,
                FallbackToLocalOnError: false,
                EnableObjectVersioning: true,
                CacheControl: "",
                NormalizeUrlsOnSave: true,
                RewriteDeliveryUrls: true,
                RedirectMissingLocal: true,
                DeleteRemoteOnMediaDelete: true,
                ProtectExternalObjectsOnDelete: true)));

        // 启用状态下清空密钥必须直接拦截（不再隐式保留旧密钥）。
        await Assert.ThrowsAsync<ArgumentException>(() =>
            settingsStore.SaveAsync(new CloudMediaSettingsUpdate(
                Version: 2,
                Enabled: true,
                Provider: S3ProviderPresets.CloudflareR2,
                Endpoint: "https://acct.r2.cloudflarestorage.com",
                Region: "auto",
                Bucket: "my-bucket",
                AccessKeyId: "ak_123",
                SecretAccessKey: "",
                KeyPrefix: "blog/media",
                PublicBaseUrl: "https://cdn2.example.com",
                KnownBaseUrls: null,
                ForcePathStyle: true,
                UseChunkEncoding: false,
                DisablePayloadSigning: true,
                DisableDefaultChecksumValidation: true,
                SupportsConditionalPut: true,
                ObjectAcl: "none",
                AutoOffloadNewUploads: true,
                KeepLocalCopy: true,
                FallbackToLocalOnError: false,
                EnableObjectVersioning: true,
                CacheControl: "",
                NormalizeUrlsOnSave: true,
                RewriteDeliveryUrls: true,
                RedirectMissingLocal: true,
                DeleteRemoteOnMediaDelete: false,
                ProtectExternalObjectsOnDelete: true)));

        // 更换 PublicBaseUrl 时直接提交完整密钥，且旧域名自动进入 KnownBaseUrls。
        var second = await settingsStore.SaveAsync(new CloudMediaSettingsUpdate(
            Version: 2,
            Enabled: true,
            Provider: S3ProviderPresets.CloudflareR2,
            Endpoint: "https://acct.r2.cloudflarestorage.com",
            Region: "auto",
            Bucket: "my-bucket",
            AccessKeyId: "ak_123",
            SecretAccessKey: "super-secret-value",
            KeyPrefix: "blog/media",
            PublicBaseUrl: "https://cdn2.example.com",
            KnownBaseUrls: null,
            ForcePathStyle: true,
            UseChunkEncoding: false,
            DisablePayloadSigning: true,
            DisableDefaultChecksumValidation: true,
            SupportsConditionalPut: true,
            ObjectAcl: "none",
            AutoOffloadNewUploads: true,
            KeepLocalCopy: true,
            FallbackToLocalOnError: false,
            EnableObjectVersioning: true,
            CacheControl: "",
            NormalizeUrlsOnSave: true,
            RewriteDeliveryUrls: true,
            RedirectMissingLocal: true,
            DeleteRemoteOnMediaDelete: true,
            ProtectExternalObjectsOnDelete: true));

        Assert.Equal("super-secret-value", second.ResolvedSecretAccessKey);
        Assert.Contains("https://cdn.example.com", second.KnownBaseUrls);

        // 环境变量覆写生效且锁定对应字段。
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CloudMedia:SecretAccessKey"] = "env-secret-override",
                ["CloudMedia:Bucket"] = "env-bucket",
            })
            .Build();
        var envStore = new CloudMediaSettingsStore(
            store,
            new FakeDistributedLock(),
            protector,
            runtime,
            NullLogger<CloudMediaSettingsStore>.Instance,
            cfg);
        var loaded = await envStore.ReadAsync();
        Assert.True(loaded.EnvOverrides.SecretAccessKey);
        Assert.True(loaded.EnvOverrides.Bucket);
        Assert.Equal("env-secret-override", loaded.ResolvedSecretAccessKey);
        Assert.Equal("env-bucket", loaded.Bucket);

        // 环境变量启用期间保存其它字段，移除环境变量后原持久化值（my-bucket / super-secret-value）必须完好恢复！
        await envStore.SaveAsync(new CloudMediaSettingsUpdate(
            Version: loaded.Version,
            Enabled: true,
            Provider: S3ProviderPresets.CloudflareR2,
            Endpoint: "https://acct.r2.cloudflarestorage.com",
            Region: "auto",
            Bucket: "env-bucket",
            AccessKeyId: "ak_123",
            SecretAccessKey: "env-secret-override",
            KeyPrefix: "updated-prefix",
            PublicBaseUrl: "https://cdn2.example.com",
            KnownBaseUrls: null,
            ForcePathStyle: true,
            UseChunkEncoding: false,
            DisablePayloadSigning: true,
            DisableDefaultChecksumValidation: true,
            SupportsConditionalPut: true,
            ObjectAcl: "none",
            AutoOffloadNewUploads: true,
            KeepLocalCopy: true,
            FallbackToLocalOnError: false,
            EnableObjectVersioning: true,
            CacheControl: "",
            NormalizeUrlsOnSave: true,
            RewriteDeliveryUrls: true,
            RedirectMissingLocal: true,
            DeleteRemoteOnMediaDelete: true,
            ProtectExternalObjectsOnDelete: true));

        var afterEnvRemoved = await settingsStore.ReadAsync();
        Assert.Equal("my-bucket", afterEnvRemoved.Bucket);
        Assert.Equal("super-secret-value", afterEnvRemoved.ResolvedSecretAccessKey);
        Assert.Equal("updated-prefix", afterEnvRemoved.KeyPrefix);
    }

    [Fact]
    public void DefaultSettingsAreSafeAndPractical()
    {
        var defaults = CloudMediaSettings.CreateDefault();
        Assert.False(defaults.Enabled);
        Assert.True(defaults.AutoOffloadNewUploads);
        Assert.True(defaults.KeepLocalCopy);
        Assert.True(defaults.RewriteDeliveryUrls);
        Assert.True(defaults.NormalizeUrlsOnSave);
        Assert.True(defaults.RedirectMissingLocal);
        Assert.True(defaults.EnableObjectVersioning);
        Assert.True(defaults.ProtectExternalObjectsOnDelete);
        Assert.False(defaults.DeleteRemoteOnMediaDelete);
        Assert.False(defaults.FallbackToLocalOnError);
    }

    [Theory]
    [InlineData("https://user:pass@cdn.example.com")]
    [InlineData("https://cdn.example.com?foo=bar")]
    [InlineData("ftp://cdn.example.com")]
    public void RejectsUnsafeBaseUrls(string badUrl)
    {
        Assert.Throws<ArgumentException>(() => CloudMediaSettings.NormalizeBaseUrl(badUrl, "PublicBaseUrl", required: true));
    }

    [Fact]
    public async Task FiveStepConnectionTesterPassesAndCleansUpProbe()
    {
        var fakeS3 = new FakeS3ObjectClient();
        var factory = new FakeS3ClientFactory(fakeS3);

        using var httpClient = new HttpClient(new StubDeliveryHandler(fakeS3));
        using var tester = new S3ConnectionTester(factory, httpClient);

        var result = await tester.RunAsync(TestSettingsFactory.CreateActive());

        Assert.True(result.Passed);
        Assert.False(result.HasWarnings);
        Assert.Equal(5, result.Steps.Count);
        Assert.All(result.Steps, static s => Assert.Equal("pass", s.Status));
        Assert.Empty(fakeS3.Objects);
    }

    private sealed class StubDeliveryHandler(FakeS3ObjectClient s3) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var key = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath.TrimStart('/'));
            if (s3.Objects.TryGetValue(key, out var item))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(item.Data),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
