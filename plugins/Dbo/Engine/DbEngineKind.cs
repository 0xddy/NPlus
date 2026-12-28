using System.Text.Json.Serialization;

namespace NetPress.Plugins.Dbo.Engine;

/// <summary>受支持的 NetPress 数据库引擎枚举。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DbEngineKind>))]
internal enum DbEngineKind
{
    Sqlite,
    PostgreSql,
    MySql,
}

internal sealed record EngineParamItem(string Name, string Value, string? Note = null);

internal sealed record DatabaseStatsSnapshot(
    string EngineName,
    string EngineLabel,
    string Version,
    string DatabaseName,
    long TotalBytes,
    long? WalBytes,
    long? ReclaimableBytes,
    string? ModeSummary,
    IReadOnlyList<EngineParamItem> Parameters);

internal sealed record DbTableSummary(
    string Name,
    string? Schema,
    string Kind,            // table | virtual | shadow
    string Ownership,       // core | system | plugin_active | plugin_disabled | plugin_suspected_orphan | custom
    string? OwnerLabel,
    long? RowCount,
    bool IsRowCountExact,
    long? DataBytes,
    long? IndexBytes,
    long? ExtraBytes,       // SQLite: null; PG: n_dead_tup; MySQL: DATA_FREE (单表展示，不跨表累加)
    string? ExtraLabel,
    bool HasPrimaryKey,
    bool IsWithoutRowId,
    bool IsHighImpact);

internal sealed record DbViewSummary(
    string Name,
    string? Schema,
    string Definition);

internal sealed record DbTriggerSummary(
    string Name,
    string TableName,
    string? Schema,
    string Timing,
    string Event,
    string Definition);

internal sealed record DbColumnInfo(
    string Name,
    string DataType,
    bool IsNullable,
    string? DefaultValue,
    bool IsPrimaryKey,
    int PrimaryKeyOrdinal,
    bool IsAutoIncrement,
    bool IsUnique,
    bool IsWritable,        // 排除隐藏列与生成列（全链路统一使用）
    bool IsGenerated,
    bool IsBinary,
    bool IsJson,
    bool IsTextLike,
    bool IsSensitive,
    string? Comment,
    string? GeneratedExpression = null,
    string? IdentityMode = null,
    bool IsDefaultExpression = false,
    string? ExtraAttributes = null);

internal sealed record DbIndexInfo(
    string Name,
    bool IsPrimary,
    bool IsUnique,
    string Type,
    IReadOnlyList<string> Columns,
    string? Definition);

internal sealed record DbForeignKeyInfo(
    string Name,
    IReadOnlyList<string> Columns,
    string ReferencedTable,
    IReadOnlyList<string> ReferencedColumns,
    string OnDelete,
    string OnUpdate);

internal sealed record DbTableSchema(
    string Name,
    string? Schema,
    string Kind,
    string Ownership,
    string? OwnerLabel,
    bool IsWithoutRowId,
    bool CanUseRowIdFallback,
    bool IsHighImpact,
    long? ApproximateRows,
    long? DataBytes,
    long? IndexBytes,
    IReadOnlyList<DbColumnInfo> Columns,
    IReadOnlyList<DbIndexInfo> Indexes,
    IReadOnlyList<DbForeignKeyInfo> ForeignKeys,
    string Ddl,
    string? RawTableDdl = null);

internal sealed record MaintenanceActionItem(
    string Id,
    string Label,
    string Description,
    bool Dangerous,
    bool AllowCleanupRole,
    bool SupportsTableScope,
    bool RequiresTableScope = false);

internal sealed record MaintenanceResultRow(
    string Target,
    string Operation,
    string Status,
    string Message);

internal sealed record MaintenanceExecutionResult(
    string Action,
    bool Succeeded,
    long? BeforeBytes,
    long? AfterBytes,
    int DurationMs,
    string Summary,
    IReadOnlyList<MaintenanceResultRow> Details);

internal sealed record ColumnSpecInput(
    string Name,
    string DataType,
    bool Nullable = true,
    bool PrimaryKey = false,
    bool AutoIncrement = false,
    bool Unique = false,
    string? DefaultValue = null,
    string? Comment = null,
    string? AfterColumn = null);

internal sealed record AlterColumnPlan(
    IReadOnlyList<string> Statements,
    bool RequiresManualRebuild,
    string? RebuildScript,
    string? Notice,
    IReadOnlyList<string>? SafeRebuildSteps = null);

internal sealed record SqlTemplateItem(
    string Id,
    string Title,
    string Category,
    string Sql);
