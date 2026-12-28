namespace NetPress.Plugins.CloudMedia;

/// <summary>Cloud Media 插件固定标识、能力、任务、路由、锁名与枚举常量。</summary>
internal static class CloudMediaIds
{
    public const string Plugin = "netpress.cloud-media";
    public const string TablePrefix = "netpress_cloud_media_";
    public const string SettingsKey = "netpress.cloud-media.settings";
    public const string SettingsLock = "netpress.cloud-media:settings";
    public const string SyncRunLock = "netpress.cloud-media:sync-run";
    public const string MaintenanceLock = "netpress.cloud-media:maintenance";
    public const string SecretProtectionPurpose = "netpress.cloud-media:credentials:v1";

    public const string View = "cloud-media:view";
    public const string Manage = "cloud-media:manage";

    public const string AdminPath = "/admin/cloud-media";
    public const string AdminObjectsPath = "/admin/cloud-media/objects";
    public const string AdminSettingsPath = "/admin/cloud-media/settings";
    public const string AdminBucketPath = "/admin/cloud-media/bucket";

    public const string SyncBatchJob = "netpress.cloud-media.sync-batch";
    public const string MaintenanceJob = "netpress.cloud-media.maintenance";

    public const int DefaultBatchSize = 20;
    public const int SliceSoftBudgetSeconds = 90;
    public const int MaxKnownBaseUrls = 10;
    public const long DefaultMediaMaxSize = 20L * 1024 * 1024;
    public const string DefaultMediaPublicPath = "/media";

    public static class Acls
    {
        public const string None = "none";
        public const string PublicRead = "public-read";
        public const string Private = "private";

        public static bool IsKnown(string? value) => value is None or PublicRead or Private;
    }

    public static class Roles
    {
        public const string Original = "original";
        public const string Variant = "variant";
        public const string EditedBackup = "edited_backup";
        public const string Animation = "animation";
        public const string Unknown = "unknown";
    }

    public static class SyncStates
    {
        public const string Synced = "synced";
        public const string Failed = "failed";
    }

    public static class RunTypes
    {
        public const string Offload = "offload";
        public const string RemoveLocal = "remove_local";
        public const string Recall = "recall";
        public const string Verify = "verify";
        public const string BucketImport = "bucket_import";

        public static bool IsKnown(string? value) =>
            value is Offload or RemoveLocal or Recall or Verify or BucketImport;
    }

    public static class RunStatuses
    {
        public const string Running = "running";
        public const string Paused = "paused";
        public const string Cancelling = "cancelling";
        public const string Completed = "completed";
        public const string Cancelled = "cancelled";
        public const string Failed = "failed";

        public static bool IsActive(string? value) => value is Running or Paused or Cancelling;
        public static bool IsTerminal(string? value) => value is Completed or Cancelled or Failed;
    }
}
