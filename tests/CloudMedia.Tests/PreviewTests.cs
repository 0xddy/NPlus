using System.Text;
using NetPress.Plugins.CloudMedia.Settings;
using NetPress.Plugins.CloudMedia.Sync;
using Xunit;

namespace NetPress.Plugins.CloudMedia.Tests;

public sealed class PreviewTests
{
    [Theory]
    [InlineData("uploads/a.png", "Image", "image/png", false)]
    [InlineData("uploads/photo.JPG", "Image", "image/jpeg", false)]
    [InlineData("uploads/icon.svg", "Image", "image/svg+xml", false)]
    [InlineData("notes/readme.txt", "Text", "text/plain; charset=utf-8", false)]
    [InlineData("data/config.json", "Text", "application/json; charset=utf-8", true)]
    [InlineData("audio/clip.wav", "Audio", "audio/wav", false)]
    [InlineData("video/demo.mp4", "Video", "video/mp4", false)]
    [InlineData("archive/backup.zip", "None", "application/octet-stream", false)]
    public void ClassifiesCommonFileExtensions(string key, string expectedKind, string expectedMime, bool expectedJson)
    {
        var desc = CloudObjectPreviewer.Classify(key);
        Assert.Equal(expectedKind, desc.Kind.ToString());
        Assert.Equal(expectedMime, desc.ContentType);
        Assert.Equal(expectedJson, desc.IsJson);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("uploads/")]
    [InlineData("../secret.txt")]
    [InlineData("uploads/../secret.txt")]
    public void RejectsInvalidPreviewKeys(string badKey)
    {
        Assert.Throws<ArgumentException>(() => CloudObjectPreviewer.ValidateKey(badKey));
    }

    [Fact]
    public async Task ReadsTextPreviewStripsBomAndTruncatesCleanlyOnUtf8Boundary()
    {
        var runtime = new CloudMediaRuntimeState();
        runtime.Update(TestSettingsFactory.CreateActive());
        var fakeS3 = new FakeS3ObjectClient();
        var previewer = new CloudObjectPreviewer(runtime, new FakeS3ClientFactory(fakeS3));

        // 带 UTF-8 BOM 的短文本。
        var shortBytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("{\"ok\":true}")).ToArray();
        fakeS3.Seed("docs/sample.json", shortBytes, "application/json");

        var shortPreview = await previewer.ReadTextAsync("docs/sample.json");
        Assert.Equal("{\"ok\":true}", shortPreview.Text);
        Assert.True(shortPreview.IsJson);
        Assert.False(shortPreview.Truncated);
        Assert.Equal("https://cdn.example.com/docs/sample.json", shortPreview.PublicUrl);

        // 超过 256 KB 的中文多字节文本（每个汉字 3 字节），截断后不应出现 U+FFFD 乱码。
        var longText = string.Concat(Enumerable.Repeat("云存储预览测试", 20_000));
        var longBytes = Encoding.UTF8.GetBytes(longText);
        Assert.True(longBytes.Length > CloudObjectPreviewer.MaxTextPreviewBytes);
        fakeS3.Seed("logs/large.txt", longBytes, "text/plain");

        var longPreview = await previewer.ReadTextAsync("logs/large.txt");
        Assert.True(longPreview.Truncated);
        Assert.Equal(longBytes.Length, longPreview.SizeBytes);
        Assert.True(longPreview.PreviewBytes <= CloudObjectPreviewer.MaxTextPreviewBytes);
        Assert.DoesNotContain('\uFFFD', longPreview.Text);
        Assert.Equal(0, fakeS3.HeadCalls);
        Assert.Equal(2, fakeS3.ReadCalls);
    }

    [Fact]
    public void ParsesContentRangeTotalLengthCleanly()
    {
        Assert.True(S3.AwsS3ObjectClient.TryParseContentRangeTotal("bytes 0-262144/1048576", out var total));
        Assert.Equal(1048576, total);
        Assert.False(S3.AwsS3ObjectClient.TryParseContentRangeTotal("bytes 0-10/*", out _));
        Assert.False(S3.AwsS3ObjectClient.TryParseContentRangeTotal(null, out _));
    }

    [Fact]
    public async Task BinaryPreviewStreamsImageAndEnforcesMaxSizeAndMissingFile()
    {
        var runtime = new CloudMediaRuntimeState();
        runtime.Update(TestSettingsFactory.CreateActive());
        var fakeS3 = new FakeS3ObjectClient();
        var previewer = new CloudObjectPreviewer(runtime, new FakeS3ClientFactory(fakeS3));

        fakeS3.Seed("img/pic.png", [137, 80, 78, 71], "image/png");
        var bin = await previewer.OpenBinaryAsync("img/pic.png");
        await using (bin.Content)
        {
            Assert.Equal("image/png", bin.ContentType);
            Assert.Equal(4, bin.SizeBytes);
        }
        Assert.Equal(0, fakeS3.HeadCalls);
        Assert.Equal(1, fakeS3.ReadCalls);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => previewer.OpenBinaryAsync("img/missing.png"));
        await Assert.ThrowsAsync<ArgumentException>(() => previewer.OpenBinaryAsync("archive/file.zip"));

        // 超过 25 MB 预览上限时拒绝代理读取
        fakeS3.HeadOverride = key => key == "video/huge.mp4"
            ? new S3.S3HeadResult(true, CloudObjectPreviewer.MaxBinaryPreviewBytes + 1, "etag", "video/mp4", DateTimeOffset.UtcNow)
            : null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => previewer.OpenBinaryAsync("video/huge.mp4"));
    }
}
