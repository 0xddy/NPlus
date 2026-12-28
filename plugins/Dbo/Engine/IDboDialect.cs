using System.Data.Common;
using NetPress.Plugins.Dbo.Sql;

namespace NetPress.Plugins.Dbo.Engine;

/// <summary>SQLite / PostgreSQL / MySQL 8.4+ 统一精简方言抽象。</summary>
internal interface IDboDialect
{
    DbEngineKind Kind { get; }
    string EngineName { get; }
    string EngineLabel { get; }

    /// <summary>按引擎原生规则转义单个标识符。</summary>
    string QuoteIdentifier(string identifier);

    /// <summary>转义表标识（PostgreSQL 可带 schema）。</summary>
    string QuoteTable(string tableName, string? schema = null);

    /// <summary>导出 SQL 时安全格式化字面量值。</summary>
    string FormatSqlLiteral(object? value, DbColumnInfo? column = null);

    /// <summary>安全向命令添加参数（PostgreSQL JSONB 显式绑定类型）。</summary>
    DbParameter AddParameter(DbCommand command, string name, object? value, DbColumnInfo? column = null);

    /// <summary>三库统一使用 ! 作为 LIKE 转义符。</summary>
    string FormatLikePredicate(string quotedColumn, string paramName, bool caseInsensitive);

    /// <summary>估算文本/JSON 列字节占用表达式。</summary>
    string ColumnByteLengthExpression(string quotedColumn);

    /// <summary>SQL 布尔常量（false）。</summary>
    string FalseLiteral { get; }

    /// <summary>构造只读查询计划语句。</summary>
    string BuildExplainSql(string singleQuerySql);

    /// <summary>采集数据库总体状态、体积与运行参数。</summary>
    Task<DatabaseStatsSnapshot> GetStatsAsync(DbConnection connection, CancellationToken ct);

    /// <summary>列出全部数据表（含普通/虚表/影子表原始元数据）。</summary>
    Task<IReadOnlyList<DbTableSummary>> ListRawTablesAsync(DbConnection connection, CancellationToken ct);

    /// <summary>轻量列出全部表名（不触发逐表 COUNT(*) 或体积统计，用于归属判定与单表查询）。</summary>
    Task<IReadOnlyList<string>> ListTableNamesAsync(DbConnection connection, CancellationToken ct);

    /// <summary>轻量读取当前库所有表/视图及其列元数据，供 SQL 编辑器实时自动补全使用。</summary>
    Task<SqlCompletionCatalog> GetCompletionCatalogAsync(DbConnection connection, CancellationToken ct);

    /// <summary>列出全部视图。</summary>
    Task<IReadOnlyList<DbViewSummary>> ListViewsAsync(DbConnection connection, CancellationToken ct);

    /// <summary>列出全部触发器。</summary>
    Task<IReadOnlyList<DbTriggerSummary>> ListTriggersAsync(DbConnection connection, CancellationToken ct);

    /// <summary>获取单条触发器的完整可执行 CREATE TRIGGER 语句（MySQL 通过 SHOW CREATE TRIGGER 读取）。</summary>
    Task<string> GetTriggerCreateSqlAsync(DbConnection connection, DbTriggerSummary trigger, CancellationToken ct) =>
        Task.FromResult(trigger.Definition);

    /// <summary>读取单表完整结构（列/可写标记/索引/外键/DDL）。</summary>
    Task<DbTableSchema?> GetTableSchemaAsync(DbConnection connection, string tableName, CancellationToken ct);

    /// <summary>生成建表 DDL。</summary>
    string BuildCreateTableSql(string tableName, IReadOnlyList<ColumnSpecInput> columns);

    /// <summary>生成新增列 DDL。</summary>
    string BuildAddColumnSql(string tableName, ColumnSpecInput column);

    /// <summary>生成修改列 DDL 或 SQLite 安全重建脚本。</summary>
    AlterColumnPlan BuildAlterColumnPlan(DbTableSchema schema, DbColumnInfo existing, ColumnSpecInput updated, IReadOnlyList<DbTriggerSummary> triggers);

    /// <summary>生成删除列 DDL。</summary>
    string BuildDropColumnSql(string tableName, string columnName);

    /// <summary>生成建索引 DDL。</summary>
    string BuildCreateIndexSql(string tableName, string indexName, IReadOnlyList<string> columns, bool unique);

    /// <summary>生成删索引 DDL。</summary>
    string BuildDropIndexSql(string tableName, string indexName);

    /// <summary>生成重命名表 DDL。</summary>
    string BuildRenameTableSql(string oldName, string newName);

    /// <summary>生成复制表语句集合（仅结构或结构+可写列数据）。</summary>
    IReadOnlyList<string> BuildCopyTableSql(DbTableSchema source, string targetTable, bool copyData);

    /// <summary>生成清空表语句集合。</summary>
    IReadOnlyList<string> BuildTruncateTableSql(string tableName, bool resetIdentity);

    /// <summary>生成删除表语句。</summary>
    string BuildDropTableSql(string tableName);

    /// <summary>生成创建/替换视图语句集合。</summary>
    IReadOnlyList<string> BuildSaveViewSql(string viewName, string selectSql, bool replaceExisting);

    /// <summary>生成删除视图语句。</summary>
    string BuildDropViewSql(string viewName);

    /// <summary>生成删除触发器语句。</summary>
    string BuildDropTriggerSql(string tableName, string triggerName);

    /// <summary>列出当前引擎支持的维护操作。</summary>
    IReadOnlyList<MaintenanceActionItem> GetMaintenanceActions();

    /// <summary>在独立连接上执行引擎维护操作并解析真实结果集。</summary>
    Task<MaintenanceExecutionResult> ExecuteMaintenanceAsync(
        DbConnection standaloneConnection,
        string action,
        string? targetTable,
        TimeProvider timeProvider,
        CancellationToken ct);

    /// <summary>开启原生会话/事务只读保护。</summary>
    Task<DbTransaction?> BeginNativeReadOnlyAsync(DbConnection standaloneConnection, CancellationToken ct);

    /// <summary>释放只读会话状态。</summary>
    Task EndNativeReadOnlyAsync(DbConnection standaloneConnection, DbTransaction? transaction, CancellationToken ct);

    /// <summary>获取按引擎适配的内置诊断 SQL 模板。</summary>
    IReadOnlyList<SqlTemplateItem> GetBuiltInTemplates();

    /// <summary>生成 PostgreSQL 序列校准 / SQLite FTS 重建等导出收尾脚本。</summary>
    Task<IReadOnlyList<string>> BuildPostExportSqlAsync(DbConnection connection, IReadOnlyList<DbTableSchema> exportedTables, CancellationToken ct);
}

internal static class LikePatternHelper
{
    public static string Escape(string raw) =>
        raw.Replace("!", "!!", StringComparison.Ordinal)
           .Replace("%", "!%", StringComparison.Ordinal)
           .Replace("_", "!_", StringComparison.Ordinal);

    public static string BuildPattern(string raw, string matchMode)
    {
        var escaped = Escape(raw);
        return matchMode switch
        {
            "exact" => escaped,
            "prefix" => escaped + "%",
            "suffix" => "%" + escaped,
            _ => "%" + escaped + "%",
        };
    }
}
