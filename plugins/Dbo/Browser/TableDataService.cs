using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using NetPress.Plugins.Dbo.Engine;
using NetPress.Plugins.Dbo.Settings;

namespace NetPress.Plugins.Dbo.Browser;

/// <summary>单表数据分页浏览、参数化筛选、高敏列掩码与行级 CRUD 服务。</summary>
internal sealed class TableDataService(
    DboConnectionAccessor accessor,
    TableSchemaService schemaService,
    DboSettingsStore settingsStore,
    DboCacheSynchronizer cacheSync)
{
    private const int CellPreviewMaxChars = 16 * 1024;
    private const string RowIdAlias = "__dbo_rowid";

    public async Task<RowQueryResponse> QueryRowsAsync(string tableName, RowQueryRequest req, CancellationToken ct)
    {
        var schema = await schemaService.GetTableSchemaAsync(tableName, ct).ConfigureAwait(false);
        var settings = await settingsStore.ReadAsync(ct).ConfigureAwait(false);

        var page = Math.Max(1, req.Page);
        var pageSize = req.PageSize is >= 1 and <= 200 ? req.PageSize : settings.DefaultPageSize;
        var revealSensitive = req.RevealSensitive ?? !settings.MaskSensitiveColumnsByDefault;
        var pkCols = schema.Columns.Where(static c => c.IsPrimaryKey).OrderBy(static c => c.PrimaryKeyOrdinal).ToList();
        var usesRowId = pkCols.Count == 0 && schema.CanUseRowIdFallback;

        await using var borrowed = await accessor.BorrowAsync(ct).ConfigureAwait(false);
        var conn = borrowed.Connection;
        var d = accessor.Dialect;
        var qTable = d.QuoteTable(schema.Name, schema.Schema);

        var whereParams = new List<(string Name, object? Value, DbColumnInfo? Col)>();
        var whereSql = BuildWhereClause(schema, d, req.Search, req.SearchMatchMode, req.FilterLogic, req.Filters, whereParams);

        long totalRows;
        await using (var countCmd = borrowed.CreateCommand($"SELECT COUNT(*) FROM {qTable}{whereSql}"))
        {
            foreach (var (name, val, col) in whereParams)
            {
                d.AddParameter(countCmd, name, val, col);
            }

            var scalar = await countCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            totalRows = scalar is null or DBNull ? 0L : Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
        }

        var orderSql = BuildOrderByClause(schema, d, req.SortBy, req.SortDir, pkCols, usesRowId);
        var pkSet = new HashSet<string>(pkCols.Select(static c => c.Name), StringComparer.OrdinalIgnoreCase);
        var binaryLenCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var selectCols = new List<string>(schema.Columns.Count + 1);
        if (usesRowId)
        {
            selectCols.Add($"_rowid_ AS {d.QuoteIdentifier(RowIdAlias)}");
        }

        foreach (var col in schema.Columns)
        {
            var qCol = d.QuoteIdentifier(col.Name);
            // 列表浏览不对非主键二进制列加载整块 BLOB，只查字节长度
            if (col.IsBinary && !pkSet.Contains(col.Name))
            {
                binaryLenCols.Add(col.Name);
                var lenExpr = d.Kind == DbEngineKind.Sqlite ? $"LENGTH({qCol})" : $"OCTET_LENGTH({qCol})";
                selectCols.Add($"{lenExpr} AS {qCol}");
            }
            else
            {
                selectCols.Add(qCol);
            }
        }

        var offset = (long)(page - 1) * pageSize;
        var rows = new List<RowEntryDto>(pageSize);
        await using (var dataCmd = borrowed.CreateCommand(
            $"SELECT {string.Join(", ", selectCols)} FROM {qTable}{whereSql}{orderSql} LIMIT @limit OFFSET @offset"))
        {
            foreach (var (name, val, col) in whereParams)
            {
                d.AddParameter(dataCmd, name, val, col);
            }

            d.AddParameter(dataCmd, "@limit", pageSize);
            d.AddParameter(dataCmd, "@offset", offset);

            await using var reader = await dataCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                rows.Add(ReadRowEntry(reader, schema.Columns, pkCols, usesRowId, revealSensitive, truncate: true, binaryLenCols));
            }
        }

        var totalPages = totalRows == 0 ? 1 : (int)Math.Ceiling(totalRows / (double)pageSize);
        return new RowQueryResponse(
            TableName: schema.Name,
            Page: page,
            PageSize: pageSize,
            TotalRows: totalRows,
            TotalPages: totalPages,
            HasPrimaryKey: pkCols.Count > 0,
            UsesRowId: usesRowId,
            RevealSensitive: revealSensitive,
            IsHighImpact: schema.IsHighImpact,
            Columns: schema.Columns,
            Rows: rows);
    }

    public async Task<RowEntryDto> GetSingleRowAsync(string tableName, RowGetRequest req, CancellationToken ct)
    {
        var schema = await schemaService.GetTableSchemaAsync(tableName, ct).ConfigureAwait(false);
        var pkCols = schema.Columns.Where(static c => c.IsPrimaryKey).OrderBy(static c => c.PrimaryKeyOrdinal).ToList();
        var usesRowId = pkCols.Count == 0 && schema.CanUseRowIdFallback;

        await using var borrowed = await accessor.BorrowAsync(ct).ConfigureAwait(false);
        var d = accessor.Dialect;
        var keyParams = new List<(string Name, object? Value, DbColumnInfo? Col)>();
        var keyWhere = BuildKeyWhereClause(schema, d, pkCols, usesRowId, new RowKeySelector(req.PrimaryKeys, req.RowId), keyParams);

        var selectCols = new List<string>(schema.Columns.Count + 1);
        if (usesRowId)
        {
            selectCols.Add($"_rowid_ AS {d.QuoteIdentifier(RowIdAlias)}");
        }

        selectCols.AddRange(schema.Columns.Select(c => d.QuoteIdentifier(c.Name)));

        await using var cmd = borrowed.CreateCommand(
            $"SELECT {string.Join(", ", selectCols)} FROM {d.QuoteTable(schema.Name, schema.Schema)} WHERE {keyWhere} LIMIT 2");
        foreach (var (name, val, col) in keyParams)
        {
            d.AddParameter(cmd, name, val, col);
        }

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            throw new KeyNotFoundException("未找到指定的数据行（可能已被删除或表结构已重建）。");
        }

        return ReadRowEntry(reader, schema.Columns, pkCols, usesRowId, req.RevealSensitive, truncate: false);
    }

    public async Task StreamBlobCellAsync(string tableName, RowBlobRequest req, HttpResponse response, CancellationToken ct)
    {
        var schema = await schemaService.GetTableSchemaAsync(tableName, ct).ConfigureAwait(false);
        var col = schema.Columns.FirstOrDefault(c => string.Equals(c.Name, req.Column, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"列不存在：{req.Column}");
        var pkCols = schema.Columns.Where(static c => c.IsPrimaryKey).OrderBy(static c => c.PrimaryKeyOrdinal).ToList();
        var usesRowId = pkCols.Count == 0 && schema.CanUseRowIdFallback;

        await using var borrowed = await accessor.BorrowAsync(ct).ConfigureAwait(false);
        var d = accessor.Dialect;
        var keyParams = new List<(string Name, object? Value, DbColumnInfo? Col)>();
        var keyWhere = BuildKeyWhereClause(schema, d, pkCols, usesRowId, new RowKeySelector(req.PrimaryKeys, req.RowId), keyParams);

        await using var cmd = borrowed.CreateCommand(
            $"SELECT {d.QuoteIdentifier(col.Name)} FROM {d.QuoteTable(schema.Name, schema.Schema)} WHERE {keyWhere} LIMIT 1");
        foreach (var (name, val, c) in keyParams)
        {
            d.AddParameter(cmd, name, val, c);
        }

        await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false) || await reader.IsDBNullAsync(0, ct).ConfigureAwait(false))
        {
            throw new KeyNotFoundException("该单元格为空（NULL）。");
        }

        var fileName = $"{schema.Name}-{col.Name}.bin".Replace("\"", "", StringComparison.Ordinal);
        response.ContentType = "application/octet-stream";
        response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";

        try
        {
            await using var stream = reader.GetStream(0);
            await stream.CopyToAsync(response.Body, 81920, ct).ConfigureAwait(false);
        }
        catch (InvalidCastException)
        {
            var fallback = Encoding.UTF8.GetBytes(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? "");
            await response.Body.WriteAsync(fallback, ct).ConfigureAwait(false);
        }
    }

    public async Task<(byte[] Bytes, string FileName)> ReadBlobCellAsync(string tableName, RowBlobRequest req, CancellationToken ct)
    {
        var schema = await schemaService.GetTableSchemaAsync(tableName, ct).ConfigureAwait(false);
        var col = schema.Columns.FirstOrDefault(c => string.Equals(c.Name, req.Column, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"列不存在：{req.Column}");
        var pkCols = schema.Columns.Where(static c => c.IsPrimaryKey).OrderBy(static c => c.PrimaryKeyOrdinal).ToList();
        var usesRowId = pkCols.Count == 0 && schema.CanUseRowIdFallback;

        await using var borrowed = await accessor.BorrowAsync(ct).ConfigureAwait(false);
        var d = accessor.Dialect;
        var keyParams = new List<(string Name, object? Value, DbColumnInfo? Col)>();
        var keyWhere = BuildKeyWhereClause(schema, d, pkCols, usesRowId, new RowKeySelector(req.PrimaryKeys, req.RowId), keyParams);

        await using var cmd = borrowed.CreateCommand(
            $"SELECT {d.QuoteIdentifier(col.Name)} FROM {d.QuoteTable(schema.Name, schema.Schema)} WHERE {keyWhere} LIMIT 1");
        foreach (var (name, val, c) in keyParams)
        {
            d.AddParameter(cmd, name, val, c);
        }

        var raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (raw is null or DBNull)
        {
            throw new KeyNotFoundException("该单元格为空（NULL）。");
        }

        var bytes = raw switch
        {
            byte[] b => b,
            string s => Encoding.UTF8.GetBytes(s),
            _ => Encoding.UTF8.GetBytes(Convert.ToString(raw, CultureInfo.InvariantCulture) ?? ""),
        };

        return (bytes, $"{schema.Name}-{col.Name}.bin");
    }

    public async Task<RowMutateResult> InsertRowAsync(string tableName, RowInsertRequest req, DboAuditActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var schema = await schemaService.GetTableSchemaAsync(tableName, ct).ConfigureAwait(false);
        EnsureTableMutable(schema);

        var colMap = schema.Columns.Where(static c => c.IsWritable).ToDictionary(static c => c.Name, StringComparer.OrdinalIgnoreCase);
        var cols = new List<DbColumnInfo>();
        var vals = new List<object?>();
        foreach (var (key, elem) in req.Values)
        {
            if (!colMap.TryGetValue(key, out var col))
            {
                continue;
            }

            // 自增主键留空时交由数据库生成
            if (col.IsAutoIncrement && (elem is null || elem.Value.ValueKind == JsonValueKind.Null || (elem.Value.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(elem.Value.GetString()))))
            {
                continue;
            }

            cols.Add(col);
            vals.Add(ConvertJsonElement(elem, col, accessor.Engine));
        }

        if (cols.Count == 0)
        {
            throw new ArgumentException("请至少提供一个可写字段的值。");
        }

        var d = accessor.Dialect;
        var colNames = string.Join(", ", cols.Select(c => d.QuoteIdentifier(c.Name)));
        var paramNames = string.Join(", ", cols.Select((_, i) => $"@v{i}"));
        var sql = $"INSERT INTO {d.QuoteTable(schema.Name, schema.Schema)} ({colNames}) VALUES ({paramNames})";

        // 通过 EF Core ExecuteSqlRawAsync 执行，自动触发宿主 DatabaseRevisionCommandInterceptor 推进公开读取缓存版本
        var dbParams = CreateDetachedParameters(cols.Select((c, i) => ($"@v{i}", vals[i], (DbColumnInfo?)c)));
        var affected = await accessor.DbContext.Database.ExecuteSqlRawAsync(sql, dbParams, ct).ConfigureAwait(false);

        var (cacheOk, warnings) = await SyncCacheIfEnabledAsync(schema.Name, ct).ConfigureAwait(false);
        await cacheSync.WriteAuditAsync(actor, "dbo.row-create", "dbo:table", schema.Name, schema.Name, $"向表 {schema.Name} 新增 1 行记录（字段：{string.Join(", ", cols.Select(static c => c.Name))}）。", null, ct).ConfigureAwait(false);
        return new RowMutateResult(true, affected, $"已向 {schema.Name} 新增 {affected} 行。", cacheOk, warnings);
    }

    public async Task<RowMutateResult> UpdateRowAsync(string tableName, RowUpdateRequest req, DboAuditActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var schema = await schemaService.GetTableSchemaAsync(tableName, ct).ConfigureAwait(false);
        EnsureTableMutable(schema);
        var pkCols = schema.Columns.Where(static c => c.IsPrimaryKey).OrderBy(static c => c.PrimaryKeyOrdinal).ToList();
        var usesRowId = pkCols.Count == 0 && schema.CanUseRowIdFallback;

        var colMap = schema.Columns.Where(static c => c.IsWritable).ToDictionary(static c => c.Name, StringComparer.OrdinalIgnoreCase);
        var setCols = new List<DbColumnInfo>();
        var setVals = new List<object?>();
        foreach (var (key, elem) in req.Values)
        {
            if (!colMap.TryGetValue(key, out var col))
            {
                continue;
            }

            setCols.Add(col);
            setVals.Add(ConvertJsonElement(elem, col, accessor.Engine));
        }

        if (setCols.Count == 0)
        {
            throw new ArgumentException("未提供任何可修改字段。");
        }

        var d = accessor.Dialect;
        var keyParams = new List<(string Name, object? Value, DbColumnInfo? Col)>();
        var keyWhere = BuildKeyWhereClause(schema, d, pkCols, usesRowId, new RowKeySelector(req.PrimaryKeys, req.RowId), keyParams);
        var setSql = string.Join(", ", setCols.Select((c, i) => $"{d.QuoteIdentifier(c.Name)} = @u{i}"));
        var sql = $"UPDATE {d.QuoteTable(schema.Name, schema.Schema)} SET {setSql} WHERE {keyWhere}";

        int affected;
        await using (var tx = await accessor.DbContext.Database.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            var allParams = new List<(string Name, object? Value, DbColumnInfo? Col)>(setCols.Count + keyParams.Count);
            for (var i = 0; i < setCols.Count; i++)
            {
                allParams.Add(($"@u{i}", setVals[i], setCols[i]));
            }

            allParams.AddRange(keyParams);
            var dbParams = CreateDetachedParameters(allParams);
            affected = await accessor.DbContext.Database.ExecuteSqlRawAsync(sql, dbParams, ct).ConfigureAwait(false);
            if (affected != 1)
            {
                await tx.RollbackAsync(ct).ConfigureAwait(false);
                throw new InvalidOperationException($"预期更新 1 行，实际匹配 {affected} 行，已自动回滚（请刷新列表后重试）。");
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        var (cacheOk, warnings) = await SyncCacheIfEnabledAsync(schema.Name, ct).ConfigureAwait(false);
        var changedNames = setCols.Select(c => c.IsSensitive ? c.Name + "([REDACTED])" : c.Name);
        await cacheSync.WriteAuditAsync(actor, "dbo.row-update", "dbo:table", schema.Name, schema.Name, $"修改表 {schema.Name} 1 行（变更列：{string.Join(", ", changedNames)}）。", null, ct).ConfigureAwait(false);
        return new RowMutateResult(true, affected, $"已更新 {schema.Name} 的 1 行记录。", cacheOk, warnings);
    }

    public async Task<RowMutateResult> DeleteRowsAsync(string tableName, RowDeleteRequest req, DboAuditActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        if (req.Rows is null || req.Rows.Count == 0)
        {
            throw new ArgumentException("请至少选择一行待删除记录。");
        }

        var schema = await schemaService.GetTableSchemaAsync(tableName, ct).ConfigureAwait(false);
        EnsureTableMutable(schema);
        var pkCols = schema.Columns.Where(static c => c.IsPrimaryKey).OrderBy(static c => c.PrimaryKeyOrdinal).ToList();
        var usesRowId = pkCols.Count == 0 && schema.CanUseRowIdFallback;
        var d = accessor.Dialect;

        // 按主键或 rowid 去重
        var dedup = new List<RowKeySelector>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in req.Rows)
        {
            var sig = usesRowId
                ? $"rowid:{row.RowId}"
                : string.Join("|", pkCols.Select(c => $"{c.Name}={row.PrimaryKeys?.GetValueOrDefault(c.Name) ?? "<null>"}"));
            if (seen.Add(sig))
            {
                dedup.Add(row);
            }
        }

        var totalDeleted = 0;
        await using (var tx = await accessor.DbContext.Database.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            foreach (var selector in dedup)
            {
                var keyParams = new List<(string Name, object? Value, DbColumnInfo? Col)>();
                var keyWhere = BuildKeyWhereClause(schema, d, pkCols, usesRowId, selector, keyParams);
                var delSql = $"DELETE FROM {d.QuoteTable(schema.Name, schema.Schema)} WHERE {keyWhere}";
                var dbParams = CreateDetachedParameters(keyParams);

                var affected = await accessor.DbContext.Database.ExecuteSqlRawAsync(delSql, dbParams, ct).ConfigureAwait(false);
                if (affected > 1)
                {
                    await tx.RollbackAsync(ct).ConfigureAwait(false);
                    throw new InvalidOperationException($"单行主键条件匹配了 {affected} 行，已中止并回滚删除。");
                }

                totalDeleted += affected;
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        var (cacheOk, warnings) = await SyncCacheIfEnabledAsync(schema.Name, ct).ConfigureAwait(false);
        await cacheSync.WriteAuditAsync(actor, "dbo.row-delete", "dbo:table", schema.Name, schema.Name, $"从表 {schema.Name} 删除 {totalDeleted} 行记录。", null, ct).ConfigureAwait(false);
        return new RowMutateResult(true, totalDeleted, $"已删除 {totalDeleted} 行记录。", cacheOk, warnings);
    }

    internal static string BuildWhereClause(
        DbTableSchema schema,
        IDboDialect d,
        string? search,
        string? searchMatchMode,
        string? filterLogic,
        IReadOnlyList<RowFilterCondition>? filters,
        List<(string Name, object? Value, DbColumnInfo? Col)> parameters)
    {
        var clauses = new List<string>();
        var colMap = schema.Columns.ToDictionary(static c => c.Name, StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var searchable = schema.Columns.Where(static c => !c.IsBinary).ToList();
            if (searchable.Count > 0)
            {
                var mode = searchMatchMode is "exact" or "prefix" ? searchMatchMode : "contains";
                var pName = $"@s{parameters.Count}";
                parameters.Add((pName, LikePatternHelper.BuildPattern(search.Trim(), mode), null));
                var orParts = searchable.Select(c => d.FormatLikePredicate(d.QuoteIdentifier(c.Name), pName, caseInsensitive: true));
                clauses.Add("(" + string.Join(" OR ", orParts) + ")");
            }
        }

        if (filters is { Count: > 0 })
        {
            var filterParts = new List<string>();
            foreach (var f in filters)
            {
                if (!colMap.TryGetValue(f.Column, out var col))
                {
                    throw new ArgumentException($"筛选列不存在：{f.Column}");
                }

                var qCol = d.QuoteIdentifier(col.Name);
                var op = (f.Op ?? "eq").Trim().ToLowerInvariant();
                switch (op)
                {
                    case "is_null":
                        filterParts.Add($"{qCol} IS NULL");
                        break;
                    case "is_not_null":
                        filterParts.Add($"{qCol} IS NOT NULL");
                        break;
                    case "like":
                    case "not_like":
                    {
                        var pName = $"@f{parameters.Count}";
                        parameters.Add((pName, LikePatternHelper.BuildPattern(f.Value ?? "", "contains"), null));
                        var expr = d.FormatLikePredicate(qCol, pName, caseInsensitive: true);
                        filterParts.Add(op == "not_like" ? $"NOT ({expr})" : expr);
                        break;
                    }
                    case "in":
                    {
                        var items = (f.Value ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                        if (items.Length == 0)
                        {
                            break;
                        }

                        var pNames = new List<string>(items.Length);
                        foreach (var item in items.Take(100))
                        {
                            var pName = $"@f{parameters.Count}";
                            parameters.Add((pName, CoerceStringValue(item, col, d.Kind), col));
                            pNames.Add(pName);
                        }

                        filterParts.Add($"{qCol} IN ({string.Join(", ", pNames)})");
                        break;
                    }
                    default:
                    {
                        var sqlOp = op switch
                        {
                            "eq" => "=",
                            "neq" => "<>",
                            "gt" => ">",
                            "gte" => ">=",
                            "lt" => "<",
                            "lte" => "<=",
                            _ => throw new ArgumentException($"不支持的筛选操作符：{f.Op}"),
                        };
                        var pName = $"@f{parameters.Count}";
                        parameters.Add((pName, CoerceStringValue(f.Value ?? "", col, d.Kind), col));
                        filterParts.Add($"{qCol} {sqlOp} {pName}");
                        break;
                    }
                }
            }

            if (filterParts.Count > 0)
            {
                var joiner = string.Equals(filterLogic, "OR", StringComparison.OrdinalIgnoreCase) ? " OR " : " AND ";
                clauses.Add("(" + string.Join(joiner, filterParts) + ")");
            }
        }

        return clauses.Count == 0 ? "" : " WHERE " + string.Join(" AND ", clauses);
    }

    private static string BuildOrderByClause(
        DbTableSchema schema,
        IDboDialect d,
        string? sortBy,
        string? sortDir,
        List<DbColumnInfo> pkCols,
        bool usesRowId)
    {
        var dir = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase) ? "DESC" : "ASC";
        if (!string.IsNullOrWhiteSpace(sortBy))
        {
            var match = schema.Columns.FirstOrDefault(c => string.Equals(c.Name, sortBy.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                var parts = new List<string> { $"{d.QuoteIdentifier(match.Name)} {dir}" };
                // 追加主键或 rowid 作为稳定次排序键，避免非唯一列分页出现重复或漏行
                foreach (var pk in pkCols)
                {
                    if (!string.Equals(pk.Name, match.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        parts.Add($"{d.QuoteIdentifier(pk.Name)} ASC");
                    }
                }

                if (pkCols.Count == 0 && usesRowId)
                {
                    parts.Add("_rowid_ ASC");
                }

                return " ORDER BY " + string.Join(", ", parts);
            }
        }

        if (pkCols.Count > 0)
        {
            return " ORDER BY " + string.Join(", ", pkCols.Select(c => $"{d.QuoteIdentifier(c.Name)} ASC"));
        }

        return usesRowId ? " ORDER BY _rowid_ ASC" : "";
    }

    private static string BuildKeyWhereClause(
        DbTableSchema schema,
        IDboDialect d,
        List<DbColumnInfo> pkCols,
        bool usesRowId,
        RowKeySelector selector,
        List<(string Name, object? Value, DbColumnInfo? Col)> parameters)
    {
        if (pkCols.Count > 0)
        {
            if (selector.PrimaryKeys is null)
            {
                throw new ArgumentException("缺少主键值。");
            }

            var parts = new List<string>(pkCols.Count);
            foreach (var pk in pkCols)
            {
                if (!selector.PrimaryKeys.TryGetValue(pk.Name, out var rawVal))
                {
                    throw new ArgumentException($"缺少主键列 {pk.Name} 的值。");
                }

                var pName = $"@pk{parameters.Count}";
                parameters.Add((pName, rawVal is null ? null : CoerceStringValue(rawVal, pk, d.Kind), pk));
                parts.Add($"{d.QuoteIdentifier(pk.Name)} = {pName}");
            }

            return string.Join(" AND ", parts);
        }

        if (usesRowId)
        {
            if (!selector.RowId.HasValue)
            {
                throw new ArgumentException("无主键表操作缺少 rowid 标识。");
            }

            parameters.Add(("@rowid", selector.RowId.Value, null));
            return "_rowid_ = @rowid";
        }

        throw new InvalidOperationException($"表 {schema.Name} 没有主键，请先在「表结构」添加主键或通过 SQL 控制台带精确条件操作。");
    }

    private static RowEntryDto ReadRowEntry(
        DbDataReader reader,
        IReadOnlyList<DbColumnInfo> columns,
        List<DbColumnInfo> pkCols,
        bool usesRowId,
        bool revealSensitive,
        bool truncate,
        HashSet<string>? binaryLenCols = null)
    {
        var offset = usesRowId ? 1 : 0;
        long? rowId = usesRowId && !reader.IsDBNull(0) ? Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture) : null;
        var cells = new Dictionary<string, RowCellDto>(columns.Count, StringComparer.Ordinal);
        var pks = new Dictionary<string, string?>(pkCols.Count, StringComparer.Ordinal);
        var pkSet = new HashSet<string>(pkCols.Select(static c => c.Name), StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < columns.Count; i++)
        {
            var col = columns[i];
            var ord = i + offset;
            if (reader.IsDBNull(ord))
            {
                cells[col.Name] = new RowCellDto(null, IsNull: true);
                if (pkSet.Contains(col.Name))
                {
                    pks[col.Name] = null;
                }

                continue;
            }

            if (binaryLenCols is not null && binaryLenCols.Contains(col.Name))
            {
                var len = Convert.ToInt64(reader.GetValue(ord), CultureInfo.InvariantCulture);
                cells[col.Name] = new RowCellDto($"[Binary · {len} B]", false, IsBinary: true, BinaryLength: len);
                continue;
            }

            var raw = reader.GetValue(ord);
            if (raw is byte[] bytes)
            {
                cells[col.Name] = new RowCellDto($"[Binary · {bytes.Length} B]", false, IsBinary: true, BinaryLength: bytes.Length);
                if (pkSet.Contains(col.Name))
                {
                    pks[col.Name] = "0x" + Convert.ToHexString(bytes);
                }

                continue;
            }

            var str = FormatScalarToString(raw);
            if (pkSet.Contains(col.Name))
            {
                pks[col.Name] = str;
            }

            if (col.IsSensitive && !revealSensitive)
            {
                cells[col.Name] = new RowCellDto("••••••••", false, IsMasked: true);
                continue;
            }

            if (truncate && str.Length > CellPreviewMaxChars)
            {
                cells[col.Name] = new RowCellDto(str[..CellPreviewMaxChars], false, Truncated: true);
            }
            else
            {
                cells[col.Name] = new RowCellDto(str, false);
            }
        }

        return new RowEntryDto(pks, rowId, cells);
    }

    private object[] CreateDetachedParameters(IEnumerable<(string Name, object? Value, DbColumnInfo? Col)> items)
    {
        var conn = accessor.DbContext.Database.GetDbConnection();
        using var tmpCmd = conn.CreateCommand();
        var list = new List<object>();
        foreach (var (name, val, col) in items)
        {
            var p = accessor.Dialect.AddParameter(tmpCmd, name, val, col);
            tmpCmd.Parameters.Remove(p);
            list.Add(p);
        }

        return [.. list];
    }

    internal static string FormatScalarToString(object raw) => raw switch
    {
        DateTime dt => (dt.Kind == DateTimeKind.Utc ? dt : dt.ToUniversalTime()).ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset dto => dto.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        _ => Convert.ToString(raw, CultureInfo.InvariantCulture) ?? "",
    };

    private static void EnsureTableMutable(DbTableSchema schema)
    {
        if (string.Equals(schema.Kind, "view", StringComparison.OrdinalIgnoreCase)
            || string.Equals(schema.Kind, "shadow", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"对象 {schema.Name}（{schema.Kind}）不支持行级直接修改。");
        }
    }

    private async Task<(bool Ok, IReadOnlyList<string> Warnings)> SyncCacheIfEnabledAsync(string tableName, CancellationToken ct)
    {
        if (tableName.StartsWith(DboIds.TablePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return (false, []);
        }

        var settings = await settingsStore.ReadAsync(ct).ConfigureAwait(false);
        if (!settings.AutoInvalidateCacheOnWrite)
        {
            return (false, []);
        }

        var res = await cacheSync.SyncAfterWriteAsync(ct).ConfigureAwait(false);
        return (res.Succeeded, res.Warnings);
    }

    internal static object? ConvertJsonElement(JsonElement? element, DbColumnInfo col, DbEngineKind engine = DbEngineKind.Sqlite, bool preferBase64ForBinary = false)
    {
        if (element is null || element.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        var e = element.Value;
        return e.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => e.TryGetInt64(out var l) ? l : e.GetDecimal(),
            JsonValueKind.String => CoerceStringValue(e.GetString() ?? "", col, engine, preferBase64ForBinary),
            _ => DboJsonContext.SerializeElement(e),
        };
    }

    internal static object CoerceStringValue(string raw, DbColumnInfo col, DbEngineKind engine = DbEngineKind.Sqlite, bool preferBase64ForBinary = false)
    {
        if (col.IsBinary)
        {
            if (raw.StartsWith("[Binary · ", StringComparison.Ordinal) && raw.EndsWith(" B]", StringComparison.Ordinal))
            {
                throw new ArgumentException($"列 {col.Name} 是二进制列，禁止将展示占位符写入数据库。");
            }

            return DecodeBinaryString(raw, col.Name, preferBase64ForBinary);
        }

        var lower = col.DataType.ToLowerInvariant();
        if (lower.Contains("int", StringComparison.Ordinal) && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
        {
            return l;
        }

        if ((lower.Contains("bool", StringComparison.Ordinal) || lower == "tinyint(1)")
            && bool.TryParse(raw, out var b))
        {
            return b;
        }

        if ((lower.Contains("dec", StringComparison.Ordinal) || lower.Contains("num", StringComparison.Ordinal) || lower.Contains("real", StringComparison.Ordinal) || lower.Contains("double", StringComparison.Ordinal) || lower.Contains("float", StringComparison.Ordinal))
            && decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var dec))
        {
            return dec;
        }

        if (lower == "uuid" && Guid.TryParse(raw, out var guid))
        {
            return guid;
        }

        if (engine != DbEngineKind.Sqlite)
        {
            if (lower.Contains("timestamp with time zone", StringComparison.Ordinal) || lower == "timestamptz")
            {
                if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
                {
                    return dto.ToUniversalTime();
                }
            }
            else if (lower.StartsWith("timestamp", StringComparison.Ordinal) || lower.StartsWith("datetime", StringComparison.Ordinal) || lower == "date")
            {
                if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt))
                {
                    return engine == DbEngineKind.PostgreSql ? DateTime.SpecifyKind(dt, DateTimeKind.Unspecified) : dt;
                }
            }
        }

        return raw;
    }

    internal static byte[] DecodeBinaryString(string raw, string columnName, bool preferBase64)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0)
        {
            return [];
        }

        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("\\x", StringComparison.OrdinalIgnoreCase))
        {
            var hex = trimmed[2..];
            try { return Convert.FromHexString(hex); }
            catch (FormatException) { throw new ArgumentException($"列 {columnName} 的十六进制二进制值格式无效。"); }
        }

        if (preferBase64)
        {
            try { return Convert.FromBase64String(trimmed); }
            catch (FormatException)
            {
                if (trimmed.Length % 2 == 0)
                {
                    try { return Convert.FromHexString(trimmed); } catch (FormatException) { }
                }

                throw new ArgumentException($"列 {columnName} 需要合法的 Base64 或 0x 十六进制二进制值。");
            }
        }

        if (trimmed.Length % 2 == 0)
        {
            try { return Convert.FromHexString(trimmed); } catch (FormatException) { }
        }

        try { return Convert.FromBase64String(trimmed); }
        catch (FormatException)
        {
            throw new ArgumentException($"列 {columnName} 需要合法的十六进制（0x...）或 Base64 二进制值。");
        }
    }
}
