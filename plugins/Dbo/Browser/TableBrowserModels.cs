using System.Text.Json;
using NetPress.Plugins.Dbo.Engine;

namespace NetPress.Plugins.Dbo.Browser;

internal sealed record ObjectsListResponse(
    string Kind,
    IReadOnlyList<DbTableSummary> Tables,
    IReadOnlyList<DbViewSummary> Views,
    IReadOnlyList<DbTriggerSummary> Triggers);

internal sealed record CreateTableRequest(
    string TableName,
    IReadOnlyList<ColumnSpecInput> Columns,
    bool PreviewOnly = false);

internal sealed record ColumnMutationRequest(
    ColumnSpecInput Column,
    bool PreviewOnly = false);

internal sealed record CreateIndexRequest(
    string IndexName,
    IReadOnlyList<string> Columns,
    bool Unique = false,
    bool PreviewOnly = false);

internal sealed record RenameTableRequest(string NewName);

internal sealed record CopyTableRequest(string TargetTable, bool CopyData = true);

internal sealed record TruncateTableRequest(bool ResetIdentity = false);

internal sealed record DropTableRequest(string ConfirmTableName);

internal sealed record SaveViewRequest(string ViewName, string SelectSql, bool ReplaceExisting = true);

internal sealed record DdlActionResult(
    bool Succeeded,
    bool PreviewOnly,
    IReadOnlyList<string> Statements,
    bool RequiresManualRebuild = false,
    string? RebuildScript = null,
    string? Notice = null,
    bool CacheRefreshed = false,
    IReadOnlyList<string>? CacheWarnings = null);

internal sealed record RowFilterCondition(
    string Column,
    string Op,          // eq | neq | like | not_like | gt | gte | lt | lte | in | is_null | is_not_null
    string? Value = null);

internal sealed record RowQueryRequest(
    int Page = 1,
    int PageSize = 50,
    string? SortBy = null,
    string? SortDir = null,     // asc | desc
    string? Search = null,
    string FilterLogic = "AND", // AND | OR
    IReadOnlyList<RowFilterCondition>? Filters = null,
    bool? RevealSensitive = null,
    string SearchMatchMode = "contains");

internal sealed record RowCellDto(
    string? Value,
    bool IsNull,
    bool IsMasked = false,
    bool IsBinary = false,
    long? BinaryLength = null,
    bool Truncated = false);

internal sealed record RowEntryDto(
    Dictionary<string, string?> PrimaryKeys,
    long? RowId,
    Dictionary<string, RowCellDto> Cells);

internal sealed record RowQueryResponse(
    string TableName,
    int Page,
    int PageSize,
    long TotalRows,
    int TotalPages,
    bool HasPrimaryKey,
    bool UsesRowId,
    bool RevealSensitive,
    bool IsHighImpact,
    IReadOnlyList<DbColumnInfo> Columns,
    IReadOnlyList<RowEntryDto> Rows);

internal sealed record RowKeySelector(
    Dictionary<string, string?>? PrimaryKeys = null,
    long? RowId = null);

internal sealed record RowGetRequest(
    Dictionary<string, string?>? PrimaryKeys = null,
    long? RowId = null,
    bool RevealSensitive = true);

internal sealed record RowBlobRequest(
    string Column,
    Dictionary<string, string?>? PrimaryKeys = null,
    long? RowId = null);

internal sealed record RowInsertRequest(Dictionary<string, JsonElement?> Values);

internal sealed record RowUpdateRequest(
    Dictionary<string, string?>? PrimaryKeys,
    long? RowId,
    Dictionary<string, JsonElement?> Values);

internal sealed record RowDeleteRequest(IReadOnlyList<RowKeySelector> Rows);

internal sealed record RowMutateResult(
    bool Succeeded,
    int AffectedRows,
    string Message,
    bool CacheRefreshed,
    IReadOnlyList<string> CacheWarnings);

internal sealed record DatabaseSearchRequest(
    string Query,
    string MatchMode = "contains",   // contains | exact | prefix
    string Scope = "all",            // all | core | plugins | custom
    IReadOnlyList<string>? Tables = null);

internal sealed record DatabaseSearchHit(
    string TableName,
    string Ownership,
    string? OwnerLabel,
    long MatchCount,
    IReadOnlyList<string> MatchedColumns);

internal sealed record DatabaseSearchResponse(
    string Query,
    string MatchMode,
    int ScannedTables,
    long TotalMatches,
    int DurationMs,
    IReadOnlyList<DatabaseSearchHit> Hits,
    int FailedTables = 0,
    IReadOnlyList<string>? FailedTableErrors = null);
