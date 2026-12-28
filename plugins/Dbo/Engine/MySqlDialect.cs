using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using NetPress.Plugins.Dbo.Sql;

namespace NetPress.Plugins.Dbo.Engine;

/// <summary>MySQL 8.4+ 方言实现（information_schema / SHOW CREATE / OPTIMIZE 结果集解析 / 显式小写 LIKE）。</summary>
internal sealed class MySqlDialect : IDboDialect
{
    public static MySqlDialect Instance { get; } = new();

    public DbEngineKind Kind => DbEngineKind.MySql;
    public string EngineName => "mysql";
    public string EngineLabel => "MySQL";
    public string FalseLiteral => "0";

    public string QuoteIdentifier(string identifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        return "`" + identifier.Replace("`", "``", StringComparison.Ordinal) + "`";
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
        byte[] bytes => "0x" + Convert.ToHexString(bytes),
        DateTime dt => "'" + (dt.Kind == DateTimeKind.Utc ? dt : dt.ToUniversalTime()).ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture) + "'",
        DateTimeOffset dto => "'" + dto.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture) + "'",
        _ => "'" + Convert.ToString(value, CultureInfo.InvariantCulture)!
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("'", "''", StringComparison.Ordinal) + "'",
    };

    public DbParameter AddParameter(DbCommand command, string name, object? value, DbColumnInfo? column = null)
    {
        var p = command.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        command.Parameters.Add(p);
        return p;
    }

    public string FormatLikePredicate(string quotedColumn, string paramName, bool caseInsensitive) =>
        caseInsensitive
            ? $"LOWER(CAST({quotedColumn} AS CHAR)) LIKE LOWER({paramName}) ESCAPE '!'"
            : $"CAST({quotedColumn} AS CHAR) LIKE {paramName} ESCAPE '!'";

    public string ColumnByteLengthExpression(string quotedColumn) =>
        $"COALESCE(SUM(OCTET_LENGTH({quotedColumn})), 0)";

    public string BuildExplainSql(string singleQuerySql) => "EXPLAIN " + singleQuerySql;

    public async Task<DatabaseStatsSnapshot> GetStatsAsync(DbConnection connection, CancellationToken ct)
    {
        var version = await SqliteDialect.ScalarStringAsync(connection, "SELECT VERSION()", ct).ConfigureAwait(false) ?? "";
        var dbName = await SqliteDialect.ScalarStringAsync(connection, "SELECT DATABASE()", ct).ConfigureAwait(false) ?? "";
        var totalBytes = await SqliteDialect.ScalarLongAsync(
            connection,
            "SELECT COALESCE(SUM(DATA_LENGTH + INDEX_LENGTH), 0) FROM information_schema.tables WHERE TABLE_SCHEMA = DATABASE()",
            ct).ConfigureAwait(false);

        var parameters = new List<EngineParamItem>
        {
            new("character_set_database", await SqliteDialect.ScalarStringAsync(connection, "SELECT @@character_set_database", ct).ConfigureAwait(false) ?? "", "库字符集"),
            new("collation_database", await SqliteDialect.ScalarStringAsync(connection, "SELECT @@collation_database", ct).ConfigureAwait(false) ?? "", "库排序规则"),
            new("time_zone", await SqliteDialect.ScalarStringAsync(connection, "SELECT @@time_zone", ct).ConfigureAwait(false) ?? "", "时区"),
            new("innodb_buffer_pool_size", await SqliteDialect.ScalarStringAsync(connection, "SELECT @@innodb_buffer_pool_size", ct).ConfigureAwait(false) ?? "", "InnoDB 缓冲池"),
            new("max_connections", await SqliteDialect.ScalarStringAsync(connection, "SELECT @@max_connections", ct).ConfigureAwait(false) ?? "", "最大连接数"),
        };

        // MySQL 的 DATA_FREE 可能属于共享表空间，不累加伪造“全库可回收字节数”
        return new DatabaseStatsSnapshot(
            EngineName,
            EngineLabel,
            version,
            dbName,
            totalBytes,
            WalBytes: null,
            ReclaimableBytes: null,
            ModeSummary: "InnoDB",
            parameters);
    }

    public async Task<IReadOnlyList<string>> ListTableNamesAsync(DbConnection connection, CancellationToken ct)
    {
        var names = new List<string>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT TABLE_NAME FROM information_schema.tables WHERE TABLE_SCHEMA = DATABASE() AND TABLE_TYPE = 'BASE TABLE' ORDER BY TABLE_NAME";
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    public async Task<IReadOnlyList<DbTableSummary>> ListRawTablesAsync(DbConnection connection, CancellationToken ct)
    {
        var pkTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var pkCmd = connection.CreateCommand())
        {
            pkCmd.CommandText = "SELECT DISTINCT TABLE_NAME FROM information_schema.table_constraints WHERE TABLE_SCHEMA = DATABASE() AND CONSTRAINT_TYPE = 'PRIMARY KEY'";
            await using var reader = await pkCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                pkTables.Add(reader.GetString(0));
            }
        }

        var list = new List<DbTableSummary>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT TABLE_NAME, COALESCE(TABLE_ROWS, 0), COALESCE(DATA_LENGTH, 0), COALESCE(INDEX_LENGTH, 0), COALESCE(DATA_FREE, 0)
            FROM information_schema.tables
            WHERE TABLE_SCHEMA = DATABASE() AND TABLE_TYPE = 'BASE TABLE'
            ORDER BY TABLE_NAME
            """;
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var name = r.GetString(0);
            var dataFree = r.GetInt64(4);
            list.Add(new DbTableSummary(
                Name: name,
                Schema: null,
                Kind: "table",
                Ownership: "custom",
                OwnerLabel: null,
                RowCount: r.GetInt64(1),
                IsRowCountExact: false,
                DataBytes: r.GetInt64(2),
                IndexBytes: r.GetInt64(3),
                ExtraBytes: dataFree > 0 ? dataFree : null,
                ExtraLabel: dataFree > 0 ? $"空闲区 {dataFree / 1024} KB" : null,
                HasPrimaryKey: pkTables.Contains(name),
                IsWithoutRowId: false,
                IsHighImpact: false));
        }

        return list;
    }

    public async Task<SqlCompletionCatalog> GetCompletionCatalogAsync(DbConnection connection, CancellationToken ct)
    {
        var objects = new List<SqlCatalogObject>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT
                t.TABLE_NAME,
                CASE WHEN t.TABLE_TYPE = 'VIEW' THEN 'view' ELSE 'table' END AS obj_kind,
                c.COLUMN_NAME,
                c.COLUMN_TYPE,
                CASE WHEN c.COLUMN_KEY = 'PRI' THEN 1 ELSE 0 END AS is_pk
            FROM information_schema.tables t
            LEFT JOIN information_schema.columns c
                ON c.TABLE_SCHEMA = t.TABLE_SCHEMA AND c.TABLE_NAME = t.TABLE_NAME
            WHERE t.TABLE_SCHEMA = DATABASE() AND t.TABLE_TYPE IN ('BASE TABLE', 'VIEW')
            ORDER BY t.TABLE_NAME, c.ORDINAL_POSITION
            """;

        string? curName = null;
        var curKind = "table";
        List<SqlCatalogColumn>? curCols = null;
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var name = reader.GetString(0);
            var kind = reader.GetString(1);
            if (!string.Equals(name, curName, StringComparison.Ordinal))
            {
                if (curName is not null && curCols is not null)
                {
                    objects.Add(new SqlCatalogObject(curName, curKind, curCols));
                }

                curName = name;
                curKind = kind;
                curCols = [];
            }

            if (!reader.IsDBNull(2))
            {
                curCols!.Add(new SqlCatalogColumn(
                    reader.GetString(2),
                    reader.IsDBNull(3) ? "" : reader.GetString(3),
                    !reader.IsDBNull(4) && reader.GetInt32(4) != 0));
            }
        }

        if (curName is not null && curCols is not null)
        {
            objects.Add(new SqlCatalogObject(curName, curKind, curCols));
        }

        return new SqlCompletionCatalog(EngineName, objects);
    }

    public async Task<IReadOnlyList<DbViewSummary>> ListViewsAsync(DbConnection connection, CancellationToken ct)
    {
        var list = new List<DbViewSummary>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT TABLE_NAME, COALESCE(VIEW_DEFINITION, '') FROM information_schema.views WHERE TABLE_SCHEMA = DATABASE() ORDER BY TABLE_NAME";
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new DbViewSummary(reader.GetString(0), null, reader.GetString(1)));
        }

        return list;
    }

    public async Task<IReadOnlyList<DbTriggerSummary>> ListTriggersAsync(DbConnection connection, CancellationToken ct)
    {
        var list = new List<DbTriggerSummary>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT TRIGGER_NAME, EVENT_OBJECT_TABLE, ACTION_TIMING, EVENT_MANIPULATION, COALESCE(ACTION_STATEMENT, '')
            FROM information_schema.triggers
            WHERE TRIGGER_SCHEMA = DATABASE()
            ORDER BY EVENT_OBJECT_TABLE, TRIGGER_NAME
            """;
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new DbTriggerSummary(reader.GetString(0), reader.GetString(1), null, reader.GetString(2), reader.GetString(3), reader.GetString(4)));
        }

        return list;
    }

    public async Task<string> GetTriggerCreateSqlAsync(DbConnection connection, DbTriggerSummary trigger, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SHOW CREATE TRIGGER {QuoteIdentifier(trigger.Name)}";
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (await reader.ReadAsync(ct).ConfigureAwait(false) && reader.FieldCount >= 3 && !reader.IsDBNull(2))
        {
            return reader.GetString(2);
        }

        return trigger.Definition;
    }

    public async Task<DbTableSchema?> GetTableSchemaAsync(DbConnection connection, string tableName, CancellationToken ct)
    {
        string? tableType = null;
        long dataBytes = 0, indexBytes = 0, approxRows = 0;
        await using (var check = connection.CreateCommand())
        {
            check.CommandText = """
                SELECT TABLE_NAME, TABLE_TYPE, COALESCE(TABLE_ROWS, 0), COALESCE(DATA_LENGTH, 0), COALESCE(INDEX_LENGTH, 0)
                FROM information_schema.tables
                WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @table
                """;
            AddParameter(check, "@table", tableName);
            await using var reader = await check.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                tableName = reader.GetString(0);
                tableType = reader.GetString(1);
                approxRows = reader.GetInt64(2);
                dataBytes = reader.GetInt64(3);
                indexBytes = reader.GetInt64(4);
            }
        }

        if (tableType is null)
        {
            return null;
        }

        // 主键序号
        var pkOrdMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        await using (var pkCmd = connection.CreateCommand())
        {
            pkCmd.CommandText = """
                SELECT COLUMN_NAME, SEQ_IN_INDEX
                FROM information_schema.statistics
                WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @table AND INDEX_NAME = 'PRIMARY'
                ORDER BY SEQ_IN_INDEX
                """;
            AddParameter(pkCmd, "@table", tableName);
            await using var reader = await pkCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                pkOrdMap[reader.GetString(0)] = reader.GetInt32(1);
            }
        }

        var columns = new List<DbColumnInfo>();
        await using (var colCmd = connection.CreateCommand())
        {
            colCmd.CommandText = """
                SELECT COLUMN_NAME, COLUMN_TYPE, IS_NULLABLE, COLUMN_DEFAULT, COLUMN_KEY, EXTRA, COLUMN_COMMENT, GENERATION_EXPRESSION
                FROM information_schema.columns
                WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @table
                ORDER BY ORDINAL_POSITION
                """;
            AddParameter(colCmd, "@table", tableName);
            await using var reader = await colCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var name = reader.GetString(0);
                var colType = reader.GetString(1);
                var nullable = string.Equals(reader.GetString(2), "YES", StringComparison.OrdinalIgnoreCase);
                var dflt = reader.IsDBNull(3) ? null : reader.GetString(3);
                var key = reader.IsDBNull(4) ? "" : reader.GetString(4);
                var extra = reader.IsDBNull(5) ? "" : reader.GetString(5);
                var comment = reader.IsDBNull(6) ? null : reader.GetString(6);
                var genExpr = reader.IsDBNull(7) ? null : reader.GetString(7);

                // MySQL 8.4 中 DEFAULT_GENERATED 表示普通列的表达式默认值（如 custom_fields DEFAULT ('{}')），绝非生成列
                var isGen = !string.IsNullOrWhiteSpace(genExpr)
                    || extra.Contains("VIRTUAL GENERATED", StringComparison.OrdinalIgnoreCase)
                    || extra.Contains("STORED GENERATED", StringComparison.OrdinalIgnoreCase);
                var isDefaultExpr = extra.Contains("DEFAULT_GENERATED", StringComparison.OrdinalIgnoreCase);
                string? extraAttrs = null;
                var onUpdIdx = extra.IndexOf("on update ", StringComparison.OrdinalIgnoreCase);
                if (onUpdIdx >= 0)
                {
                    extraAttrs = extra[onUpdIdx..].Trim();
                }

                var isAutoInc = extra.Contains("auto_increment", StringComparison.OrdinalIgnoreCase);
                var pkOrd = pkOrdMap.GetValueOrDefault(name, 0);
                var lower = colType.ToLowerInvariant();
                var isBinary = lower.Contains("blob", StringComparison.Ordinal) || lower.Contains("binary", StringComparison.Ordinal);
                var isJson = lower == "json";
                var isTextLike = isJson || lower.Contains("char", StringComparison.Ordinal) || lower.Contains("text", StringComparison.Ordinal);

                // 还原为可执行 DEFAULT SQL 片段（区分 NULL、空串 ''、字面量与表达式）
                string? formattedDefault = null;
                if (!isGen && dflt is not null)
                {
                    formattedDefault = FormatMySqlDefaultExpression(dflt, colType, isDefaultExpr);
                }

                columns.Add(new DbColumnInfo(
                    Name: name,
                    DataType: colType,
                    IsNullable: nullable,
                    DefaultValue: formattedDefault,
                    IsPrimaryKey: pkOrd > 0,
                    PrimaryKeyOrdinal: pkOrd,
                    IsAutoIncrement: isAutoInc,
                    IsUnique: string.Equals(key, "UNI", StringComparison.OrdinalIgnoreCase) || (pkOrd == 1 && pkOrdMap.Count == 1),
                    IsWritable: !isGen,
                    IsGenerated: isGen,
                    IsBinary: isBinary,
                    IsJson: isJson,
                    IsTextLike: isTextLike,
                    IsSensitive: DboIds.IsSensitiveColumn(tableName, name),
                    Comment: string.IsNullOrEmpty(comment) ? null : comment,
                    GeneratedExpression: isGen ? genExpr : null,
                    IsDefaultExpression: isDefaultExpr,
                    ExtraAttributes: extraAttrs));
            }
        }

        // 索引
        var idxGrouped = new Dictionary<string, (bool Unique, string Type, List<(int Seq, string Col)> Cols)>(StringComparer.OrdinalIgnoreCase);
        await using (var idxCmd = connection.CreateCommand())
        {
            idxCmd.CommandText = """
                SELECT INDEX_NAME, NON_UNIQUE, INDEX_TYPE, SEQ_IN_INDEX, COLUMN_NAME
                FROM information_schema.statistics
                WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @table
                ORDER BY INDEX_NAME, SEQ_IN_INDEX
                """;
            AddParameter(idxCmd, "@table", tableName);
            await using var reader = await idxCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var idxName = reader.GetString(0);
                var unique = reader.GetInt64(1) == 0;
                var idxType = reader.GetString(2);
                var seq = reader.GetInt32(3);
                var col = reader.IsDBNull(4) ? "<expr>" : reader.GetString(4);
                if (!idxGrouped.TryGetValue(idxName, out var entry))
                {
                    entry = (unique, idxType, []);
                    idxGrouped[idxName] = entry;
                }

                entry.Cols.Add((seq, col));
            }
        }

        var indexes = idxGrouped.Select(kv => new DbIndexInfo(
            Name: kv.Key,
            IsPrimary: string.Equals(kv.Key, "PRIMARY", StringComparison.OrdinalIgnoreCase),
            IsUnique: kv.Value.Unique,
            Type: kv.Value.Type,
            Columns: [.. kv.Value.Cols.OrderBy(static x => x.Seq).Select(static x => x.Col)],
            Definition: null)).ToList();

        // 外键
        var fkGrouped = new Dictionary<string, (string RefTable, string OnDelete, string OnUpdate, List<(int Pos, string Col, string RefCol)> Pairs)>(StringComparer.OrdinalIgnoreCase);
        await using (var fkCmd = connection.CreateCommand())
        {
            fkCmd.CommandText = """
                SELECT k.CONSTRAINT_NAME, k.ORDINAL_POSITION, k.COLUMN_NAME, k.REFERENCED_TABLE_NAME, k.REFERENCED_COLUMN_NAME, r.DELETE_RULE, r.UPDATE_RULE
                FROM information_schema.key_column_usage k
                JOIN information_schema.referential_constraints r
                  ON r.CONSTRAINT_SCHEMA = k.CONSTRAINT_SCHEMA AND r.CONSTRAINT_NAME = k.CONSTRAINT_NAME AND r.TABLE_NAME = k.TABLE_NAME
                WHERE k.TABLE_SCHEMA = DATABASE() AND k.TABLE_NAME = @table AND k.REFERENCED_TABLE_NAME IS NOT NULL
                ORDER BY k.CONSTRAINT_NAME, k.ORDINAL_POSITION
                """;
            AddParameter(fkCmd, "@table", tableName);
            await using var reader = await fkCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var fkName = reader.GetString(0);
                var pos = reader.GetInt32(1);
                var col = reader.GetString(2);
                var refTable = reader.GetString(3);
                var refCol = reader.GetString(4);
                var onDel = reader.GetString(5);
                var onUpd = reader.GetString(6);
                if (!fkGrouped.TryGetValue(fkName, out var entry))
                {
                    entry = (refTable, onDel, onUpd, []);
                    fkGrouped[fkName] = entry;
                }

                entry.Pairs.Add((pos, col, refCol));
            }
        }

        var foreignKeys = fkGrouped.Select(kv =>
        {
            var ordered = kv.Value.Pairs.OrderBy(static p => p.Pos).ToList();
            return new DbForeignKeyInfo(
                kv.Key,
                [.. ordered.Select(static p => p.Col)],
                kv.Value.RefTable,
                [.. ordered.Select(static p => p.RefCol)],
                kv.Value.OnDelete,
                kv.Value.OnUpdate);
        }).ToList();

        var ddl = "";
        await using (var ddlCmd = connection.CreateCommand())
        {
            ddlCmd.CommandText = string.Equals(tableType, "VIEW", StringComparison.OrdinalIgnoreCase)
                ? $"SHOW CREATE VIEW {QuoteIdentifier(tableName)}"
                : $"SHOW CREATE TABLE {QuoteIdentifier(tableName)}";
            await using var reader = await ddlCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false) && reader.FieldCount >= 2)
            {
                ddl = reader.GetString(1).TrimEnd(';') + ";";
            }
        }

        return new DbTableSchema(
            Name: tableName,
            Schema: null,
            Kind: string.Equals(tableType, "VIEW", StringComparison.OrdinalIgnoreCase) ? "view" : "table",
            Ownership: "custom",
            OwnerLabel: null,
            IsWithoutRowId: false,
            CanUseRowIdFallback: false,
            IsHighImpact: false,
            ApproximateRows: approxRows,
            DataBytes: dataBytes,
            IndexBytes: indexBytes,
            Columns: columns,
            Indexes: indexes,
            ForeignKeys: foreignKeys,
            Ddl: ddl);
    }

    public string BuildCreateTableSql(string tableName, IReadOnlyList<ColumnSpecInput> columns)
    {
        var pkCols = columns.Where(static c => c.PrimaryKey).ToList();
        var lines = new List<string>(columns.Count + 1);
        foreach (var c in columns)
        {
            var sb = new StringBuilder();
            sb.Append("  ").Append(QuoteIdentifier(c.Name)).Append(' ').Append(c.DataType.Trim());
            sb.Append(!c.Nullable || c.PrimaryKey ? " NOT NULL" : " NULL");
            if (c.AutoIncrement && pkCols.Count == 1 && c.PrimaryKey)
            {
                sb.Append(" AUTO_INCREMENT");
            }

            if (!string.IsNullOrWhiteSpace(c.DefaultValue) && !c.AutoIncrement)
            {
                sb.Append(" DEFAULT ").Append(c.DefaultValue.Trim());
            }

            if (!string.IsNullOrWhiteSpace(c.Comment))
            {
                sb.Append(" COMMENT ").Append(FormatSqlLiteral(c.Comment.Trim()));
            }

            lines.Add(sb.ToString());
        }

        if (pkCols.Count > 0)
        {
            lines.Add($"  PRIMARY KEY ({string.Join(", ", pkCols.Select(c => QuoteIdentifier(c.Name)))})");
        }

        foreach (var uq in columns.Where(c => c.Unique && !(pkCols.Count == 1 && c.PrimaryKey)))
        {
            lines.Add($"  UNIQUE KEY {QuoteIdentifier("ux_" + tableName + "_" + uq.Name)} ({QuoteIdentifier(uq.Name)})");
        }

        return $"CREATE TABLE {QuoteIdentifier(tableName)} (\n{string.Join(",\n", lines)}\n) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_bin;";
    }

    public string BuildAddColumnSql(string tableName, ColumnSpecInput column)
    {
        var sb = new StringBuilder();
        sb.Append("ALTER TABLE ").Append(QuoteIdentifier(tableName))
          .Append(" ADD COLUMN ").Append(QuoteIdentifier(column.Name)).Append(' ').Append(column.DataType.Trim())
          .Append(column.Nullable ? " NULL" : " NOT NULL");
        if (!string.IsNullOrWhiteSpace(column.DefaultValue))
        {
            sb.Append(" DEFAULT ").Append(column.DefaultValue.Trim());
        }

        if (!string.IsNullOrWhiteSpace(column.Comment))
        {
            sb.Append(" COMMENT ").Append(FormatSqlLiteral(column.Comment.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(column.AfterColumn))
        {
            sb.Append(" AFTER ").Append(QuoteIdentifier(column.AfterColumn.Trim()));
        }

        return sb.Append(';').ToString();
    }

    public AlterColumnPlan BuildAlterColumnPlan(DbTableSchema schema, DbColumnInfo existing, ColumnSpecInput updated, IReadOnlyList<DbTriggerSummary> triggers)
    {
        var sb = new StringBuilder();
        sb.Append("ALTER TABLE ").Append(QuoteIdentifier(schema.Name));
        if (!string.Equals(existing.Name, updated.Name, StringComparison.Ordinal))
        {
            sb.Append(" CHANGE COLUMN ").Append(QuoteIdentifier(existing.Name)).Append(' ').Append(QuoteIdentifier(updated.Name));
        }
        else
        {
            sb.Append(" MODIFY COLUMN ").Append(QuoteIdentifier(existing.Name));
        }

        sb.Append(' ').Append(updated.DataType.Trim())
          .Append(updated.Nullable ? " NULL" : " NOT NULL");
        if (existing.IsAutoIncrement)
        {
            sb.Append(" AUTO_INCREMENT");
        }

        if (updated.DefaultValue is not null && updated.DefaultValue.Trim().Length > 0 && !existing.IsAutoIncrement)
        {
            sb.Append(" DEFAULT ").Append(updated.DefaultValue.Trim());
        }

        if (!string.IsNullOrWhiteSpace(existing.ExtraAttributes))
        {
            sb.Append(' ').Append(existing.ExtraAttributes);
        }

        var comment = updated.Comment ?? existing.Comment;
        if (!string.IsNullOrWhiteSpace(comment))
        {
            sb.Append(" COMMENT ").Append(FormatSqlLiteral(comment.Trim()));
        }

        return new AlterColumnPlan([sb.Append(';').ToString()], false, null, null);
    }

    private string FormatMySqlDefaultExpression(string rawDefault, string columnType, bool isDefaultExpression)
    {
        if (isDefaultExpression)
        {
            var trimmed = rawDefault.Trim();
            if (trimmed.Equals("CURRENT_TIMESTAMP", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("CURRENT_TIMESTAMP(", StringComparison.OrdinalIgnoreCase)
                || (trimmed.StartsWith('(') && trimmed.EndsWith(')')))
            {
                return trimmed;
            }

            return "(" + trimmed + ")";
        }

        var lower = columnType.ToLowerInvariant();
        var isNumeric = lower.Contains("int", StringComparison.Ordinal)
            || lower.StartsWith("decimal", StringComparison.Ordinal)
            || lower.StartsWith("numeric", StringComparison.Ordinal)
            || lower.StartsWith("float", StringComparison.Ordinal)
            || lower.StartsWith("double", StringComparison.Ordinal)
            || lower.StartsWith("bit", StringComparison.Ordinal);
        if (isNumeric && decimal.TryParse(rawDefault, NumberStyles.Any, CultureInfo.InvariantCulture, out _))
        {
            return rawDefault;
        }

        return FormatSqlLiteral(rawDefault);
    }

    public string BuildDropColumnSql(string tableName, string columnName) =>
        $"ALTER TABLE {QuoteIdentifier(tableName)} DROP COLUMN {QuoteIdentifier(columnName)};";

    public string BuildCreateIndexSql(string tableName, string indexName, IReadOnlyList<string> columns, bool unique) =>
        $"CREATE {(unique ? "UNIQUE " : "")}INDEX {QuoteIdentifier(indexName)} ON {QuoteIdentifier(tableName)} ({string.Join(", ", columns.Select(QuoteIdentifier))});";

    public string BuildDropIndexSql(string tableName, string indexName) =>
        $"DROP INDEX {QuoteIdentifier(indexName)} ON {QuoteIdentifier(tableName)};";

    public string BuildRenameTableSql(string oldName, string newName) =>
        $"RENAME TABLE {QuoteIdentifier(oldName)} TO {QuoteIdentifier(newName)};";

    public IReadOnlyList<string> BuildCopyTableSql(DbTableSchema source, string targetTable, bool copyData)
    {
        var stmts = new List<string> { $"CREATE TABLE {QuoteIdentifier(targetTable)} LIKE {QuoteIdentifier(source.Name)};" };
        if (copyData)
        {
            var writable = source.Columns.Where(static c => c.IsWritable).Select(c => QuoteIdentifier(c.Name)).ToList();
            if (writable.Count > 0)
            {
                var cols = string.Join(", ", writable);
                stmts.Add($"INSERT INTO {QuoteIdentifier(targetTable)} ({cols}) SELECT {cols} FROM {QuoteIdentifier(source.Name)};");
            }
        }

        return stmts;
    }

    public IReadOnlyList<string> BuildTruncateTableSql(string tableName, bool resetIdentity) =>
        resetIdentity
            ? [$"TRUNCATE TABLE {QuoteIdentifier(tableName)};"]
            : [$"DELETE FROM {QuoteIdentifier(tableName)};"];

    public string BuildDropTableSql(string tableName) => $"DROP TABLE IF EXISTS {QuoteIdentifier(tableName)};";

    public IReadOnlyList<string> BuildSaveViewSql(string viewName, string selectSql, bool replaceExisting) =>
        [$"CREATE {(replaceExisting ? "OR REPLACE " : "")}VIEW {QuoteIdentifier(viewName)} AS {selectSql.Trim().TrimEnd(';')};"];

    public string BuildDropViewSql(string viewName) => $"DROP VIEW IF EXISTS {QuoteIdentifier(viewName)};";

    public string BuildDropTriggerSql(string tableName, string triggerName) => $"DROP TRIGGER IF EXISTS {QuoteIdentifier(triggerName)};";

    public IReadOnlyList<MaintenanceActionItem> GetMaintenanceActions() =>
    [
        new("analyze", "更新统计信息（ANALYZE TABLE）", "更新 InnoDB 索引统计分布。", false, true, true),
        new("check", "表健康检查（CHECK TABLE）", "检查表结构与索引页完整性。", false, true, true),
        new("optimize", "碎片整理（OPTIMIZE TABLE）", "整理表碎片，大表执行时可能产生额外 I/O。", true, false, true),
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

        var verb = action switch
        {
            "analyze" => "ANALYZE TABLE",
            "check" => "CHECK TABLE",
            "optimize" => "OPTIMIZE TABLE",
            _ => throw new ArgumentException($"MySQL 不支持维护操作：{action}"),
        };

        var targets = new List<string>();
        if (!string.IsNullOrWhiteSpace(targetTable))
        {
            targets.Add(targetTable);
        }
        else
        {
            var tables = await ListRawTablesAsync(standaloneConnection, ct).ConfigureAwait(false);
            targets.AddRange(tables.Select(static t => t.Name));
        }

        var details = new List<MaintenanceResultRow>();
        var allOk = true;
        foreach (var tbl in targets)
        {
            await using var cmd = standaloneConnection.CreateCommand();
            cmd.CommandTimeout = 120;
            cmd.CommandText = $"{verb} {QuoteIdentifier(tbl)}";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var t = reader.IsDBNull(0) ? tbl : reader.GetString(0);
                var op = reader.IsDBNull(1) ? action : reader.GetString(1);
                var msgType = reader.IsDBNull(2) ? "status" : reader.GetString(2);
                var msgText = reader.IsDBNull(3) ? "" : reader.GetString(3);
                if (string.Equals(msgType, "error", StringComparison.OrdinalIgnoreCase))
                {
                    allOk = false;
                }

                details.Add(new(t, op, msgType, msgText));
            }
        }

        var after = (await GetStatsAsync(standaloneConnection, ct).ConfigureAwait(false)).TotalBytes;
        var elapsed = Math.Max(0, (int)(timeProvider.GetUtcNow() - start).TotalMilliseconds);
        var summary = allOk
            ? $"已对 {targets.Count} 张表完成 {verb}。"
            : $"对 {targets.Count} 张表执行 {verb} 时存在异常，请查看详情。";
        return new MaintenanceExecutionResult(action, allOk, before, after, elapsed, summary, details);
    }

    public async Task<DbTransaction?> BeginNativeReadOnlyAsync(DbConnection standaloneConnection, CancellationToken ct)
    {
        await using (var cmd = standaloneConnection.CreateCommand())
        {
            cmd.CommandText = "SET TRANSACTION READ ONLY;";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return await standaloneConnection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
    }

    public async Task EndNativeReadOnlyAsync(DbConnection standaloneConnection, DbTransaction? transaction, CancellationToken ct)
    {
        if (transaction is not null)
        {
            await transaction.RollbackAsync(ct).ConfigureAwait(false);
            await transaction.DisposeAsync().ConfigureAwait(false);
        }
    }

    public IReadOnlyList<SqlTemplateItem> GetBuiltInTemplates() =>
    [
        new("top-tables", "体积最大的表 Top 20", "诊断",
            "SELECT TABLE_NAME, TABLE_ROWS, DATA_LENGTH, INDEX_LENGTH, DATA_FREE\nFROM information_schema.tables\nWHERE TABLE_SCHEMA = DATABASE()\nORDER BY (DATA_LENGTH + INDEX_LENGTH) DESC\nLIMIT 20;"),
        new("top-revisions", "修订数最多的文章 Top 20", "诊断",
            "SELECT r.content_id, c.title, COUNT(*) AS revisions, SUM(OCTET_LENGTH(r.body)) AS body_bytes\nFROM content_revisions r\nLEFT JOIN contents c ON c.id = r.content_id\nGROUP BY r.content_id, c.title\nORDER BY revisions DESC\nLIMIT 20;"),
        new("jobs-summary", "后台任务按状态统计", "运维",
            "SELECT type, status, COUNT(*) AS total, MAX(created_at) AS latest_at\nFROM jobs\nGROUP BY type, status\nORDER BY total DESC;"),
    ];

    public Task<IReadOnlyList<string>> BuildPostExportSqlAsync(DbConnection connection, IReadOnlyList<DbTableSchema> exportedTables, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>([]);
}
