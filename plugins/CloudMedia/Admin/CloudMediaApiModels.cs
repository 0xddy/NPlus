using NetPress.Plugins.CloudMedia.S3;
using NetPress.Plugins.CloudMedia.Settings;
using NetPress.Plugins.CloudMedia.Sync;

namespace NetPress.Plugins.CloudMedia.Admin;

internal sealed record ApiErrorResponse(string Title, string Detail, string Code);

internal sealed record SyncRunDto(
    long Id,
    string RunType,
    string Status,
    int TotalItems,
    int ProcessedItems,
    int SucceededItems,
    int SkippedItems,
    int FailedItems,
    long BytesTransferred,
    string SummaryMessage,
    DateTime StartedAt,
    DateTime? FinishedAt,
    DateTime UpdatedAt);

internal sealed record SyncErrorDto(
    long Id,
    long RunId,
    long? MediaId,
    string TargetPath,
    string ErrorCode,
    string ErrorMessage,
    int RetryCount,
    bool Resolved,
    DateTime CreatedAt);

internal sealed record CloudObjectDto(
    long Id,
    string LocalPath,
    long? MediaId,
    string Role,
    string Provider,
    string Bucket,
    string RemoteKey,
    long SizeBytes,
    string MimeType,
    string SyncState,
    bool LocalExists,
    bool IsExternalImport,
    string PublicUrl,
    DateTime SyncedAt,
    DateTime? VerifiedAt);

internal sealed record OverviewResponse(
    bool Enabled,
    bool Configured,
    string Provider,
    string Bucket,
    string PublicBaseUrl,
    int TotalMediaCount,
    int SyncedMediaCount,
    int PendingLocalMediaCount,
    int TrackedObjectCount,
    int CloudOnlyObjectCount,
    int DualCopyObjectCount,
    int ExternalImportCount,
    long TotalCloudBytes,
    int UnresolvedErrorCount,
    SyncRunDto? ActiveRun,
    IReadOnlyList<SyncRunDto> RecentRuns);

internal sealed record SettingsResponse(
    long Version,
    bool Enabled,
    string Provider,
    string Endpoint,
    string Region,
    string Bucket,
    string AccessKeyId,
    string SecretAccessKey,
    CloudMediaEnvOverrides EnvOverrides,
    string KeyPrefix,
    string PublicBaseUrl,
    IReadOnlyList<string> KnownBaseUrls,
    bool ForcePathStyle,
    bool UseChunkEncoding,
    bool DisablePayloadSigning,
    bool DisableDefaultChecksumValidation,
    bool SupportsConditionalPut,
    string ObjectAcl,
    bool AutoOffloadNewUploads,
    bool KeepLocalCopy,
    bool FallbackToLocalOnError,
    bool EnableObjectVersioning,
    string CacheControl,
    bool NormalizeUrlsOnSave,
    bool RewriteDeliveryUrls,
    bool RedirectMissingLocal,
    bool DeleteRemoteOnMediaDelete,
    bool ProtectExternalObjectsOnDelete,
    bool HasCloudOnlyObjects,
    long SiteMediaMaxSizeBytes,
    string SiteMediaPublicPath,
    IReadOnlyList<S3ProviderPreset> Presets);

internal sealed record StartSyncRequest(string RunType);

internal sealed record RetryErrorsRequest(IReadOnlyList<long>? ErrorIds);

internal sealed record RetryErrorsResponse(int Retried, int Succeeded, int Failed);

internal sealed record BucketImportRequest(IReadOnlyList<string> Keys);

internal sealed record SingleMediaActionResponse(long MediaId, int AffectedFiles, long BytesTransferred);

internal sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

internal sealed record SyncRunsResponse(SyncRunDto? Active, IReadOnlyList<SyncRunDto> Recent);

internal sealed record BucketBrowseResponse(
    string Prefix,
    IReadOnlyList<string> Folders,
    IReadOnlyList<BucketObjectView> Objects,
    string? NextContinuationToken,
    bool IsTruncated,
    long SiteMaxSizeBytes);

internal sealed record ObjectTextPreviewDto(
    string Key,
    string FileName,
    long SizeBytes,
    string ContentType,
    bool IsJson,
    string Text,
    bool Truncated,
    int PreviewBytes,
    DateTimeOffset? LastModified,
    string PublicUrl);
