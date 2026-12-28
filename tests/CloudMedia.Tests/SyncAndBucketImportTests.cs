using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NetPress.Contents;
using NetPress.Media;
using NetPress.Plugins.CloudMedia.Data;
using NetPress.Plugins.CloudMedia.S3;
using NetPress.Plugins.CloudMedia.Settings;
using NetPress.Plugins.CloudMedia.Storage;
using NetPress.Plugins.CloudMedia.Sync;
using Xunit;

namespace NetPress.Plugins.CloudMedia.Tests;

public sealed class SyncAndBucketImportTests
{
    [Fact]
    public async Task OffloadSpansMultipleSlicesWithSameTimestampPauseResumeRemoveLocalRecallAndBucketReset()
    {
        await using var fixture = new SqliteTestFixture();
        var local = new FakeLocalFileStore();
        var fakeS3 = new FakeS3ObjectClient();
        var runtime = new CloudMediaRuntimeState();
        runtime.Update(TestSettingsFactory.CreateActive(keepLocal: true, versioning: true), force: true);
        var index = new CloudObjectIndex();
        var invalidator = new FakePageCacheInvalidator();
        var jobQueue = new FakeJobQueue();
        var site = new FakeSiteInfo();

        var hybrid = new CloudHybridFileStore(
            local, runtime, index, new FakeS3ClientFactory(fakeS3),
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System, NullLogger<CloudHybridFileStore>.Instance);

        // 构造 22 条媒体（含相同时间戳、含 1 条 .svg 与 1 条带缩略图），验证跨 2 个分片与组合游标不漏不重。
        var mediaItems = new Dictionary<long, MediaItem>();
        var sharedStamp = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        for (long i = 1; i <= 21; i++)
        {
            var path = $"2026/12/item-{i:00}.jpg";
            var bytes = Encoding.UTF8.GetBytes($"photo-bytes-{i}");
            local.Seed(path, bytes);
            var variants = new Dictionary<string, MediaVariant>();
            if (i == 1)
            {
                var thumb = "2026/12/item-01-150x150.jpg";
                local.Seed(thumb, Encoding.UTF8.GetBytes("thumb-1"));
                variants["thumbnail"] = new(thumb, 150, 150, "image/jpeg");
            }

            // 前 5 条故意使用完全相同时间戳，测试 (PublishedAt, Id) 组合游标。
            var stamp = i <= 5 ? sharedStamp : sharedStamp.AddMinutes(i);
            mediaItems[i] = MakeMedia(i, path, "image/jpeg", bytes.Length, variants, stamp);
        }

        local.Seed("2026/12/vector.svg", Encoding.UTF8.GetBytes("<svg/>"));
        mediaItems[22] = MakeMedia(22, "2026/12/vector.svg", "image/svg+xml", 6, [], sharedStamp.AddMinutes(30));

        var fakeMedia = new FakeMediaLibrary(mediaItems, hybrid);
        var fakeContents = new FakeContentStore(mediaItems.Values.ToList());

        await using var db = fixture.CreateDb();
        var browser = new CloudBucketBrowser(runtime, index, new FakeS3ClientFactory(fakeS3), db, fakeMedia);
        var sync = new CloudSyncService(
            db, runtime, index, hybrid, new FakeS3ClientFactory(fakeS3), fakeMedia, fakeContents,
            jobQueue, new FakeDistributedLock(), site, TimeProvider.System,
            NullLogger<CloudSyncService>.Instance, invalidator);

        // 1. 第一分片（20 条）执行后自动入队带新游标的 UniqueKey，暂停后恢复完成第二分片。
        var offloadRun = await sync.StartRunAsync(CloudMediaIds.RunTypes.Offload, null, 1);
        Assert.Single(jobQueue.Enqueued);
        Assert.Equal($"cloud-media:run:{offloadRun.Id}:0", jobQueue.Enqueued[0].Options?.UniqueKey);

        await sync.ExecuteSliceAsync(offloadRun.Id, browser);
        var mid = await db.SyncRuns.AsNoTracking().SingleAsync(r => r.Id == offloadRun.Id);
        Assert.Equal(CloudMediaIds.RunStatuses.Running, mid.Status);
        Assert.Equal(20, mid.ProcessedItems);
        Assert.Equal(2, jobQueue.Enqueued.Count);
        Assert.NotEqual(jobQueue.Enqueued[0].Options?.UniqueKey, jobQueue.Enqueued[1].Options?.UniqueKey);

        // 暂停 -> 恢复 -> 执行第二分片完成全部 22 条（21 上云 + 1 个 SVG 跳过）。
        await sync.PauseRunAsync(offloadRun.Id);
        jobQueue.CompleteUniqueKey(jobQueue.Enqueued[1].Options!.UniqueKey!);
        await sync.ResumeRunAsync(offloadRun.Id);
        await sync.ExecuteSliceAsync(offloadRun.Id, browser);

        var done = await db.SyncRuns.AsNoTracking().SingleAsync(r => r.Id == offloadRun.Id);
        Assert.Equal(CloudMediaIds.RunStatuses.Completed, done.Status);
        Assert.Equal(22, done.ProcessedItems);
        Assert.Equal(21, done.SucceededItems);
        Assert.Equal(1, done.SkippedItems);
        Assert.Equal(22, await db.Objects.CountAsync()); // 21 原件 + 1 缩略图
        Assert.Contains("contents", invalidator.InvalidatedTags);

        // 2. 释放本地安全校验：HeadObject 大小不匹配时拒绝删除本地。
        fakeS3.HeadOverride = _ => new S3HeadResult(true, 999999, "bad", "image/jpeg", DateTimeOffset.UtcNow);
        var badRemoveRun = await sync.StartRunAsync(CloudMediaIds.RunTypes.RemoveLocal, null, 1);
        await sync.ExecuteSliceAsync(badRemoveRun.Id, browser);
        await sync.ExecuteSliceAsync(badRemoveRun.Id, browser);
        Assert.True(local.Files.ContainsKey("2026/12/item-01.jpg"));
        Assert.True(await db.SyncErrors.AnyAsync(e => e.ErrorCode == "remove_local_failed"));

        // 3. 恢复正常 HeadObject，验证按 ErrorCode 重试 remove_local_failed 执行真实释放本地。
        fakeS3.HeadOverride = null;
        var (retried, retryOk, retryFail) = await sync.RetryErrorsAsync(null, browser, 1);
        Assert.True(retried > 0);
        Assert.Equal(retried, retryOk);
        Assert.Equal(0, retryFail);
        Assert.False(local.Files.ContainsKey("2026/12/item-01.jpg"));
        Assert.True(await sync.HasCloudOnlyObjectsAsync());

        // 4. Recall 拉回本地（跨 2 片），完成后可安全重置旧桶映射。
        var recallRun = await sync.StartRunAsync(CloudMediaIds.RunTypes.Recall, null, 1);
        await sync.ExecuteSliceAsync(recallRun.Id, browser);
        await sync.ExecuteSliceAsync(recallRun.Id, browser);
        Assert.True(local.Files.ContainsKey("2026/12/item-01.jpg"));
        Assert.False(await sync.HasCloudOnlyObjectsAsync());

        // 5. 切桶重置：清除旧桶映射与内存索引，并关闭旧桶遗留 remote_delete_failed 错误。
        db.SyncErrors.Add(new SyncErrorRow
        {
            RunId = 0,
            TargetPath = "uploads/old-deleted.jpg",
            ErrorCode = "remote_delete_failed",
            ErrorMessage = "old error",
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        await sync.ResetMappingsForBucketSwitchAsync();
        Assert.Equal(0, await db.Objects.CountAsync());
        Assert.Equal(0, index.Count);
        Assert.False(await db.SyncErrors.AnyAsync(e => !e.Resolved && e.ErrorCode == "remote_delete_failed"));
    }

    [Fact]
    public async Task OffloadWithoutVersioningRefusesToOverwriteExistingS3ObjectAndKeepLocalFalseDeletesAfterDbCommit()
    {
        await using var fixture = new SqliteTestFixture();
        var local = new FakeLocalFileStore();
        var fakeS3 = new FakeS3ObjectClient();
        // 共享桶已存在同名 Key。
        fakeS3.Seed("uploads/2026/12/conflict.jpg", Encoding.UTF8.GetBytes("EXISTING-BUCKET-DATA"));

        var runtime = new CloudMediaRuntimeState();
        runtime.Update(TestSettingsFactory.CreateActive(keepLocal: false, versioning: false), force: true);
        var index = new CloudObjectIndex();

        var hybrid = new CloudHybridFileStore(
            local, runtime, index, new FakeS3ClientFactory(fakeS3),
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System, NullLogger<CloudHybridFileStore>.Instance);

        local.Seed("2026/12/conflict.jpg", Encoding.UTF8.GetBytes("NEW-LOCAL-DATA"));
        local.Seed("2026/12/clean.jpg", Encoding.UTF8.GetBytes("CLEAN-LOCAL-DATA"));

        var mediaItems = new Dictionary<long, MediaItem>
        {
            [1] = MakeMedia(1, "2026/12/conflict.jpg", "image/jpeg", 14, [], DateTimeOffset.UtcNow),
            [2] = MakeMedia(2, "2026/12/clean.jpg", "image/jpeg", 16, [], DateTimeOffset.UtcNow.AddSeconds(1)),
        };

        await using var db = fixture.CreateDb();
        var fakeMedia = new FakeMediaLibrary(mediaItems, hybrid);
        var sync = new CloudSyncService(
            db, runtime, index, hybrid, new FakeS3ClientFactory(fakeS3), fakeMedia,
            new FakeContentStore(mediaItems.Values.ToList()),
            new FakeJobQueue(), new FakeDistributedLock(), new FakeSiteInfo(),
            TimeProvider.System, NullLogger<CloudSyncService>.Instance);

        // 1. 冲突 Key 绝不能覆盖原桶文件，且本地文件完好。
        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.OffloadSingleMediaAsync(1));
        Assert.Equal("EXISTING-BUCKET-DATA", Encoding.UTF8.GetString(fakeS3.Objects["uploads/2026/12/conflict.jpg"].Data));
        Assert.True(local.Files.ContainsKey("2026/12/conflict.jpg"));

        // 2. 无冲突文件落库成功后再删除本地副本。
        var (uploaded, _) = await sync.OffloadSingleMediaAsync(2);
        Assert.Equal(1, uploaded);
        Assert.False(local.Files.ContainsKey("2026/12/clean.jpg"));
        var row = await db.Objects.AsNoTracking().SingleAsync(x => x.LocalPath == "2026/12/clean.jpg");
        Assert.False(row.LocalExists);
    }

    [Fact]
    public async Task DisabledDeliveryBlocksCloudOnlyOperationsAndEnqueueFailureCompensatesRunStatus()
    {
        await using var fixture = new SqliteTestFixture();
        var local = new FakeLocalFileStore();
        var fakeS3 = new FakeS3ObjectClient();
        var runtime = new CloudMediaRuntimeState();
        var disabled = TestSettingsFactory.CreateActive(keepLocal: false);
        disabled.Enabled = false;
        runtime.Update(disabled, force: true);

        var index = new CloudObjectIndex();
        var hybrid = new CloudHybridFileStore(
            local, runtime, index, new FakeS3ClientFactory(fakeS3),
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System, NullLogger<CloudHybridFileStore>.Instance);

        var jobQueue = new FakeJobQueue();
        await using var db = fixture.CreateDb();
        var fakeMedia = new FakeMediaLibrary(new Dictionary<long, MediaItem>(), hybrid);
        var sync = new CloudSyncService(
            db, runtime, index, hybrid, new FakeS3ClientFactory(fakeS3), fakeMedia,
            new FakeContentStore([]), jobQueue, new FakeDistributedLock(), new FakeSiteInfo(),
            TimeProvider.System, NullLogger<CloudSyncService>.Instance);

        // 总开关关闭时禁止产生仅云端对象的操作。
        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.StartRunAsync(CloudMediaIds.RunTypes.RemoveLocal, null, 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.StartRunAsync(CloudMediaIds.RunTypes.BucketImport, ["a.jpg"], 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.StartRunAsync(CloudMediaIds.RunTypes.Offload, null, 1));

        // 开启后若入队抛异常，run 必须被补偿为 Failed，不能永久卡在 Running 阻断后续任务。
        runtime.Update(TestSettingsFactory.CreateActive(keepLocal: true), force: true);
        jobQueue.EnqueueException = new InvalidOperationException("Queue unavailable");
        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.StartRunAsync(CloudMediaIds.RunTypes.Verify, null, 1));

        var failedRun = await db.SyncRuns.AsNoTracking().SingleAsync();
        Assert.Equal(CloudMediaIds.RunStatuses.Failed, failedRun.Status);
        Assert.False(await sync.HasActiveRunAsync());

        // 中文对象键的 PayloadJson 须以原生 UTF-8 落库，不转义为 \uXXXX。
        jobQueue.EnqueueException = null;
        var cnRun = await sync.StartRunAsync(CloudMediaIds.RunTypes.BucketImport, ["中文目录/封面.jpg"], 1);
        var cnRunRow = await db.SyncRuns.AsNoTracking().SingleAsync(r => r.Id == cnRun.Id);
        Assert.Contains("中文目录/封面.jpg", cnRunRow.PayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u4E2D", cnRunRow.PayloadJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BucketZeroCopyImportWorksWhenAutoOffloadIsOffAndOnlyBindsOriginalOnce()
    {
        await using var fixture = new SqliteTestFixture();
        var local = new FakeLocalFileStore();
        var fakeS3 = new FakeS3ObjectClient();
        var externalBytes = Encoding.UTF8.GetBytes("high-res-image-data");
        fakeS3.Seed("raw/2026/cover.jpg", externalBytes, "image/jpeg");

        var runtime = new CloudMediaRuntimeState();
        runtime.Update(TestSettingsFactory.CreateActive(keepLocal: false, autoOffload: false), force: true);
        var index = new CloudObjectIndex();

        var hybrid = new CloudHybridFileStore(
            local, runtime, index, new FakeS3ClientFactory(fakeS3),
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System, NullLogger<CloudHybridFileStore>.Instance);

        var fakeMedia = new FakeMediaLibrary(new Dictionary<long, MediaItem>(), hybrid, generateVariantOnUpload: true);
        await using var db = fixture.CreateDb();
        var browser = new CloudBucketBrowser(runtime, index, new FakeS3ClientFactory(fakeS3), db, fakeMedia);

        var browse = await browser.ListAsync("raw/2026/", null, untrackedOnly: true, pageSize: 20);
        Assert.Single(browse.Objects);
        Assert.True(browse.Objects[0].CanImport);

        var imported = await browser.ImportSingleAsync("raw/2026/cover.jpg", authorId: 7);

        Assert.Equal(0, fakeS3.PutCalls);
        Assert.True(index.TryGetByLocalPath(imported.Path, out var origEntry));
        Assert.Equal("raw/2026/cover.jpg", origEntry.RemoteKey);
        Assert.True(origEntry.IsExternalImport);

        var thumbPath = imported.Variants["thumbnail"].Path;
        Assert.True(local.Files.ContainsKey(thumbPath));
        Assert.False(index.ContainsLocalPath(thumbPath));
    }

    private static MediaItem MakeMedia(
        long id,
        string path,
        string mime,
        long size,
        Dictionary<string, MediaVariant> variants,
        DateTimeOffset createdAt) => new()
    {
        Id = id,
        Uid = Guid.NewGuid(),
        Title = Path.GetFileNameWithoutExtension(path),
        FileName = Path.GetFileName(path),
        Storage = "local",
        Path = path,
        MimeType = mime,
        Size = size,
        Sha256 = "0000",
        Variants = variants,
        Url = "/media/" + path,
        CreatedAt = createdAt,
    };

    private sealed class FakeMediaLibrary(
        Dictionary<long, MediaItem> store,
        CloudHybridFileStore fileStore,
        bool generateVariantOnUpload = false) : IMediaLibrary
    {
        private long _nextId = 500;

        public async Task<MediaSaveResult> UploadAsync(MediaUpload upload, CancellationToken cancellationToken = default)
        {
            // 模拟宿主 MediaLibrary.UploadAsync 将入参流缓冲成 MemoryStream 后再调用 TryCreateAsync。
            using var buffered = new MemoryStream();
            await upload.Content.CopyToAsync(buffered, cancellationToken);
            buffered.Position = 0;

            var id = _nextId++;
            var path = $"2026/12/{upload.FileName}";
            var created = await fileStore.TryCreateAsync(path, buffered, cancellationToken);
            if (!created)
            {
                path = $"2026/12/2-{upload.FileName}";
                buffered.Position = 0;
                await fileStore.TryCreateAsync(path, buffered, cancellationToken);
            }

            var variants = new Dictionary<string, MediaVariant>(StringComparer.Ordinal);
            if (generateVariantOnUpload)
            {
                var thumbPath = $"2026/12/{Path.GetFileNameWithoutExtension(upload.FileName)}-150x150.jpg";
                using var thumbStream = new MemoryStream(Encoding.UTF8.GetBytes("generated-thumb"));
                await fileStore.TryCreateAsync(thumbPath, thumbStream, cancellationToken);
                variants["thumbnail"] = new MediaVariant(thumbPath, 150, 150, "image/jpeg");
            }

            var item = new MediaItem
            {
                Id = id,
                Uid = Guid.NewGuid(),
                Title = upload.Title ?? Path.GetFileNameWithoutExtension(upload.FileName),
                FileName = upload.FileName,
                Storage = "local",
                Path = path,
                MimeType = upload.ContentType ?? "image/jpeg",
                Size = buffered.Length,
                Sha256 = "abcd",
                Variants = variants,
                Url = fileStore.PublicUrl(path),
                CreatedAt = DateTimeOffset.UtcNow,
            };
            store[id] = item;
            return MediaSaveResult.Saved(item);
        }

        public Task<MediaItem?> GetAsync(long id, CancellationToken cancellationToken = default) =>
            Task.FromResult(store.GetValueOrDefault(id));

        public Task<IReadOnlyDictionary<long, MediaItem>> ForIdsAsync(IReadOnlyList<long> ids, CancellationToken cancellationToken = default)
        {
            var dict = new Dictionary<long, MediaItem>();
            foreach (var id in ids)
            {
                if (store.TryGetValue(id, out var item)) dict[id] = item;
            }
            return Task.FromResult<IReadOnlyDictionary<long, MediaItem>>(dict);
        }

        public Task<MediaPage> QueryAsync(MediaQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(new MediaPage([.. store.Values.Take(query.PageSize)], query.Page, query.PageSize, store.Count));

        public Task<MediaItem> UpdateAsync(long id, string? title = null, string? alt = null, string? caption = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> DeleteAsync(long id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public string UrlFor(MediaItem item, string? size = null) => item.Url;
        public Task<MediaItem?> RegenerateAsync(long id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<MediaMonth>> MonthsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MediaMonth>>([]);
        public Task<MediaItem> AttachAsync(long id, long? contentId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<MediaItem> EditImageAsync(long id, ImageEdit edit, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<MediaItem> RestoreOriginalAsync(long id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class FakeContentStore(List<MediaItem> media) : IContentStore
    {
        public Task<ContentPage> QueryAsync(ContentQuery query, CancellationToken cancellationToken = default)
        {
            var ordered = media
                .Select(static m => new Content
                {
                    Id = m.Id,
                    Uid = m.Uid,
                    Type = MediaContentType.Name,
                    Status = ContentStatus.Published,
                    Slug = m.FileName,
                    Title = m.Title,
                    Locale = "zh-CN",
                    PublishedAt = m.CreatedAt,
                    CreatedAt = m.CreatedAt,
                    UpdatedAt = m.CreatedAt,
                    Version = 1,
                })
                .OrderBy(static c => c.PublishedAt)
                .ThenBy(static c => c.Id)
                .ToList();

            if (query.PublishedAfterCursor is { } cur)
            {
                ordered = ordered.Where(c =>
                    (c.PublishedAt ?? c.CreatedAt) > cur.PublishedAt
                    || ((c.PublishedAt ?? c.CreatedAt) == cur.PublishedAt && c.Id > cur.Id)).ToList();
            }

            var slice = ordered.Take(query.PageSize).ToList();
            return Task.FromResult(new ContentPage(slice, 1, query.PageSize, ordered.Count));
        }

        public Task<Content?> GetAsync(long id, CancellationToken cancellationToken = default) => Task.FromResult<Content?>(null);
        public Task<Content?> FindAsync(string type, string slug, CancellationToken cancellationToken = default) => Task.FromResult<Content?>(null);
        public Task<ContentSaveResult> SaveAsync(ContentDraft draft, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyDictionary<string, int>> CountByStatusAsync(ContentQuery query, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> DeleteAsync(long id, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<Revision>> RevisionsAsync(long contentId, bool includeAutosaves = false, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<Revision?> GetRevisionAsync(long revisionId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ContentSaveResult> RestoreAsync(long contentId, long revisionId, int version, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<Revision> AutosaveAsync(ContentDraft draft, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<Content?> FindBySlugHistoryAsync(IReadOnlyList<string> types, string slug, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
