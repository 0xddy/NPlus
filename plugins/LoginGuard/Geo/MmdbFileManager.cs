using System.Globalization;
using MaxMind.Db;
using Microsoft.Extensions.Logging;
using NetPress.Plugins;
using NetPress.Plugins.LoginGuard.Jobs;
using NetPress.Plugins.LoginGuard.Settings;

namespace NetPress.Plugins.LoginGuard.Geo;

/// <summary>单次远程同步结果。</summary>
internal sealed record MmdbSyncResult(
    MmdbSlotStatus Status,
    bool Changed,
    string Message,
    bool Skipped = false);

/// <summary>
/// 三槽位 MMDB 文件管理：
/// 统一以每槽位分布式锁串行化配置修改、手动上传、远程同步与重载（严格锁顺序：槽位锁 → 设置锁），
/// 确保先验后存再切 Reader、条件请求 304 与实际生效托管文件严格一致、失败绝不丢失旧库。
/// </summary>
internal sealed class MmdbFileManager(
    IpGeoResolver resolver,
    LoginGuardSettingsCache settingsCache,
    MmdbRemoteDownloader downloader,
    IDistributedLock locks,
    TimeProvider clock,
    ILogger<MmdbFileManager> logger)
{
    public void ReloadAll(LoginGuardSettings settings)
    {
        ReloadSlotSafe(LoginGuardIds.MmdbSlots.GlobalCity, settings);
        ReloadSlotSafe(LoginGuardIds.MmdbSlots.CnPrecision, settings);
        ReloadSlotSafe(LoginGuardIds.MmdbSlots.Asn, settings);
    }

    public async Task ReloadAllLockedAsync(LoginGuardSettingsStore settingsStore, CancellationToken cancellationToken)
    {
        foreach (var slot in new[]
        {
            LoginGuardIds.MmdbSlots.GlobalCity,
            LoginGuardIds.MmdbSlots.CnPrecision,
            LoginGuardIds.MmdbSlots.Asn,
        })
        {
            try
            {
                await ReloadSlotLockedAsync(slot, settingsStore, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Login Guard 重载 MMDB 槽位 {Slot} 失败，将继续以降级模式运行。", slot);
            }
        }
    }

    public MmdbSlotStatus ReloadSlot(string slot, LoginGuardSettings settings)
    {
        var config = settings.SlotOf(slot);
        var holder = resolver.HolderOf(slot);
        if (!config.Enabled)
        {
            holder.Unload(null);
            return holder.GetStatus(config);
        }

        var effectivePath = ResolveEffectivePath(settings, config);
        if (string.IsNullOrEmpty(effectivePath))
        {
            holder.Unload(UnloadedHintForMode(config.Mode));
            return holder.GetStatus(config);
        }

        var accessMode = ToAccessMode(settings.MmdbAccessMode);
        holder.LoadFromFile(effectivePath, config.Format, accessMode, clock);
        return holder.GetStatus(config);
    }

    public async Task<MmdbSlotStatus> ReloadSlotLockedAsync(
        string slot,
        LoginGuardSettingsStore settingsStore,
        CancellationToken cancellationToken)
    {
        if (!LoginGuardIds.MmdbSlots.IsKnown(slot))
        {
            throw new InvalidDataException($"未知的 IP 数据库槽位：{slot}");
        }

        await using var lease = await locks.AcquireAsync(LoginGuardIds.MmdbSyncLockPrefix + slot, cancellationToken);
        var settings = await settingsStore.ReadAsync(cancellationToken);
        return ReloadSlot(slot, settings);
    }

    public void ReloadSlotSafe(string slot, LoginGuardSettings settings)
    {
        try
        {
            ReloadSlot(slot, settings);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Login Guard 加载 MMDB 槽位 {Slot} 失败，将继续以降级模式运行。", slot);
        }
    }

    /// <summary>在槽位锁内校验并更新槽位配置，同时在模式/格式/地址变更时重置失效的远程同步状态。</summary>
    public async Task<MmdbSlotStatus> UpdateSlotAsync(
        string slot,
        bool enabled,
        string mode,
        string format,
        string externalPath,
        string remoteUrl,
        bool autoUpdate,
        int updateIntervalDays,
        LoginGuardSettingsStore settingsStore,
        CancellationToken cancellationToken)
    {
        if (!LoginGuardIds.MmdbSlots.IsKnown(slot))
        {
            throw new InvalidDataException($"未知的 IP 数据库槽位：{slot}");
        }

        await using var lease = await locks.AcquireAsync(LoginGuardIds.MmdbSyncLockPrefix + slot, cancellationToken);

        var current = await settingsStore.ReadAsync(cancellationToken);
        var preview = current.Clone();
        var previewSlot = preview.SlotOf(slot);

        var trimmedExternal = (externalPath ?? "").Trim();
        var trimmedRemoteUrl = (remoteUrl ?? "").Trim();
        var sourceChanged = !string.Equals(mode, previewSlot.Mode, StringComparison.Ordinal)
            || !string.Equals(format, previewSlot.Format, StringComparison.Ordinal)
            || !string.Equals(trimmedRemoteUrl, previewSlot.RemoteUrl, StringComparison.Ordinal);

        previewSlot.Enabled = enabled;
        previewSlot.Mode = mode;
        previewSlot.Format = format;
        previewSlot.ExternalPath = trimmedExternal;
        previewSlot.RemoteUrl = trimmedRemoteUrl;
        previewSlot.AutoUpdate = autoUpdate;
        previewSlot.UpdateIntervalDays = updateIntervalDays;
        LoginGuardSettingsStore.ValidateSlot(previewSlot, slot);

        ValidatedMmdbCandidate? candidate = null;
        try
        {
            if (previewSlot.Enabled)
            {
                var effectivePath = ResolveEffectivePath(preview, previewSlot);
                if (!string.IsNullOrEmpty(effectivePath)
                    && (previewSlot.Mode == LoginGuardIds.MmdbModes.Path || File.Exists(effectivePath)))
                {
                    candidate = MmdbSlotHolder.OpenAndValidate(effectivePath, previewSlot.Format, ToAccessMode(preview.MmdbAccessMode));
                }
            }

            var updated = await settingsStore.UpdateAsync(
                s =>
                {
                    var cfg = s.SlotOf(slot);
                    cfg.Enabled = enabled;
                    cfg.Mode = mode;
                    cfg.Format = format;
                    cfg.ExternalPath = trimmedExternal;
                    cfg.RemoteUrl = trimmedRemoteUrl;
                    cfg.AutoUpdate = autoUpdate;
                    cfg.UpdateIntervalDays = updateIntervalDays;
                    if (sourceChanged)
                    {
                        cfg.RemoteETag = "";
                        cfg.RemoteLastModified = "";
                        cfg.LastSyncAt = null;
                        cfg.LastSyncStatus = "";
                        cfg.LastSyncMessage = "";
                    }

                    return s;
                },
                cancellationToken);

            var holder = resolver.HolderOf(slot);
            var updatedSlot = updated.SlotOf(slot);
            if (!updatedSlot.Enabled)
            {
                holder.Unload(null);
            }
            else if (candidate is not null)
            {
                holder.CommitCandidate(candidate, clock);
            }
            else
            {
                holder.Unload(UnloadedHintForMode(updatedSlot.Mode));
            }

            return holder.GetStatus(updatedSlot);
        }
        finally
        {
            candidate?.Dispose();
        }
    }

    /// <summary>
    /// 安全上传替换顺序（持单槽位分布式锁）：
    /// 1. 写入唯一版本化文件；2. 在写锁外构造并校验候选 Reader；3. 通过回调持久化设置；4. 切入新 Reader；5. 清理旧托管文件。
    /// </summary>
    public async Task<MmdbSlotStatus> UploadManagedAsync(
        string slot,
        string format,
        Stream sourceStream,
        LoginGuardSettings currentSettings,
        Func<string, string, Task<LoginGuardSettings>> persistSettingsAsync,
        CancellationToken cancellationToken)
    {
        if (!LoginGuardIds.MmdbSlots.IsKnown(slot))
        {
            throw new InvalidDataException($"未知的 IP 数据库槽位：{slot}");
        }

        if (!LoginGuardIds.MmdbFormats.IsKnown(format))
        {
            throw new InvalidDataException($"不支持的数据库格式：{format}");
        }

        await using var lease = await locks.AcquireAsync(LoginGuardIds.MmdbSyncLockPrefix + slot, cancellationToken);
        return await UploadManagedCoreAsync(slot, format, sourceStream, currentSettings, persistSettingsAsync, cancellationToken);
    }

    public async Task<MmdbSlotStatus> UploadManagedWithStoreAsync(
        string slot,
        string requestedFormat,
        Stream sourceStream,
        LoginGuardSettingsStore settingsStore,
        CancellationToken cancellationToken)
    {
        if (!LoginGuardIds.MmdbSlots.IsKnown(slot))
        {
            throw new InvalidDataException($"未知的 IP 数据库槽位：{slot}");
        }

        await using var lease = await locks.AcquireAsync(LoginGuardIds.MmdbSyncLockPrefix + slot, cancellationToken);
        var currentSettings = await settingsStore.ReadAsync(cancellationToken);
        var effectiveFormat = string.IsNullOrWhiteSpace(requestedFormat)
            ? currentSettings.SlotOf(slot).Format
            : requestedFormat.Trim();

        if (!LoginGuardIds.MmdbFormats.IsKnown(effectiveFormat))
        {
            throw new InvalidDataException($"不支持的数据库格式：{effectiveFormat}");
        }

        return await UploadManagedCoreAsync(
            slot,
            effectiveFormat,
            sourceStream,
            currentSettings,
            (newFileName, persistedFormat) => settingsStore.UpdateAsync(
                s =>
                {
                    var cfg = s.SlotOf(slot);
                    cfg.Enabled = true;
                    cfg.Mode = LoginGuardIds.MmdbModes.Managed;
                    cfg.Format = persistedFormat;
                    cfg.ManagedFileName = newFileName;
                    cfg.RemoteETag = "";
                    cfg.RemoteLastModified = "";
                    cfg.LastSyncAt = null;
                    cfg.LastSyncStatus = "";
                    cfg.LastSyncMessage = "";
                    return s;
                },
                cancellationToken),
            cancellationToken);
    }

    private async Task<MmdbSlotStatus> UploadManagedCoreAsync(
        string slot,
        string format,
        Stream sourceStream,
        LoginGuardSettings currentSettings,
        Func<string, string, Task<LoginGuardSettings>> persistSettingsAsync,
        CancellationToken cancellationToken)
    {
        var holder = resolver.HolderOf(slot);
        var directory = currentSettings.ManagedStorageDirectory;
        Directory.CreateDirectory(directory);

        var (newFileName, targetPath) = AllocateVersionedPath(directory, slot);
        var previousManaged = currentSettings.SlotOf(slot).ManagedFileName;
        var createdFile = false;

        try
        {
            await using (var fs = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                createdFile = true;
                await sourceStream.CopyToAsync(fs, cancellationToken);
                await fs.FlushAsync(cancellationToken);
            }

            var accessMode = ToAccessMode(currentSettings.MmdbAccessMode);
            using var candidate = MmdbSlotHolder.OpenAndValidate(targetPath, format, accessMode);

            var savedSettings = await persistSettingsAsync(newFileName, format);
            holder.CommitCandidate(candidate, clock);

            DeletePreviousManaged(directory, previousManaged, newFileName);
            return holder.GetStatus(savedSettings.SlotOf(slot));
        }
        catch
        {
            if (createdFile)
            {
                TryDeleteFile(targetPath);
            }

            throw;
        }
    }

    /// <summary>
    /// 从远程地址拉取并校验热重载指定槽位：
    /// 持单槽位分布式锁防并发覆盖，严格校验条件请求 304 与当前生效托管文件一致，失败时完整保留旧库。
    /// </summary>
    public async Task<MmdbSyncResult> SyncRemoteSlotAsync(
        string slot,
        LoginGuardSettingsStore settingsStore,
        bool force = false,
        string? overrideUrl = null,
        string? overrideFormat = null,
        bool? overrideAutoUpdate = null,
        int? overrideIntervalDays = null,
        bool onlyIfAutoUpdateDue = false,
        CancellationToken cancellationToken = default)
    {
        if (!LoginGuardIds.MmdbSlots.IsKnown(slot))
        {
            throw new InvalidDataException($"未知的 IP 数据库槽位：{slot}");
        }

        await using var lease = await locks.AcquireAsync(LoginGuardIds.MmdbSyncLockPrefix + slot, cancellationToken);

        var currentSettings = await settingsStore.ReadAsync(cancellationToken);
        var currentSlot = currentSettings.SlotOf(slot);
        var holder = resolver.HolderOf(slot);
        var now = clock.GetUtcNow();

        // 后台周期任务在拿锁后重新核验资格，防止下载前管理员已停用槽位或切换为本地/上传模式。
        if (onlyIfAutoUpdateDue && !MmdbSyncJob.IsSyncDue(currentSettings, currentSlot, now))
        {
            return new MmdbSyncResult(holder.GetStatus(currentSlot), Changed: false, Message: "未到期或已停用自动同步。", Skipped: true);
        }

        var effectiveUrl = overrideUrl is not null ? overrideUrl.Trim() : currentSlot.RemoteUrl.Trim();
        var effectiveFormat = !string.IsNullOrWhiteSpace(overrideFormat) ? overrideFormat.Trim() : currentSlot.Format;
        var effectiveAutoUpdate = overrideAutoUpdate ?? currentSlot.AutoUpdate;
        var effectiveIntervalDays = overrideIntervalDays ?? currentSlot.UpdateIntervalDays;

        MmdbRemoteDownloader.ValidateUrl(effectiveUrl);
        if (!LoginGuardIds.MmdbFormats.IsKnown(effectiveFormat))
        {
            throw new InvalidDataException($"不支持的数据库格式：{effectiveFormat}");
        }

        if (effectiveIntervalDays is < LoginGuardIds.MinUpdateIntervalDays or > LoginGuardIds.MaxUpdateIntervalDays)
        {
            throw new InvalidDataException(
                $"自动更新周期必须在 {LoginGuardIds.MinUpdateIntervalDays} 到 {LoginGuardIds.MaxUpdateIntervalDays} 天之间。");
        }

        var directory = currentSettings.ManagedStorageDirectory;
        var managedPath = ResolveManagedPath(currentSettings, currentSlot);
        var managedFileExists = !string.IsNullOrEmpty(managedPath) && File.Exists(managedPath);
        var urlChanged = !string.Equals(effectiveUrl, currentSlot.RemoteUrl, StringComparison.Ordinal);
        var formatChanged = !string.Equals(effectiveFormat, currentSlot.Format, StringComparison.Ordinal);
        var hasValidators = !string.IsNullOrWhiteSpace(currentSlot.RemoteETag)
            || !string.IsNullOrWhiteSpace(currentSlot.RemoteLastModified);

        // 仅当当前本身就是 remote 模式、托管文件存在且 Reader 实际加载的正是该托管文件与格式时，才允许条件请求 304。
        var useConditional = !force
            && currentSlot.Mode == LoginGuardIds.MmdbModes.Remote
            && !urlChanged
            && !formatChanged
            && managedFileExists
            && holder.IsLoadedFor(managedPath, effectiveFormat)
            && hasValidators;

        var previousManaged = currentSlot.ManagedFileName;
        string? targetPath = null;

        try
        {
            Directory.CreateDirectory(directory);
            var (newFileName, allocatedPath) = AllocateVersionedPath(directory, slot);
            targetPath = allocatedPath;

            var download = await downloader.DownloadToFileAsync(
                effectiveUrl,
                targetPath,
                useConditional ? currentSlot.RemoteETag : null,
                useConditional ? currentSlot.RemoteLastModified : null,
                LoginGuardIds.MaxMmdbUploadBytes,
                cancellationToken);

            if (download.NotModified)
            {
                if (!useConditional)
                {
                    throw new InvalidDataException("远程服务器返回了意外的 304 响应，请检查下载地址或稍后重试。");
                }

                const string unchangedMsg = "远程数据库已是最新，无需重复下载。";
                var savedUnchanged = await settingsStore.UpdateAsync(
                    s =>
                    {
                        var cfg = s.SlotOf(slot);
                        cfg.Enabled = true;
                        cfg.Mode = LoginGuardIds.MmdbModes.Remote;
                        cfg.Format = effectiveFormat;
                        cfg.RemoteUrl = effectiveUrl;
                        cfg.AutoUpdate = effectiveAutoUpdate;
                        cfg.UpdateIntervalDays = effectiveIntervalDays;
                        cfg.RemoteETag = download.ETag ?? cfg.RemoteETag;
                        cfg.RemoteLastModified = download.LastModified ?? cfg.RemoteLastModified;
                        cfg.LastSyncAt = now;
                        cfg.LastSyncStatus = LoginGuardIds.MmdbSyncStatuses.Unchanged;
                        cfg.LastSyncMessage = unchangedMsg;
                        return s;
                    },
                    cancellationToken);

                return new MmdbSyncResult(holder.GetStatus(savedUnchanged.SlotOf(slot)), Changed: false, Message: unchangedMsg);
            }

            var accessMode = ToAccessMode(currentSettings.MmdbAccessMode);
            using var candidate = MmdbSlotHolder.OpenAndValidate(targetPath, effectiveFormat, accessMode);
            var sizeMb = (download.BytesWritten / (1024d * 1024d)).ToString("0.00", CultureInfo.InvariantCulture);
            var okMsg = $"已从远程同步并热重载（{sizeMb} MB）。";

            var savedSettings = await settingsStore.UpdateAsync(
                s =>
                {
                    var cfg = s.SlotOf(slot);
                    cfg.Enabled = true;
                    cfg.Mode = LoginGuardIds.MmdbModes.Remote;
                    cfg.Format = effectiveFormat;
                    cfg.RemoteUrl = effectiveUrl;
                    cfg.AutoUpdate = effectiveAutoUpdate;
                    cfg.UpdateIntervalDays = effectiveIntervalDays;
                    cfg.ManagedFileName = newFileName;
                    cfg.RemoteETag = download.ETag ?? "";
                    cfg.RemoteLastModified = download.LastModified ?? "";
                    cfg.LastSyncAt = now;
                    cfg.LastSyncStatus = LoginGuardIds.MmdbSyncStatuses.Ok;
                    cfg.LastSyncMessage = okMsg;
                    return s;
                },
                cancellationToken);

            holder.CommitCandidate(candidate, clock);
            DeletePreviousManaged(directory, previousManaged, newFileName);

            return new MmdbSyncResult(holder.GetStatus(savedSettings.SlotOf(slot)), Changed: true, Message: okMsg);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (targetPath is not null)
            {
                TryDeleteFile(targetPath);
            }

            var errMsg = ex.Message.Length > 300 ? ex.Message[..300] : ex.Message;
            try
            {
                await settingsStore.UpdateAsync(
                    s =>
                    {
                        var cfg = s.SlotOf(slot);
                        cfg.LastSyncAt = now;
                        cfg.LastSyncStatus = LoginGuardIds.MmdbSyncStatuses.Failed;
                        cfg.LastSyncMessage = errMsg;
                        return s;
                    },
                    CancellationToken.None);
            }
            catch (Exception persistEx)
            {
                logger.LogWarning(persistEx, "记录槽位 {Slot} 同步失败状态时出错。", slot);
            }

            if (!holder.IsLoaded)
            {
                holder.RecordError("", effectiveFormat, $"远程拉取失败：{errMsg}");
            }

            throw;
        }
        catch
        {
            if (targetPath is not null)
            {
                TryDeleteFile(targetPath);
            }

            throw;
        }
    }

    public IReadOnlyList<MmdbSlotStatus> GetAllStatuses(LoginGuardSettings? settings = null, bool redactSensitive = false)
    {
        var effective = settings ?? settingsCache.Current;
        MmdbSlotStatus[] list =
        [
            resolver.GlobalCitySlot.GetStatus(effective.GlobalCity),
            resolver.CnPrecisionSlot.GetStatus(effective.CnPrecision),
            resolver.AsnSlot.GetStatus(effective.Asn),
        ];
        if (!redactSensitive) return list;

        for (var i = 0; i < list.Length; i++)
        {
            var s = list[i];
            list[i] = s with
            {
                EffectivePath = "",
                ExternalPath = "",
                ManagedFileName = "",
                RemoteUrl = MmdbRemoteDownloader.SanitizeForDisplay(s.RemoteUrl),
                LastError = string.IsNullOrEmpty(s.LastError) || s.LastError.StartsWith("尚未", StringComparison.Ordinal)
                    ? s.LastError
                    : "数据库加载异常（详情需管理权限查看）。",
                LastSyncMessage = string.Equals(s.LastSyncStatus, LoginGuardIds.MmdbSyncStatuses.Failed, StringComparison.Ordinal)
                    ? "远程同步失败（详情需管理权限查看）。"
                    : s.LastSyncMessage,
            };
        }

        return list;
    }

    public static string ResolveManagedPath(LoginGuardSettings settings, MmdbSlotConfig slot)
    {
        if (string.IsNullOrWhiteSpace(slot.ManagedFileName) || string.IsNullOrWhiteSpace(settings.ManagedStorageDirectory))
        {
            return "";
        }

        return Path.Combine(settings.ManagedStorageDirectory, Path.GetFileName(slot.ManagedFileName));
    }

    public static string ResolveEffectivePath(LoginGuardSettings settings, MmdbSlotConfig slot)
    {
        if (slot.Mode == LoginGuardIds.MmdbModes.Path)
        {
            return string.IsNullOrWhiteSpace(slot.ExternalPath) ? "" : Path.GetFullPath(slot.ExternalPath.Trim());
        }

        return ResolveManagedPath(settings, slot);
    }

    public static string UnloadedHintForMode(string mode) => mode switch
    {
        LoginGuardIds.MmdbModes.Remote => "尚未从远程地址拉取数据库，点击「立即拉取」或等待周期任务自动更新。",
        LoginGuardIds.MmdbModes.Path => "尚未填写本地数据库文件路径。",
        _ => "尚未上传托管数据库文件。",
    };

    public static FileAccessMode ToAccessMode(string mode) =>
        string.Equals(mode, LoginGuardIds.MmdbAccessModes.Memory, StringComparison.Ordinal)
            ? FileAccessMode.Memory
            : FileAccessMode.MemoryMapped;

    private (string FileName, string FullPath) AllocateVersionedPath(string directory, string slot)
    {
        var stamp = clock.GetUtcNow().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var uniqueSuffix = Guid.NewGuid().ToString("N")[..8];
        var fileName = $"{slot}.{stamp}.{uniqueSuffix}.mmdb";
        return (fileName, Path.Combine(directory, fileName));
    }

    private static void DeletePreviousManaged(string directory, string previousManaged, string currentManaged)
    {
        if (!string.IsNullOrWhiteSpace(previousManaged)
            && !string.Equals(previousManaged, currentManaged, StringComparison.OrdinalIgnoreCase))
        {
            TryDeleteFile(Path.Combine(directory, Path.GetFileName(previousManaged)));
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 忽略旧文件清理失败，不影响主流程。
        }
    }
}
