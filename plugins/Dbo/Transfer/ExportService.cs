using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NetPress.Plugins;
using NetPress.Plugins.Dbo.Browser;
using NetPress.Plugins.Dbo.Engine;

namespace NetPress.Plugins.Dbo.Transfer;

/// <summary>流式 SQL / CSV / JSON 导出与 SQLite Online Backup 一致性热备快照服务。</summary>
internal sealed class ExportService(
    DboConnectionAccessor accessor,
    TableSchemaService schemaService,
    DboCacheSynchronizer cacheSync,
    IDistributedLock distributedLock,
    TimeProvider timeProvider)
{
    private const int InsertBatchSize = 100;
    private const int MaxInsertBatchChars = 1_000_000;

    public async Task WriteSqlDumpAsync(Stream output, SqlExportRequest req, DboAuditActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var d = accessor.Dialect;
        var now = timeProvider.GetUtcNow();

        await using var borrowed = await accessor.BorrowAsync(ct).ConfigureAwait(false);
        var conn = borrowed.Connection;
        var rawTables = await d.ListRawTablesAsync(conn, ct).ConfigureAwait(false);
        var selectedSet = req.Tables is { Count: > 0 }
            ? new HashSet<string>(req.Tables, StringComparer.OrdinalIgnoreCase)
            : null;

        // 部分导出包含 search_documents 时，自动补齐 SQLite 依赖虚表 search_fts，避免回放触发器报错
        if (selectedSet is not null
            && d.Kind == DbEngineKind.Sqlite
            && selectedSet.Contains("search_documents")
            && rawTables.Any(static t => string.Equals(t.Name, "search_fts", StringComparison.OrdinalIgnoreCase)))
        {
            selectedSet.Add("search_fts");
        }

        var schemas = new List<DbTableSchema>();
        foreach (var t in rawTables)
        {
            if (string.Equals(t.Kind, "shadow", StringComparison.OrdinalIgnoreCase)
                || t.Name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (selectedSet is not null && !selectedSet.Contains(t.Name))
            {
                continue;
            }

            var s = await d.GetTableSchemaAsync(conn, t.Name, ct).ConfigureAwait(false);
            if (s is not null)
            {
                schemas.Add(s);
            }
        }

        // 外键依赖拓扑排序（父表在前、子表在后，遇环按字母序稳定输出）
        var ordered = SortByForeignKeys(schemas);

        await using var writer = new StreamWriter(output, new UTF8Encoding(false), bufferSize: 16 * 1024, leaveOpen: true);
        await writer.WriteLineAsync("-- NP-DBO SQL Export").ConfigureAwait(false);
        await writer.WriteLineAsync($"-- Engine: {d.EngineLabel} | GeneratedAt (UTC): {now:O}").ConfigureAwait(false);
        await writer.WriteLineAsync($"-- Tables: {ordered.Count}").ConfigureAwait(false);
        await writer.WriteLineAsync().ConfigureAwait(false);

        if (req.IncludeDropTable)
        {
            for (var i = ordered.Count - 1; i >= 0; i--)
            {
                await writer.WriteLineAsync(d.BuildDropTableSql(ordered[i].Name)).ConfigureAwait(false);
            }

            await writer.WriteLineAsync().ConfigureAwait(false);
        }

        foreach (var table in ordered)
        {
            ct.ThrowIfCancellationRequested();
            if (req.IncludeStructure && !string.IsNullOrWhiteSpace(table.Ddl))
            {
                await writer.WriteLineAsync($"-- Structure for {table.Name}").ConfigureAwait(false);
                await writer.WriteLineAsync(table.Ddl).ConfigureAwait(false);
                await writer.WriteLineAsync().ConfigureAwait(false);
            }

            // SQLite FTS5 虚表数据由末尾 rebuild 重建，不直接导出 INSERT
            var isVirtual = string.Equals(table.Kind, "virtual", StringComparison.OrdinalIgnoreCase);
            if (req.IncludeData && !isVirtual)
            {
                await WriteTableInsertStatementsAsync(conn, d, table, writer, ct).ConfigureAwait(false);
            }

            await writer.FlushAsync(ct).ConfigureAwait(false);
        }

        if (req.IncludeViews)
        {
            var views = await d.ListViewsAsync(conn, ct).ConfigureAwait(false);
            foreach (var v in views)
            {
                await writer.WriteLineAsync($"-- View: {v.Name}").ConfigureAwait(false);
                if (v.Definition.TrimStart().StartsWith("CREATE", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync(v.Definition.TrimEnd(';') + ";").ConfigureAwait(false);
                }
                else
                {
                    await writer.WriteLineAsync($"CREATE VIEW {d.QuoteIdentifier(v.Name)} AS {v.Definition.TrimEnd(';')};").ConfigureAwait(false);
                }

                await writer.WriteLineAsync().ConfigureAwait(false);
            }
        }

        if (req.IncludeTriggers)
        {
            var exportedNames = new HashSet<string>(ordered.Select(static s => s.Name), StringComparer.OrdinalIgnoreCase);
            var triggers = await d.ListTriggersAsync(conn, ct).ConfigureAwait(false);
            foreach (var tr in triggers)
            {
                if (!exportedNames.Contains(tr.TableName))
                {
                    continue;
                }

                var createSql = await d.GetTriggerCreateSqlAsync(conn, tr, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(createSql))
                {
                    continue;
                }

                await writer.WriteLineAsync($"-- Trigger: {tr.Name} on {tr.TableName}").ConfigureAwait(false);
                await writer.WriteLineAsync(createSql.TrimEnd(';') + ";").ConfigureAwait(false);
                await writer.WriteLineAsync().ConfigureAwait(false);
            }
        }

        var postSql = await d.BuildPostExportSqlAsync(conn, ordered, ct).ConfigureAwait(false);
        if (postSql.Count > 0)
        {
            await writer.WriteLineAsync("-- Post-export maintenance (sequences / full-text rebuild)").ConfigureAwait(false);
            foreach (var stmt in postSql)
            {
                await writer.WriteLineAsync(stmt).ConfigureAwait(false);
            }
        }

        await writer.FlushAsync(ct).ConfigureAwait(false);

        await cacheSync.WriteAuditAsync(
            actor,
            "dbo.export",
            "dbo:export",
            "sql",
            "导出 SQL 脚本",
            $"流式导出 SQL 脚本，涵盖 {ordered.Count} 张表（结构：{req.IncludeStructure}，数据：{req.IncludeData}）。",
            null,
            ct).ConfigureAwait(false);
    }

    public async Task<(string ContentType, string FileName)> WriteTableExportAsync(
        Stream output,
        TableExportRequest req,
        DboAuditActor actor,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var schema = await schemaService.GetTableSchemaAsync(req.TableName, ct).ConfigureAwait(false);
        var format = req.Format?.Trim().ToLowerInvariant() switch
        {
            "json" => "json",
            "sql" => "sql",
            _ => "csv",
        };

        var d = accessor.Dialect;
        var cols = format == "sql"
            ? schema.Columns.Where(static c => c.IsWritable).ToList()
            : [.. schema.Columns];

        var whereParams = new List<(string Name, object? Value, DbColumnInfo? Col)>();
        var whereSql = TableDataService.BuildWhereClause(schema, d, req.Search, null, req.FilterLogic, req.Filters, whereParams);
        var colSelect = string.Join(", ", cols.Select(c => d.QuoteIdentifier(c.Name)));
        var sql = $"SELECT {colSelect} FROM {d.QuoteTable(schema.Name, schema.Schema)}{whereSql}";

        await using var borrowed = await accessor.BorrowAsync(ct).ConfigureAwait(false);
        await using var cmd = borrowed.CreateCommand(sql, timeoutSeconds: 120);
        foreach (var (name, val, col) in whereParams)
        {
            d.AddParameter(cmd, name, val, col);
        }

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);

        var stamp = timeProvider.GetUtcNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        if (format == "csv")
        {
            var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: req.IncludeBom);
            await using var writer = new StreamWriter(output, encoding, bufferSize: 16 * 1024, leaveOpen: true);
            await writer.WriteLineAsync(string.Join(",", cols.Select(c => EscapeCsv(c.Name, false)))).ConfigureAwait(false);
            var rowNum = 0;
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var fields = new string[cols.Count];
                for (var i = 0; i < cols.Count; i++)
                {
                    if (reader.IsDBNull(i))
                    {
                        fields[i] = "";
                    }
                    else
                    {
                        var val = reader.GetValue(i);
                        var isBinaryVal = val is byte[];
                        var str = val is byte[] bytes ? "0x" + Convert.ToHexString(bytes) : TableDataService.FormatScalarToString(val);
                        // 防公式注入仅对文本列生效，绝不破坏负数/数值列（如 -12.5）
                        var guardFormula = req.PreventCsvFormula && !isBinaryVal && cols[i].IsTextLike;
                        fields[i] = EscapeCsv(str, guardFormula);
                    }
                }

                await writer.WriteLineAsync(string.Join(",", fields)).ConfigureAwait(false);
                if (++rowNum % 200 == 0)
                {
                    await writer.FlushAsync(ct).ConfigureAwait(false);
                }
            }

            await writer.FlushAsync(ct).ConfigureAwait(false);
            await cacheSync.WriteAuditAsync(actor, "dbo.export", "dbo:table", schema.Name, schema.Name, $"导出表 {schema.Name} 为 CSV（{rowNum} 行）。", null, ct).ConfigureAwait(false);
            return ("text/csv; charset=utf-8", $"{schema.Name}-{stamp}.csv");
        }

        if (format == "json")
        {
            await using var jsonWriter = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            jsonWriter.WriteStartArray();
            var rowNum = 0;
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                jsonWriter.WriteStartObject();
                for (var i = 0; i < cols.Count; i++)
                {
                    jsonWriter.WritePropertyName(cols[i].Name);
                    if (reader.IsDBNull(i))
                    {
                        jsonWriter.WriteNullValue();
                        continue;
                    }

                    var raw = reader.GetValue(i);
                    switch (raw)
                    {
                        case bool b: jsonWriter.WriteBooleanValue(b); break;
                        case int iv: jsonWriter.WriteNumberValue(iv); break;
                        case long lv: jsonWriter.WriteNumberValue(lv); break;
                        case double dv when double.IsFinite(dv): jsonWriter.WriteNumberValue(dv); break;
                        case float fv when float.IsFinite(fv): jsonWriter.WriteNumberValue(fv); break;
                        case decimal mv: jsonWriter.WriteNumberValue(mv); break;
                        case byte[] bytes: jsonWriter.WriteStringValue(Convert.ToBase64String(bytes)); break;
                        default: jsonWriter.WriteStringValue(TableDataService.FormatScalarToString(raw)); break;
                    }
                }

                jsonWriter.WriteEndObject();
                if (++rowNum % 100 == 0)
                {
                    await jsonWriter.FlushAsync(ct).ConfigureAwait(false);
                }
            }

            jsonWriter.WriteEndArray();
            await jsonWriter.FlushAsync(ct).ConfigureAwait(false);
            await cacheSync.WriteAuditAsync(actor, "dbo.export", "dbo:table", schema.Name, schema.Name, $"导出表 {schema.Name} 为 JSON（{rowNum} 行）。", null, ct).ConfigureAwait(false);
            return ("application/json; charset=utf-8", $"{schema.Name}-{stamp}.json");
        }

        // SQL INSERT 导出（同时按行数与字符长度切批，保证导出的脚本不超过导入语句上限）
        await using (var writer = new StreamWriter(output, new UTF8Encoding(false), bufferSize: 16 * 1024, leaveOpen: true))
        {
            var colList = string.Join(", ", cols.Select(c => d.QuoteIdentifier(c.Name)));
            var qTable = d.QuoteTable(schema.Name, schema.Schema);
            var prefix = $"INSERT INTO {qTable} ({colList}) VALUES\n  ";
            var batch = new List<string>(InsertBatchSize);
            var batchChars = prefix.Length;
            var rowNum = 0;
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var literals = new string[cols.Count];
                for (var i = 0; i < cols.Count; i++)
                {
                    var val = reader.IsDBNull(i) ? null : reader.GetValue(i);
                    literals[i] = d.FormatSqlLiteral(val, cols[i]);
                }

                var tuple = "(" + string.Join(", ", literals) + ")";
                if (batch.Count > 0 && (batch.Count >= InsertBatchSize || batchChars + tuple.Length + 4 > MaxInsertBatchChars))
                {
                    await writer.WriteLineAsync($"{prefix}{string.Join(",\n  ", batch)};").ConfigureAwait(false);
                    batch.Clear();
                    batchChars = prefix.Length;
                    await writer.FlushAsync(ct).ConfigureAwait(false);
                }

                batch.Add(tuple);
                batchChars += tuple.Length + 4;
                rowNum++;
            }

            if (batch.Count > 0)
            {
                await writer.WriteLineAsync($"{prefix}{string.Join(",\n  ", batch)};").ConfigureAwait(false);
            }

            await writer.FlushAsync(ct).ConfigureAwait(false);
            await cacheSync.WriteAuditAsync(actor, "dbo.export", "dbo:table", schema.Name, schema.Name, $"导出表 {schema.Name} 为 SQL（{rowNum} 行）。", null, ct).ConfigureAwait(false);
        }

        return ("application/sql; charset=utf-8", $"{schema.Name}-{stamp}.sql");
    }

    /// <summary>
    /// 使用 SQLite Online Backup API 生成完整一致性临时 .db 快照；
    /// 锁仅覆盖备份阶段，目标连接显式 Pooling=false 确保关闭后不持有句柄。
    /// </summary>
    public async Task<(string TempFilePath, string DownloadFileName)> CreateSqliteSnapshotAsync(DboAuditActor actor, CancellationToken ct)
    {
        if (accessor.Engine != DbEngineKind.Sqlite)
        {
            throw new InvalidOperationException("在线一致性 .db 快照仅适用于 SQLite 数据库。");
        }

        var sourceCs = accessor.GetRequiredConnectionString();
        var tempPath = Path.Combine(Path.GetTempPath(), $"np-dbo-snap-{Guid.NewGuid():N}.db");
        var destCs = new SqliteConnectionStringBuilder
        {
            DataSource = tempPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString();

        try
        {
            await using (var lease = await distributedLock.AcquireAsync(DboIds.MaintenanceLock, ct).ConfigureAwait(false))
            {
                await using var source = new SqliteConnection(sourceCs);
                await using var dest = new SqliteConnection(destCs);
                await source.OpenAsync(ct).ConfigureAwait(false);
                await dest.OpenAsync(ct).ConfigureAwait(false);
                source.BackupDatabase(dest);
            }

            var stamp = timeProvider.GetUtcNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var sizeBytes = new FileInfo(tempPath).Length;
            await cacheSync.WriteAuditAsync(
                actor,
                "dbo.export",
                "dbo:snapshot",
                "sqlite",
                "SQLite 一致性快照",
                $"生成 SQLite 在线热备快照（{sizeBytes} 字节）。",
                null,
                ct).ConfigureAwait(false);

            return (tempPath, $"netpress-sqlite-{stamp}.db");
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    public static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 临时目录清理失败忽略
        }
    }

    private static async Task WriteTableInsertStatementsAsync(DbConnection conn, IDboDialect d, DbTableSchema table, StreamWriter writer, CancellationToken ct)
    {
        var writable = table.Columns.Where(static c => c.IsWritable).ToList();
        if (writable.Count == 0)
        {
            return;
        }

        var colList = string.Join(", ", writable.Select(c => d.QuoteIdentifier(c.Name)));
        var qTable = d.QuoteTable(table.Name, table.Schema);

        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 120;
        cmd.CommandText = $"SELECT {colList} FROM {qTable}";
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);

        var prefix = $"INSERT INTO {qTable} ({colList}) VALUES\n  ";
        var batch = new List<string>(InsertBatchSize);
        var batchChars = prefix.Length;
        var hasHeader = false;
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (!hasHeader)
            {
                await writer.WriteLineAsync($"-- Data for {table.Name}").ConfigureAwait(false);
                hasHeader = true;
            }

            var literals = new string[writable.Count];
            for (var i = 0; i < writable.Count; i++)
            {
                var val = reader.IsDBNull(i) ? null : reader.GetValue(i);
                literals[i] = d.FormatSqlLiteral(val, writable[i]);
            }

            var tuple = "(" + string.Join(", ", literals) + ")";
            if (batch.Count > 0 && (batch.Count >= InsertBatchSize || batchChars + tuple.Length + 4 > MaxInsertBatchChars))
            {
                await writer.WriteLineAsync($"{prefix}{string.Join(",\n  ", batch)};").ConfigureAwait(false);
                batch.Clear();
                batchChars = prefix.Length;
            }

            batch.Add(tuple);
            batchChars += tuple.Length + 4;
        }

        if (batch.Count > 0)
        {
            await writer.WriteLineAsync($"{prefix}{string.Join(",\n  ", batch)};").ConfigureAwait(false);
        }

        if (hasHeader)
        {
            await writer.WriteLineAsync().ConfigureAwait(false);
        }
    }

    private static List<DbTableSchema> SortByForeignKeys(List<DbTableSchema> schemas)
    {
        var byName = schemas.ToDictionary(static s => s.Name, StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<DbTableSchema>(schemas.Count);

        void Visit(DbTableSchema s)
        {
            if (!visited.Add(s.Name))
            {
                return;
            }

            visiting.Add(s.Name);
            foreach (var fk in s.ForeignKeys)
            {
                if (!string.Equals(fk.ReferencedTable, s.Name, StringComparison.OrdinalIgnoreCase)
                    && byName.TryGetValue(fk.ReferencedTable, out var parent)
                    && !visiting.Contains(parent.Name))
                {
                    Visit(parent);
                }
            }

            visiting.Remove(s.Name);
            ordered.Add(s);
        }

        foreach (var s in schemas.OrderBy(static x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            Visit(s);
        }

        return ordered;
    }

    private static string EscapeCsv(string raw, bool preventFormula)
    {
        var value = raw;
        if (preventFormula && value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            value = "'" + value;
        }

        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
        {
            return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        }

        return value;
    }
}
