using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using Npgsql;
using NpgsqlTypes;
using NetPress.Plugins.Dbo.Sql;

namespace NetPress.Plugins.Dbo.Engine;

/// <summary>PostgreSQL 方言实现（pg_catalog / jsonb 参数显式绑定 / 序列校准 / VACUUM ANALYZE）。</summary>
internal sealed class PostgresDialect : IDboDialect
{
    public static PostgresDialect Instance { get; } = new();

    public DbEngineKind Kind => DbEngineKind.PostgreSql;
    public string EngineName => "postgresql";
    public string EngineLabel => "PostgreSQL";
    public string FalseLiteral => "FALSE";

    public string QuoteIdentifier(string identifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        return "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    public string QuoteTable(string tableName, string? schema = null) =>
        string.IsNullOrWhiteSpace(schema)
            ? QuoteIdentifier(tableName)
            : $"{QuoteIdentifier(schema)}.{QuoteIdentifier(tableName)}";

    public string FormatSqlLiteral(object? value, DbColumnInfo? column = null) => value switch
    {
        null or DBNull => "NULL",
        bool b => b ? "TRUE" : "FALSE",
        byte or sbyte or short or ushort or int or uint or long or ulong => Convert.ToString(value, CultureInfo.InvariantCulture)!,
        float f => float.IsFinite(f) ? f.ToString("R", CultureInfo.InvariantCulture) : "NULL",
        double d => double.IsFinite(d) ? d.ToString("R", CultureInfo.InvariantCulture) : "NULL",
        decimal m => m.ToString(CultureInfo.InvariantCulture),
        byte[] bytes => "E'\\\\x" + Convert.ToHexString(bytes) + "'",
        DateTime dt => "'" + (dt.Kind == DateTimeKind.Utc ? dt : dt.ToUniversalTime()).ToString("O", CultureInfo.InvariantCulture) + "'",
        DateTimeOffset dto => "'" + dto.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) + "'",
        _ => "'" + Convert.ToString(value, CultureInfo.InvariantCulture)!.Replace("'", "''", StringComparison.Ordinal) + "'"
            + (column?.DataType.Equals("jsonb", StringComparison.OrdinalIgnoreCase) == true ? "::jsonb" : ""),
    };

    public DbParameter AddParameter(DbCommand command, string name, object? value, DbColumnInfo? column = null)
    {
        if (command is NpgsqlCommand npg && column is not null)
        {
            var dt = column.DataType.ToLowerInvariant();
            if (dt == "jsonb")
            {
                var p = new NpgsqlParameter(name, NpgsqlDbType.Jsonb) { Value = value ?? DBNull.Value };
                npg.Parameters.Add(p);
                return p;
            }

            if (dt == "json")
            {
                var p = new NpgsqlParameter(name, NpgsqlDbType.Json) { Value = value ?? DBNull.Value };
                npg.Parameters.Add(p);
                return p;
            }

            if (dt == "uuid")
            {
                var typed = value is string s && Guid.TryParse(s, out var g) ? (object)g : value;
                var p = new NpgsqlParameter(name, NpgsqlDbType.Uuid) { Value = typed ?? DBNull.Value };
                npg.Parameters.Add(p);
                return p;
            }

            if (dt == "bytea")
            {
                var p = new NpgsqlParameter(name, NpgsqlDbType.Bytea) { Value = value ?? DBNull.Value };
                npg.Parameters.Add(p);
                return p;
            }

            if (dt.Contains("timestamp with time zone", StringComparison.Ordinal) || dt == "timestamptz")
            {
                var typed = value is string s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
                    ? (object)dto.ToUniversalTime()
                    : value;
                var p = new NpgsqlParameter(name, NpgsqlDbType.TimestampTz) { Value = typed ?? DBNull.Value };
                npg.Parameters.Add(p);
                return p;
            }

            if (dt.StartsWith("timestamp", StringComparison.Ordinal))
            {
                var typed = value is string s && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                    ? (object)DateTime.SpecifyKind(d, DateTimeKind.Unspecified)
                    : value;
                var p = new NpgsqlParameter(name, NpgsqlDbType.Timestamp) { Value = typed ?? DBNull.Value };
                npg.Parameters.Add(p);
                return p;
            }
        }

        var param = command.CreateParameter();
        param.ParameterName = name;
        param.Value = value ?? DBNull.Value;
        command.Parameters.Add(param);
        return param;
    }

    public string FormatLikePredicate(string quotedColumn, string paramName, bool caseInsensitive) =>
        caseInsensitive
            ? $"CAST({quotedColumn} AS TEXT) ILIKE {paramName} ESCAPE '!'"
            : $"CAST({quotedColumn} AS TEXT) LIKE {paramName} ESCAPE '!'";

    public string ColumnByteLengthExpression(string quotedColumn) =>
        $"COALESCE(SUM(pg_column_size({quotedColumn})), 0)";

    public string BuildExplainSql(string singleQuerySql) => "EXPLAIN " + singleQuerySql;

    public async Task<DatabaseStatsSnapshot> GetStatsAsync(DbConnection connection, CancellationToken ct)
    {
        var version = await SqliteDialect.ScalarStringAsync(connection, "SHOW server_version", ct).ConfigureAwait(false) ?? "";
        var dbName = await SqliteDialect.ScalarStringAsync(connection, "SELECT current_database()", ct).ConfigureAwait(false) ?? "";
        var totalBytes = await SqliteDialect.ScalarLongAsync(connection, "SELECT pg_database_size(current_database())", ct).ConfigureAwait(false);
        var deadTuples = await SqliteDialect.ScalarLongAsync(connection, "SELECT COALESCE(SUM(n_dead_tup), 0) FROM pg_stat_user_tables", ct).ConfigureAwait(false);

        var parameters = new List<EngineParamItem>
        {
            new("current_schema", await ResolveSchemaAsync(connection, ct).ConfigureAwait(false), "默认 Schema"),
            new("server_encoding", await SqliteDialect.ScalarStringAsync(connection, "SHOW server_encoding", ct).ConfigureAwait(false) ?? "", "字符编码"),
            new("TimeZone", await SqliteDialect.ScalarStringAsync(connection, "SHOW TimeZone", ct).ConfigureAwait(false) ?? "", "会话时区"),
            new("shared_buffers", await SqliteDialect.ScalarStringAsync(connection, "SHOW shared_buffers", ct).ConfigureAwait(false) ?? "", "共享缓冲区"),
            new("max_connections", await SqliteDialect.ScalarStringAsync(connection, "SHOW max_connections", ct).ConfigureAwait(false) ?? "", "最大连接数"),
            new("dead_tuples", deadTuples.ToString(CultureInfo.InvariantCulture), "用户表累计死元组"),
        };

        return new DatabaseStatsSnapshot(
            EngineName,
            EngineLabel,
            version,
            dbName,
            totalBytes,
            WalBytes: null,
            ReclaimableBytes: null,
            ModeSummary: $"Dead Tuples: {deadTuples}",
            parameters);
    }

    public async Task<IReadOnlyList<string>> ListTableNamesAsync(DbConnection connection, CancellationToken ct)
    {
        var schema = await ResolveSchemaAsync(connection, ct).ConfigureAwait(false);
        var names = new List<string>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT c.relname
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @schema AND c.relkind IN ('r', 'p')
            ORDER BY c.relname
            """;
        AddParameter(cmd, "@schema", schema);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    public async Task<SqlCompletionCatalog> GetCompletionCatalogAsync(DbConnection connection, CancellationToken ct)
    {
        var schema = await ResolveSchemaAsync(connection, ct).ConfigureAwait(false);
        var objects = new List<SqlCatalogObject>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT
                c.relname,
                CASE WHEN c.relkind = 'v' THEN 'view' ELSE 'table' END AS obj_kind,
                a.attname,
                CASE WHEN a.attname IS NULL THEN '' ELSE pg_catalog.format_type(a.atttypid, a.atttypmod) END AS data_type,
                COALESCE(EXISTS (
                    SELECT 1 FROM pg_index i
                    WHERE i.indrelid = c.oid AND i.indisprimary AND a.attnum = ANY(i.indkey)
                ), false) AS is_pk
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
            WHERE n.nspname = @schema AND c.relkind IN ('r', 'p', 'v')
            ORDER BY c.relname, a.attnum
            """;
        AddParameter(cmd, "@schema", schema);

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
                    !reader.IsDBNull(4) && reader.GetBoolean(4)));
            }
        }

        if (curName is not null && curCols is not null)
        {
            objects.Add(new SqlCatalogObject(curName, curKind, curCols));
        }

        return new SqlCompletionCatalog(EngineName, objects);
    }

    public async Task<IReadOnlyList<DbTableSummary>> ListRawTablesAsync(DbConnection connection, CancellationToken ct)
    {
        var schema = await ResolveSchemaAsync(connection, ct).ConfigureAwait(false);
        var list = new List<DbTableSummary>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT
                c.relname,
                COALESCE(s.n_live_tup, c.reltuples::bigint, 0) AS row_est,
                pg_table_size(c.oid) AS data_bytes,
                pg_indexes_size(c.oid) AS index_bytes,
                COALESCE(s.n_dead_tup, 0) AS dead_tup,
                EXISTS (SELECT 1 FROM pg_index i WHERE i.indrelid = c.oid AND i.indisprimary) AS has_pk
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_stat_user_tables s ON s.relid = c.oid
            WHERE n.nspname = @schema AND c.relkind IN ('r', 'p')
            ORDER BY c.relname
            """;
        AddParameter(cmd, "@schema", schema);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var dead = reader.IsDBNull(4) ? 0L : reader.GetInt64(4);
            list.Add(new DbTableSummary(
                Name: reader.GetString(0),
                Schema: schema,
                Kind: "table",
                Ownership: "custom",
                OwnerLabel: null,
                RowCount: Math.Max(0, reader.GetInt64(1)),
                IsRowCountExact: false,
                DataBytes: reader.GetInt64(2),
                IndexBytes: reader.GetInt64(3),
                ExtraBytes: dead,
                ExtraLabel: dead > 0 ? $"{dead} 死元组" : null,
                HasPrimaryKey: reader.GetBoolean(5),
                IsWithoutRowId: false,
                IsHighImpact: false));
        }

        return list;
    }

    public async Task<IReadOnlyList<DbViewSummary>> ListViewsAsync(DbConnection connection, CancellationToken ct)
    {
        var schema = await ResolveSchemaAsync(connection, ct).ConfigureAwait(false);
        var list = new List<DbViewSummary>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT viewname, COALESCE(definition, '')
            FROM pg_views
            WHERE schemaname = @schema
            ORDER BY viewname
            """;
        AddParameter(cmd, "@schema", schema);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new DbViewSummary(reader.GetString(0), schema, reader.GetString(1)));
        }

        return list;
    }

    public async Task<IReadOnlyList<DbTriggerSummary>> ListTriggersAsync(DbConnection connection, CancellationToken ct)
    {
        var schema = await ResolveSchemaAsync(connection, ct).ConfigureAwait(false);
        var list = new List<DbTriggerSummary>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT t.tgname, c.relname, pg_get_triggerdef(t.oid)
            FROM pg_trigger t
            JOIN pg_class c ON c.oid = t.tgrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @schema AND NOT t.tgisinternal
            ORDER BY c.relname, t.tgname
            """;
        AddParameter(cmd, "@schema", schema);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var def = reader.IsDBNull(2) ? "" : reader.GetString(2);
            list.Add(new DbTriggerSummary(reader.GetString(0), reader.GetString(1), schema, "", "", def));
        }

        return list;
    }

    public async Task<DbTableSchema?> GetTableSchemaAsync(DbConnection connection, string tableName, CancellationToken ct)
    {
        var schema = await ResolveSchemaAsync(connection, ct).ConfigureAwait(false);

        // 确认表存在并拿 oid
        long? oid = null;
        string? relKind = null;
        long dataBytes = 0, indexBytes = 0, approxRows = 0;
        await using (var check = connection.CreateCommand())
        {
            check.CommandText = """
                SELECT c.oid::bigint, c.relkind::text, pg_table_size(c.oid), pg_indexes_size(c.oid), COALESCE(c.reltuples::bigint, 0)
                FROM pg_class c
                JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = @schema AND c.relname = @table AND c.relkind IN ('r', 'p', 'v')
                """;
            AddParameter(check, "@schema", schema);
            AddParameter(check, "@table", tableName);
            await using var reader = await check.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                oid = reader.GetInt64(0);
                relKind = reader.GetString(1);
                dataBytes = reader.GetInt64(2);
                indexBytes = reader.GetInt64(3);
                approxRows = Math.Max(0, reader.GetInt64(4));
            }
        }

        if (oid is null)
        {
            return null;
        }

        // 主键列及顺序
        var pkOrdMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        await using (var pkCmd = connection.CreateCommand())
        {
            pkCmd.CommandText = """
                SELECT a.attname, k.ord
                FROM pg_constraint con
                CROSS JOIN LATERAL unnest(con.conkey) WITH ORDINALITY AS k(attnum, ord)
                JOIN pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.attnum
                WHERE con.conrelid = @oid::oid AND con.contype = 'p'
                ORDER BY k.ord
                """;
            AddParameter(pkCmd, "@oid", oid.Value);
            await using var reader = await pkCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                pkOrdMap[reader.GetString(0)] = reader.GetInt32(1);
            }
        }

        // 列定义（排除系统隐藏列，标记生成列）
        var columns = new List<DbColumnInfo>();
        await using (var colCmd = connection.CreateCommand())
        {
            colCmd.CommandText = """
                SELECT
                    a.attname,
                    pg_catalog.format_type(a.atttypid, a.atttypmod) AS full_type,
                    NOT a.attnotnull AS is_nullable,
                    pg_get_expr(ad.adbin, ad.adrelid) AS default_expr,
                    a.attidentity::text AS identity_kind,
                    a.attgenerated::text AS generated_kind,
                    col_description(a.attrelid, a.attnum) AS col_comment
                FROM pg_attribute a
                LEFT JOIN pg_attrdef ad ON ad.adrelid = a.attrelid AND ad.adnum = a.attnum
                WHERE a.attrelid = @oid::oid AND a.attnum > 0 AND NOT a.attisdropped
                ORDER BY a.attnum
                """;
            AddParameter(colCmd, "@oid", oid.Value);
            await using var reader = await colCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var colName = reader.GetString(0);
                var fullType = reader.GetString(1);
                var isNullable = reader.GetBoolean(2);
                var dflt = reader.IsDBNull(3) ? null : reader.GetString(3);
                var identity = reader.IsDBNull(4) ? "" : reader.GetString(4);
                var generated = reader.IsDBNull(5) ? "" : reader.GetString(5);
                var comment = reader.IsDBNull(6) ? null : reader.GetString(6);

                var isGen = !string.IsNullOrEmpty(generated);
                var identityMode = identity switch
                {
                    "a" => "ALWAYS",
                    "d" => "BY DEFAULT",
                    _ => null,
                };
                var pkOrd = pkOrdMap.GetValueOrDefault(colName, 0);
                var isAutoInc = identityMode is not null || (dflt?.StartsWith("nextval(", StringComparison.OrdinalIgnoreCase) == true);
                var lower = fullType.ToLowerInvariant();
                var isBinary = lower == "bytea";
                var isJson = lower is "json" or "jsonb";
                var isTextLike = isJson || lower.Contains("char", StringComparison.Ordinal) || lower == "text" || lower == "uuid";

                columns.Add(new DbColumnInfo(
                    Name: colName,
                    DataType: fullType,
                    IsNullable: isNullable,
                    DefaultValue: isGen ? null : dflt,
                    IsPrimaryKey: pkOrd > 0,
                    PrimaryKeyOrdinal: pkOrd,
                    IsAutoIncrement: isAutoInc,
                    IsUnique: pkOrd == 1 && pkOrdMap.Count == 1,
                    IsWritable: !isGen,
                    IsGenerated: isGen,
                    IsBinary: isBinary,
                    IsJson: isJson,
                    IsTextLike: isTextLike,
                    IsSensitive: DboIds.IsSensitiveColumn(tableName, colName),
                    Comment: comment,
                    GeneratedExpression: isGen ? dflt : null,
                    IdentityMode: identityMode));
            }
        }

        // 索引（记录是否由约束派生，导出 DDL 时避免与 CONSTRAINT UNIQUE/PK 重复）
        var indexes = new List<DbIndexInfo>();
        var constraintIndexNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var idxCmd = connection.CreateCommand())
        {
            idxCmd.CommandText = """
                SELECT
                    ic.relname,
                    i.indisprimary,
                    i.indisunique,
                    am.amname,
                    pg_get_indexdef(i.indexrelid),
                    ARRAY(
                        SELECT a.attname
                        FROM unnest(i.indkey::int2[]) WITH ORDINALITY AS k(attnum, ord)
                        LEFT JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum
                        ORDER BY k.ord
                    ),
                    EXISTS (SELECT 1 FROM pg_constraint con WHERE con.conindid = i.indexrelid) AS is_constraint_backed
                FROM pg_index i
                JOIN pg_class ic ON ic.oid = i.indexrelid
                JOIN pg_am am ON am.oid = ic.relam
                WHERE i.indrelid = @oid::oid
                ORDER BY i.indisprimary DESC, ic.relname
                """;
            AddParameter(idxCmd, "@oid", oid.Value);
            await using var reader = await idxCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var idxName = reader.GetString(0);
                var cols = reader.IsDBNull(5) ? [] : ((string?[])reader.GetValue(5)).Select(static s => s ?? "<expr>").ToList();
                if (!reader.IsDBNull(6) && reader.GetBoolean(6))
                {
                    constraintIndexNames.Add(idxName);
                }

                indexes.Add(new DbIndexInfo(
                    Name: idxName,
                    IsPrimary: reader.GetBoolean(1),
                    IsUnique: reader.GetBoolean(2),
                    Type: reader.GetString(3).ToUpperInvariant(),
                    Columns: cols,
                    Definition: reader.IsDBNull(4) ? null : reader.GetString(4)));
            }
        }

        // 外键（严格按 conkey / confkey 保序）
        var foreignKeys = new List<DbForeignKeyInfo>();
        await using (var fkCmd = connection.CreateCommand())
        {
            fkCmd.CommandText = """
                SELECT
                    con.conname,
                    refc.relname,
                    con.confdeltype::text,
                    con.confupdtype::text,
                    ARRAY(
                        SELECT a.attname
                        FROM unnest(con.conkey) WITH ORDINALITY AS k(attnum, ord)
                        JOIN pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.attnum
                        ORDER BY k.ord
                    ),
                    ARRAY(
                        SELECT a.attname
                        FROM unnest(con.confkey) WITH ORDINALITY AS k(attnum, ord)
                        JOIN pg_attribute a ON a.attrelid = con.confrelid AND a.attnum = k.attnum
                        ORDER BY k.ord
                    )
                FROM pg_constraint con
                JOIN pg_class refc ON refc.oid = con.confrelid
                WHERE con.conrelid = @oid::oid AND con.contype = 'f'
                ORDER BY con.conname
                """;
            AddParameter(fkCmd, "@oid", oid.Value);
            await using var reader = await fkCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                foreignKeys.Add(new DbForeignKeyInfo(
                    Name: reader.GetString(0),
                    Columns: [.. (string[])reader.GetValue(4)],
                    ReferencedTable: reader.GetString(1),
                    ReferencedColumns: [.. (string[])reader.GetValue(5)],
                    OnDelete: MapPgFkAction(reader.GetString(2)),
                    OnUpdate: MapPgFkAction(reader.GetString(3))));
            }
        }

        // 重建规范 DDL（列 + Identity/生成列 + pg_get_constraintdef + 仅非约束索引 pg_get_indexdef）
        var ddl = await BuildPgDdlAsync(connection, oid.Value, schema, tableName, columns, indexes, constraintIndexNames, ct).ConfigureAwait(false);

        return new DbTableSchema(
            Name: tableName,
            Schema: schema,
            Kind: relKind == "v" ? "view" : "table",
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
            if (c.AutoIncrement && pkCols.Count == 1 && c.PrimaryKey)
            {
                sb.Append(" GENERATED BY DEFAULT AS IDENTITY");
            }

            if (!c.Nullable || c.PrimaryKey)
            {
                sb.Append(" NOT NULL");
            }

            if (c.Unique && !(pkCols.Count == 1 && c.PrimaryKey))
            {
                sb.Append(" UNIQUE");
            }

            if (!string.IsNullOrWhiteSpace(c.DefaultValue) && !c.AutoIncrement)
            {
                sb.Append(" DEFAULT ").Append(c.DefaultValue.Trim());
            }

            lines.Add(sb.ToString());
        }

        if (pkCols.Count > 0)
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
        var stmts = new List<string>();
        var colName = existing.Name;
        if (!string.Equals(existing.Name, updated.Name, StringComparison.Ordinal))
        {
            stmts.Add($"ALTER TABLE {QuoteTable(schema.Name, schema.Schema)} RENAME COLUMN {QuoteIdentifier(existing.Name)} TO {QuoteIdentifier(updated.Name)};");
            colName = updated.Name;
        }

        if (!string.Equals(existing.DataType, updated.DataType.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            stmts.Add($"ALTER TABLE {QuoteTable(schema.Name, schema.Schema)} ALTER COLUMN {QuoteIdentifier(colName)} TYPE {updated.DataType.Trim()};");
        }

        if (existing.IsNullable != updated.Nullable)
        {
            var action = updated.Nullable ? "DROP NOT NULL" : "SET NOT NULL";
            stmts.Add($"ALTER TABLE {QuoteTable(schema.Name, schema.Schema)} ALTER COLUMN {QuoteIdentifier(colName)} {action};");
        }

        var prevDef = existing.DefaultValue?.Trim() ?? "";
        var nextDef = updated.DefaultValue?.Trim() ?? "";
        if (!string.Equals(prevDef, nextDef, StringComparison.Ordinal))
        {
            stmts.Add(string.IsNullOrEmpty(nextDef)
                ? $"ALTER TABLE {QuoteTable(schema.Name, schema.Schema)} ALTER COLUMN {QuoteIdentifier(colName)} DROP DEFAULT;"
                : $"ALTER TABLE {QuoteTable(schema.Name, schema.Schema)} ALTER COLUMN {QuoteIdentifier(colName)} SET DEFAULT {nextDef};");
        }

        return new AlterColumnPlan(stmts, false, null, null);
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
        var stmts = new List<string>
        {
            $"CREATE TABLE {QuoteIdentifier(targetTable)} (LIKE {QuoteTable(source.Name, source.Schema)} INCLUDING DEFAULTS INCLUDING IDENTITY INCLUDING GENERATED INCLUDING CONSTRAINTS INCLUDING INDEXES);",
        };
        if (copyData)
        {
            var writable = source.Columns.Where(static c => c.IsWritable).Select(c => QuoteIdentifier(c.Name)).ToList();
            if (writable.Count > 0)
            {
                var cols = string.Join(", ", writable);
                var hasAlwaysIdentity = source.Columns.Any(static c => string.Equals(c.IdentityMode, "ALWAYS", StringComparison.OrdinalIgnoreCase));
                var overrideClause = hasAlwaysIdentity ? " OVERRIDING SYSTEM VALUE" : "";
                stmts.Add($"INSERT INTO {QuoteIdentifier(targetTable)} ({cols}){overrideClause} SELECT {cols} FROM {QuoteTable(source.Name, source.Schema)};");
                foreach (var idCol in source.Columns.Where(static c => c.IsAutoIncrement && c.IsPrimaryKey))
                {
                    var qCol = QuoteIdentifier(idCol.Name);
                    stmts.Add($"SELECT setval(pg_get_serial_sequence({FormatSqlLiteral(targetTable)}, {FormatSqlLiteral(idCol.Name)}), COALESCE(MAX({qCol}), 1), MAX({qCol}) IS NOT NULL) FROM {QuoteIdentifier(targetTable)};");
                }
            }
        }

        return stmts;
    }

    public IReadOnlyList<string> BuildTruncateTableSql(string tableName, bool resetIdentity) =>
        [$"TRUNCATE TABLE {QuoteIdentifier(tableName)}{(resetIdentity ? " RESTART IDENTITY" : "")};"];

    public string BuildDropTableSql(string tableName) => $"DROP TABLE IF EXISTS {QuoteIdentifier(tableName)};";

    public IReadOnlyList<string> BuildSaveViewSql(string viewName, string selectSql, bool replaceExisting) =>
        [$"CREATE {(replaceExisting ? "OR REPLACE " : "")}VIEW {QuoteIdentifier(viewName)} AS {selectSql.Trim().TrimEnd(';')};"];

    public string BuildDropViewSql(string viewName) => $"DROP VIEW IF EXISTS {QuoteIdentifier(viewName)};";

    public string BuildDropTriggerSql(string tableName, string triggerName) =>
        $"DROP TRIGGER IF EXISTS {QuoteIdentifier(triggerName)} ON {QuoteIdentifier(tableName)};";

    public IReadOnlyList<MaintenanceActionItem> GetMaintenanceActions() =>
    [
        new("analyze", "更新统计信息（ANALYZE）", "刷新规划器统计信息，不阻塞读写。", false, true, true, false),
        new("vacuum_analyze", "空间回收与分析（VACUUM ANALYZE）", "清理死元组并更新统计信息，不阻塞在线读写。", false, false, true, false),
        new("reindex", "重建单表索引（REINDEX TABLE）", "重建指定表的全部索引，消除索引膨胀。", true, false, true, true),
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
        string sql;
        string summary;
        switch (action)
        {
            case "analyze":
                sql = string.IsNullOrWhiteSpace(targetTable) ? "ANALYZE;" : $"ANALYZE {QuoteIdentifier(targetTable)};";
                summary = string.IsNullOrWhiteSpace(targetTable) ? "整库 ANALYZE 完成。" : $"表 {targetTable} ANALYZE 完成。";
                break;
            case "vacuum_analyze":
                sql = string.IsNullOrWhiteSpace(targetTable) ? "VACUUM (ANALYZE);" : $"VACUUM (ANALYZE) {QuoteIdentifier(targetTable)};";
                summary = string.IsNullOrWhiteSpace(targetTable) ? "整库 VACUUM (ANALYZE) 完成。" : $"表 {targetTable} VACUUM (ANALYZE) 完成。";
                break;
            case "reindex":
                if (string.IsNullOrWhiteSpace(targetTable))
                {
                    throw new ArgumentException("REINDEX 操作请指定目标数据表。");
                }

                sql = $"REINDEX TABLE {QuoteIdentifier(targetTable)};";
                summary = $"表 {targetTable} 索引重建完成。";
                break;
            default:
                throw new ArgumentException($"PostgreSQL 不支持维护操作：{action}");
        }

        await using var cmd = standaloneConnection.CreateCommand();
        cmd.CommandTimeout = 120;
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        var after = (await GetStatsAsync(standaloneConnection, ct).ConfigureAwait(false)).TotalBytes;
        var elapsed = Math.Max(0, (int)(timeProvider.GetUtcNow() - start).TotalMilliseconds);
        return new MaintenanceExecutionResult(
            action,
            true,
            before,
            after,
            elapsed,
            summary,
            [new(targetTable ?? "database", action.ToUpperInvariant(), "ok", summary)]);
    }

    public async Task<DbTransaction?> BeginNativeReadOnlyAsync(DbConnection standaloneConnection, CancellationToken ct)
    {
        var tx = await standaloneConnection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
        await using var cmd = standaloneConnection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SET TRANSACTION READ ONLY;";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return tx;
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
            "SELECT relname AS table_name, pg_size_pretty(pg_total_relation_size(relid)) AS total_size, n_live_tup, n_dead_tup\nFROM pg_stat_user_tables\nORDER BY pg_total_relation_size(relid) DESC\nLIMIT 20;"),
        new("top-revisions", "修订数最多的文章 Top 20", "诊断",
            "SELECT r.content_id, c.title, COUNT(*) AS revisions, SUM(pg_column_size(r.body)) AS body_bytes\nFROM content_revisions r\nLEFT JOIN contents c ON c.id = r.content_id\nGROUP BY r.content_id, c.title\nORDER BY revisions DESC\nLIMIT 20;"),
        new("jobs-summary", "后台任务按状态统计", "运维",
            "SELECT type, status, COUNT(*) AS total, MAX(created_at) AS latest_at\nFROM jobs\nGROUP BY type, status\nORDER BY total DESC;"),
    ];

    public Task<IReadOnlyList<string>> BuildPostExportSqlAsync(DbConnection connection, IReadOnlyList<DbTableSchema> exportedTables, CancellationToken ct)
    {
        var list = new List<string>();
        foreach (var table in exportedTables)
        {
            foreach (var col in table.Columns.Where(static c => c.IsAutoIncrement && c.IsPrimaryKey))
            {
                var qTable = QuoteTable(table.Name, table.Schema);
                var qCol = QuoteIdentifier(col.Name);
                list.Add($"SELECT setval(pg_get_serial_sequence({FormatSqlLiteral(table.Name)}, {FormatSqlLiteral(col.Name)}), COALESCE(MAX({qCol}), 1), MAX({qCol}) IS NOT NULL) FROM {qTable};");
            }
        }

        return Task.FromResult<IReadOnlyList<string>>(list);
    }

    private static async Task<string> ResolveSchemaAsync(DbConnection connection, CancellationToken ct)
    {
        var current = await SqliteDialect.ScalarStringAsync(connection, "SELECT COALESCE(current_schema(), 'public')", ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(current) ? "public" : current;
    }

    private async Task<string> BuildPgDdlAsync(
        DbConnection connection,
        long oid,
        string schema,
        string tableName,
        IReadOnlyList<DbColumnInfo> columns,
        IReadOnlyList<DbIndexInfo> indexes,
        HashSet<string> constraintIndexNames,
        CancellationToken ct)
    {
        var lines = new List<string>();
        foreach (var c in columns)
        {
            var sb = new StringBuilder();
            sb.Append("  ").Append(QuoteIdentifier(c.Name)).Append(' ').Append(c.DataType);
            if (!string.IsNullOrWhiteSpace(c.IdentityMode))
            {
                sb.Append(" GENERATED ").Append(c.IdentityMode).Append(" AS IDENTITY");
            }
            else if (c.IsGenerated && !string.IsNullOrWhiteSpace(c.GeneratedExpression))
            {
                sb.Append(" GENERATED ALWAYS AS (").Append(c.GeneratedExpression).Append(") STORED");
            }

            if (!c.IsNullable && string.IsNullOrWhiteSpace(c.IdentityMode))
            {
                sb.Append(" NOT NULL");
            }

            if (string.IsNullOrWhiteSpace(c.IdentityMode) && !c.IsGenerated && !string.IsNullOrWhiteSpace(c.DefaultValue))
            {
                sb.Append(" DEFAULT ").Append(c.DefaultValue);
            }

            lines.Add(sb.ToString());
        }

        await using (var conCmd = connection.CreateCommand())
        {
            conCmd.CommandText = """
                SELECT conname, pg_get_constraintdef(oid)
                FROM pg_constraint
                WHERE conrelid = @oid::oid AND contype IN ('p', 'u', 'f', 'c')
                ORDER BY CASE contype WHEN 'p' THEN 1 WHEN 'u' THEN 2 WHEN 'c' THEN 3 ELSE 4 END, conname
                """;
            AddParameter(conCmd, "@oid", oid);
            await using var reader = await conCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                lines.Add($"  CONSTRAINT {QuoteIdentifier(reader.GetString(0))} {reader.GetString(1)}");
            }
        }

        var ddl = new StringBuilder();
        ddl.Append("CREATE TABLE ").Append(QuoteTable(tableName, schema)).AppendLine(" (");
        ddl.AppendLine(string.Join(",\n", lines));
        ddl.AppendLine(");");
        foreach (var idx in indexes.Where(i => !i.IsPrimary && !constraintIndexNames.Contains(i.Name) && !string.IsNullOrWhiteSpace(i.Definition)))
        {
            ddl.AppendLine(idx.Definition!.TrimEnd(';') + ";");
        }

        return ddl.ToString().TrimEnd();
    }

    private static string MapPgFkAction(string code) => code switch
    {
        "c" => "CASCADE",
        "n" => "SET NULL",
        "d" => "SET DEFAULT",
        "r" => "RESTRICT",
        _ => "NO ACTION",
    };
}
