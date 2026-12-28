using System.Text.Json.Serialization;

namespace NetPress.Plugins.LoginGuard.Settings;

/// <summary>单个 MMDB 槽位持久化配置（全部字段明文显式回显）。</summary>
internal sealed class MmdbSlotConfig
{
    public bool Enabled { get; set; }
    public string Mode { get; set; } = LoginGuardIds.MmdbModes.Remote;
    public string Format { get; set; } = LoginGuardIds.MmdbFormats.GeoIp2City;
    public string ExternalPath { get; set; } = "";
    public string ManagedFileName { get; set; } = "";
    public string RemoteUrl { get; set; } = "";
    public bool AutoUpdate { get; set; } = true;
    public int UpdateIntervalDays { get; set; } = LoginGuardIds.DefaultUpdateIntervalDays;
    public string RemoteETag { get; set; } = "";
    public string RemoteLastModified { get; set; } = "";
    public DateTimeOffset? LastSyncAt { get; set; }
    public string LastSyncStatus { get; set; } = "";
    public string LastSyncMessage { get; set; } = "";

    public MmdbSlotConfig Clone() => new()
    {
        Enabled = Enabled,
        Mode = Mode,
        Format = Format,
        ExternalPath = ExternalPath,
        ManagedFileName = ManagedFileName,
        RemoteUrl = RemoteUrl,
        AutoUpdate = AutoUpdate,
        UpdateIntervalDays = UpdateIntervalDays,
        RemoteETag = RemoteETag,
        RemoteLastModified = RemoteLastModified,
        LastSyncAt = LastSyncAt,
        LastSyncStatus = LastSyncStatus,
        LastSyncMessage = LastSyncMessage,
    };

    public static MmdbSlotConfig CreateDefault(string slot, string format) => new()
    {
        Enabled = true,
        Mode = LoginGuardIds.MmdbModes.Remote,
        Format = format,
        RemoteUrl = LoginGuardIds.DefaultMmdbUrls.ForSlot(slot),
        AutoUpdate = true,
        UpdateIntervalDays = LoginGuardIds.DefaultUpdateIntervalDays,
    };
}

/// <summary>Login Guard 完整持久化设置模型（无隐式留空默认值）。</summary>
internal sealed class LoginGuardSettings
{
    public bool Enabled { get; set; } = true;
    public string Preset { get; set; } = LoginGuardIds.Presets.Balanced;

    public int SampleIntervalMinutes { get; set; } = 10;
    public int RetentionDays { get; set; } = 90;

    public int ConcurrentWindowMinutes { get; set; } = 30;
    public int DeviceThresholdWatch { get; set; } = 4;
    public int DeviceThresholdMedium { get; set; } = 5;
    public int DeviceThresholdHigh { get; set; } = 6;
    public double ProxyJumpWeight { get; set; } = 0.2;
    public bool ExcludeTokenTraffic { get; set; } = true;

    public List<int> CustomHostingAsns { get; set; } = [];

    public string ManagedStorageDirectory { get; set; } = "";
    public string MmdbAccessMode { get; set; } = LoginGuardIds.MmdbAccessModes.MemoryMapped;

    public MmdbSlotConfig GlobalCity { get; set; } = MmdbSlotConfig.CreateDefault(
        LoginGuardIds.MmdbSlots.GlobalCity,
        LoginGuardIds.MmdbFormats.GeoIp2City);

    public MmdbSlotConfig CnPrecision { get; set; } = MmdbSlotConfig.CreateDefault(
        LoginGuardIds.MmdbSlots.CnPrecision,
        LoginGuardIds.MmdbFormats.GeoCn);

    public MmdbSlotConfig Asn { get; set; } = MmdbSlotConfig.CreateDefault(
        LoginGuardIds.MmdbSlots.Asn,
        LoginGuardIds.MmdbFormats.GeoIp2Asn);

    public bool AlertEmailEnabled { get; set; }
    public string AlertEmailRecipients { get; set; } = "";
    public int AlertCooldownHours { get; set; } = 6;

    public MmdbSlotConfig SlotOf(string slot) => slot switch
    {
        LoginGuardIds.MmdbSlots.GlobalCity => GlobalCity,
        LoginGuardIds.MmdbSlots.CnPrecision => CnPrecision,
        LoginGuardIds.MmdbSlots.Asn => Asn,
        _ => throw new InvalidDataException($"未知的 IP 数据库槽位：{slot}"),
    };

    public LoginGuardSettings Clone() => new()
    {
        Enabled = Enabled,
        Preset = Preset ?? LoginGuardIds.Presets.Balanced,
        SampleIntervalMinutes = SampleIntervalMinutes,
        RetentionDays = RetentionDays,
        ConcurrentWindowMinutes = ConcurrentWindowMinutes,
        DeviceThresholdWatch = DeviceThresholdWatch,
        DeviceThresholdMedium = DeviceThresholdMedium,
        DeviceThresholdHigh = DeviceThresholdHigh,
        ProxyJumpWeight = ProxyJumpWeight,
        ExcludeTokenTraffic = ExcludeTokenTraffic,
        CustomHostingAsns = CustomHostingAsns is null ? [] : [.. CustomHostingAsns],
        ManagedStorageDirectory = ManagedStorageDirectory ?? "",
        MmdbAccessMode = MmdbAccessMode ?? LoginGuardIds.MmdbAccessModes.MemoryMapped,
        GlobalCity = (GlobalCity ?? MmdbSlotConfig.CreateDefault(LoginGuardIds.MmdbSlots.GlobalCity, LoginGuardIds.MmdbFormats.GeoIp2City)).Clone(),
        CnPrecision = (CnPrecision ?? MmdbSlotConfig.CreateDefault(LoginGuardIds.MmdbSlots.CnPrecision, LoginGuardIds.MmdbFormats.GeoCn)).Clone(),
        Asn = (Asn ?? MmdbSlotConfig.CreateDefault(LoginGuardIds.MmdbSlots.Asn, LoginGuardIds.MmdbFormats.GeoIp2Asn)).Clone(),
        AlertEmailEnabled = AlertEmailEnabled,
        AlertEmailRecipients = AlertEmailRecipients ?? "",
        AlertCooldownHours = AlertCooldownHours,
    };

    public static void ApplyPreset(LoginGuardSettings target, string preset)
    {
        switch (preset)
        {
            case LoginGuardIds.Presets.Relaxed:
                target.Preset = LoginGuardIds.Presets.Relaxed;
                target.SampleIntervalMinutes = 15;
                target.ConcurrentWindowMinutes = 20;
                target.DeviceThresholdWatch = 6;
                target.DeviceThresholdMedium = 7;
                target.DeviceThresholdHigh = 8;
                target.ProxyJumpWeight = 0.0;
                break;
            case LoginGuardIds.Presets.Strict:
                target.Preset = LoginGuardIds.Presets.Strict;
                target.SampleIntervalMinutes = 5;
                target.ConcurrentWindowMinutes = 45;
                target.DeviceThresholdWatch = 3;
                target.DeviceThresholdMedium = 4;
                target.DeviceThresholdHigh = 5;
                target.ProxyJumpWeight = 0.5;
                break;
            case LoginGuardIds.Presets.Balanced:
                target.Preset = LoginGuardIds.Presets.Balanced;
                target.SampleIntervalMinutes = 10;
                target.ConcurrentWindowMinutes = 30;
                target.DeviceThresholdWatch = 4;
                target.DeviceThresholdMedium = 5;
                target.DeviceThresholdHigh = 6;
                target.ProxyJumpWeight = 0.2;
                break;
        }
    }

    public static LoginGuardSettings CreateDefault(string defaultManagedDir) => new()
    {
        ManagedStorageDirectory = defaultManagedDir,
    };
}
