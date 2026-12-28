using System.Data.Common;
using System.Text;
using System.Text.Json;
using NetPress.Data;
using NetPress.Plugins;
using NetPress.Plugins.Dbo.Browser;
using NetPress.Plugins.Dbo.Engine;
using NetPress.Plugins.Dbo.Settings;
using NetPress.Plugins.Dbo.Sql;

namespace NetPress.Plugins.Dbo.Transfer;

/// <summary>流式 SQL 脚本导入与单表 CSV/JSON 列映射安全导入服务。</summary>
internal sealed class ImportService(
    DboConnectionAccessor accessor,
    TableSchemaService schemaService,
    DboSettingsStore settingsStore,
    DboCacheSynchronizer cacheSync,
    IDistributedLock distributedLock,
    TimeProvider timeProvider,
    IPluginDatabase? pluginDatabase = null)
{
    private const int MaxErrorDetails = 50;

    public async Task<SqlImportResult> ImportSqlAsync(TextReader reader, SqlImportOptions opts, DboAuditActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var start = timeProvider.GetUtcNow();
        var mode = string.Equals(opts.Mode, "continue_on_error", StringComparison.OrdinalIgnoreCase)
            ? "continue_on_error"
            : "single_transaction";

        if (opts.PreviewOnly)
        {
            var total = 0;
            var writes = 0;
            var dangers = 0;
            var previews = new List<string>(5);
            foreach (var slice in SqlStatementSplitter.SplitStream(reader, accessor.Engine))
            {
                ct.ThrowIfCancellationRequested();
                total++;
                var analysis = SqlDangerClassifier.Analyze(slice.Text, accessor.Engine);
                if (!analysis.IsReadOnlyQuery) writes++;
                if (analysis.DangerReasons.Count > 0) dangers++;
                if (previews.Count < 5)
                {
                    previews.Add(slice.Text.Length > 200 ? slice.Text[..200] + "…" : slice.Text);
                }
            }

            var elapsed = Math.Max(0, (int)(timeProvider.GetUtcNow() - start).TotalMilliseconds);
            return new SqlImportResult(true, true, mode, false, total, 0, 0, writes, dangers, elapsed, false, [], previews, []);
        }

        await using var lease = await distributedLock.AcquireAsync(DboIds.MaintenanceLock, ct).ConfigureAwait(false);
        var settings = await settingsStore.ReadAsync(ct).ConfigureAwait(false);
        var totalStmts = 0;
        var succeededStmts = 0;
        var failedStmts = 0;
        var writeStmts = 0;
        var dangerStmts = 0;
        var committedWrites = 0;
        var rolledBack = false;
        var errors = new List<SqlImportErrorItem>();

        await using var conn = await accessor.OpenStandaloneAsync(ct).ConfigureAwait(false);
        DbTransaction? tx = null;
        var useTx = mode == "single_transaction";
        try
        {
            if (useTx)
            {
                tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            }

            try
            {
                foreach (var slice in SqlStatementSplitter.SplitStream(reader, accessor.Engine))
                {
                    ct.ThrowIfCancellationRequested();
                    totalStmts++;
                    var analysis = SqlDangerClassifier.Analyze(slice.Text, accessor.Engine);
                    if (!analysis.IsReadOnlyQuery) writeStmts++;
                    if (analysis.DangerReasons.Count > 0) dangerStmts++;

                    // 单事务模式遇到事务控制、无事务维护命令，或 MySQL 隐式提交 DDL 时拒绝继续，防止伪造回滚语义
                    if (useTx && (analysis.IsTransactionControl || analysis.IsMaintenanceNoTx))
                    {
                        failedStmts++;
                        errors.Add(new(slice.Index, slice.StartLine, ShortSnippet(slice.Text), $"语句包含事务控制或无事务命令（{analysis.Verb}），请切换为「逐条独立执行」模式导入。"));
                        break;
                    }

                    if (useTx && accessor.Engine == DbEngineKind.MySql && analysis.CausesMySqlImplicitCommit)
                    {
                        failedStmts++;
                        errors.Add(new(slice.Index, slice.StartLine, ShortSnippet(slice.Text), $"MySQL 的 {analysis.Verb} 语句会触发隐式提交，无法保证单事务整体回滚；请切换为「逐条独立执行」模式导入。"));
                        break;
                    }

                    try
                    {
                        await using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandTimeout = Math.Max(settings.SqlTimeoutSeconds, 60);
                        cmd.CommandText = slice.Text;
                        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                        succeededStmts++;
                        if (!analysis.IsReadOnlyQuery && !useTx)
                        {
                            committedWrites++;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        failedStmts++;
                        if (errors.Count < MaxErrorDetails)
                        {
                            errors.Add(new(slice.Index, slice.StartLine, ShortSnippet(slice.Text), DboErrorFormatter.FormatSingleLine(ex)));
                        }

                        if (useTx)
                        {
                            break;
                        }
                    }
                }
            }
            catch (InvalidOperationException ex)
            {
                // 例如单条语句长度超限等词法切分错误：纳入失败统计，保留此前已提交写的缓存与审计收尾
                failedStmts++;
                if (errors.Count < MaxErrorDetails)
                {
                    errors.Add(new(totalStmts + 1, 0, "(statement split error)", DboErrorFormatter.FormatSingleLine(ex)));
                }
            }

            if (tx is not null)
            {
                if (failedStmts == 0)
                {
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                    committedWrites = writeStmts;
                }
                else
                {
                    await tx.RollbackAsync(ct).ConfigureAwait(false);
                    rolledBack = true;
                    committedWrites = 0;
                }
            }
        }
        finally
        {
            if (tx is not null)
            {
                await tx.DisposeAsync().ConfigureAwait(false);
            }

            if (committedWrites > 0 && ct.IsCancellationRequested)
            {
                using var tailCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    if (settings.AutoInvalidateCacheOnWrite)
                    {
                        await cacheSync.SyncAfterWriteAsync(tailCts.Token).ConfigureAwait(false);
                    }

                    await cacheSync.WriteAuditAsync(
                        actor, "dbo.import", "dbo:import", opts.FileName ?? "sql", opts.FileName ?? "SQL 脚本导入（部分提交）",
                        $"SQL 导入取消前已提交 {committedWrites} 条写语句。", null, tailCts.Token).ConfigureAwait(false);
                }
                catch { /* 取消收尾最佳努力 */ }
            }
        }

        var cacheRefreshed = false;
        IReadOnlyList<string> cacheWarnings = [];
        if (committedWrites > 0 && settings.AutoInvalidateCacheOnWrite)
        {
            var sync = await cacheSync.SyncAfterWriteAsync(ct).ConfigureAwait(false);
            cacheRefreshed = sync.Succeeded;
            cacheWarnings = sync.Warnings;
        }

        var durationMs = Math.Max(0, (int)(timeProvider.GetUtcNow() - start).TotalMilliseconds);
        if (committedWrites > 0 || failedStmts > 0)
        {
            await cacheSync.WriteAuditAsync(
                actor,
                "dbo.import",
                "dbo:import",
                opts.FileName ?? "sql",
                opts.FileName ?? "SQL 脚本导入",
                $"导入 SQL（模式：{mode}）：共 {totalStmts} 条，成功 {succeededStmts}，失败 {failedStmts}，回滚：{rolledBack}，耗时 {durationMs} ms。",
                null,
                ct).ConfigureAwait(false);
        }

        return new SqlImportResult(
            Succeeded: failedStmts == 0,
            PreviewOnly: false,
            Mode: mode,
            RolledBack: rolledBack,
            TotalStatements: totalStmts,
            SucceededStatements: succeededStmts,
            FailedStatements: failedStmts,
            WriteStatements: writeStmts,
            DangerStatements: dangerStmts,
            DurationMs: durationMs,
            CacheRefreshed: cacheRefreshed,
            CacheWarnings: cacheWarnings,
            PreviewSnippets: [],
            Errors: errors);
    }

    public async Task<TabularPreviewResponse> PreviewTabularAsync(Stream stream, string format, string tableName, CancellationToken ct)
    {
        var schema = await schemaService.GetTableSchemaAsync(tableName, ct).ConfigureAwait(false);
        var writableCols = schema.Columns.Where(static c => c.IsWritable).Select(static c => c.Name).ToList();
        var normalizedFormat = string.Equals(format, "json", StringComparison.OrdinalIgnoreCase) ? "json" : "csv";

        List<string> sourceCols;
        var sampleRows = new List<IReadOnlyList<string?>>(5);

        if (normalizedFormat == "csv")
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            sourceCols = ReadNextCsvRow(reader) ?? throw new ArgumentException("CSV 文件为空。");
            while (sampleRows.Count < 5)
            {
                var row = ReadNextCsvRow(reader);
                if (row is null) break;
                sampleRows.Add(row);
            }
        }
        else
        {
            var colSet = new List<string>();
            var colSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rawSamples = new List<Dictionary<string, string?>>(5);
            await foreach (var item in ReadJsonObjectRowsAsync(stream, ct).ConfigureAwait(false))
            {
                foreach (var k in item.Keys)
                {
                    if (colSeen.Add(k))
                    {
                        colSet.Add(k);
                    }
                }

                rawSamples.Add(item);
                if (rawSamples.Count >= 5)
                {
                    break;
                }
            }

            if (colSet.Count == 0)
            {
                throw new ArgumentException("JSON 文件必须是包含对象的非空数组。");
            }

            sourceCols = colSet;
            foreach (var obj in rawSamples)
            {
                sampleRows.Add([.. sourceCols.Select(c => obj.GetValueOrDefault(c))]);
            }
        }

        // 自动按忽略大小写和下划线建议映射可写列
        var writableLookup = writableCols.ToDictionary(static c => NormalizeColKey(c), static c => c, StringComparer.OrdinalIgnoreCase);
        var mappings = new List<TabularColumnMapping>();
        foreach (var src in sourceCols)
        {
            if (writableLookup.TryGetValue(NormalizeColKey(src), out var target))
            {
                mappings.Add(new TabularColumnMapping(src, target));
            }
        }

        return new TabularPreviewResponse(normalizedFormat, schema.Name, sourceCols, writableCols, mappings, sampleRows);
    }

    public async Task<TabularImportResult> ExecuteTabularImportAsync(Stream stream, TabularImportOptions opts, DboAuditActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(opts);
        var start = timeProvider.GetUtcNow();
        var schema = await schemaService.GetTableSchemaAsync(opts.TableName, ct).ConfigureAwait(false);
        var conflictMode = opts.ConflictMode?.Trim().ToLowerInvariant() switch
        {
            "ignore" => "ignore",
            "upsert" => "upsert",
            _ => "insert",
        };

        var writableMap = schema.Columns.Where(static c => c.IsWritable).ToDictionary(static c => c.Name, StringComparer.OrdinalIgnoreCase);
        var validMappings = new List<(string Source, DbColumnInfo Target)>();
        var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in opts.Mappings)
        {
            if (string.IsNullOrWhiteSpace(m.SourceColumn) || string.IsNullOrWhiteSpace(m.TargetColumn))
            {
                continue;
            }

            if (!writableMap.TryGetValue(m.TargetColumn, out var targetCol))
            {
                throw new ArgumentException($"目标列 {m.TargetColumn} 不存在或为不可写列（生成列/隐藏列）。");
            }

            if (seenTargets.Add(targetCol.Name))
            {
                validMappings.Add((m.SourceColumn, targetCol));
            }
        }

        if (validMappings.Count == 0)
        {
            throw new ArgumentException("请至少映射一个有效的可写目标列。");
        }

        var pkCols = schema.Columns.Where(static c => c.IsPrimaryKey).OrderBy(static c => c.PrimaryKeyOrdinal).ToList();
        if (conflictMode == "upsert")
        {
            if (pkCols.Count == 0 || !pkCols.All(pk => seenTargets.Contains(pk.Name)))
            {
                throw new ArgumentException("按主键覆盖更新（Upsert）要求目标表具有主键且全部主键列均已映射。");
            }
        }

        await using var lease = await distributedLock.AcquireAsync(DboIds.MaintenanceLock, ct).ConfigureAwait(false);
        var settings = await settingsStore.ReadAsync(ct).ConfigureAwait(false);
        var d = accessor.Dialect;
        var qTable = d.QuoteTable(schema.Name, schema.Schema);

        var totalRows = 0;
        var inserted = 0;
        var updated = 0;
        var skipped = 0;
        var failed = 0;
        var errors = new List<TabularImportErrorItem>();

        await using var conn = await accessor.OpenStandaloneAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            await foreach (var rowValues in StreamMappedRowsAsync(stream, opts.Format, validMappings, accessor.Engine, ct).ConfigureAwait(false))
            {
                totalRows++;
                try
                {
                    var outcome = await WriteSingleTabularRowAsync(conn, tx, d, qTable, validMappings, pkCols, rowValues, conflictMode, ct).ConfigureAwait(false);
                    switch (outcome)
                    {
                        case RowWriteOutcome.Inserted: inserted++; break;
                        case RowWriteOutcome.Updated: updated++; break;
                        case RowWriteOutcome.Skipped: skipped++; break;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed++;
                    if (errors.Count < MaxErrorDetails)
                    {
                        errors.Add(new(totalRows, DboErrorFormatter.FormatSingleLine(ex)));
                    }

                    // 任意模式遇非忽略错误即回滚整批，保持事务一致性
                    await tx.RollbackAsync(ct).ConfigureAwait(false);
                    var failMs = Math.Max(0, (int)(timeProvider.GetUtcNow() - start).TotalMilliseconds);
                    return new TabularImportResult(false, schema.Name, conflictMode, totalRows, 0, 0, 0, failed, failMs, false, [], errors);
                }
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }

        var cacheRefreshed = false;
        IReadOnlyList<string> cacheWarnings = [];
        if ((inserted > 0 || updated > 0) && settings.AutoInvalidateCacheOnWrite)
        {
            var sync = await cacheSync.SyncAfterWriteAsync(ct).ConfigureAwait(false);
            cacheRefreshed = sync.Succeeded;
            cacheWarnings = sync.Warnings;
        }

        var durationMs = Math.Max(0, (int)(timeProvider.GetUtcNow() - start).TotalMilliseconds);
        var upsertCombined = conflictMode == "upsert" && accessor.Engine is DbEngineKind.Sqlite or DbEngineKind.PostgreSql;
        var summaryText = upsertCombined
            ? $"向表 {schema.Name} 导入 {opts.Format.ToUpperInvariant()}（策略：upsert）：共 {totalRows} 行，新增或更新 {inserted + updated}，跳过 {skipped}。"
            : $"向表 {schema.Name} 导入 {opts.Format.ToUpperInvariant()}（策略：{conflictMode}）：共 {totalRows} 行，新增 {inserted}，更新 {updated}，忽略重复 {skipped}。";

        await cacheSync.WriteAuditAsync(
            actor,
            "dbo.import",
            "dbo:table",
            schema.Name,
            schema.Name,
            summaryText,
            null,
            ct).ConfigureAwait(false);

        return new TabularImportResult(true, schema.Name, conflictMode, totalRows, inserted, updated, skipped, 0, durationMs, cacheRefreshed, cacheWarnings, [], upsertCombined);
    }

    private enum RowWriteOutcome { Inserted, Updated, Skipped }

    private async Task<RowWriteOutcome> WriteSingleTabularRowAsync(
        DbConnection conn,
        DbTransaction tx,
        IDboDialect d,
        string qTable,
        List<(string Source, DbColumnInfo Target)> mappings,
        List<DbColumnInfo> pkCols,
        object?[] values,
        string conflictMode,
        CancellationToken ct)
    {
        var colNames = string.Join(", ", mappings.Select(m => d.QuoteIdentifier(m.Target.Name)));
        var paramNames = string.Join(", ", mappings.Select((_, i) => $"@p{i}"));

        // MySQL 按主键覆盖：精确按主键 UPDATE 命中 0 行再 INSERT，避免 ON DUPLICATE KEY UPDATE 误改其他唯一键冲突行
        if (conflictMode == "upsert" && d.Kind == DbEngineKind.MySql)
        {
            var pkSet = new HashSet<string>(pkCols.Select(static c => c.Name), StringComparer.OrdinalIgnoreCase);
            var nonPkIdx = Enumerable.Range(0, mappings.Count).Where(i => !pkSet.Contains(mappings[i].Target.Name)).ToList();
            var pkIdx = Enumerable.Range(0, mappings.Count).Where(i => pkSet.Contains(mappings[i].Target.Name)).ToList();

            if (nonPkIdx.Count > 0)
            {
                var setClause = string.Join(", ", nonPkIdx.Select(i => $"{d.QuoteIdentifier(mappings[i].Target.Name)} = @u{i}"));
                var whereClause = string.Join(" AND ", pkIdx.Select(i => $"{d.QuoteIdentifier(mappings[i].Target.Name)} = @k{i}"));
                await using var updCmd = conn.CreateCommand();
                updCmd.Transaction = tx;
                updCmd.CommandText = $"UPDATE {qTable} SET {setClause} WHERE {whereClause}";
                foreach (var i in nonPkIdx) d.AddParameter(updCmd, $"@u{i}", values[i], mappings[i].Target);
                foreach (var i in pkIdx) d.AddParameter(updCmd, $"@k{i}", values[i], mappings[i].Target);
                var updAffected = await updCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                if (updAffected > 0)
                {
                    return RowWriteOutcome.Updated;
                }
            }
            else
            {
                var whereClause = string.Join(" AND ", pkIdx.Select(i => $"{d.QuoteIdentifier(mappings[i].Target.Name)} = @k{i}"));
                await using var existsCmd = conn.CreateCommand();
                existsCmd.Transaction = tx;
                existsCmd.CommandText = $"SELECT 1 FROM {qTable} WHERE {whereClause} LIMIT 1";
                foreach (var i in pkIdx) d.AddParameter(existsCmd, $"@k{i}", values[i], mappings[i].Target);
                if (await existsCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null)
                {
                    return RowWriteOutcome.Skipped;
                }
            }

            await using var insCmd = conn.CreateCommand();
            insCmd.Transaction = tx;
            insCmd.CommandText = $"INSERT INTO {qTable} ({colNames}) VALUES ({paramNames})";
            for (var i = 0; i < mappings.Count; i++) d.AddParameter(insCmd, $"@p{i}", values[i], mappings[i].Target);
            await insCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return RowWriteOutcome.Inserted;
        }

        if (conflictMode == "upsert")
        {
            // SQLite & PostgreSQL 原生 ON CONFLICT (pk...) DO UPDATE SET ...
            var pkSet = new HashSet<string>(pkCols.Select(static c => c.Name), StringComparer.OrdinalIgnoreCase);
            var pkList = string.Join(", ", pkCols.Select(c => d.QuoteIdentifier(c.Name)));
            var nonPkCols = mappings.Where(m => !pkSet.Contains(m.Target.Name)).ToList();
            var sql = nonPkCols.Count > 0
                ? $"INSERT INTO {qTable} ({colNames}) VALUES ({paramNames}) ON CONFLICT ({pkList}) DO UPDATE SET {string.Join(", ", nonPkCols.Select(m => $"{d.QuoteIdentifier(m.Target.Name)} = excluded.{d.QuoteIdentifier(m.Target.Name)}"))}"
                : $"INSERT INTO {qTable} ({colNames}) VALUES ({paramNames}) ON CONFLICT ({pkList}) DO NOTHING";

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            for (var i = 0; i < mappings.Count; i++) d.AddParameter(cmd, $"@p{i}", values[i], mappings[i].Target);
            var affected = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return affected > 0 ? RowWriteOutcome.Inserted : RowWriteOutcome.Skipped;
        }

        if (conflictMode == "ignore")
        {
            if (d.Kind is DbEngineKind.Sqlite or DbEngineKind.PostgreSql)
            {
                // ON CONFLICT DO NOTHING 仅忽略唯一/主键冲突，绝不静默吞掉 NOT NULL / CHECK 错误
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = $"INSERT INTO {qTable} ({colNames}) VALUES ({paramNames}) ON CONFLICT DO NOTHING";
                for (var i = 0; i < mappings.Count; i++) d.AddParameter(cmd, $"@p{i}", values[i], mappings[i].Target);
                var affected = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                return affected > 0 ? RowWriteOutcome.Inserted : RowWriteOutcome.Skipped;
            }

            // MySQL：捕获精确唯一键冲突，绝不使用会静默吞掉非空/截断错误的 INSERT IGNORE
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = $"INSERT INTO {qTable} ({colNames}) VALUES ({paramNames})";
                for (var i = 0; i < mappings.Count; i++) d.AddParameter(cmd, $"@p{i}", values[i], mappings[i].Target);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                return RowWriteOutcome.Inserted;
            }
            catch (DbException ex) when (IsUniqueConflict(ex))
            {
                return RowWriteOutcome.Skipped;
            }
        }

        // 普通 INSERT
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $"INSERT INTO {qTable} ({colNames}) VALUES ({paramNames})";
            for (var i = 0; i < mappings.Count; i++) d.AddParameter(cmd, $"@p{i}", values[i], mappings[i].Target);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return RowWriteOutcome.Inserted;
    }

    private bool IsUniqueConflict(DbException ex)
    {
        if (pluginDatabase is not null && pluginDatabase.IsUniqueViolation(ex))
        {
            return true;
        }

        return ex is MySql.Data.MySqlClient.MySqlException { Number: 1062 or 1169 }
            or Microsoft.Data.Sqlite.SqliteException { SqliteExtendedErrorCode: 2067 or 1555 or 2579 }
            or Npgsql.PostgresException { SqlState: "23505" };
    }

    private static async IAsyncEnumerable<object?[]> StreamMappedRowsAsync(
        Stream stream,
        string format,
        List<(string Source, DbColumnInfo Target)> mappings,
        DbEngineKind engine,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        if (string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
        {
            await foreach (var obj in ReadJsonObjectRowsAsync(stream, ct).ConfigureAwait(false))
            {
                var row = new object?[mappings.Count];
                for (var i = 0; i < mappings.Count; i++)
                {
                    var raw = obj.GetValueOrDefault(mappings[i].Source);
                    row[i] = raw is null ? null : TableDataService.CoerceStringValue(raw, mappings[i].Target, engine, preferBase64ForBinary: true);
                }

                yield return row;
            }

            yield break;
        }

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var headers = ReadNextCsvRow(reader) ?? throw new ArgumentException("CSV 文件缺少表头行。");
        var headerIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < headers.Count; i++)
        {
            headerIndex.TryAdd(headers[i], i);
        }

        var idxMap = new int[mappings.Count];
        for (var i = 0; i < mappings.Count; i++)
        {
            if (!headerIndex.TryGetValue(mappings[i].Source, out var idx))
            {
                throw new ArgumentException($"CSV 表头中找不到已映射的源列：{mappings[i].Source}");
            }

            idxMap[i] = idx;
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var csvRow = ReadNextCsvRow(reader);
            if (csvRow is null)
            {
                break;
            }

            if (csvRow.Count == 1 && string.IsNullOrEmpty(csvRow[0]))
            {
                continue;
            }

            var values = new object?[mappings.Count];
            for (var i = 0; i < mappings.Count; i++)
            {
                var srcIdx = idxMap[i];
                if (srcIdx >= csvRow.Count)
                {
                    values[i] = null;
                    continue;
                }

                var raw = csvRow[srcIdx];
                if (string.IsNullOrEmpty(raw) && mappings[i].Target.IsNullable && !mappings[i].Target.IsTextLike)
                {
                    values[i] = null;
                }
                else
                {
                    values[i] = TableDataService.CoerceStringValue(raw, mappings[i].Target, engine, preferBase64ForBinary: false);
                }
            }

            yield return values;
        }
    }

    private static async IAsyncEnumerable<Dictionary<string, string?>> ReadJsonObjectRowsAsync(
        Stream stream,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var elem in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(stream, DboJsonContext.Default.JsonElement, ct).ConfigureAwait(false))
        {
            if (elem.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("JSON 导入文件的每一项必须是对象。");
            }

            var dict = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in elem.EnumerateObject())
            {
                dict[prop.Name] = prop.Value.ValueKind switch
                {
                    JsonValueKind.Null or JsonValueKind.Undefined => null,
                    JsonValueKind.String => prop.Value.GetString(),
                    _ => DboJsonContext.SerializeElement(prop.Value),
                };
            }

            yield return dict;
        }
    }

    /// <summary>RFC 4180 流式 CSV 单行解析器，正确支持双引号内换行与双引号转义。</summary>
    internal static List<string>? ReadNextCsvRow(TextReader reader)
    {
        var ch = reader.Read();
        if (ch == -1)
        {
            return null;
        }

        var fields = new List<string>();
        var cell = new StringBuilder();
        var inQuotes = false;

        while (ch != -1)
        {
            var c = (char)ch;
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (reader.Peek() == '"')
                    {
                        reader.Read();
                        cell.Append('"');
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    cell.Append(c);
                }
            }
            else
            {
                if (c == '"' && cell.Length == 0)
                {
                    inQuotes = true;
                }
                else if (c == ',')
                {
                    fields.Add(cell.ToString());
                    cell.Clear();
                }
                else if (c == '\r')
                {
                    if (reader.Peek() == '\n')
                    {
                        reader.Read();
                    }

                    fields.Add(cell.ToString());
                    return fields;
                }
                else if (c == '\n')
                {
                    fields.Add(cell.ToString());
                    return fields;
                }
                else
                {
                    cell.Append(c);
                }
            }

            ch = reader.Read();
        }

        if (inQuotes)
        {
            throw new ArgumentException("CSV 格式错误：文件末尾存在未闭合的双引号，请检查文件是否完整。");
        }

        fields.Add(cell.ToString());
        return fields;
    }

    private static string NormalizeColKey(string name) => name.Replace("_", "", StringComparison.Ordinal).Trim();

    private static string ShortSnippet(string sql) => sql.Length > 120 ? sql[..120] + "…" : sql;
}
