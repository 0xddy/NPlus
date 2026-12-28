using System.Text.RegularExpressions;
using NetPress.Plugins.Dbo.Engine;
using NetPress.Plugins.Dbo.Settings;

namespace NetPress.Plugins.Dbo.Browser;

/// <summary>数据表 / 视图 / 触发器清单与可视化 DDL 管理服务。</summary>
internal sealed partial class TableSchemaService(
    DboConnectionAccessor accessor,
    DboSettingsStore settingsStore,
    TableOwnershipClassifier ownershipClassifier,
    DboCacheSynchronizer cacheSync)
{
    public async Task<ObjectsListResponse> ListObjectsAsync(
        string kind,
        string? ownershipFilter,
        string? search,
        string? sort,
        CancellationToken ct)
    {
        await using var borrowed = await accessor.BorrowAsync(ct).ConfigureAwait(false);
        var conn = borrowed.Connection;
        var dialect = accessor.Dialect;
        var normalizedKind = string.IsNullOrWhiteSpace(kind) ? "tables" : kind.Trim().ToLowerInvariant();

        if (normalizedKind == "views")
        {
            var views = await dialect.ListViewsAsync(conn, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(search))
            {
                views = views.Where(v => v.Name.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            }

            return new ObjectsListResponse("views", [], views, []);
        }

        if (normalizedKind == "triggers")
        {
            var triggers = await dialect.ListTriggersAsync(conn, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(search))
            {
                var kw = search.Trim();
                triggers = triggers.Where(t =>
                    t.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)
                    || t.TableName.Contains(kw, StringComparison.OrdinalIgnoreCase)).ToList();
            }

            return new ObjectsListResponse("triggers", [], [], triggers);
        }

        var rawTables = await dialect.ListRawTablesAsync(conn, ct).ConfigureAwait(false);
        var ownerCtx = await ownershipClassifier.LoadContextAsync(conn, dialect, rawTables, ct).ConfigureAwait(false);

        var enriched = rawTables.Select(t =>
        {
            var (own, label, highImpact) = ownershipClassifier.Classify(t.Name, t.Kind, ownerCtx);
            return t with { Ownership = own, OwnerLabel = label, IsHighImpact = highImpact };
        }).AsEnumerable();

        if (!string.IsNullOrWhiteSpace(ownershipFilter) && !string.Equals(ownershipFilter, "all", StringComparison.OrdinalIgnoreCase))
        {
            enriched = ownershipFilter.ToLowerInvariant() switch
            {
                "plugins" => enriched.Where(static t => t.Ownership is "plugin_active" or "plugin_disabled" or "plugin_suspected_orphan"),
                var exact => enriched.Where(t => string.Equals(t.Ownership, exact, StringComparison.OrdinalIgnoreCase)),
            };
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var kw = search.Trim();
            enriched = enriched.Where(t =>
                t.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)
                || (t.OwnerLabel?.Contains(kw, StringComparison.OrdinalIgnoreCase) == true));
        }

        enriched = (sort ?? "name").ToLowerInvariant() switch
        {
            "size_desc" => enriched.OrderByDescending(static t => (t.DataBytes ?? 0) + (t.IndexBytes ?? 0)).ThenBy(static t => t.Name, StringComparer.OrdinalIgnoreCase),
            "rows_desc" => enriched.OrderByDescending(static t => t.RowCount ?? -1).ThenBy(static t => t.Name, StringComparer.OrdinalIgnoreCase),
            _ => enriched.OrderBy(static t => t.Name, StringComparer.OrdinalIgnoreCase),
        };

        return new ObjectsListResponse("tables", [.. enriched], [], []);
    }

    public async Task<DbTableSchema> GetTableSchemaAsync(string tableName, CancellationToken ct)
    {
        await using var borrowed = await accessor.BorrowAsync(ct).ConfigureAwait(false);
        var conn = borrowed.Connection;
        var dialect = accessor.Dialect;

        var schema = await dialect.GetTableSchemaAsync(conn, tableName.Trim(), ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"数据表或视图不存在：{tableName}");
        var tableNames = await dialect.ListTableNamesAsync(conn, ct).ConfigureAwait(false);
        var ownerCtx = await ownershipClassifier.LoadContextAsync(conn, dialect, tableNames, ct).ConfigureAwait(false);
        var (own, label, highImpact) = ownershipClassifier.Classify(schema.Name, schema.Kind, ownerCtx);
        return schema with { Ownership = own, OwnerLabel = label, IsHighImpact = highImpact };
    }

    public async Task<DdlActionResult> CreateTableAsync(CreateTableRequest req, DboAuditActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        ValidateNewIdentifier(req.TableName, "表名");
        if (req.Columns is null || req.Columns.Count == 0)
        {
            throw new ArgumentException("至少需要定义一列。");
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in req.Columns)
        {
            ValidateNewIdentifier(col.Name, "列名");
            ValidateDataType(col.DataType);
            if (!seen.Add(col.Name))
            {
                throw new ArgumentException($"列名重复：{col.Name}");
            }
        }

        var sql = accessor.Dialect.BuildCreateTableSql(req.TableName.Trim(), req.Columns);
        if (req.PreviewOnly)
        {
            return new DdlActionResult(true, true, [sql]);
        }

        return await ExecuteDdlAsync([sql], "dbo.table-create", "dbo:table", req.TableName.Trim(), $"创建数据表 {req.TableName.Trim()}", actor, ct).ConfigureAwait(false);
    }

    public async Task<DdlActionResult> AddColumnAsync(string tableName, ColumnMutationRequest req, DboAuditActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var schema = await GetTableSchemaAsync(tableName, ct).ConfigureAwait(false);
        ValidateNewIdentifier(req.Column.Name, "列名");
        ValidateDataType(req.Column.DataType);
        if (!string.IsNullOrWhiteSpace(req.Column.AfterColumn)
            && !schema.Columns.Any(c => string.Equals(c.Name, req.Column.AfterColumn.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException($"参照列不存在：{req.Column.AfterColumn}");
        }

        var sql = accessor.Dialect.BuildAddColumnSql(schema.Name, req.Column);
        if (req.PreviewOnly)
        {
            return new DdlActionResult(true, true, [sql]);
        }

        return await ExecuteDdlAsync([sql], "dbo.column-add", "dbo:table", schema.Name, $"为表 {schema.Name} 新增列 {req.Column.Name}", actor, ct).ConfigureAwait(false);
    }

    public async Task<DdlActionResult> AlterColumnAsync(string tableName, string columnName, ColumnMutationRequest req, DboAuditActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var schema = await GetTableSchemaAsync(tableName, ct).ConfigureAwait(false);
        var existing = schema.Columns.FirstOrDefault(c => string.Equals(c.Name, columnName, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"列不存在：{columnName}");

        ValidateNewIdentifier(req.Column.Name, "新列名");
        ValidateDataType(req.Column.DataType);

        IReadOnlyList<DbTriggerSummary> triggers = [];
        if (accessor.Engine == DbEngineKind.Sqlite)
        {
            await using var b = await accessor.BorrowAsync(ct).ConfigureAwait(false);
            triggers = await accessor.Dialect.ListTriggersAsync(b.Connection, ct).ConfigureAwait(false);
        }

        var plan = accessor.Dialect.BuildAlterColumnPlan(schema, existing, req.Column, triggers);
        if (plan.RequiresManualRebuild)
        {
            return new DdlActionResult(true, req.PreviewOnly, [], true, plan.RebuildScript, plan.Notice);
        }

        if (plan.SafeRebuildSteps is { Count: > 0 })
        {
            if (req.PreviewOnly)
            {
                return new DdlActionResult(true, true, plan.SafeRebuildSteps, RequiresManualRebuild: false, RebuildScript: plan.RebuildScript, Notice: plan.Notice);
            }

            return await ExecuteSqliteSafeRebuildAsync(
                plan.SafeRebuildSteps,
                "dbo.column-alter",
                "dbo:table",
                schema.Name,
                $"安全重建 SQLite 表 {schema.Name} 修改列 {existing.Name} -> {req.Column.Name}",
                actor,
                ct).ConfigureAwait(false);
        }

        if (plan.Statements.Count == 0)
        {
            return new DdlActionResult(true, req.PreviewOnly, [], Notice: "未检测到列属性变更。");
        }

        if (req.PreviewOnly)
        {
            return new DdlActionResult(true, true, plan.Statements);
        }

        return await ExecuteDdlAsync(plan.Statements, "dbo.column-alter", "dbo:table", schema.Name, $"修改表 {schema.Name} 列 {existing.Name} -> {req.Column.Name}", actor, ct).ConfigureAwait(false);
    }

    public async Task<DdlActionResult> DropColumnAsync(string tableName, string columnName, DboAuditActor actor, CancellationToken ct)
    {
        var schema = await GetTableSchemaAsync(tableName, ct).ConfigureAwait(false);
        var existing = schema.Columns.FirstOrDefault(c => string.Equals(c.Name, columnName, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"列不存在：{columnName}");
        var sql = accessor.Dialect.BuildDropColumnSql(schema.Name, existing.Name);
        return await ExecuteDdlAsync([sql], "dbo.column-drop", "dbo:table", schema.Name, $"删除表 {schema.Name} 的列 {existing.Name}", actor, ct).ConfigureAwait(false);
    }

    public async Task<DdlActionResult> CreateIndexAsync(string tableName, CreateIndexRequest req, DboAuditActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var schema = await GetTableSchemaAsync(tableName, ct).ConfigureAwait(false);
        ValidateNewIdentifier(req.IndexName, "索引名");
        if (req.Columns is null || req.Columns.Count == 0)
        {
            throw new ArgumentException("请至少选择一个索引列。");
        }

        var validatedCols = new List<string>(req.Columns.Count);
        foreach (var col in req.Columns)
        {
            var match = schema.Columns.FirstOrDefault(c => string.Equals(c.Name, col, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"列不存在：{col}");
            validatedCols.Add(match.Name);
        }

        var sql = accessor.Dialect.BuildCreateIndexSql(schema.Name, req.IndexName.Trim(), validatedCols, req.Unique);
        if (req.PreviewOnly)
        {
            return new DdlActionResult(true, true, [sql]);
        }

        return await ExecuteDdlAsync([sql], "dbo.index-create", "dbo:table", schema.Name, $"为表 {schema.Name} 创建索引 {req.IndexName.Trim()}", actor, ct).ConfigureAwait(false);
    }

    public async Task<DdlActionResult> DropIndexAsync(string tableName, string indexName, DboAuditActor actor, CancellationToken ct)
    {
        var schema = await GetTableSchemaAsync(tableName, ct).ConfigureAwait(false);
        var existing = schema.Indexes.FirstOrDefault(i => string.Equals(i.Name, indexName, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"索引不存在：{indexName}");
        if (existing.IsPrimary)
        {
            throw new ArgumentException("不支持直接通过此操作删除主键索引。");
        }

        var sql = accessor.Dialect.BuildDropIndexSql(schema.Name, existing.Name);
        return await ExecuteDdlAsync([sql], "dbo.index-drop", "dbo:table", schema.Name, $"删除表 {schema.Name} 的索引 {existing.Name}", actor, ct).ConfigureAwait(false);
    }

    public async Task<DdlActionResult> RenameTableAsync(string tableName, RenameTableRequest req, DboAuditActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var schema = await GetTableSchemaAsync(tableName, ct).ConfigureAwait(false);
        ValidateNewIdentifier(req.NewName, "新表名");
        var sql = accessor.Dialect.BuildRenameTableSql(schema.Name, req.NewName.Trim());
        return await ExecuteDdlAsync([sql], "dbo.table-rename", "dbo:table", schema.Name, $"重命名表 {schema.Name} -> {req.NewName.Trim()}", actor, ct).ConfigureAwait(false);
    }

    public async Task<DdlActionResult> CopyTableAsync(string tableName, CopyTableRequest req, DboAuditActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var schema = await GetTableSchemaAsync(tableName, ct).ConfigureAwait(false);
        ValidateNewIdentifier(req.TargetTable, "目标表名");
        var stmts = accessor.Dialect.BuildCopyTableSql(schema, req.TargetTable.Trim(), req.CopyData);
        return await ExecuteDdlAsync(stmts, "dbo.table-copy", "dbo:table", req.TargetTable.Trim(), $"复制表 {schema.Name} 至 {req.TargetTable.Trim()}（含数据：{req.CopyData}）", actor, ct).ConfigureAwait(false);
    }

    public async Task<DdlActionResult> TruncateTableAsync(string tableName, TruncateTableRequest req, DboAuditActor actor, CancellationToken ct)
    {
        var schema = await GetTableSchemaAsync(tableName, ct).ConfigureAwait(false);
        var stmts = accessor.Dialect.BuildTruncateTableSql(schema.Name, req.ResetIdentity);
        return await ExecuteDdlAsync(stmts, "dbo.table-truncate", "dbo:table", schema.Name, $"清空数据表 {schema.Name}", actor, ct).ConfigureAwait(false);
    }

    public async Task<DdlActionResult> DropTableAsync(string tableName, DropTableRequest req, DboAuditActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var schema = await GetTableSchemaAsync(tableName, ct).ConfigureAwait(false);
        if (!string.Equals(req.ConfirmTableName?.Trim(), schema.Name, StringComparison.Ordinal))
        {
            throw new ArgumentException("确认表名与目标表名不一致，已取消删除。");
        }

        var sql = accessor.Dialect.BuildDropTableSql(schema.Name);
        return await ExecuteDdlAsync([sql], "dbo.table-drop", "dbo:table", schema.Name, $"删除数据表 {schema.Name}", actor, ct).ConfigureAwait(false);
    }

    public async Task<DdlActionResult> SaveViewAsync(SaveViewRequest req, DboAuditActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        ValidateNewIdentifier(req.ViewName, "视图名");
        if (string.IsNullOrWhiteSpace(req.SelectSql))
        {
            throw new ArgumentException("视图 SELECT 查询不能为空。");
        }

        var trimmedSelect = req.SelectSql.Trim();
        if (!trimmedSelect.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
            && !trimmedSelect.StartsWith("WITH", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("视图定义必须以 SELECT 或 WITH 开头。");
        }

        var stmts = accessor.Dialect.BuildSaveViewSql(req.ViewName.Trim(), trimmedSelect, req.ReplaceExisting);
        return await ExecuteDdlAsync(stmts, "dbo.view-save", "dbo:view", req.ViewName.Trim(), $"保存视图 {req.ViewName.Trim()}", actor, ct).ConfigureAwait(false);
    }

    public async Task<DdlActionResult> DropViewAsync(string viewName, DboAuditActor actor, CancellationToken ct)
    {
        await using var b = await accessor.BorrowAsync(ct).ConfigureAwait(false);
        var views = await accessor.Dialect.ListViewsAsync(b.Connection, ct).ConfigureAwait(false);
        var existing = views.FirstOrDefault(v => string.Equals(v.Name, viewName, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"视图不存在：{viewName}");
        var sql = accessor.Dialect.BuildDropViewSql(existing.Name);
        return await ExecuteDdlAsync([sql], "dbo.view-drop", "dbo:view", existing.Name, $"删除视图 {existing.Name}", actor, ct).ConfigureAwait(false);
    }

    public async Task<DdlActionResult> DropTriggerAsync(string tableName, string triggerName, DboAuditActor actor, CancellationToken ct)
    {
        await using var b = await accessor.BorrowAsync(ct).ConfigureAwait(false);
        var triggers = await accessor.Dialect.ListTriggersAsync(b.Connection, ct).ConfigureAwait(false);
        var existing = triggers.FirstOrDefault(t =>
            string.Equals(t.Name, triggerName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(t.TableName, tableName, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"表 {tableName} 上不存在触发器：{triggerName}");
        var sql = accessor.Dialect.BuildDropTriggerSql(existing.TableName, existing.Name);
        return await ExecuteDdlAsync([sql], "dbo.trigger-drop", "dbo:trigger", $"{existing.TableName}.{existing.Name}", $"删除触发器 {existing.Name}（表 {existing.TableName}）", actor, ct).ConfigureAwait(false);
    }

    private async Task<DdlActionResult> ExecuteSqliteSafeRebuildAsync(
        IReadOnlyList<string> steps,
        string auditAction,
        string objectType,
        string objectId,
        string summary,
        DboAuditActor actor,
        CancellationToken ct)
    {
        await using var conn = await accessor.OpenStandaloneAsync(ct).ConfigureAwait(false);
        var originalFk = await SqliteDialect.ScalarLongAsync(conn, "PRAGMA foreign_keys", ct).ConfigureAwait(false);

        await using (var offCmd = conn.CreateCommand())
        {
            offCmd.CommandText = "PRAGMA foreign_keys = OFF;";
            await offCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        try
        {
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            try
            {
                foreach (var sql in steps)
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandTimeout = 60;
                    cmd.CommandText = sql;
                    try
                    {
                        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        ex.Data[DboErrorFormatter.FailedSqlDataKey] = sql;
                        throw;
                    }
                }

                // 在 COMMIT 前编程检查 PRAGMA foreign_key_check，发现任何违规行立即回滚
                var violations = new List<string>();
                await using (var fkCmd = conn.CreateCommand())
                {
                    fkCmd.Transaction = tx;
                    fkCmd.CommandText = "PRAGMA foreign_key_check;";
                    await using var reader = await fkCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        var tbl = reader.IsDBNull(0) ? "?" : reader.GetString(0);
                        var rowid = reader.IsDBNull(1) ? "?" : reader.GetValue(1)?.ToString();
                        var parent = reader.IsDBNull(2) ? "?" : reader.GetString(2);
                        violations.Add($"{tbl}(rowid={rowid}) -> {parent}");
                        if (violations.Count >= 5)
                        {
                            break;
                        }
                    }
                }

                if (violations.Count > 0)
                {
                    await tx.RollbackAsync(ct).ConfigureAwait(false);
                    throw new InvalidOperationException($"表重建后检测到外键约束违规，已自动回滚全部变更：{string.Join("；", violations)}");
                }

                await tx.CommitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { /* 已回滚 */ }
                throw;
            }
        }
        finally
        {
            if (originalFk != 0)
            {
                await using var onCmd = conn.CreateCommand();
                onCmd.CommandText = "PRAGMA foreign_keys = ON;";
                await onCmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        var settings = await settingsStore.ReadAsync(ct).ConfigureAwait(false);
        var cacheResult = new CacheSyncResult(true, []);
        if (settings.AutoInvalidateCacheOnWrite)
        {
            cacheResult = await cacheSync.SyncAfterWriteAsync(ct).ConfigureAwait(false);
        }

        await cacheSync.WriteAuditAsync(actor, auditAction, objectType, objectId, objectId, summary, null, ct).ConfigureAwait(false);
        return new DdlActionResult(true, false, steps, CacheRefreshed: settings.AutoInvalidateCacheOnWrite && cacheResult.Succeeded, CacheWarnings: cacheResult.Warnings);
    }

    private async Task<DdlActionResult> ExecuteDdlAsync(
        IReadOnlyList<string> statements,
        string auditAction,
        string objectType,
        string objectId,
        string summary,
        DboAuditActor actor,
        CancellationToken ct)
    {
        await using var conn = await accessor.OpenStandaloneAsync(ct).ConfigureAwait(false);
        var wrapInTx = statements.Count > 1 && accessor.Engine is DbEngineKind.Sqlite or DbEngineKind.PostgreSql;
        if (wrapInTx)
        {
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            try
            {
                foreach (var sql in statements)
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandTimeout = 60;
                    cmd.CommandText = sql;
                    try
                    {
                        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        ex.Data[DboErrorFormatter.FailedSqlDataKey] = sql;
                        throw;
                    }
                }

                await tx.CommitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { /* 已回滚 */ }
                throw;
            }
        }
        else
        {
            foreach (var sql in statements)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandTimeout = 60;
                cmd.CommandText = sql;
                try
                {
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ex.Data[DboErrorFormatter.FailedSqlDataKey] = sql;
                    throw;
                }
            }
        }

        var settings = await settingsStore.ReadAsync(ct).ConfigureAwait(false);
        var cacheResult = new CacheSyncResult(true, []);
        if (settings.AutoInvalidateCacheOnWrite)
        {
            cacheResult = await cacheSync.SyncAfterWriteAsync(ct).ConfigureAwait(false);
        }

        await cacheSync.WriteAuditAsync(actor, auditAction, objectType, objectId, objectId, summary, null, ct).ConfigureAwait(false);
        return new DdlActionResult(true, false, statements, CacheRefreshed: settings.AutoInvalidateCacheOnWrite && cacheResult.Succeeded, CacheWarnings: cacheResult.Warnings);
    }

    internal static void ValidateNewIdentifier(string? identifier, string fieldLabel)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new ArgumentException($"{fieldLabel}不能为空。");
        }

        var trimmed = identifier.Trim();
        if (trimmed.Length > 64 || !SafeIdentifierRegex().IsMatch(trimmed))
        {
            throw new ArgumentException($"{fieldLabel}不合法：仅允许字母、数字与下划线，以字母或下划线开头，长度不超过 64。");
        }
    }

    private static void ValidateDataType(string? dataType)
    {
        if (string.IsNullOrWhiteSpace(dataType))
        {
            throw new ArgumentException("列数据类型不能为空。");
        }

        var trimmed = dataType.Trim();
        if (trimmed.Length > 80 || !SafeDataTypeRegex().IsMatch(trimmed))
        {
            throw new ArgumentException($"列数据类型格式不合法：{dataType}");
        }
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeIdentifierRegex();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_\s\(\),]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeDataTypeRegex();
}
