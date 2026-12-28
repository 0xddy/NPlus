using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NetPress.Blocks;
using NetPress.Caching;
using NetPress.Contents;
using NetPress.Contents.Fields;
using NetPress.Plugins.CloudMedia.Delivery;
using NetPress.Plugins.CloudMedia.Settings;
using NetPress.Plugins.CloudMedia.Storage;
using Xunit;

namespace NetPress.Plugins.CloudMedia.Tests;

public sealed class HybridStoreAndDeliveryTests
{
    [Fact]
    public async Task LocalOnlyPathsBypassCloudForSiteFontsAndSvg()
    {
        await using var fixture = new SqliteTestFixture();
        var local = new FakeLocalFileStore();
        var fakeS3 = new FakeS3ObjectClient();
        var runtime = new CloudMediaRuntimeState();
        runtime.Update(TestSettingsFactory.CreateActive(), force: true);
        var index = new CloudObjectIndex();

        var store = CreateHybridStore(local, runtime, index, fakeS3, fixture);

        using var fontStream = new MemoryStream(Encoding.UTF8.GetBytes("woff2-bytes"));
        Assert.True(await store.TryCreateAsync("site-fonts/abc123.woff2", fontStream));

        using var svgStream = new MemoryStream(Encoding.UTF8.GetBytes("<svg></svg>"));
        Assert.True(await store.TryCreateAsync("2026/12/logo.svg", svgStream));

        Assert.Equal(0, fakeS3.PutCalls);
        Assert.Equal(0, index.Count);
        Assert.Equal("/media/site-fonts/abc123.woff2", store.PublicUrl("site-fonts/abc123.woff2"));
        Assert.Equal("/media/2026/12/logo.svg", store.PublicUrl("2026/12/logo.svg"));
    }

    [Fact]
    public async Task TryCreateProtectsPathCollisionEvenWhenAutoOffloadDisabledAndPreservesCallerStream()
    {
        await using var fixture = new SqliteTestFixture();
        var local = new FakeLocalFileStore();
        var fakeS3 = new FakeS3ObjectClient();
        var runtime = new CloudMediaRuntimeState();
        runtime.Update(TestSettingsFactory.CreateActive(keepLocal: false, autoOffload: true), force: true);
        var index = new CloudObjectIndex();

        var store = CreateHybridStore(local, runtime, index, fakeS3, fixture);

        // 先上传仅云端文件，并校验调用方流未被关闭。
        using var imgStream = new MemoryStream(Encoding.UTF8.GetBytes("fake-jpeg-bytes"));
        Assert.True(await store.TryCreateAsync("2026/12/banner.jpg", imgStream));
        Assert.True(imgStream.CanRead);
        Assert.False(local.Files.ContainsKey("2026/12/banner.jpg"));
        Assert.StartsWith("https://cdn.example.com/uploads/2026/12/", store.PublicUrl("2026/12/banner.jpg"));

        // 关闭自动上云后，新建同名路径仍必须返回 false（防止抢占仅云端路径）。
        runtime.Update(TestSettingsFactory.CreateActive(keepLocal: true, autoOffload: false), force: true);
        using var collisionStream = new MemoryStream(Encoding.UTF8.GetBytes("another-file"));
        Assert.False(await store.TryCreateAsync("2026/12/banner.jpg", collisionStream));
        Assert.False(local.Files.ContainsKey("2026/12/banner.jpg"));

        // 换成 -2 路径则可正常落本地。
        collisionStream.Position = 0;
        Assert.True(await store.TryCreateAsync("2026/12/banner-2.jpg", collisionStream));
        Assert.True(local.Files.ContainsKey("2026/12/banner-2.jpg"));
    }

    [Fact]
    public async Task SaveAsyncOverwriteRotatesVersionUpdatesLocalAndInvalidatesCache()
    {
        var invalidator = new FakePageCacheInvalidator();
        await using var fixture = new SqliteTestFixture(sc => sc.AddSingleton<IPublicPageCacheInvalidator>(invalidator));
        var local = new FakeLocalFileStore();
        var fakeS3 = new FakeS3ObjectClient();
        var runtime = new CloudMediaRuntimeState();
        runtime.Update(TestSettingsFactory.CreateActive(keepLocal: true, versioning: true), force: true);
        var index = new CloudObjectIndex();

        var store = CreateHybridStore(local, runtime, index, fakeS3, fixture);

        using var v1 = new MemoryStream(Encoding.UTF8.GetBytes("version-1"));
        Assert.True(await store.TryCreateAsync("2026/12/thumb.jpg", v1));

        // 模拟 MediaHooks.Uploaded 回填 media_id。
        await using (var db = fixture.CreateDb())
        {
            var row = await db.Objects.SingleAsync(x => x.LocalPath == "2026/12/thumb.jpg");
            row.MediaId = 42;
            await db.SaveChangesAsync();
        }

        var oldKey = index.TryGetByLocalPath("2026/12/thumb.jpg", out var entry1) ? entry1.RemoteKey : "";
        Assert.NotEmpty(oldKey);

        using var v2 = new MemoryStream(Encoding.UTF8.GetBytes("version-2-updated"));
        await store.SaveAsync("2026/12/thumb.jpg", v2);

        Assert.True(index.TryGetByLocalPath("2026/12/thumb.jpg", out var entry2));
        Assert.NotEqual(oldKey, entry2.RemoteKey);
        Assert.False(fakeS3.Objects.ContainsKey(oldKey));
        Assert.True(fakeS3.Objects.ContainsKey(entry2.RemoteKey));
        Assert.Equal("version-2-updated", Encoding.UTF8.GetString(local.Files["2026/12/thumb.jpg"]));
        Assert.Contains("media:42", invalidator.InvalidatedTags);
    }

    [Fact]
    public async Task DeleteAsyncProtectsExternalImportAndIsolatesS3Errors()
    {
        await using var fixture = new SqliteTestFixture();
        var local = new FakeLocalFileStore();
        var fakeS3 = new FakeS3ObjectClient();
        fakeS3.Seed("shared/external-photo.jpg", Encoding.UTF8.GetBytes("external-bytes"));

        var runtime = new CloudMediaRuntimeState();
        runtime.Update(TestSettingsFactory.CreateActive(deleteRemote: true, protectExternal: true), force: true);
        var index = new CloudObjectIndex();
        var store = CreateHybridStore(local, runtime, index, fakeS3, fixture);

        // 1. 零拷贝绑定外部对象，即使处于回滚（MediaId == null）也必须受保护，绝不删外部原件。
        var ctx = new BucketImportContext("shared/external-photo.jpg", 14, "etag1", "image/jpeg");
        using (BucketImportScope.Begin(ctx))
        {
            using var ms = new MemoryStream(Encoding.UTF8.GetBytes("external-bytes"));
            Assert.True(await store.TryCreateAsync("2026/12/external-photo.jpg", ms));
        }

        await store.DeleteAsync("2026/12/external-photo.jpg");
        Assert.True(fakeS3.Objects.ContainsKey("shared/external-photo.jpg"));
        Assert.False(index.ContainsLocalPath("2026/12/external-photo.jpg"));

        // 2. 普通云端对象删除时若 S3 抛异常，必须内部吸收并记录 sync_errors，绝不抛出阻断宿主。
        using var normalMs = new MemoryStream(Encoding.UTF8.GetBytes("normal-bytes"));
        Assert.True(await store.TryCreateAsync("2026/12/normal.jpg", normalMs));
        fakeS3.DeleteException = new InvalidOperationException("Simulated S3 timeout");

        await store.DeleteAsync("2026/12/normal.jpg");

        await using var db = fixture.CreateDb();
        var errors = await db.SyncErrors.AsNoTracking().ToListAsync();
        Assert.Single(errors);
        Assert.Equal("remote_delete_failed", errors[0].ErrorCode);
    }

    [Fact]
    public void NormalizeKeepsAbsoluteUrlForUrlFieldsAndRelativeForBlocksWhileDeliverySkipsCodeBlocks()
    {
        var settings = TestSettingsFactory.CreateActive();
        var runtime = new CloudMediaRuntimeState();
        runtime.Update(settings, force: true);

        var index = new CloudObjectIndex();
        index.Upsert(new CloudObjectEntry(
            "2026/12/hero.jpg",
            "uploads/2026/12/261225180000-abcd/hero.jpg",
            10,
            CloudMediaIds.SyncStates.Synced,
            LocalExists: true,
            IsExternalImport: false,
            SizeBytes: 1234));

        var site = new FakeSiteInfo("https://blog.example.com");
        var types = new FakeContentTypeRegistry();
        var normalizer = new ContentNormalizeFilter(runtime, index, site, types);

        var cloudUrl = "https://cdn.example.com/uploads/2026/12/261225180000-abcd/hero.jpg";
        var oldCdnUrl = "https://old-cdn.example.com/uploads/2026/12/261225180000-abcd/hero.jpg";

        using var attrsDoc = JsonDocument.Parse($$"""{"media":10,"src":"{{cloudUrl}}","caption":"<img src=\"{{oldCdnUrl}}\">"}""");
        using var codeDoc = JsonDocument.Parse($$"""{"text":"curl {{cloudUrl}}"}""");
        using var urlFieldDoc = JsonDocument.Parse($$""" "{{cloudUrl}}" """);
        using var richFieldDoc = JsonDocument.Parse($$""" "<p><img src=\"{{cloudUrl}}\"></p>" """);

        var draft = new ContentDraft("post")
        {
            Title = "Test",
            FeaturedImageUrl = cloudUrl,
            Fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["source_url"] = urlFieldDoc.RootElement.Clone(),
                ["summary_html"] = richFieldDoc.RootElement.Clone(),
            },
            Body = new BlockTree
            {
                Blocks =
                [
                    new Block { Type = "core/image", Attrs = attrsDoc.RootElement.Clone() },
                    new Block { Type = "core/code", Attrs = codeDoc.RootElement.Clone() },
                ],
            },
        };

        var normalized = normalizer.Apply(draft);

        // Url 字段与 FeaturedImageUrl 必须保持本站绝对 URL，确保通过宿主 UrlFieldType 校验。
        Assert.Equal("https://blog.example.com/media/2026/12/hero.jpg", normalized.FeaturedImageUrl);
        Assert.Equal("https://blog.example.com/media/2026/12/hero.jpg", normalized.Fields["source_url"].GetString());

        // RichText 与区块属性规范化为相对路径 /media/...，但 core/code 字面源码绝不能被改写。
        Assert.Equal("<p><img src=\"/media/2026/12/hero.jpg\"></p>", normalized.Fields["summary_html"].GetString());
        Assert.Equal("/media/2026/12/hero.jpg", normalized.Body.Blocks[0].GetString("src"));
        Assert.Equal("<img src=\"/media/2026/12/hero.jpg\">", normalized.Body.Blocks[0].GetString("caption"));
        Assert.Equal($"curl {cloudUrl}", normalized.Body.Blocks[1].GetString("text"));

        // 输出期正向重写：改写正文与 srcset，但跳过 <code>/<pre> 示例与未同步文件。
        var html = """
            <img src="/media/2026/12/hero.jpg" srcset="https://blog.example.com/media/2026/12/hero.jpg 1x, /media/2026/12/unsynced.jpg 2x">
            <pre><code>&lt;img src="/media/2026/12/hero.jpg"&gt;</code></pre>
            <code><img src="/media/2026/12/hero.jpg"></code>
            """;
        var delivered = MediaUrlRewriter.RewriteHtmlToCloud(html, "/media", "https://blog.example.com", settings, index);

        Assert.Contains($"src=\"{cloudUrl}\"", delivered);
        Assert.Contains($"srcset=\"{cloudUrl} 1x, /media/2026/12/unsynced.jpg 2x\"", delivered);
        Assert.Contains("<code><img src=\"/media/2026/12/hero.jpg\"></code>", delivered);
    }

    [Fact]
    public async Task MissingLocalFallbackRedirects302AndSkipsSvg()
    {
        var settings = TestSettingsFactory.CreateActive();
        var runtime = new CloudMediaRuntimeState();
        runtime.Update(settings, force: true);

        var index = new CloudObjectIndex();
        index.Upsert(new CloudObjectEntry(
            "2026/12/pic.jpg",
            "uploads/2026/12/pic.jpg",
            1,
            CloudMediaIds.SyncStates.Synced,
            LocalExists: false,
            IsExternalImport: false,
            SizeBytes: 500));

        var handler = new MissingLocalFallbackHandler(runtime, index);

        var okCtx = new DefaultHttpContext();
        okCtx.Request.Method = "GET";
        okCtx.Request.Path = "/media/2026/12/pic.jpg";
        var handled = await handler.HandleAsync(okCtx);
        Assert.True(handled.Handled);
        Assert.NotNull(handled.Value);

        var svgCtx = new DefaultHttpContext();
        svgCtx.Request.Method = "GET";
        svgCtx.Request.Path = "/media/2026/12/icon.svg";
        var svgResult = await handler.HandleAsync(svgCtx);
        Assert.False(svgResult.Handled);

        var postCtx = new DefaultHttpContext();
        postCtx.Request.Method = "POST";
        postCtx.Request.Path = "/media/2026/12/pic.jpg";
        Assert.False((await handler.HandleAsync(postCtx)).Handled);
    }

    [Fact]
    public async Task SaveAsyncLocalFallbackInvalidatesStaleCloudMapping()
    {
        await using var fixture = new SqliteTestFixture();
        var local = new FakeLocalFileStore();
        var fakeS3 = new FakeS3ObjectClient();
        var runtime = new CloudMediaRuntimeState();
        runtime.Update(TestSettingsFactory.CreateActive(keepLocal: true, fallbackToLocal: true), force: true);
        var index = new CloudObjectIndex();
        var store = CreateHybridStore(local, runtime, index, fakeS3, fixture);

        using var v1 = new MemoryStream(Encoding.UTF8.GetBytes("v1"));
        Assert.True(await store.TryCreateAsync("2026/12/card.jpg", v1));
        Assert.StartsWith("https://cdn.example.com/", store.PublicUrl("2026/12/card.jpg"));

        // S3 失败触发 SaveAsync 降级覆写本地 -> 旧云端映射必须立即失效，PublicUrl 回落本地新版。
        fakeS3.PutException = new InvalidOperationException("S3 down");
        using var v2 = new MemoryStream(Encoding.UTF8.GetBytes("v2-local-newer"));
        await store.SaveAsync("2026/12/card.jpg", v2);

        Assert.Equal("/media/2026/12/card.jpg", store.PublicUrl("2026/12/card.jpg"));
        Assert.Equal("v2-local-newer", Encoding.UTF8.GetString(local.Files["2026/12/card.jpg"]));
        // 旧映射直接从索引和台账移除，防止后续一致性核验把旧云端对象误恢复为 Synced 并在释放本地时误删新版。
        Assert.False(index.TryGetByLocalPath("2026/12/card.jpg", out _));
        await using var db = fixture.CreateDb();
        Assert.Empty(db.Objects.Where(x => x.LocalPath == "2026/12/card.jpg").ToList());
    }

    [Fact]
    public async Task DuplicateRemoteKeyImportThrowsInsteadOfInfiniteRetryLoop()
    {
        await using var fixture = new SqliteTestFixture();
        var local = new FakeLocalFileStore();
        var fakeS3 = new FakeS3ObjectClient();
        var runtime = new CloudMediaRuntimeState();
        runtime.Update(TestSettingsFactory.CreateActive(), force: true);
        var index = new CloudObjectIndex();
        var store = CreateHybridStore(local, runtime, index, fakeS3, fixture);

        using (BucketImportScope.Begin(new BucketImportContext("ext/dup.jpg", 10, "e1", "image/jpeg")))
        {
            using var s1 = new MemoryStream(Encoding.UTF8.GetBytes("0123456789"));
            Assert.True(await store.TryCreateAsync("2026/12/dup.jpg", s1));
        }

        // 并发再次导入相同 RemoteKey 到不同本地名时，必须抛异常终止而不是返回 false 触发死循环。
        using (BucketImportScope.Begin(new BucketImportContext("ext/dup.jpg", 10, "e1", "image/jpeg")))
        {
            using var s2 = new MemoryStream(Encoding.UTF8.GetBytes("0123456789"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.TryCreateAsync("2026/12/dup-2.jpg", s2));
        }
    }

    [Fact]
    public async Task TryCreateRespectsStreamOffsetAndSupportsNonSeekableDualWrite()
    {
        await using var fixture = new SqliteTestFixture();
        var local = new FakeLocalFileStore();
        var fakeS3 = new FakeS3ObjectClient();
        var runtime = new CloudMediaRuntimeState();
        runtime.Update(TestSettingsFactory.CreateActive(keepLocal: true, versioning: false), force: true);
        var index = new CloudObjectIndex();
        var store = CreateHybridStore(local, runtime, index, fakeS3, fixture);

        // 1. 可 Seek 流从偏移位置 5 开始读取，不能私自归零。
        using var offsetStream = new MemoryStream(Encoding.UTF8.GetBytes("SKIP_PAYLOAD"));
        offsetStream.Position = 5;
        Assert.True(await store.TryCreateAsync("2026/12/offset.txt", offsetStream));
        Assert.Equal("PAYLOAD", Encoding.UTF8.GetString(local.Files["2026/12/offset.txt"]));
        Assert.Equal("PAYLOAD", Encoding.UTF8.GetString(fakeS3.Objects["uploads/2026/12/offset.txt"].Data));

        // 2. 不可 Seek 流双写云端 + 本地副本均完整写入（不能在第二遍读到 EOF）。
        using var nonSeek = new NonSeekableMemoryStream(Encoding.UTF8.GetBytes("STREAM_BODY"));
        Assert.True(await store.TryCreateAsync("2026/12/nonseek.txt", nonSeek));
        Assert.Equal("STREAM_BODY", Encoding.UTF8.GetString(local.Files["2026/12/nonseek.txt"]));
        Assert.Equal("STREAM_BODY", Encoding.UTF8.GetString(fakeS3.Objects["uploads/2026/12/nonseek.txt"].Data));
    }

    private sealed class NonSeekableMemoryStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public override bool CanSeek => false;
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    }

    private static CloudHybridFileStore CreateHybridStore(
        FakeLocalFileStore local,
        CloudMediaRuntimeState runtime,
        CloudObjectIndex index,
        FakeS3ObjectClient s3,
        SqliteTestFixture fixture) =>
        new(
            local,
            runtime,
            index,
            new FakeS3ClientFactory(s3),
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            NullLogger<CloudHybridFileStore>.Instance);

    private sealed class FakeContentTypeRegistry : IContentTypeRegistry
    {
        private readonly ContentTypeDefinition _post = new()
        {
            Name = "post",
            Label = "文章",
            Fields =
            [
                new FieldDefinition { Name = "source_url", Type = FieldTypes.Url, Label = "来源网址" },
                new FieldDefinition { Name = "summary_html", Type = FieldTypes.RichText, Label = "富文本摘要" },
            ],
        };

        public string Name => "content-types";
        public bool IsFrozen => true;
        public IReadOnlyList<ContentTypeDefinition> All => [_post];
        public ContentTypeDefinition? Find(string name) => string.Equals(name, "post", StringComparison.Ordinal) ? _post : null;
        public ContentTypeDefinition Get(string name) => Find(name) ?? throw new KeyNotFoundException(name);
        public void Add(string name, Action<ContentTypeBuilder> configure) => throw new NotSupportedException();
        public void Replace(string name, Action<ContentTypeBuilder> configure) => throw new NotSupportedException();
        public void Modify(string name, Action<ContentTypeBuilder> configure) => throw new NotSupportedException();
    }
}
