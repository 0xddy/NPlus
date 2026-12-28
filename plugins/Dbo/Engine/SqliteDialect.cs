using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using NetPress.Plugins.Dbo.Sql;

namespace NetPress.Plugins.Dbo.Engine;

/// <summary>SQLite 3 方言实现（table_list / table_xinfo / PRAGMA / WAL / 安全重建脚本）。</summary>
internal sealed partial class SqliteDialect : IDboDialect
{
    public static SqliteDialect Instance { get; } = new();

    public DbEngineKind Kind => DbEngineKind.Sqlite;
    public string EngineName => "sqlite";
    public string EngineLabel => "SQLite";
    public string FalseLiteral => "0";

    public string QuoteIdentifier(string identifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        return "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    public string QuoteTable(string tableName, string? schema = null) => QuoteIdentifier(tableName);

    public string FormatSqlLiteral(object? value, DbColumnInfo? column = null) => value switch
    {
        null or DBNull => "NULL",
        bool b => b ? "1" : "0",
        byte or sbyte or short or ushort or int or uint or long or ulong => Convert.ToString(value, CultureInfo.InvariantCulture)!,
        float f => float.IsFinite(f) ? f.ToString("R", CultureInfo.InvariantCulture) : "NULL",
        double d => double.IsFinite(d) ? d.ToString("R", CultureInfo.InvariantCulture) : "NULL",
        decimal m => m.ToString(CultureInfo.InvariantCulture),
        byte[] bytes => "X'" + Convert.ToHexString(bytes) + "'",
        DateTime dt => "'" + (dt.Kind == DateTimeKind.Utc ? dt : dt.ToUniversalTime()).ToString("O", CultureInfo.InvariantCulture) + "'",
        DateTimeOffset dto => "'" + dto.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) + "'",
        _ => "'" + Convert.ToString(value, CultureInfo.InvariantCulture)!.Replace("'", "''", StringComparison.Ordinal) + "'",
    };

    public DbParameter AddParameter(DbCommand command, string name, object? value, DbColumnInfo? column = null)
    {
        var p = command.CreateParameter();
        p.ParameterName = name;
        if (value is DateTime dt)
        {
            p.Value = dt.Kind == DateTimeKind.Utc ? dt : dt.ToUniversalTime();
        }
        else if (value is DateTimeOffset dto)
        {
            p.Value = dto.ToUniversalTime().UtcDateTime;
        }
        else
        {
            p.Value = value ?? DBNull.Value;
        }

        command.Parameters.Add(p);
        return p;
    }

    public string FormatLikePredicate(string quotedColumn, string paramName, bool caseInsensitive) =>
        $"CAST({quotedColumn} AS TEXT) LIKE {paramName} ESCAPE '!'";

    public string ColumnByteLengthExpression(string quotedColumn) =>
        $"COALESCE(SUM(LENGTH(CAST({quotedColumn} AS BLOB))), 0)";

    public string BuildExplainSql(string singleQuerySql) => "EXPLAIN QUERY PLAN " + singleQuerySql;

    public async Task<DatabaseStatsSnapshot> GetStatsAsync(DbConnection connection, CancellationToken ct)
    {
        var version = await ScalarStringAsync(connection, "SELECT sqlite_version()", ct).ConfigureAwait(false) ?? "3";
        var pageCount = await ScalarLongAsync(connection, "PRAGMA page_count", ct).ConfigureAwait(false);
        var pageSize = await ScalarLongAsync(connection, "PRAGMA page_size", ct).ConfigureAwait(false);
        var freelistCount = await ScalarLongAsync(connection, "PRAGMA freelist_count", ct).ConfigureAwait(false);
        var journalMode = await ScalarStringAsync(connection, "PRAGMA journal_mode", ct).ConfigureAwait(false) ?? "delete";
        var foreignKeys = await ScalarLongAsync(connection, "PRAGMA foreign_keys", ct).ConfigureAwait(false);
        var busyTimeout = await ScalarLongAsync(connection, "PRAGMA busy_timeout", ct).ConfigureAwait(false);
        var cacheSize = await ScalarLongAsync(connection, "PRAGMA cache_size", ct).ConfigureAwait(false);
        var synchronous = await ScalarLongAsync(connection, "PRAGMA synchronous", ct).ConfigureAwait(false);

        var totalBytes = pageCount * pageSize;
        long? walBytes = null;
        var dbName = "main";
        if (connection is SqliteConnection sqlite && !string.IsNullOrWhiteSpace(sqlite.DataSource) && sqlite.DataSource != ":memory:")
        {
            dbName = Path.GetFileName(sqlite.DataSource);
            if (File.Exists(sqlite.DataSource))
            {
                totalBytes = new FileInfo(sqlite.DataSource).Length;
            }

            var walPath = sqlite.DataSource + "-wal";
            if (File.Exists(walPath))
            {
                walBytes = new FileInfo(walPath).Length;
            }
        }

        var reclaimable = freelistCount * pageSize + (walBytes ?? 0);
        var parameters = new List<EngineParamItem>
        {
            new("journal_mode", journalMode.ToUpperInvariant(), "日志模式"),
            new("page_size", $"{pageSize} B", "页大小"),
            new("page_count", pageCount.ToString(CultureInfo.InvariantCulture), "总页数"),
            new("freelist_count", $"{freelistCount} ({freelistCount * pageSize / 1024} KB)", "空闲可回收页"),
            new("foreign_keys", foreignKeys != 0 ? "ON" : "OFF", "外键约束"),
            new("busy_timeout", $"{busyTimeout} ms", "锁忙等待"),
            new("cache_size", cacheSize.ToString(CultureInfo.InvariantCulture), "页缓存配置"),
            new("synchronous", synchronous.ToString(CultureInfo.InvariantCulture), "同步级别"),
        };

        return new DatabaseStatsSnapshot(
            EngineName,
            EngineLabel,
            version,
            dbName,
            totalBytes,
            walBytes,
            reclaimable,
            journalMode.ToUpperInvariant(),
            parameters);
    }

    private static readonly HashSet<(string Table, string Column)> KnownSqliteJsonColumns = new(TableColumnComparer.Instance)
    {
        ("settings", "value"),
        ("plugin_documents", "json"),
        ("shell_descriptors", "plugins"),
        ("contents", "body"),
        ("contents", "fields"),
        ("contents", "custom_fields"),
        ("terms", "fields"),
        ("content_revisions", "body"),
        ("content_revisions", "fields"),
        ("content_revisions", "custom_fields"),
        ("user_profiles", "fields"),
        ("regions", "body"),
        ("access_tokens", "scopes"),
        ("comments", "fields"),
        ("menus", "locations"),
        ("menu_items", "fields"),
        ("media_files", "variants"),
        ("jobs", "payload"),
        ("audit_logs", "details"),
    };

    private sealed class TableColumnComparer : IEqualityComparer<(string Table, string Column)>
    {
        public static TableColumnComparer Instance { get; } = new();
        public bool Equals((string Table, string Column) x, (string Table, string Column) y) =>
            string.Equals(x.Table, y.Table, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Column, y.Column, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Table, string Column) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Table),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Column));
    }

    private static bool IsSqliteJsonColumn(string tableName, string colName, string declaredType) =>
        declaredType.Contains("JSON", StringComparison.OrdinalIgnoreCase)
        || KnownSqliteJsonColumns.Contains((tableName, colName))
        || colName.EndsWith("_json", StringComparison.OrdinalIgnoreCase)
        || string.Equals(colName, "json", StringComparison.OrdinalIgnoreCase)
        || string.Equals(colName, "custom_fields", StringComparison.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<string>> ListTableNamesAsync(DbConnection connection, CancellationToken ct)
    {
        var names = new List<string>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA table_list";
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var schema = reader.IsDBNull(0) ? "main" : reader.GetString(0);
            if (!string.Equals(schema, "main", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var type = reader.IsDBNull(2) ? "table" : reader.GetString(2);
            if (!string.Equals(type, "view", StringComparison.OrdinalIgnoreCase))
            {
                names.Add(reader.GetString(1));
            }
        }

        return names;
    }

    public async Task<SqlCompletionCatalog> GetCompletionCatalogAsync(DbConnection connection, CancellationToken ct)
    {
        var entries = new List<(string Name, string Kind)>();
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "PRAGMA table_list";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var schema = reader.IsDBNull(0) ? "main" : reader.GetString(0);
                if (!string.Equals(schema, "main", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var name = reader.GetString(1);
                var rawType = reader.IsDBNull(2) ? "table" : reader.GetString(2);
                if (string.Equals(rawType, "shadow", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var kind = rawType.ToLowerInvariant() switch
                {
                    "view" => "view",
                    "virtual" => "virtual",
                    _ => "table",
                };
                entries.Add((name, kind));
            }
        }

        entries.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));

        var objects = new List<SqlCatalogObject>(entries.Count);
        foreach (var (name, kind) in entries)
        {
            var cols = new List<SqlCatalogColumn>();
            try
            {
                await using var infoCmd = connection.CreateCommand();
                infoCmd.CommandText = $"PRAGMA table_xinfo({QuoteIdentifier(name)})";
                await using var r = await infoCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    var hidden = !r.IsDBNull(6) ? r.GetInt64(6) : 0;
                    if (hidden == 1)
                    {
                        continue;
                    }

                    var colName = r.GetString(1);
                    var colType = r.IsDBNull(2) ? "" : r.GetString(2);
                    var isPk = !r.IsDBNull(5) && r.GetInt64(5) > 0;
                    cols.Add(new SqlCatalogColumn(colName, colType, isPk));
                }
            }
            catch (DbException)
            {
                // 损坏视图不阻塞整库补全目录
            }

            objects.Add(new SqlCatalogObject(name, kind, cols));
        }

        return new SqlCompletionCatalog(EngineName, objects);
    }

    public async Task<IReadOnlyList<DbTableSummary>> ListRawTablesAsync(DbConnection connection, CancellationToken ct)
    {
        var tables = new List<(string Name, string Type, bool WithoutRowId)>();
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "PRAGMA table_list";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var schema = reader.IsDBNull(0) ? "main" : reader.GetString(0);
                if (!string.Equals(schema, "main", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var name = reader.GetString(1);
                var type = reader.IsDBNull(2) ? "table" : reader.GetString(2);
                if (string.Equals(type, "view", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var wr = !reader.IsDBNull(4) && reader.GetInt64(4) != 0;
                tables.Add((name, type, wr));
            }
        }

        // 若编译启用了 dbstat，则一次性批量获取每张表的精确占用页体积
        var tableBytes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            await using var statCmd = connection.CreateCommand();
            statCmd.CommandText = "SELECT name, SUM(pgsize) FROM dbstat GROUP BY name";
            await using var reader = await statCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (!reader.IsDBNull(0) && !reader.IsDBNull(1))
                {
                    tableBytes[reader.GetString(0)] = reader.GetInt64(1);
                }
            }
        }
        catch (DbException)
        {
            // 部分 SQLite 构建未启用 SQLITE_ENABLE_DBSTAT_VTAB，优雅降级为 null
        }

        var result = new List<DbTableSummary>(tables.Count);
        foreach (var (name, type, wr) in tables)
        {
            long? rowCount = null;
            var hasPk = false;
            if (!string.Equals(type, "shadow", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    rowCount = await ScalarLongAsync(connection, $"SELECT COUNT(*) FROM {QuoteIdentifier(name)}", ct).ConfigureAwait(false);
                }
                catch (DbException)
                {
                    rowCount = null;
                }

                hasPk = await HasPrimaryKeyAsync(connection, name, ct).ConfigureAwait(false);
            }

            tableBytes.TryGetValue(name, out var bytes);
            result.Add(new DbTableSummary(
                Name: name,
                Schema: "main",
                Kind: type,
                Ownership: "custom",
                OwnerLabel: null,
                RowCount: rowCount,
                IsRowCountExact: rowCount.HasValue,
                DataBytes: tableBytes.ContainsKey(name) ? bytes : null,
                IndexBytes: null,
                ExtraBytes: null,
                ExtraLabel: null,
                HasPrimaryKey: hasPk,
                IsWithoutRowId: wr,
                IsHighImpact: false));
        }

        return result;
    }

    public async Task<IReadOnlyList<DbViewSummary>> ListViewsAsync(DbConnection connection, CancellationToken ct)
    {
        var list = new List<DbViewSummary>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name, COALESCE(sql, '') FROM sqlite_master WHERE type = 'view' ORDER BY name";
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new DbViewSummary(reader.GetString(0), "main", reader.GetString(1)));
        }

        return list;
    }

    public async Task<IReadOnlyList<DbTriggerSummary>> ListTriggersAsync(DbConnection connection, CancellationToken ct)
    {
        var list = new List<DbTriggerSummary>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name, tbl_name, COALESCE(sql, '') FROM sqlite_master WHERE type = 'trigger' ORDER BY tbl_name, name";
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var sql = reader.GetString(2);
            var (timing, ev) = ParseSqliteTriggerMeta(sql);
            list.Add(new DbTriggerSummary(reader.GetString(0), reader.GetString(1), "main", timing, ev, sql));
        }

        return list;
    }

    public async Task<DbTableSchema?> GetTableSchemaAsync(DbConnection connection, string tableName, CancellationToken ct)
    {
        string? tableType = null;
        var withoutRowId = false;
        await using (var listCmd = connection.CreateCommand())
        {
            listCmd.CommandText = "PRAGMA table_list";
            await using var reader = await listCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (string.Equals(reader.GetString(0), "main", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(reader.GetString(1), tableName, StringComparison.OrdinalIgnoreCase))
                {
                    tableName = reader.GetString(1);
                    tableType = reader.IsDBNull(2) ? "table" : reader.GetString(2);
                    withoutRowId = !reader.IsDBNull(4) && reader.GetInt64(4) != 0;
                    break;
                }
            }
        }

        if (tableType is null)
        {
            return null;
        }

        string tableDdl = "";
        await using (var ddlCmd = connection.CreateCommand())
        {
            ddlCmd.CommandText = "SELECT COALESCE(sql, '') FROM sqlite_master WHERE name = @name AND type IN ('table', 'view')";
            AddParameter(ddlCmd, "@name", tableName);
            tableDdl = (await ddlCmd.ExecuteScalarAsync(ct).ConfigureAwait(false))?.ToString() ?? "";
        }

        var (indexes, uniqueSingleCols) = await GetIndexesAsync(connection, tableName, ct).ConfigureAwait(false);

        var columns = new List<DbColumnInfo>();
        await using (var colCmd = connection.CreateCommand())
        {
            colCmd.CommandText = $"PRAGMA table_xinfo({QuoteIdentifier(tableName)})";
            await using var reader = await colCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var colName = reader.GetString(1);
                var dataType = reader.IsDBNull(2) ? "" : reader.GetString(2);
                var notNull = !reader.IsDBNull(3) && reader.GetInt64(3) != 0;
                var dflt = reader.IsDBNull(4) ? null : reader.GetString(4);
                var pkOrd = reader.IsDBNull(5) ? 0 : reader.GetInt32(5);
                var hidden = reader.IsDBNull(6) ? 0 : reader.GetInt32(6);
                var isGenerated = hidden is 2 or 3;
                var isWritable = hidden == 0;
                var isAutoInc = pkOrd == 1
                    && string.Equals(dataType, "INTEGER", StringComparison.OrdinalIgnoreCase)
                    && !withoutRowId;
                var upper = dataType.ToUpperInvariant();
                var isBinary = upper.Contains("BLOB", StringComparison.Ordinal);
                var isJson = IsSqliteJsonColumn(tableName, colName, dataType);
                var isTextLike = !isBinary && (upper.Length == 0 || upper.Contains("TEXT", StringComparison.Ordinal) || upper.Contains("CHAR", StringComparison.Ordinal) || upper.Contains("CLOB", StringComparison.Ordinal));

                columns.Add(new DbColumnInfo(
                    Name: colName,
                    DataType: string.IsNullOrWhiteSpace(dataType) ? "TEXT" : dataType,
                    IsNullable: !notNull && pkOrd == 0,
                    DefaultValue: dflt,
                    IsPrimaryKey: pkOrd > 0,
                    PrimaryKeyOrdinal: pkOrd,
                    IsAutoIncrement: isAutoInc,
                    IsUnique: uniqueSingleCols.Contains(colName),
                    IsWritable: isWritable,
                    IsGenerated: isGenerated,
                    IsBinary: isBinary,
                    IsJson: isJson,
                    IsTextLike: isTextLike,
                    IsSensitive: DboIds.IsSensitiveColumn(tableName, colName),
                    Comment: null));
            }
        }

        // 仅单列主键视为单列唯一与自增；联合主键绝不标记单列 UNIQUE 或自增
        var pkCount = columns.Count(static c => c.IsPrimaryKey);
        if (pkCount == 1)
        {
            for (var i = 0; i < columns.Count; i++)
            {
                if (columns[i].IsPrimaryKey)
                {
                    columns[i] = columns[i] with { IsUnique = true };
                }
            }
        }
        else if (pkCount > 1)
        {
            for (var i = 0; i < columns.Count; i++)
            {
                if (columns[i].IsAutoIncrement)
                {
                    columns[i] = columns[i] with { IsAutoIncrement = false };
                }
            }
        }

        var foreignKeys = await GetForeignKeysAsync(connection, tableName, ct).ConfigureAwait(false);
        var ddlBuilder = new StringBuilder(tableDdl);
        if (ddlBuilder.Length > 0 && !tableDdl.TrimEnd().EndsWith(';'))
        {
            ddlBuilder.Append(';');
        }

        foreach (var idx in indexes.Where(static i => !string.IsNullOrWhiteSpace(i.Definition)))
        {
            ddlBuilder.Append('\n').Append(idx.Definition!.TrimEnd(';')).Append(';');
        }

        long? approxRows = null;
        if (!string.Equals(tableType, "shadow", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                approxRows = await ScalarLongAsync(connection, $"SELECT COUNT(*) FROM {QuoteIdentifier(tableName)}", ct).ConfigureAwait(false);
            }
            catch (DbException)
            {
                approxRows = null;
            }
        }

        var hasPk = columns.Any(static c => c.IsPrimaryKey);
        var canUseRowId = !hasPk && string.Equals(tableType, "table", StringComparison.OrdinalIgnoreCase) && !withoutRowId;

        return new DbTableSchema(
            Name: tableName,
            Schema: "main",
            Kind: tableType,
            Ownership: "custom",
            OwnerLabel: null,
            IsWithoutRowId: withoutRowId,
            CanUseRowIdFallback: canUseRowId,
            IsHighImpact: false,
            ApproximateRows: approxRows,
            DataBytes: null,
            IndexBytes: null,
            Columns: columns,
            Indexes: indexes,
            ForeignKeys: foreignKeys,
            Ddl: ddlBuilder.ToString(),
            RawTableDdl: tableDdl);
    }

    public string BuildCreateTableSql(string tableName, IReadOnlyList<ColumnSpecInput> columns)
    {
        var pkCols = columns.Where(static c => c.PrimaryKey).ToList();
        var lines = new List<string>(columns.Count + 1);
        foreach (var c in columns)
        {
            var sb = new StringBuilder();
            sb.Append("  ").Append(QuoteIdentifier(c.Name)).Append(' ').Append(c.DataType.Trim());
            if (pkCols.Count == 1 && c.PrimaryKey)
            {
                sb.Append(" PRIMARY KEY");
                if (c.AutoIncrement && c.DataType.Trim().Equals("INTEGER", StringComparison.OrdinalIgnoreCase))
                {
                    sb.Append(" AUTOINCREMENT");
                }
            }

            if (!c.Nullable && !(pkCols.Count == 1 && c.PrimaryKey))
            {
                sb.Append(" NOT NULL");
            }

            if (c.Unique && !(pkCols.Count == 1 && c.PrimaryKey))
            {
                sb.Append(" UNIQUE");
            }

            if (!string.IsNullOrWhiteSpace(c.DefaultValue))
            {
                sb.Append(" DEFAULT ").Append(c.DefaultValue.Trim());
            }

            lines.Add(sb.ToString());
        }

        if (pkCols.Count > 1)
        {
            lines.Add($"  PRIMARY KEY ({string.Join(", ", pkCols.Select(c => QuoteIdentifier(c.Name)))})");
        }

        return $"CREATE TABLE {QuoteIdentifier(tableName)} (\n{string.Join(",\n", lines)}\n);";
    }

    public string BuildAddColumnSql(string tableName, ColumnSpecInput column)
    {
        var sb = new StringBuilder();
        sb.Append("ALTER TABLE ").Append(QuoteIdentifier(tableName))
          .Append(" ADD COLUMN ").Append(QuoteIdentifier(column.Name)).Append(' ').Append(column.DataType.Trim());
        if (!column.Nullable)
        {
            sb.Append(" NOT NULL");
        }

        if (!string.IsNullOrWhiteSpace(column.DefaultValue))
        {
            sb.Append(" DEFAULT ").Append(column.DefaultValue.Trim());
        }

        return sb.Append(';').ToString();
    }

    public AlterColumnPlan BuildAlterColumnPlan(DbTableSchema schema, DbColumnInfo existing, ColumnSpecInput updated, IReadOnlyList<DbTriggerSummary> triggers)
    {
        var onlyRename = !string.Equals(existing.Name, updated.Name, StringComparison.Ordinal)
            && string.Equals(existing.DataType, updated.DataType.Trim(), StringComparison.OrdinalIgnoreCase)
            && existing.IsNullable == updated.Nullable
            && string.Equals(existing.DefaultValue ?? "", updated.DefaultValue?.Trim() ?? "", StringComparison.Ordinal);

        if (onlyRename)
        {
            var sql = $"ALTER TABLE {QuoteIdentifier(schema.Name)} RENAME COLUMN {QuoteIdentifier(existing.Name)} TO {QuoteIdentifier(updated.Name)};";
            return new AlterColumnPlan([sql], false, null, null);
        }

        // 复杂表（含外键/CHECK/生成列/联合唯一约束/COLLATE/STRICT/WITHOUT ROWID）禁止简化重建，避免静默丢失表级约束
        var rawDdl = schema.RawTableDdl ?? schema.Ddl;
        if (HasComplexRebuildConstraints(schema, rawDdl))
        {
            return new AlterColumnPlan(
                [],
                RequiresManualRebuild: true,
                RebuildScript: null,
                Notice: "该 SQLite 表包含外键、CHECK、生成列、联合唯一约束或 COLLATE/STRICT/WITHOUT ROWID 定义；为避免自动重建丢失表级约束，不支持直接可视化改列，请参考当前表结构 DDL 在 SQL 控制台手动执行迁移。");
        }

        // 简单表：由服务端通过专用安全重建执行器执行（事务外关外键 → BEGIN IMMEDIATE → 重建 → 编程校验 foreign_key_check 并遇违规立即回滚 → COMMIT → 恢复外键）
        var tmpName = $"__dbo_rebuild_{schema.Name}";
        var newSpecs = schema.Columns
            .Where(static c => c.IsWritable)
            .Select(c => string.Equals(c.Name, existing.Name, StringComparison.OrdinalIgnoreCase)
                ? updated with { PrimaryKey = c.IsPrimaryKey, AutoIncrement = c.IsAutoIncrement, Unique = c.IsUnique }
                : new ColumnSpecInput(c.Name, c.DataType, c.IsNullable, c.IsPrimaryKey, c.IsAutoIncrement, c.IsUnique, c.DefaultValue))
            .ToList();

        var oldCopyCols = schema.Columns.Where(static c => c.IsWritable).Select(c => QuoteIdentifier(c.Name)).ToList();
        var newCopyCols = schema.Columns.Where(static c => c.IsWritable)
            .Select(c => string.Equals(c.Name, existing.Name, StringComparison.OrdinalIgnoreCase)
                ? QuoteIdentifier(updated.Name)
                : QuoteIdentifier(c.Name))
            .ToList();

        var steps = new List<string>
        {
            BuildCreateTableSql(tmpName, newSpecs),
            $"INSERT INTO {QuoteIdentifier(tmpName)} ({string.Join(", ", newCopyCols)})\nSELECT {string.Join(", ", oldCopyCols)} FROM {QuoteIdentifier(schema.Name)};",
            $"DROP TABLE {QuoteIdentifier(schema.Name)};",
            $"ALTER TABLE {QuoteIdentifier(tmpName)} RENAME TO {QuoteIdentifier(schema.Name)};",
        };

        foreach (var idx in schema.Indexes.Where(static i => !string.IsNullOrWhiteSpace(i.Definition)))
        {
            var def = idx.Definition!;
            if (!string.Equals(existing.Name, updated.Name, StringComparison.Ordinal))
            {
                def = def.Replace(QuoteIdentifier(existing.Name), QuoteIdentifier(updated.Name), StringComparison.Ordinal);
            }

            steps.Add(def.TrimEnd(';') + ";");
        }

        foreach (var trig in triggers.Where(t => string.Equals(t.TableName, schema.Name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(t.Definition)))
        {
            steps.Add(trig.Definition.TrimEnd(';') + ";");
        }

        var preview = new StringBuilder();
        preview.AppendLine("-- SQLite 事务外关外键 + 外键校验自动回滚安全重建计划（点击保存将由插件安全执行器运行）");
        preview.AppendLine("PRAGMA foreign_keys = OFF;");
        preview.AppendLine("BEGIN IMMEDIATE;");
        foreach (var step in steps)
        {
            preview.AppendLine(step);
        }

        preview.AppendLine("-- 执行器将校验 PRAGMA foreign_key_check，若存在任何违规行立即 ROLLBACK");
        preview.AppendLine("COMMIT;");
        preview.AppendLine("PRAGMA foreign_keys = ON;");

        return new AlterColumnPlan(
            [],
            RequiresManualRebuild: false,
            RebuildScript: preview.ToString(),
            Notice: "SQLite 将通过安全重建执行器完成列修改（事务外关外键并在提交前自动校验 foreign_key_check，违规自动回滚）。",
            SafeRebuildSteps: steps);
    }

    public string BuildDropColumnSql(string tableName, string columnName) =>
        $"ALTER TABLE {QuoteIdentifier(tableName)} DROP COLUMN {QuoteIdentifier(columnName)};";

    public string BuildCreateIndexSql(string tableName, string indexName, IReadOnlyList<string> columns, bool unique) =>
        $"CREATE {(unique ? "UNIQUE " : "")}INDEX {QuoteIdentifier(indexName)} ON {QuoteIdentifier(tableName)} ({string.Join(", ", columns.Select(QuoteIdentifier))});";

    public string BuildDropIndexSql(string tableName, string indexName) =>
        $"DROP INDEX IF EXISTS {QuoteIdentifier(indexName)};";

    public string BuildRenameTableSql(string oldName, string newName) =>
        $"ALTER TABLE {QuoteIdentifier(oldName)} RENAME TO {QuoteIdentifier(newName)};";

    public IReadOnlyList<string> BuildCopyTableSql(DbTableSchema source, string targetTable, bool copyData)
    {
        var createSql = TryRewriteCreateTableTarget(source.RawTableDdl, targetTable);
        if (createSql is null)
        {
            var specs = source.Columns.Where(static c => c.IsWritable)
                .Select(static c => new ColumnSpecInput(c.Name, c.DataType, c.IsNullable, c.IsPrimaryKey, c.IsAutoIncrement, c.IsUnique, c.DefaultValue))
                .ToList();
            createSql = BuildCreateTableSql(targetTable, specs);
        }

        var stmts = new List<string> { createSql };
        if (copyData)
        {
            var writableCols = source.Columns.Where(static c => c.IsWritable).Select(c => QuoteIdentifier(c.Name)).ToList();
            if (writableCols.Count > 0)
            {
                var cols = string.Join(", ", writableCols);
                stmts.Add($"INSERT INTO {QuoteIdentifier(targetTable)} ({cols}) SELECT {cols} FROM {QuoteIdentifier(source.Name)};");
            }
        }

        return stmts;
    }

    private static bool HasComplexRebuildConstraints(DbTableSchema schema, string rawDdl)
    {
        if (schema.ForeignKeys.Count > 0
            || schema.IsWithoutRowId
            || schema.Columns.Any(static c => !c.IsWritable || c.IsGenerated)
            || schema.Indexes.Any(static i => i.IsUnique && !i.IsPrimary && i.Columns.Count > 1))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(rawDdl))
        {
            return false;
        }

        return ComplexSqliteDdlRegex().IsMatch(rawDdl);
    }

    private string? TryRewriteCreateTableTarget(string? rawTableDdl, string targetTable)
    {
        if (string.IsNullOrWhiteSpace(rawTableDdl))
        {
            return null;
        }

        var match = SqliteCreateTableHeadRegex().Match(rawTableDdl);
        if (!match.Success)
        {
            return null;
        }

        var rewritten = rawTableDdl[..match.Groups["name"].Index]
            + QuoteIdentifier(targetTable)
            + rawTableDdl[(match.Groups["name"].Index + match.Groups["name"].Length)..];
        return rewritten.TrimEnd().TrimEnd(';') + ";";
    }

    [GeneratedRegex(@"\b(?:CHECK\s*\(|COLLATE\b|STRICT\b|WITHOUT\s+ROWID\b|GENERATED\s+ALWAYS\b|FOREIGN\s+KEY\b|REFERENCES\b|UNIQUE\s*\()", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ComplexSqliteDdlRegex();

    [GeneratedRegex(@"^\s*CREATE\s+(?:TEMP(?:ORARY)?\s+)?TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?(?:(?:""[^""]*""|`[^`]*`|\[[^\]]*\]|[^\s.(]+)\s*\.\s*)?(?<name>""(?:""""|[^""])*""|`(?:``|[^`])*`|\[[^\]]*\]|[^\s(]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SqliteCreateTableHeadRegex();

    public IReadOnlyList<string> BuildTruncateTableSql(string tableName, bool resetIdentity)
    {
        var list = new List<string> { $"DELETE FROM {QuoteIdentifier(tableName)};" };
        if (resetIdentity)
        {
            list.Add($"DELETE FROM \"sqlite_sequence\" WHERE \"name\" = {FormatSqlLiteral(tableName)};");
        }

        return list;
    }

    public string BuildDropTableSql(string tableName) => $"DROP TABLE IF EXISTS {QuoteIdentifier(tableName)};";

    public IReadOnlyList<string> BuildSaveViewSql(string viewName, string selectSql, bool replaceExisting)
    {
        var list = new List<string>();
        if (replaceExisting)
        {
            list.Add($"DROP VIEW IF EXISTS {QuoteIdentifier(viewName)};");
        }

        list.Add($"CREATE VIEW {QuoteIdentifier(viewName)} AS {selectSql.Trim().TrimEnd(';')};");
        return list;
    }

    public string BuildDropViewSql(string viewName) => $"DROP VIEW IF EXISTS {QuoteIdentifier(viewName)};";

    public string BuildDropTriggerSql(string tableName, string triggerName) => $"DROP TRIGGER IF EXISTS {QuoteIdentifier(triggerName)};";

    public IReadOnlyList<MaintenanceActionItem> GetMaintenanceActions() =>
    [
        new("checkpoint", "合并 WAL 日志", "将 WAL 日志合并回主库并截断空闲日志空间。", false, true, false),
        new("analyze", "更新统计信息", "刷新查询统计信息，提升索引命中率。", false, true, true),
        new("integrity_check", "完整性校验", "校验数据库页结构与索引完整性。", false, true, false),
        new("vacuum", "压缩回收磁盘空间（VACUUM）", "重建库文件回收空闲空间，期间短暂加锁并需等量临时空间。", true, false, false),
    ];

    public async Task<MaintenanceExecutionResult> ExecuteMaintenanceAsync(
        DbConnection standaloneConnection,
        string action,
        string? targetTable,
        TimeProvider timeProvider,
        CancellationToken ct)
    {
        var start = timeProvider.GetUtcNow();
        var before = (await GetStatsAsync(standaloneConnection, ct).ConfigureAwait(false)).TotalBytes;
        var details = new List<MaintenanceResultRow>();
        var succeeded = true;
        string summary;

        switch (action)
        {
            case "checkpoint":
            {
                await using var cmd = standaloneConnection.CreateCommand();
                cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var busy = reader.GetInt64(0);
                    var logPages = reader.GetInt64(1);
                    var ckptPages = reader.GetInt64(2);
                    succeeded = busy == 0;
                    var msg = busy == 0
                        ? $"已合并 {ckptPages}/{logPages} 页并截断 WAL。"
                        : $"仍有并发读占用（busy={busy}），仅合并 {ckptPages}/{logPages} 页。";
                    details.Add(new("main", "wal_checkpoint(TRUNCATE)", busy == 0 ? "ok" : "warning", msg));
                    summary = msg;
                }
                else
                {
                    summary = "WAL Checkpoint 已完成。";
                }

                break;
            }
            case "analyze":
            {
                var sql = string.IsNullOrWhiteSpace(targetTable)
                    ? "ANALYZE; PRAGMA optimize;"
                    : $"ANALYZE {QuoteIdentifier(targetTable)}; PRAGMA optimize;";
                await using var cmd = standaloneConnection.CreateCommand();
                cmd.CommandText = sql;
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                summary = string.IsNullOrWhiteSpace(targetTable) ? "整库统计信息已更新。" : $"表 {targetTable} 统计信息已更新。";
                details.Add(new(targetTable ?? "main", "ANALYZE", "ok", summary));
                break;
            }
            case "integrity_check":
            {
                await using var cmd = standaloneConnection.CreateCommand();
                cmd.CommandText = "PRAGMA integrity_check";
                var rows = new List<string>();
                await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    rows.Add(reader.IsDBNull(0) ? "" : reader.GetString(0));
                }

                succeeded = rows.Count == 1 && string.Equals(rows[0], "ok", StringComparison.OrdinalIgnoreCase);
                foreach (var r in rows.Take(50))
                {
                    details.Add(new("main", "integrity_check", succeeded ? "ok" : "error", r));
                }

                summary = succeeded ? "数据库完整性校验通过（ok）。" : $"检测到 {rows.Count} 项完整性异常。";
                break;
            }
            case "vacuum":
            {
                await using var cmd = standaloneConnection.CreateCommand();
                cmd.CommandTimeout = 120;
                cmd.CommandText = "VACUUM";
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                summary = "VACUUM 压缩回收完成。";
                details.Add(new("main", "VACUUM", "ok", summary));
                break;
            }
            default:
                throw new ArgumentException($"SQLite 不支持维护操作：{action}");
        }

        var after = (await GetStatsAsync(standaloneConnection, ct).ConfigureAwait(false)).TotalBytes;
        var elapsed = Math.Max(0, (int)(timeProvider.GetUtcNow() - start).TotalMilliseconds);
        return new MaintenanceExecutionResult(action, succeeded, before, after, elapsed, summary, details);
    }

    public async Task<DbTransaction?> BeginNativeReadOnlyAsync(DbConnection standaloneConnection, CancellationToken ct)
    {
        await using var cmd = standaloneConnection.CreateCommand();
        cmd.CommandText = "PRAGMA query_only = ON;";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return null;
    }

    public async Task EndNativeReadOnlyAsync(DbConnection standaloneConnection, DbTransaction? transaction, CancellationToken ct)
    {
        await using var cmd = standaloneConnection.CreateCommand();
        cmd.CommandText = "PRAGMA query_only = OFF;";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public IReadOnlyList<SqlTemplateItem> GetBuiltInTemplates() =>
    [
        new("top-revisions", "修订数最多的文章 Top 20", "诊断",
            "SELECT r.content_id, c.title, c.status, COUNT(*) AS revisions, SUM(LENGTH(CAST(r.body AS BLOB))) AS body_bytes\nFROM content_revisions r\nLEFT JOIN contents c ON c.id = r.content_id\nGROUP BY r.content_id, c.title, c.status\nORDER BY revisions DESC\nLIMIT 20;"),
        new("largest-contents", "正文体积最大的文章 Top 20", "诊断",
            "SELECT id, type, status, title, LENGTH(CAST(body AS BLOB)) AS body_bytes, updated_at\nFROM contents\nORDER BY body_bytes DESC\nLIMIT 20;"),
        new("jobs-summary", "后台任务按状态统计", "运维",
            "SELECT type, status, COUNT(*) AS total, MAX(created_at) AS latest_at\nFROM jobs\nGROUP BY type, status\nORDER BY total DESC;"),
        new("plugin-docs", "各插件文档占用统计", "运维",
            "SELECT plugin_id, collection, COUNT(*) AS rows, SUM(LENGTH(CAST(json AS BLOB))) AS json_bytes\nFROM plugin_documents\nGROUP BY plugin_id, collection\nORDER BY json_bytes DESC;"),
        new("sqlite-pragmas", "查看 SQLite 关键运行参数", "引擎",
            "SELECT 'version' AS param, sqlite_version() AS val\nUNION ALL SELECT 'journal_mode', (SELECT journal_mode FROM pragma_journal_mode)\nUNION ALL SELECT 'page_count', CAST((SELECT page_count FROM pragma_page_count) AS TEXT)\nUNION ALL SELECT 'freelist_count', CAST((SELECT freelist_count FROM pragma_freelist_count) AS TEXT);"),
    ];

    public Task<IReadOnlyList<string>> BuildPostExportSqlAsync(DbConnection connection, IReadOnlyList<DbTableSchema> exportedTables, CancellationToken ct)
    {
        var list = new List<string>();
        if (exportedTables.Any(static t => string.Equals(t.Name, "search_fts", StringComparison.OrdinalIgnoreCase)))
        {
            list.Add("INSERT INTO \"search_fts\"(\"search_fts\") VALUES('rebuild');");
        }

        return Task.FromResult<IReadOnlyList<string>>(list);
    }

    private async Task<bool> HasPrimaryKeyAsync(DbConnection connection, string tableName, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"PRAGMA table_xinfo({QuoteIdentifier(tableName)})";
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (!reader.IsDBNull(5) && reader.GetInt32(5) > 0)
            {
                return true;
            }
        }

        return false;
    }

    private async Task<(IReadOnlyList<DbIndexInfo> Indexes, HashSet<string> UniqueSingleCols)> GetIndexesAsync(DbConnection connection, string tableName, CancellationToken ct)
    {
        var rawIndexes = new List<(string Name, bool Unique, string Origin, bool IsPartial)>();
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = $"PRAGMA index_list({QuoteIdentifier(tableName)})";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var name = reader.GetString(1);
                var unique = !reader.IsDBNull(2) && reader.GetInt64(2) != 0;
                var origin = reader.IsDBNull(3) ? "c" : reader.GetString(3);
                var partial = reader.FieldCount > 4 && !reader.IsDBNull(4) && reader.GetInt64(4) != 0;
                rawIndexes.Add((name, unique, origin, partial));
            }
        }

        var ddlMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using (var ddlCmd = connection.CreateCommand())
        {
            ddlCmd.CommandText = "SELECT name, COALESCE(sql, '') FROM sqlite_master WHERE type = 'index' AND tbl_name = @tbl";
            AddParameter(ddlCmd, "@tbl", tableName);
            await using var reader = await ddlCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                ddlMap[reader.GetString(0)] = reader.GetString(1);
            }
        }

        var result = new List<DbIndexInfo>(rawIndexes.Count);
        var uniqueSingleCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, unique, origin, isPartial) in rawIndexes)
        {
            var cols = new List<string>();
            await using var colCmd = connection.CreateCommand();
            colCmd.CommandText = $"PRAGMA index_xinfo({QuoteIdentifier(name)})";
            await using var reader = await colCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var isKey = !reader.IsDBNull(5) && reader.GetInt64(5) != 0;
                if (!isKey)
                {
                    continue;
                }

                var col = reader.IsDBNull(2) ? "<expr>" : reader.GetString(2);
                var desc = !reader.IsDBNull(3) && reader.GetInt64(3) != 0;
                cols.Add(desc ? col + " DESC" : col);
            }

            if (unique && !isPartial && !string.Equals(origin, "pk", StringComparison.OrdinalIgnoreCase) && cols.Count == 1)
            {
                var colClean = cols[0].EndsWith(" DESC", StringComparison.Ordinal) ? cols[0][..^5] : cols[0];
                if (colClean != "<expr>")
                {
                    uniqueSingleCols.Add(colClean);
                }
            }

            ddlMap.TryGetValue(name, out var def);
            result.Add(new DbIndexInfo(
                Name: name,
                IsPrimary: string.Equals(origin, "pk", StringComparison.OrdinalIgnoreCase),
                IsUnique: unique,
                Type: "BTREE",
                Columns: cols,
                Definition: string.IsNullOrWhiteSpace(def) ? null : def));
        }

        return (result, uniqueSingleCols);
    }

    private async Task<IReadOnlyList<DbForeignKeyInfo>> GetForeignKeysAsync(DbConnection connection, string tableName, CancellationToken ct)
    {
        var grouped = new Dictionary<int, (string RefTable, string OnDelete, string OnUpdate, List<(int Seq, string From, string To)> Pairs)>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"PRAGMA foreign_key_list({QuoteIdentifier(tableName)})";
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var id = reader.GetInt32(0);
            var seq = reader.GetInt32(1);
            var refTable = reader.GetString(2);
            var from = reader.GetString(3);
            var to = reader.IsDBNull(4) ? "" : reader.GetString(4);
            var onUpdate = reader.IsDBNull(5) ? "NO ACTION" : reader.GetString(5);
            var onDelete = reader.IsDBNull(6) ? "NO ACTION" : reader.GetString(6);
            if (!grouped.TryGetValue(id, out var entry))
            {
                entry = (refTable, onDelete, onUpdate, []);
                grouped[id] = entry;
            }

            entry.Pairs.Add((seq, from, to));
        }

        return grouped.OrderBy(static kv => kv.Key)
            .Select(kv =>
            {
                var ordered = kv.Value.Pairs.OrderBy(static p => p.Seq).ToList();
                return new DbForeignKeyInfo(
                    Name: $"fk_{tableName}_{kv.Key}",
                    Columns: [.. ordered.Select(static p => p.From)],
                    ReferencedTable: kv.Value.RefTable,
                    ReferencedColumns: [.. ordered.Select(static p => p.To)],
                    OnDelete: kv.Value.OnDelete,
                    OnUpdate: kv.Value.OnUpdate);
            })
            .ToList();
    }

    private static (string Timing, string Event) ParseSqliteTriggerMeta(string sql)
    {
        var match = SqliteTriggerRegex().Match(sql);
        if (!match.Success)
        {
            return ("", "");
        }

        var timing = match.Groups["timing"].Success ? match.Groups["timing"].Value.ToUpperInvariant() : "AFTER";
        var ev = match.Groups["event"].Value.ToUpperInvariant();
        return (timing, ev);
    }

    [GeneratedRegex(@"\b(?:(?<timing>BEFORE|AFTER|INSTEAD\s+OF)\s+)?(?<event>INSERT|UPDATE|DELETE)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SqliteTriggerRegex();

    internal static async Task<long> ScalarLongAsync(DbConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var val = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return val is null or DBNull ? 0L : Convert.ToInt64(val, CultureInfo.InvariantCulture);
    }

    internal static async Task<string?> ScalarStringAsync(DbConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var val = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return val is null or DBNull ? null : Convert.ToString(val, CultureInfo.InvariantCulture);
    }
}
