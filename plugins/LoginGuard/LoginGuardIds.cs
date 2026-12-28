namespace NetPress.Plugins.LoginGuard;

/// <summary>Login Guard 插件固定标识、能力、任务、路由与枚举常量。</summary>
internal static class LoginGuardIds
{
    public const string Plugin = "netpress.login-guard";
    public const string TablePrefix = "netpress_login_guard_";
    public const string SettingsKey = "netpress.login-guard";
    public const string SettingsLock = "netpress.login-guard:settings";
    public const string PruneLock = "netpress.login-guard:prune";
    public const string MmdbSyncLockPrefix = "netpress.login-guard:mmdb-sync:";

    public const string View = "login-guard:view";
    public const string Manage = "login-guard:manage";
    public const string UsersEdit = "users:edit";

    public const string AdminPath = "/admin/login-guard";
    public const string AdminRisksPath = "/admin/login-guard/risks";
    public const string AdminUsersPath = "/admin/login-guard/users";
    public const string AdminMmdbPath = "/admin/login-guard/mmdb";
    public const string AdminSettingsPath = "/admin/login-guard/settings";
    public const string AdminReviewsPath = "/admin/login-guard/reviews";

    public const string EvaluateJob = "netpress.login-guard.evaluate";
    public const string PruneJob = "netpress.login-guard.prune";
    public const string AlertDigestJob = "netpress.login-guard.alert-digest";
    public const string MmdbSyncJob = "netpress.login-guard.mmdb-sync";

    public const string DeviceCookieName = "np_lg_did";
    public const string HttpItemDeviceId = "netpress.login-guard.device-id";

    public const long MaxMmdbUploadBytes = 200L * 1024 * 1024;
    public const int MinRetentionDays = 35;
    public const int MaxRetentionDays = 365;
    public const int MinUpdateIntervalDays = 1;
    public const int MaxUpdateIntervalDays = 90;
    public const int DefaultUpdateIntervalDays = 7;

    public static class EventTypes
    {
        public const string Login = "login";
        public const string Sample = "sample";
    }

    public static class AuthMethods
    {
        public const string Cookie = "cookie";
        public const string Token = "token";
    }

    public static class NetworkTypes
    {
        public const string Residential = "residential";
        public const string Mobile = "mobile";
        public const string Hosting = "hosting";
        public const string Unknown = "unknown";
    }

    public static class RiskLevels
    {
        public const string Normal = "normal";
        public const string Watch = "watch";
        public const string Medium = "medium";
        public const string High = "high";

        public static bool IsKnown(string? value) =>
            value is Normal or Watch or Medium or High;
    }

    public static class Presets
    {
        public const string Relaxed = "relaxed";
        public const string Balanced = "balanced";
        public const string Strict = "strict";
        public const string Custom = "custom";

        public static bool IsKnown(string? value) =>
            value is Relaxed or Balanced or Strict or Custom;
    }

    public static class ReviewActions
    {
        public const string Lock = "lock";
        public const string Unlock = "unlock";
        public const string Dismiss = "dismiss";
        public const string WhitelistAdd = "whitelist_add";
        public const string WhitelistRemove = "whitelist_remove";
    }

    public static class MmdbSlots
    {
        public const string GlobalCity = "global-city";
        public const string CnPrecision = "cn-precision";
        public const string Asn = "asn";

        public static bool IsKnown(string? value) =>
            value is GlobalCity or CnPrecision or Asn;
    }

    public static class MmdbModes
    {
        public const string Remote = "remote";
        public const string Managed = "managed";
        public const string Path = "path";

        public static bool IsKnown(string? value) =>
            value is Remote or Managed or Path;
    }

    public static class MmdbSyncStatuses
    {
        public const string Ok = "ok";
        public const string Unchanged = "unchanged";
        public const string Failed = "failed";
    }

    public static class DefaultMmdbUrls
    {
        public const string GlobalCity = "https://github.com/P3TERX/GeoLite.mmdb/releases/latest/download/GeoLite2-City.mmdb";
        public const string CnPrecision = "https://github.com/ljxi/GeoCN/releases/latest/download/GeoCN.mmdb";
        public const string Asn = "https://github.com/P3TERX/GeoLite.mmdb/releases/latest/download/GeoLite2-ASN.mmdb";

        public static string ForSlot(string slot) => slot switch
        {
            MmdbSlots.GlobalCity => GlobalCity,
            MmdbSlots.CnPrecision => CnPrecision,
            MmdbSlots.Asn => Asn,
            _ => "",
        };
    }

    public static class MmdbFormats
    {
        public const string GeoIp2City = "geoip2-city";
        public const string GeoCn = "geocn";
        public const string FlatCn = "flat-cn";
        public const string GeoIp2Asn = "geoip2-asn";

        public static bool IsKnown(string? value) =>
            value is GeoIp2City or GeoCn or FlatCn or GeoIp2Asn;
    }

    public static class MmdbAccessModes
    {
        public const string MemoryMapped = "memory-mapped";
        public const string Memory = "memory";

        public static bool IsKnown(string? value) =>
            value is MemoryMapped or Memory;
    }

    public static class Dimensions
    {
        public const string ConcurrentActive = "concurrent_active";
        public const string DeviceSpread = "device_spread";
        public const string ImpossibleTravel = "impossible_travel";
        public const string RegionPingPong = "region_pingpong";
        public const string NovelLoginRegions = "novel_login_regions";
    }
}
