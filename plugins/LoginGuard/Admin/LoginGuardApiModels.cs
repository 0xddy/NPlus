using NetPress.Plugins.LoginGuard.Geo;
using NetPress.Plugins.LoginGuard.Risk;
using NetPress.Plugins.LoginGuard.Settings;
using NetPress.Plugins.LoginGuard.Tracking;

namespace NetPress.Plugins.LoginGuard.Admin;

internal sealed record OverviewResponse(
    bool Enabled,
    string Preset,
    int HighCount,
    int MediumCount,
    int WatchCount,
    int WhitelistedCount,
    int EventsLast24h,
    long QueueEnqueued,
    long QueueDropped,
    int QueuePending,
    ProxyHealthStatus ProxyHealth,
    IReadOnlyList<MmdbSlotStatus> MmdbSlots);

internal sealed record RiskQueueItemDto(
    long UserId,
    string UserName,
    string DisplayName,
    string Email,
    IReadOnlyList<string> Roles,
    bool IsLockedOut,
    DateTimeOffset? LockoutEnd,
    int RiskScore,
    string RiskLevel,
    string SummaryReason,
    string HomeRegion,
    int RecentRegions,
    int RecentProvinces,
    int RecentDevices,
    int RecentConcurrentHits,
    string LastIp,
    string LastRegion,
    DateTime? LastActiveAt,
    bool IsWhitelisted,
    string ReviewNote,
    DateTime? ReviewedAt);

internal sealed record PagedResponse<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total, int TotalPages);

internal sealed record UserEvidenceDetailResponse(
    long UserId,
    string UserName,
    string DisplayName,
    string Email,
    IReadOnlyList<string> Roles,
    bool IsLockedOut,
    DateTimeOffset? LockoutEnd,
    bool CanLockTarget,
    bool CanUnlockTarget,
    string? LockDisabledReason,
    int RiskScore,
    string RiskLevel,
    string SummaryReason,
    string HomeRegion,
    int RecentRegions,
    int RecentProvinces,
    int RecentDevices,
    int RecentConcurrentHits,
    string LastIp,
    string LastRegion,
    DateTime? LastActiveAt,
    DateTime? RiskResetAt,
    bool IsWhitelisted,
    string ReviewNote,
    DateTime? ReviewedAt,
    RiskEvidenceDocument Evidence,
    IReadOnlyList<DeviceMatrixItem> Devices,
    IReadOnlyList<RegionBreakdownItem> Regions);

internal sealed record EventTimelineItemDto(
    long Id,
    string EventType,
    string AuthMethod,
    string Ip,
    string DeviceId,
    string UaFamily,
    string CountryCode,
    string Region,
    string District,
    string Isp,
    int? Asn,
    string AsnOrg,
    string NetworkType,
    DateTime OccurredAt,
    int? GapMinutesFromPrev,
    int? DistanceKmFromPrev,
    bool IsCrossProvinceJump);

internal sealed record ReviewLogDto(
    long Id,
    long UserId,
    string UserName,
    string DisplayName,
    string Action,
    int ScoreSnapshot,
    string ReasonSnapshot,
    DateTime? LockUntil,
    bool IsPermanent,
    string Note,
    long OperatorId,
    string OperatorName,
    DateTime CreatedAt);

internal sealed class LockUserRequest
{
    public int? DurationHours { get; set; }
    public bool? Permanent { get; set; }
    public string? Note { get; set; }
}

internal sealed class UnlockUserRequest
{
    public bool ResetRisk { get; set; }
    public string? Note { get; set; }
}

internal sealed class DismissUserRequest
{
    public string? Note { get; set; }
}

internal sealed class WhitelistUserRequest
{
    public bool? Whitelisted { get; set; }
    public string? Note { get; set; }
}

internal sealed class SavePolicySettingsRequest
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
    public List<int>? CustomHostingAsns { get; set; }
    public string ManagedStorageDirectory { get; set; } = "";
    public string MmdbAccessMode { get; set; } = LoginGuardIds.MmdbAccessModes.MemoryMapped;
    public bool AlertEmailEnabled { get; set; }
    public string? AlertEmailRecipients { get; set; }
    public int AlertCooldownHours { get; set; } = 6;
}

internal sealed class UpdateMmdbSlotRequest
{
    public bool Enabled { get; set; }
    public string Mode { get; set; } = LoginGuardIds.MmdbModes.Remote;
    public string Format { get; set; } = LoginGuardIds.MmdbFormats.GeoIp2City;
    public string ExternalPath { get; set; } = "";
    public string RemoteUrl { get; set; } = "";
    public bool AutoUpdate { get; set; } = true;
    public int UpdateIntervalDays { get; set; } = LoginGuardIds.DefaultUpdateIntervalDays;
}

internal sealed class SyncMmdbSlotRequest
{
    public string? RemoteUrl { get; set; }
    public string? Format { get; set; }
    public bool? AutoUpdate { get; set; }
    public int? UpdateIntervalDays { get; set; }
    public bool Force { get; set; }
}

internal sealed record SyncMmdbSlotResponse(
    MmdbSlotStatus Slot,
    bool Changed,
    string Message);

internal sealed record SyncAllMmdbResponse(
    MmdbOverviewResponse Overview,
    int UpdatedCount,
    int UnchangedCount,
    int FailedCount,
    string Message);

internal sealed class MmdbLookupRequest
{
    public string Ip { get; set; } = "";
}

internal sealed record MmdbLookupResponse(
    IpLookupDiagnostics Lookup,
    ProxyHealthStatus ProxyHealth);

internal sealed record MmdbOverviewResponse(
    string ManagedStorageDirectory,
    string AccessMode,
    IReadOnlyList<MmdbSlotStatus> Slots);

internal sealed record ActionResultResponse(
    bool Ok,
    string Message,
    bool? IsLockedOut = null,
    DateTimeOffset? LockoutEnd = null,
    int? RiskScore = null,
    string? RiskLevel = null,
    bool? IsWhitelisted = null);

internal sealed record ErrorResponse(string Code, string Detail);
