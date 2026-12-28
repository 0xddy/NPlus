using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using NetPress.Plugins;
using NetPress.Plugins.LoginGuard.Geo;
using NetPress.Settings;

namespace NetPress.Plugins.LoginGuard.Settings;

/// <summary>Shell 级设置快照缓存：供热路径无 I/O 读取当前策略与开关。</summary>
internal sealed class LoginGuardSettingsCache
{
    private volatile LoginGuardSettings _current;
    private volatile bool _initialized;

    public LoginGuardSettingsCache(IConfiguration configuration, IHostEnvironment environment)
    {
        DefaultManagedDirectory = ResolveDefaultManagedDirectory(configuration, environment);
        _current = LoginGuardSettings.CreateDefault(DefaultManagedDirectory);
    }

    public string DefaultManagedDirectory { get; }

    public bool IsInitialized => _initialized;

    public LoginGuardSettings Current => _current;

    public void Update(LoginGuardSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _current = settings.Clone();
        _initialized = true;
    }

    /// <summary>遵循宿主约定：优先读取 DataDirectory 配置，否则回落 ContentRoot/data。</summary>
    public static string ResolveDefaultManagedDirectory(IConfiguration configuration, IHostEnvironment environment)
    {
        var configured = configuration["DataDirectory"];
        var dataRoot = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(environment.ContentRootPath, "data")
            : Path.GetFullPath(configured);
        return Path.Combine(dataRoot, "plugin-data", LoginGuardIds.Plugin, "mmdb");
    }
}

/// <summary>基于 NetPress ISettingStore 的强类型设置读写与显式校验。</summary>
internal sealed class LoginGuardSettingsStore(
    ISettingStore store,
    IDistributedLock locks,
    LoginGuardSettingsCache cache)
{
    public async Task<LoginGuardSettings> ReadAsync(CancellationToken cancellationToken = default)
    {
        var loaded = await store.GetAsync(LoginGuardIds.SettingsKey, LoginGuardJsonContext.Default.LoginGuardSettings, cancellationToken);
        var normalized = Normalize(loaded);
        cache.Update(normalized);
        return normalized;
    }

    public async Task<LoginGuardSettings> SaveAsync(LoginGuardSettings draft, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var validated = ValidateAndNormalize(draft);

        await using var lease = await locks.AcquireAsync(LoginGuardIds.SettingsLock, cancellationToken);
        var element = JsonSerializer.SerializeToElement(validated, LoginGuardJsonContext.Default.LoginGuardSettings);
        await store.SaveAsync(LoginGuardIds.SettingsKey, element, owner: LoginGuardIds.Plugin, cancellationToken);
        cache.Update(validated);
        return validated;
    }

    public async Task<LoginGuardSettings> UpdateAsync(
        Func<LoginGuardSettings, LoginGuardSettings> mutate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        await using var lease = await locks.AcquireAsync(LoginGuardIds.SettingsLock, cancellationToken);
        var existing = Normalize(await store.GetAsync(LoginGuardIds.SettingsKey, LoginGuardJsonContext.Default.LoginGuardSettings, cancellationToken));
        var updated = ValidateAndNormalize(mutate(existing.Clone()));
        var element = JsonSerializer.SerializeToElement(updated, LoginGuardJsonContext.Default.LoginGuardSettings);
        await store.SaveAsync(LoginGuardIds.SettingsKey, element, owner: LoginGuardIds.Plugin, cancellationToken);
        cache.Update(updated);
        return updated;
    }

    private LoginGuardSettings Normalize(LoginGuardSettings? raw)
    {
        var result = raw is null ? LoginGuardSettings.CreateDefault(cache.DefaultManagedDirectory) : raw.Clone();
        if (string.IsNullOrWhiteSpace(result.ManagedStorageDirectory))
        {
            result.ManagedStorageDirectory = cache.DefaultManagedDirectory;
        }

        result.Preset = LoginGuardIds.Presets.IsKnown(result.Preset) ? result.Preset : LoginGuardIds.Presets.Balanced;
        result.MmdbAccessMode = LoginGuardIds.MmdbAccessModes.IsKnown(result.MmdbAccessMode)
            ? result.MmdbAccessMode
            : LoginGuardIds.MmdbAccessModes.MemoryMapped;
        result.SampleIntervalMinutes = Math.Clamp(result.SampleIntervalMinutes, 5, 60);
        result.RetentionDays = Math.Clamp(result.RetentionDays, LoginGuardIds.MinRetentionDays, LoginGuardIds.MaxRetentionDays);
        result.ConcurrentWindowMinutes = Math.Clamp(result.ConcurrentWindowMinutes, 5, 120);
        result.AlertCooldownHours = Math.Clamp(result.AlertCooldownHours, 1, 72);
        result.ProxyJumpWeight = Math.Clamp(result.ProxyJumpWeight, 0.0, 1.0);
        result.CustomHostingAsns = [.. result.CustomHostingAsns.Where(static a => a > 0).Distinct().Order()];
        result.GlobalCity ??= MmdbSlotConfig.CreateDefault(LoginGuardIds.MmdbSlots.GlobalCity, LoginGuardIds.MmdbFormats.GeoIp2City);
        result.CnPrecision ??= MmdbSlotConfig.CreateDefault(LoginGuardIds.MmdbSlots.CnPrecision, LoginGuardIds.MmdbFormats.GeoCn);
        result.Asn ??= MmdbSlotConfig.CreateDefault(LoginGuardIds.MmdbSlots.Asn, LoginGuardIds.MmdbFormats.GeoIp2Asn);
        NormalizeSlot(result.GlobalCity);
        NormalizeSlot(result.CnPrecision);
        NormalizeSlot(result.Asn);
        return result;
    }

    private static void NormalizeSlot(MmdbSlotConfig slot)
    {
        slot.Mode = LoginGuardIds.MmdbModes.IsKnown(slot.Mode) ? slot.Mode : LoginGuardIds.MmdbModes.Remote;
        slot.UpdateIntervalDays = Math.Clamp(slot.UpdateIntervalDays, LoginGuardIds.MinUpdateIntervalDays, LoginGuardIds.MaxUpdateIntervalDays);
        slot.RemoteUrl = (slot.RemoteUrl ?? "").Trim();
        slot.ExternalPath = (slot.ExternalPath ?? "").Trim();
        slot.ManagedFileName = Path.GetFileName((slot.ManagedFileName ?? "").Trim());
        slot.RemoteETag = (slot.RemoteETag ?? "").Trim();
        slot.RemoteLastModified = (slot.RemoteLastModified ?? "").Trim();
        slot.LastSyncStatus = (slot.LastSyncStatus ?? "").Trim();
        slot.LastSyncMessage = (slot.LastSyncMessage ?? "").Trim();
    }

    private LoginGuardSettings ValidateAndNormalize(LoginGuardSettings draft)
    {
        var copy = draft.Clone();
        if (!LoginGuardIds.Presets.IsKnown(copy.Preset))
        {
            throw new InvalidDataException("无效的策略预设值。");
        }

        if (copy.SampleIntervalMinutes is < 5 or > 60)
        {
            throw new InvalidDataException("活跃采样间隔必须在 5 到 60 分钟之间。");
        }

        if (copy.RetentionDays is < LoginGuardIds.MinRetentionDays or > LoginGuardIds.MaxRetentionDays)
        {
            throw new InvalidDataException($"流水保留天数必须在 {LoginGuardIds.MinRetentionDays} 到 {LoginGuardIds.MaxRetentionDays} 天之间。");
        }

        if (copy.ConcurrentWindowMinutes is < 5 or > 120)
        {
            throw new InvalidDataException("并发多活窗口必须在 5 到 120 分钟之间。");
        }

        if (copy.DeviceThresholdWatch < 2 || copy.DeviceThresholdMedium <= copy.DeviceThresholdWatch || copy.DeviceThresholdHigh <= copy.DeviceThresholdMedium)
        {
            throw new InvalidDataException("设备膨胀阈值必须严格递增且起始阈值不小于 2。");
        }

        if (copy.ProxyJumpWeight is < 0.0 or > 1.0)
        {
            throw new InvalidDataException("机房/代理跳变权重必须在 0 到 1 之间。");
        }

        if (copy.AlertCooldownHours is < 1 or > 72)
        {
            throw new InvalidDataException("告警邮件冷却时间必须在 1 到 72 小时之间。");
        }

        if (!LoginGuardIds.MmdbAccessModes.IsKnown(copy.MmdbAccessMode))
        {
            throw new InvalidDataException("无效的数据库加载模式。");
        }

        if (string.IsNullOrWhiteSpace(copy.ManagedStorageDirectory))
        {
            throw new InvalidDataException("请填写有效的托管存储目录绝对路径。");
        }

        var trimmedDir = copy.ManagedStorageDirectory.Trim();
        if (!Path.IsPathFullyQualified(trimmedDir))
        {
            throw new InvalidDataException("托管存储目录必须是绝对路径。");
        }

        try
        {
            copy.ManagedStorageDirectory = Path.GetFullPath(trimmedDir);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidDataException($"托管存储目录路径无效：{ex.Message}", ex);
        }

        copy.CustomHostingAsns = [.. (copy.CustomHostingAsns ?? []).Where(static a => a > 0).Distinct().Order()];
        copy.AlertEmailRecipients = (copy.AlertEmailRecipients ?? "").Trim();

        if (copy.AlertEmailEnabled && string.IsNullOrWhiteSpace(copy.AlertEmailRecipients))
        {
            throw new InvalidDataException("开启管理员告警邮件时，请至少填写一个收件邮箱。");
        }

        ValidateSlot(copy.GlobalCity, LoginGuardIds.MmdbSlots.GlobalCity);
        ValidateSlot(copy.CnPrecision, LoginGuardIds.MmdbSlots.CnPrecision);
        ValidateSlot(copy.Asn, LoginGuardIds.MmdbSlots.Asn);

        return copy;
    }

    internal static void ValidateSlot(MmdbSlotConfig slot, string slotKey)
    {
        if (!LoginGuardIds.MmdbModes.IsKnown(slot.Mode))
        {
            throw new InvalidDataException($"槽位 {slotKey} 的供给模式无效。");
        }

        if (!LoginGuardIds.MmdbFormats.IsKnown(slot.Format))
        {
            throw new InvalidDataException($"槽位 {slotKey} 的数据格式无效。");
        }

        slot.ExternalPath = (slot.ExternalPath ?? "").Trim();
        slot.RemoteUrl = (slot.RemoteUrl ?? "").Trim();
        slot.ManagedFileName = Path.GetFileName((slot.ManagedFileName ?? "").Trim());
        slot.RemoteETag = (slot.RemoteETag ?? "").Trim();
        slot.RemoteLastModified = (slot.RemoteLastModified ?? "").Trim();
        slot.LastSyncStatus = (slot.LastSyncStatus ?? "").Trim();
        slot.LastSyncMessage = (slot.LastSyncMessage ?? "").Trim();

        if (slot.UpdateIntervalDays is < LoginGuardIds.MinUpdateIntervalDays or > LoginGuardIds.MaxUpdateIntervalDays)
        {
            throw new InvalidDataException(
                $"槽位 {slotKey} 的自动更新周期必须在 {LoginGuardIds.MinUpdateIntervalDays} 到 {LoginGuardIds.MaxUpdateIntervalDays} 天之间。");
        }

        if (slot.Mode == LoginGuardIds.MmdbModes.Remote)
        {
            if (slot.Enabled || !string.IsNullOrEmpty(slot.RemoteUrl))
            {
                MmdbRemoteDownloader.ValidateUrl(slot.RemoteUrl);
            }
        }
        else if (!string.IsNullOrEmpty(slot.RemoteUrl))
        {
            MmdbRemoteDownloader.ValidateUrl(slot.RemoteUrl);
        }

        if (slot.Mode == LoginGuardIds.MmdbModes.Path && slot.Enabled && !string.IsNullOrEmpty(slot.ExternalPath))
        {
            if (!Path.IsPathFullyQualified(slot.ExternalPath))
            {
                throw new InvalidDataException($"槽位 {slotKey} 的外部文件路径必须是绝对路径。");
            }

            try
            {
                slot.ExternalPath = Path.GetFullPath(slot.ExternalPath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new InvalidDataException($"槽位 {slotKey} 的外部文件路径无效：{ex.Message}", ex);
            }
        }
    }
}
