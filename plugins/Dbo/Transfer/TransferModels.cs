using NetPress.Plugins.Dbo.Browser;

namespace NetPress.Plugins.Dbo.Transfer;

internal sealed record SqlExportRequest(
    IReadOnlyList<string>? Tables = null,
    bool IncludeStructure = true,
    bool IncludeData = true,
    bool IncludeDropTable = false,
    bool IncludeViews = true,
    bool IncludeTriggers = true);

internal sealed record TableExportRequest(
    string TableName,
    string Format = "csv",             // csv | json | sql
    bool IncludeBom = true,
    bool PreventCsvFormula = true,
    string? Search = null,
    string FilterLogic = "AND",
    IReadOnlyList<RowFilterCondition>? Filters = null);

internal sealed record SqlImportOptions(
    bool PreviewOnly = false,
    string Mode = "single_transaction", // single_transaction | continue_on_error
    string? FileName = null);

internal sealed record SqlImportErrorItem(
    int StatementIndex,
    int StartLine,
    string Snippet,
    string Message);

internal sealed record SqlImportResult(
    bool Succeeded,
    bool PreviewOnly,
    string Mode,
    bool RolledBack,
    int TotalStatements,
    int SucceededStatements,
    int FailedStatements,
    int WriteStatements,
    int DangerStatements,
    int DurationMs,
    bool CacheRefreshed,
    IReadOnlyList<string> CacheWarnings,
    IReadOnlyList<string> PreviewSnippets,
    IReadOnlyList<SqlImportErrorItem> Errors);

internal sealed record TabularColumnMapping(string SourceColumn, string TargetColumn);

internal sealed record TabularPreviewResponse(
    string Format,
    string TableName,
    IReadOnlyList<string> SourceColumns,
    IReadOnlyList<string> TargetWritableColumns,
    IReadOnlyList<TabularColumnMapping> SuggestedMappings,
    IReadOnlyList<IReadOnlyList<string?>> SampleRows);

internal sealed record TabularImportOptions(
    string TableName,
    string Format,                      // csv | json
    string ConflictMode,                // insert | ignore | upsert
    IReadOnlyList<TabularColumnMapping> Mappings,
    string? FileName = null);

internal sealed record TabularImportErrorItem(int RowNumber, string Message);

internal sealed record TabularImportResult(
    bool Succeeded,
    string TableName,
    string ConflictMode,
    int TotalRows,
    int InsertedRows,
    int UpdatedRows,
    int SkippedRows,
    int FailedRows,
    int DurationMs,
    bool CacheRefreshed,
    IReadOnlyList<string> CacheWarnings,
    IReadOnlyList<TabularImportErrorItem> Errors,
    bool UpsertCountsCombined = false);
