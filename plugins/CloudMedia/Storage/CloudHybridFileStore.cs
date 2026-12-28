using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NetPress.Caching;
using NetPress.Data;
using NetPress.Media;
using NetPress.Plugins.CloudMedia.Data;
using NetPress.Plugins.CloudMedia.S3;
using NetPress.Plugins.CloudMedia.Settings;

namespace NetPress.Plugins.CloudMedia.Storage;

/// <summary>
/// 包装宿主原 LocalFileStore 的混合代理（Name 固定为 "local"）：
/// 保持 media_files.Storage="local" 不变，卸载零崩溃；site-fonts/ 与 .svg 严格直通本地。
/// </summary>
internal sealed class CloudHybridFileStore : IAtomicFileStore
{
    private enum InsertOutcome { Inserted, LocalPathConflict, RemoteKeyConflict }

    private readonly IFileStore _local;
    private readonly CloudMediaRuntimeState _runtime;
    private readonly CloudObjectIndex _index;
    private readonly IS3ClientFactory _s3Factory;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _clock;
    private readonly ILogger<CloudHybridFileStore> _logger;

    public CloudHybridFileStore(
        IFileStore local,
        CloudMediaRuntimeState runtime,
        CloudObjectIndex index,
        IS3ClientFactory s3Factory,
        IServiceScopeFactory scopeFactory,
        TimeProvider clock,
        ILogger<CloudHybridFileStore> logger)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(s3Factory);
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _local = local;
        _runtime = runtime;
        _index = index;
        _s3Factory = s3Factory;
        _scopeFactory = scopeFactory;
        _clock = clock;
        _logger = logger;
    }

    public string Name => "local";

    public IFileStore InnerLocal => _local;

    public string PublicUrl(string path)
    {
        var normalized = CloudKeyBuilder.NormalizeLocalPath(path);
        if (CloudKeyBuilder.IsLocalOnlyPath(normalized))
        {
            return _local.PublicUrl(normalized);
        }

        var settings = _runtime.Current;
        if (!settings.IsActiveDelivery)
        {
            return _local.PublicUrl(normalized);
        }

        if (_index.TryGetByLocalPath(normalized, out var entry) && entry.IsSynced)
        {
            return CloudKeyBuilder.BuildPublicUrl(settings.PublicBaseUrl, entry.RemoteKey);
        }

        return _local.PublicUrl(normalized);
    }

    public async Task<bool> TryCreateAsync(string path, Stream content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var normalized = CloudKeyBuilder.NormalizeLocalPath(path);
        var initialPos = content.CanSeek ? content.Position : 0L;

        if (CloudKeyBuilder.IsLocalOnlyPath(normalized))
        {
            return await TryCreateLocalAsync(normalized, content, cancellationToken).ConfigureAwait(false);
        }

        if (!_index.TryReserveCreate(normalized))
        {
            return false;
        }

        MemoryStream? replayBuffer = null;
        try
        {
            // 全局路径唯一性保护：覆盖开启/关闭自动上云与导入模式，防止覆盖已有本地或仅云端对象。
            if (await _local.ExistsAsync(normalized, cancellationToken).ConfigureAwait(false)
                || _index.ContainsLocalPath(normalized)
                || await ExistsInDbAsync(normalized, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            var settings = _runtime.Current;

            // 分支 A：外部桶零拷贝导入上下文（优先于「新上传自动上云」开关判断，且一次性消费）。
            var importCtx = BucketImportScope.Current;
            if (importCtx is not null && settings.IsActiveDelivery && importCtx.TryConsumeForOriginal())
            {
                try
                {
                    var now = _clock.GetUtcNow().UtcDateTime;
                    var actualSize = content.CanSeek ? Math.Max(0L, content.Length - initialPos) : importCtx.SizeBytes;
                    var row = new CloudObjectRow
                    {
                        LocalPath = normalized,
                        MediaId = null,
                        Role = CloudMediaIds.Roles.Original,
                        Provider = settings.Provider,
                        Bucket = settings.Bucket,
                        RemoteKey = importCtx.SourceRemoteKey,
                        RemoteKeyHash = CloudKeyBuilder.ComputeRemoteKeyHash(importCtx.SourceRemoteKey),
                        ETag = importCtx.ETag,
                        SizeBytes = actualSize > 0 ? actualSize : importCtx.SizeBytes,
                        MimeType = string.IsNullOrWhiteSpace(importCtx.ContentType)
                            ? CloudKeyBuilder.ResolveContentHeaders(normalized).ContentType
                            : importCtx.ContentType,
                        SyncState = CloudMediaIds.SyncStates.Synced,
                        LocalExists = false,
                        IsExternalImport = true,
                        SyncedAt = now,
                        VerifiedAt = now,
                        UpdatedAt = now,
                    };

                    var outcome = await TryInsertObjectRowAsync(row, cancellationToken).ConfigureAwait(false);
                    if (outcome == InsertOutcome.RemoteKeyConflict)
                    {
                        // 并发导入同一 RemoteKey：明确终止，严禁返回 false 让宿主无上限递增文件名死循环。
                        throw new InvalidOperationException($"云端对象「{importCtx.SourceRemoteKey}」已登记在媒体库中，请勿重复导入。");
                    }

                    if (outcome == InsertOutcome.LocalPathConflict)
                    {
                        importCtx.ReleaseConsumption();
                        return false;
                    }

                    _index.Upsert(ToEntry(row));
                    return true;
                }
                catch
                {
                    importCtx.ReleaseConsumption();
                    throw;
                }
            }

            // 分支 B：未启用自动上云（或交付未开启/连接未配全），且前面已确认无仅云端路径冲突 -> 写本地。
            if (!settings.IsActiveOffload)
            {
                RestorePosition(content, initialPos);
                return await TryCreateLocalAsync(normalized, content, cancellationToken).ConfigureAwait(false);
            }

            // 分支 C：常规新上传 -> 写云端（并按需写本地副本）。
            // 若调用方传入不可 Seek 流且需要多次读取（保留本地 / 降级回写 / 条件降级），先在内存中缓冲一次。
            Stream effectiveStream = content;
            var effectiveStart = initialPos;
            var mayNeedReplay = settings.KeepLocalCopy || settings.FallbackToLocalOnError || settings.SupportsConditionalPut;
            if (!content.CanSeek && mayNeedReplay)
            {
                replayBuffer = new MemoryStream();
                await content.CopyToAsync(replayBuffer, cancellationToken).ConfigureAwait(false);
                replayBuffer.Position = 0;
                effectiveStream = replayBuffer;
                effectiveStart = 0;
            }

            var remoteKey = CloudKeyBuilder.BuildRemoteKey(normalized, settings, _clock);
            var (mimeType, disposition) = CloudKeyBuilder.ResolveContentHeaders(normalized);
            var client = _s3Factory.GetActiveClient(settings);

            S3PutResult putResult;
            try
            {
                RestorePosition(effectiveStream, effectiveStart);
                putResult = await client.PutAsync(
                    remoteKey,
                    effectiveStream,
                    new S3PutOptions(mimeType, settings.CacheControl, disposition, ConditionalCreate: true),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && settings.FallbackToLocalOnError)
            {
                _logger.LogWarning(ex, "云存储写入失败，已按配置自动降级写入本地：{Path}", normalized);
                RestorePosition(effectiveStream, effectiveStart);
                return await TryCreateLocalAsync(normalized, effectiveStream, cancellationToken).ConfigureAwait(false);
            }

            if (!putResult.Created)
            {
                return false;
            }

            var localExists = false;
            if (settings.KeepLocalCopy)
            {
                try
                {
                    RestorePosition(effectiveStream, effectiveStart);
                    localExists = await TryCreateLocalAsync(normalized, effectiveStream, cancellationToken).ConfigureAwait(false);
                    if (!localExists)
                    {
                        await SafeDeleteRemoteAsync(client, remoteKey).ConfigureAwait(false);
                        return false;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "云端上传已成功，但写入本地副本失败（将标记仅云端）：{Path}", normalized);
                    localExists = false;
                }
            }

            var utcNow = _clock.GetUtcNow().UtcDateTime;
            var contentSize = putResult.SizeBytes > 0
                ? putResult.SizeBytes
                : (effectiveStream.CanSeek ? Math.Max(0L, effectiveStream.Length - effectiveStart) : 0L);

            var newRow = new CloudObjectRow
            {
                LocalPath = normalized,
                MediaId = null,
                Role = CloudMediaIds.Roles.Unknown,
                Provider = settings.Provider,
                Bucket = settings.Bucket,
                RemoteKey = remoteKey,
                RemoteKeyHash = CloudKeyBuilder.ComputeRemoteKeyHash(remoteKey),
                ETag = putResult.ETag,
                SizeBytes = contentSize,
                MimeType = mimeType,
                SyncState = CloudMediaIds.SyncStates.Synced,
                LocalExists = localExists,
                IsExternalImport = false,
                SyncedAt = utcNow,
                VerifiedAt = utcNow,
                UpdatedAt = utcNow,
            };

            if (await TryInsertObjectRowAsync(newRow, cancellationToken).ConfigureAwait(false) != InsertOutcome.Inserted)
            {
                await SafeDeleteRemoteAsync(client, remoteKey).ConfigureAwait(false);
                if (localExists)
                {
                    await SafeDeleteLocalAsync(normalized).ConfigureAwait(false);
                }

                return false;
            }

            _index.Upsert(ToEntry(newRow));
            return true;
        }
        finally
        {
            replayBuffer?.Dispose();
            _index.ReleaseCreate(normalized);
        }
    }

    public async Task SaveAsync(string path, Stream content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var normalized = CloudKeyBuilder.NormalizeLocalPath(path);
        var initialPos = content.CanSeek ? content.Position : 0L;

        if (CloudKeyBuilder.IsLocalOnlyPath(normalized))
        {
            await _local.SaveAsync(normalized, content, cancellationToken).ConfigureAwait(false);
            return;
        }

        var settings = _runtime.Current;
        if (!settings.IsActiveOffload)
        {
            await _local.SaveAsync(normalized, content, cancellationToken).ConfigureAwait(false);
            // 本地已覆盖为新版，必须失效旧云端映射，防止前台继续吐旧云图或 RemoveLocal 误删本地新版。
            await InvalidateMappingAfterLocalOverwriteAsync(normalized, cancellationToken).ConfigureAwait(false);
            return;
        }

        MemoryStream? replayBuffer = null;
        try
        {
            Stream effectiveStream = content;
            var effectiveStart = initialPos;
            if (!content.CanSeek && (settings.KeepLocalCopy || settings.FallbackToLocalOnError))
            {
                replayBuffer = new MemoryStream();
                await content.CopyToAsync(replayBuffer, cancellationToken).ConfigureAwait(false);
                replayBuffer.Position = 0;
                effectiveStream = replayBuffer;
                effectiveStart = 0;
            }

            var existingRow = await FindObjectRowAsync(normalized, cancellationToken).ConfigureAwait(false);
            var previousKey = existingRow?.RemoteKey;
            var previousIsExternal = existingRow?.IsExternalImport == true;

            var remoteKey = CloudKeyBuilder.BuildRemoteKey(normalized, settings, _clock);
            var (mimeType, disposition) = CloudKeyBuilder.ResolveContentHeaders(normalized);
            var client = _s3Factory.GetActiveClient(settings);

            S3PutResult putResult;
            try
            {
                RestorePosition(effectiveStream, effectiveStart);
                putResult = await client.PutAsync(
                    remoteKey,
                    effectiveStream,
                    new S3PutOptions(mimeType, settings.CacheControl, disposition, ConditionalCreate: false),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && settings.FallbackToLocalOnError)
            {
                _logger.LogWarning(ex, "覆盖写入云存储失败，自动降级覆盖本地并失效旧云端映射：{Path}", normalized);
                RestorePosition(effectiveStream, effectiveStart);
                await _local.SaveAsync(normalized, effectiveStream, cancellationToken).ConfigureAwait(false);
                await InvalidateMappingAfterLocalOverwriteAsync(normalized, cancellationToken).ConfigureAwait(false);
                return;
            }

            var localExists = false;
            if (settings.KeepLocalCopy)
            {
                try
                {
                    RestorePosition(effectiveStream, effectiveStart);
                    await _local.SaveAsync(normalized, effectiveStream, cancellationToken).ConfigureAwait(false);
                    localExists = true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "覆盖写入云端已成功，但同步覆盖本地副本失败，尝试删除旧本地副本防读脏数据：{Path}", normalized);
                    await SafeDeleteLocalAsync(normalized).ConfigureAwait(false);
                    localExists = false;
                }
            }
            else if (existingRow?.LocalExists == true || await _local.ExistsAsync(normalized, cancellationToken).ConfigureAwait(false))
            {
                await SafeDeleteLocalAsync(normalized).ConfigureAwait(false);
                localExists = false;
            }

            var utcNow = _clock.GetUtcNow().UtcDateTime;
            var size = putResult.SizeBytes > 0
                ? putResult.SizeBytes
                : (effectiveStream.CanSeek ? Math.Max(0L, effectiveStream.Length - effectiveStart) : 0L);

            var mediaId = await UpsertAfterSaveAsync(
                normalized,
                settings,
                remoteKey,
                putResult.ETag,
                size,
                mimeType,
                localExists,
                utcNow,
                cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrEmpty(previousKey)
                && !string.Equals(previousKey, remoteKey, StringComparison.Ordinal)
                && !(previousIsExternal && settings.ProtectExternalObjectsOnDelete))
            {
                await SafeDeleteRemoteAsync(client, previousKey).ConfigureAwait(false);
            }

            if (mediaId is { } id)
            {
                await InvalidateMediaCacheTagAsync(id, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            replayBuffer?.Dispose();
        }
    }

    public async Task<Stream?> OpenReadAsync(string path, CancellationToken cancellationToken = default)
    {
        var normalized = CloudKeyBuilder.NormalizeLocalPath(path);
        var localStream = await _local.OpenReadAsync(normalized, cancellationToken).ConfigureAwait(false);
        if (localStream is not null || CloudKeyBuilder.IsLocalOnlyPath(normalized))
        {
            return localStream;
        }

        var settings = _runtime.Current;
        if (!settings.HasConnectionConfigured)
        {
            return null;
        }

        string? remoteKey = null;
        if (_index.TryGetByLocalPath(normalized, out var entry) && entry.IsSynced)
        {
            remoteKey = entry.RemoteKey;
        }
        else
        {
            var row = await FindObjectRowAsync(normalized, cancellationToken).ConfigureAwait(false);
            if (row is not null && string.Equals(row.SyncState, CloudMediaIds.SyncStates.Synced, StringComparison.Ordinal))
            {
                _index.Upsert(ToEntry(row));
                remoteKey = row.RemoteKey;
            }
        }

        if (string.IsNullOrEmpty(remoteKey))
        {
            return null;
        }

        var client = _s3Factory.GetActiveClient(settings);
        return await client.OpenReadAsync(remoteKey, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> ExistsAsync(string path, CancellationToken cancellationToken = default)
    {
        var normalized = CloudKeyBuilder.NormalizeLocalPath(path);
        if (await _local.ExistsAsync(normalized, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        if (CloudKeyBuilder.IsLocalOnlyPath(normalized))
        {
            return false;
        }

        if (_index.TryGetByLocalPath(normalized, out var entry) && entry.IsSynced)
        {
            return true;
        }

        return await ExistsInDbAsync(normalized, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string path, CancellationToken cancellationToken = default)
    {
        var normalized = CloudKeyBuilder.NormalizeLocalPath(path);
        await SafeDeleteLocalAsync(normalized).ConfigureAwait(false);

        if (CloudKeyBuilder.IsLocalOnlyPath(normalized))
        {
            return;
        }

        CloudObjectRow? row;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CloudMediaDbContext>();
            row = await db.Objects.SingleOrDefaultAsync(x => x.LocalPath == normalized, cancellationToken).ConfigureAwait(false);
            if (row is not null)
            {
                db.Objects.Remove(row);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        _index.Remove(normalized);

        if (row is null)
        {
            return;
        }

        var settings = _runtime.Current;

        // 外部导入原件保护始终最高优先级（含回滚场景），绝不误删外部共享桶文件。
        if (row.IsExternalImport && settings.ProtectExternalObjectsOnDelete)
        {
            return;
        }

        // 仅当记录属于当前激活桶时才删远端，杜绝错删新桶同名对象。
        if (!string.Equals(row.Bucket, settings.Bucket, StringComparison.Ordinal))
        {
            return;
        }

        var shouldDeleteRemote = row.MediaId is null || settings.DeleteRemoteOnMediaDelete;
        if (!shouldDeleteRemote || !settings.HasConnectionConfigured)
        {
            return;
        }

        try
        {
            var client = _s3Factory.GetActiveClient(settings);
            await client.DeleteAsync(row.RemoteKey, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "删除云端对象失败（本地与追踪记录已清理）：{RemoteKey}", row.RemoteKey);
            await RecordDeleteErrorAsync(row.MediaId, row.RemoteKey, ex).ConfigureAwait(false);
        }
    }

    internal static CloudObjectEntry ToEntry(CloudObjectRow row) => new(
        row.LocalPath,
        row.RemoteKey,
        row.MediaId,
        row.SyncState,
        row.LocalExists,
        row.IsExternalImport,
        row.SizeBytes);

    private async Task InvalidateMappingAfterLocalOverwriteAsync(string normalized, CancellationToken cancellationToken)
    {
        long? mediaId = null;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CloudMediaDbContext>();
            var row = await db.Objects.SingleOrDefaultAsync(x => x.LocalPath == normalized, cancellationToken).ConfigureAwait(false);
            if (row is null)
            {
                _index.Remove(normalized);
                return;
            }

            mediaId = row.MediaId;
            // 本地已被新版覆盖，直接移除旧云端映射，防止核验误复活旧映射导致释放本地时删掉新版文件。
            db.Objects.Remove(row);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            _index.Remove(normalized);
        }

        if (mediaId is { } id)
        {
            await InvalidateMediaCacheTagAsync(id, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> TryCreateLocalAsync(string normalized, Stream content, CancellationToken cancellationToken)
    {
        if (_local is IAtomicFileStore atomic)
        {
            return await atomic.TryCreateAsync(normalized, content, cancellationToken).ConfigureAwait(false);
        }

        if (await _local.ExistsAsync(normalized, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        await _local.SaveAsync(normalized, content, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> ExistsInDbAsync(string normalized, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CloudMediaDbContext>();
        return await db.Objects.AsNoTracking().AnyAsync(x => x.LocalPath == normalized, cancellationToken).ConfigureAwait(false);
    }

    private async Task<CloudObjectRow?> FindObjectRowAsync(string normalized, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CloudMediaDbContext>();
        return await db.Objects.AsNoTracking().SingleOrDefaultAsync(x => x.LocalPath == normalized, cancellationToken).ConfigureAwait(false);
    }

    private async Task<InsertOutcome> TryInsertObjectRowAsync(CloudObjectRow row, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CloudMediaDbContext>();
        var pluginDb = scope.ServiceProvider.GetService<IPluginDatabase>();
        db.Objects.Add(row);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return InsertOutcome.Inserted;
        }
        catch (DbUpdateException ex) when (pluginDb is not null && pluginDb.IsUniqueViolation(ex))
        {
            db.Entry(row).State = EntityState.Detached;
            var remoteExists = await db.Objects.AsNoTracking()
                .AnyAsync(x => x.RemoteKeyHash == row.RemoteKeyHash, cancellationToken)
                .ConfigureAwait(false);
            return remoteExists ? InsertOutcome.RemoteKeyConflict : InsertOutcome.LocalPathConflict;
        }
    }

    private async Task<long?> UpsertAfterSaveAsync(
        string normalized,
        CloudMediaSettings settings,
        string remoteKey,
        string etag,
        long sizeBytes,
        string mimeType,
        bool localExists,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CloudMediaDbContext>();
        var row = await db.Objects.SingleOrDefaultAsync(x => x.LocalPath == normalized, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            row = new CloudObjectRow
            {
                LocalPath = normalized,
                MediaId = null,
                Role = CloudMediaIds.Roles.Unknown,
                Provider = settings.Provider,
                Bucket = settings.Bucket,
                RemoteKey = remoteKey,
                RemoteKeyHash = CloudKeyBuilder.ComputeRemoteKeyHash(remoteKey),
                ETag = etag,
                SizeBytes = sizeBytes,
                MimeType = mimeType,
                SyncState = CloudMediaIds.SyncStates.Synced,
                LocalExists = localExists,
                IsExternalImport = false,
                SyncedAt = utcNow,
                VerifiedAt = utcNow,
                UpdatedAt = utcNow,
            };
            db.Objects.Add(row);
        }
        else
        {
            row.Provider = settings.Provider;
            row.Bucket = settings.Bucket;
            row.RemoteKey = remoteKey;
            row.RemoteKeyHash = CloudKeyBuilder.ComputeRemoteKeyHash(remoteKey);
            row.ETag = etag;
            row.SizeBytes = sizeBytes;
            row.MimeType = mimeType;
            row.SyncState = CloudMediaIds.SyncStates.Synced;
            row.LocalExists = localExists;
            row.IsExternalImport = false;
            row.SyncedAt = utcNow;
            row.VerifiedAt = utcNow;
            row.UpdatedAt = utcNow;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        _index.Upsert(ToEntry(row));
        return row.MediaId;
    }

    private async Task InvalidateMediaCacheTagAsync(long mediaId, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var invalidator = scope.ServiceProvider.GetService<IPublicPageCacheInvalidator>();
            if (invalidator is not null)
            {
                await invalidator.InvalidateByTagAsync($"media:{mediaId}", cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "驱逐媒体页面缓存标签 media:{MediaId} 失败。", mediaId);
        }
    }

    private async Task RecordDeleteErrorAsync(long? mediaId, string remoteKey, Exception ex)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<CloudMediaDbContext>();
            var msg = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message;
            db.SyncErrors.Add(new SyncErrorRow
            {
                RunId = 0,
                MediaId = mediaId,
                TargetPath = remoteKey.Length > 1024 ? remoteKey[..1024] : remoteKey,
                ErrorCode = "remote_delete_failed",
                ErrorMessage = msg,
                RetryCount = 0,
                Resolved = false,
                CreatedAt = _clock.GetUtcNow().UtcDateTime,
            });
            await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception inner)
        {
            _logger.LogDebug(inner, "写入云端删除失败明细表时发生异常。");
        }
    }

    private async Task SafeDeleteRemoteAsync(IS3ObjectClient client, string remoteKey)
    {
        try
        {
            await client.DeleteAsync(remoteKey, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "回滚清理远端对象失败：{RemoteKey}", remoteKey);
        }
    }

    private async Task SafeDeleteLocalAsync(string normalized)
    {
        try
        {
            await _local.DeleteAsync(normalized, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "删除本地媒体副本失败：{Path}", normalized);
        }
    }

    private static void RestorePosition(Stream stream, long position)
    {
        if (stream.CanSeek)
        {
            stream.Position = position;
        }
    }
}
