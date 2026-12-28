namespace NetPress.Plugins.Dbo.Sql;

internal sealed record SqlExecuteRequest(
    string Sql,
    string Mode = "execute",         // execute | dry_run | explain
    bool UseTransaction = false,
    bool ReadOnlyGuard = false,
    bool Confirmed = false,
    int? MaxRows = null,
    int? TimeoutSeconds = null);

internal sealed record SqlDangerWarning(
    int StatementIndex,
    int StartLine,
    string Reason,
    string Snippet);

internal sealed record SqlColumnMeta(string Name, string DataType);

internal sealed record SqlStatementResult(
    int Index,
    int StartLine,
    string Verb,
    bool IsQuery,
    bool Succeeded,
    int AffectedRows,
    int DurationMs,
    bool Truncated,
    IReadOnlyList<SqlColumnMeta> Columns,
    IReadOnlyList<IReadOnlyList<string?>> Rows,
    string? ErrorMessage = null,
    string? ErrorDetail = null,
    string? SqlState = null,
    string? ErrorCode = null,
    string? ExceptionType = null,
    string? FailedSql = null);

internal sealed record SqlExecuteResponse(
    bool Succeeded,
    bool RequiresConfirmation,
    string Mode,
    bool RolledBack,
    int TotalStatements,
    int SucceededStatements,
    int TotalDurationMs,
    bool CacheRefreshed,
    IReadOnlyList<string> CacheWarnings,
    string? Notice,
    IReadOnlyList<SqlDangerWarning> DangerWarnings,
    IReadOnlyList<SqlStatementResult> Results);

internal sealed record SavedQueryDto(
    long Id,
    string Name,
    string Sql,
    string? Description,
    string CreatedBy,
    DateTimeOffset UpdatedAt);

internal sealed record SaveQueryRequest(
    long? Id,
    string Name,
    string Sql,
    string? Description);

internal sealed record SqlCatalogColumn(
    string Name,
    string DataType,
    bool IsPrimaryKey);

internal sealed record SqlCatalogObject(
    string Name,
    string Kind,   // table | view | virtual
    IReadOnlyList<SqlCatalogColumn> Columns);

internal sealed record SqlCompletionCatalog(
    string Engine,
    IReadOnlyList<SqlCatalogObject> Objects);
