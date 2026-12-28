namespace NetPress.Plugins.Dbo.Cleanup;

internal sealed record CleanupItemScan(
    string Id,
    string Group,            // safe | caution
    string Title,
    string Description,
    string TableName,
    long Count,
    long EstimatedBytes,
    bool DefaultChecked,
    string PolicySummary,
    string? WarningNote = null,
    bool CanPreview = false);

internal sealed record SuspectedOrphanPlugin(
    string CandidateId,
    long DocumentCount,
    long SettingCount,
    IReadOnlyList<string> Tables,
    IReadOnlyList<string> MigrationTables,
    string Notice);

internal sealed record CleanupScanReport(
    DateTimeOffset ScannedAt,
    IReadOnlyList<CleanupItemScan> Items,
    IReadOnlyList<SuspectedOrphanPlugin> SuspectedOrphans);

internal sealed record CleanupExecuteRequest(IReadOnlyList<string> Items);

internal sealed record CleanupItemResult(
    string Id,
    string Title,
    long Deleted,
    long Skipped,
    string Status,           // succeeded | queued | skipped | failed
    string Message);

internal sealed record CleanupExecuteResult(
    bool Succeeded,
    long TotalDeleted,
    long TotalSkipped,
    long? BeforeBytes,
    long? AfterBytes,
    int DurationMs,
    bool CacheRefreshed,
    IReadOnlyList<string> CacheWarnings,
    IReadOnlyList<CleanupItemResult> Results);

internal sealed record OrphanPluginCleanupRequest(
    string CandidateId,
    bool DeleteDocuments,
    bool DeleteSettings,
    IReadOnlyList<string> DropTables);

internal sealed record OrphanPluginCleanupResult(
    string CandidateId,
    long DeletedDocuments,
    long DeletedSettings,
    IReadOnlyList<string> DroppedTables,
    bool CacheRefreshed,
    IReadOnlyList<string> CacheWarnings);

internal sealed record StaleDraftPreviewItem(
    long Id,
    string Type,
    string Title,
    DateTimeOffset UpdatedAt,
    long CommentCount,
    long RevisionCount);

internal sealed record CleanupRunSummaryDto(
    long Id,
    string Trigger,
    string Actor,
    string Kind,
    string SummaryJson,
    long TotalAffected,
    long? ReclaimedBytes,
    int DurationMs,
    string Status,
    string? ErrorMessage,
    DateTimeOffset CreatedAt);

internal sealed record OverviewResponse(
    Engine.DatabaseStatsSnapshot Stats,
    int TotalTables,
    int CoreTables,
    int PluginTables,
    int SuspectedOrphanTables,
    int ViewCount,
    long EstimatedTotalRows,
    CleanupRunSummaryDto? LastRun,
    IReadOnlyList<Engine.MaintenanceActionItem> MaintenanceActions,
    bool CanManage,
    bool HasSearchRebuild);
