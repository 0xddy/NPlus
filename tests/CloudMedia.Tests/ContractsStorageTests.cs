using System.Text;
using NetPress.Plugins.CloudMedia.Contracts;
using NetPress.Plugins.CloudMedia.Settings;
using NetPress.Plugins.CloudMedia.Storage;
using Xunit;

namespace NetPress.Plugins.CloudMedia.Tests;

public sealed class ContractsStorageTests
{
    [Fact]
    public async Task ScopedClientSupportsFullBasicFileLifecycleAndIsolatesPrefix()
    {
        var runtime = new CloudMediaRuntimeState();
        runtime.Update(TestSettingsFactory.CreateActive());
        var fakeS3 = new FakeS3ObjectClient();
        ICloudMediaStorage storage = new CloudMediaStorage(runtime, new FakeS3ClientFactory(fakeS3));

        Assert.True(storage.IsAvailable);
        Assert.Equal("cloudflare-r2", storage.Provider);
        Assert.Equal("https://cdn.example.com", storage.PublicBaseUrl);

        var scope = storage.GetScope("downloads");
        Assert.Equal("downloads", scope.ScopeName);

        // 1. 不存在时 Exists/Head/OpenRead 返回 false / null
        Assert.False(await scope.ExistsAsync("2026/app.zip"));
        Assert.Null(await scope.HeadAsync("2026/app.zip"));
        Assert.Null(await scope.OpenReadAsync("2026/app.zip"));

        // 2. Upload -> 自动隔离到 <keyPrefix>/ext/downloads/...
        var payload = Encoding.UTF8.GetBytes("release-binary-v1");
        using (var ms = new MemoryStream(payload))
        {
            var uploaded = await scope.UploadAsync(
                "2026/app.zip",
                ms,
                new CloudUploadOptions(ContentType: "application/zip", ContentDisposition: "attachment; filename=\"app.zip\""));

            Assert.Equal("2026/app.zip", uploaded.RelativePath);
            Assert.Equal("uploads/ext/downloads/2026/app.zip", uploaded.RemoteKey);
            Assert.Equal("https://cdn.example.com/uploads/ext/downloads/2026/app.zip", uploaded.PublicUrl);
            Assert.Equal(payload.Length, uploaded.SizeBytes);
            Assert.False(string.IsNullOrEmpty(uploaded.ETag));
        }

        // 3. Exists / Head / OpenRead
        Assert.True(await scope.ExistsAsync("2026/app.zip"));
        var info = await scope.HeadAsync("2026/app.zip");
        Assert.NotNull(info);
        Assert.Equal("2026/app.zip", info!.RelativePath);
        Assert.Equal("application/zip", info.ContentType);
        Assert.Equal(payload.Length, info.SizeBytes);

        await using (var readStream = await scope.OpenReadAsync("2026/app.zip"))
        {
            Assert.NotNull(readStream);
            using var reader = new StreamReader(readStream!, Encoding.UTF8);
            Assert.Equal("release-binary-v1", await reader.ReadToEndAsync());
        }

        // 4. ListAsync 自动剥离内部前缀，仅返回当前 scope 内的相对路径
        fakeS3.Seed("uploads/2026/12/media.jpg", [1, 2, 3]);
        fakeS3.Seed("uploads/ext/other-plugin/secret.txt", [4, 5]);
        fakeS3.Seed("uploads/ext/downloads/readme.txt", [6, 7]);

        var rootPage = await scope.ListAsync();
        Assert.Single(rootPage.Prefixes);
        Assert.Equal("2026/", rootPage.Prefixes[0]);
        Assert.Single(rootPage.Items);
        Assert.Equal("readme.txt", rootPage.Items[0].RelativePath);

        var subPage = await scope.ListAsync("2026/");
        Assert.Empty(subPage.Prefixes);
        Assert.Single(subPage.Items);
        Assert.Equal("2026/app.zip", subPage.Items[0].RelativePath);

        // 5. Overwrite=false 拒绝覆盖已存在对象
        using (var ms2 = new MemoryStream("v2"u8.ToArray()))
        {
            await Assert.ThrowsAsync<IOException>(() =>
                scope.UploadAsync("2026/app.zip", ms2, new CloudUploadOptions(Overwrite: false)));
        }

        // 6. 更换 CDN 域名后 GetPublicUrl 实时反映新域名
        var updated = TestSettingsFactory.CreateActive();
        updated.PublicBaseUrl = "https://cdn-new.example.com";
        runtime.Update(updated, force: true);
        Assert.Equal("https://cdn-new.example.com/uploads/ext/downloads/2026/app.zip", scope.GetPublicUrl("2026/app.zip"));

        // 7. Delete 幂等删除
        await scope.DeleteAsync("2026/app.zip");
        Assert.False(await scope.ExistsAsync("2026/app.zip"));
        await scope.DeleteAsync("2026/app.zip");
    }

    [Fact]
    public async Task RejectsOverwriteWhenProviderDoesNotSupportConditionalPut()
    {
        var settings = TestSettingsFactory.CreateActive();
        settings.SupportsConditionalPut = false;
        var runtime = new CloudMediaRuntimeState();
        runtime.Update(settings);
        var fakeS3 = new FakeS3ObjectClient();
        fakeS3.Seed("uploads/ext/files/doc.pdf", [1, 2, 3], "application/pdf");

        ICloudMediaStorage storage = new CloudMediaStorage(runtime, new FakeS3ClientFactory(fakeS3));
        var scope = storage.GetScope("files");

        using var ms = new MemoryStream([9, 9]);
        await Assert.ThrowsAsync<IOException>(() =>
            scope.UploadAsync("doc.pdf", ms, new CloudUploadOptions(Overwrite: false)));
    }

    [Fact]
    public async Task InactiveStorageReportsUnavailableAndThrowsOnOperations()
    {
        var runtime = new CloudMediaRuntimeState();
        runtime.Update(CloudMediaSettings.CreateDefault());
        ICloudMediaStorage storage = new CloudMediaStorage(runtime, new FakeS3ClientFactory(new FakeS3ObjectClient()));

        Assert.False(storage.IsAvailable);
        var scope = storage.GetScope("demo");
        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.ExistsAsync("a.txt"));
        Assert.Throws<InvalidOperationException>(() => scope.GetPublicUrl("a.txt"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Upper")]
    [InlineData("../media")]
    [InlineData("a/b")]
    [InlineData("-bad")]
    public void RejectsInvalidScopeNames(string badScope)
    {
        var runtime = new CloudMediaRuntimeState();
        ICloudMediaStorage storage = new CloudMediaStorage(runtime, new FakeS3ClientFactory(new FakeS3ObjectClient()));
        Assert.Throws<ArgumentException>(() => storage.GetScope(badScope));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("../escape.txt")]
    [InlineData("a/../b.txt")]
    [InlineData("folder/")]
    public async Task RejectsInvalidRelativePaths(string badPath)
    {
        var runtime = new CloudMediaRuntimeState();
        runtime.Update(TestSettingsFactory.CreateActive());
        ICloudMediaStorage storage = new CloudMediaStorage(runtime, new FakeS3ClientFactory(new FakeS3ObjectClient()));
        var scope = storage.GetScope("demo");
        await Assert.ThrowsAsync<ArgumentException>(() => scope.ExistsAsync(badPath));
    }
}
