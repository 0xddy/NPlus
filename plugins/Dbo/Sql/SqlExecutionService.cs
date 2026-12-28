using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using NetPress.Plugins.Dbo.Browser;
using NetPress.Plugins.Dbo.Engine;
using NetPress.Plugins.Dbo.Settings;

namespace NetPress.Plugins.Dbo.Sql;

/// <summary>
/// 原生 SQL 控制台执行引擎：
/// 使用独立短连接、支持全量预检二次确认、原生只读保护、事务回滚试运行（Dry-Run）、EXPLAIN、结果集行数与单元格截断。
/// </summary>
internal sealed class SqlExecutionService(
    DboConnectionAccessor accessor,
    DboSettingsStore settingsStore,
    DboCacheSynchronizer cacheSync,
    TimeProvider timeProvider)
{
    private const int MaxCellChars = 16 * 1024;
    private const int MaxStatementsPerConsoleRun = 200;
    private const int MaxTotalResultRowsPerRun = 10_000;
    private const int MaxTotalResultCharsPerRun = 8 * 1024 * 1024;

    private sealed class ResultBudget
    {
        public int RemainingRows { get; set; } = MaxTotalResultRowsPerRun;
        public int RemainingChars { get; set; } = MaxTotalResultCharsPerRun;
    }

    public async Task<SqlExecuteResponse> ExecuteAsync(SqlExecuteRequest req, DboAuditActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        if (string.IsNullOrWhiteSpace(req.Sql))
        {
            throw new ArgumentException("请输入要执行的 SQL 语句。");
        }

        var settings = await settingsStore.ReadAsync(ct).ConfigureAwait(false);
        var mode = req.Mode?.Trim().ToLowerInvariant() switch
        {
            "dry_run" => "dry_run",
            "explain" => "explain",
            _ => "execute",
        };
        var maxRows = Math.Clamp(req.MaxRows ?? settings.SqlMaxRows, 10, 5000);
        var timeoutSec = Math.Clamp(req.TimeoutSeconds ?? settings.SqlTimeoutSeconds, 5, 120);

        var slices = SqlStatementSplitter.Split(req.Sql, accessor.Engine);
        if (slices.Count == 0)
        {
            throw new ArgumentException("未检测到可执行的有效 SQL 语句。");
        }

        if (slices.Count > MaxStatementsPerConsoleRun)
        {
            throw new ArgumentException($"SQL 控制台单次最多执行 {MaxStatementsPerConsoleRun} 条语句，大批量脚本请前往「导入与导出」页签执行。");
        }

        // 1. 全量预检：避免前半部分已提交、后半部分才要求确认
        var analyses = slices.Select(s => SqlDangerClassifier.Analyze(s.Text, accessor.Engine)).ToList();

        if (mode == "explain")
        {
            if (slices.Count != 1 || !analyses[0].IsReadOnlyQuery)
            {
                throw new ArgumentException("查看执行计划仅支持单条只读查询语句（SELECT / WITH）。");
            }
        }

        if (req.ReadOnlyGuard && mode != "explain")
        {
            var firstWriteIdx = analyses.FindIndex(static a => !a.IsReadOnlyQuery);
            if (firstWriteIdx >= 0)
            {
                throw new InvalidOperationException(
                    $"当前已启用「只读保护」，已拦截第 {slices[firstWriteIdx].Index} 条非只读语句（{analyses[firstWriteIdx].Verb}）。如需执行写入或结构变更，请取消勾选只读保护。");
            }
        }

        if (mode == "dry_run")
        {
            var disallowedIdx = analyses.FindIndex(static a => !a.IsDryRunAllowed);
            if (disallowedIdx >= 0)
            {
                var verb = analyses[disallowedIdx].Verb;
                throw new InvalidOperationException(
                    $"第 {slices[disallowedIdx].Index} 条语句（{verb}）属于 DDL、维护或显式事务控制语句，无法可靠回滚，不支持试运行预览。");
            }
        }

        var warnings = new List<SqlDangerWarning>();
        if (mode == "execute" && !req.Confirmed)
        {
            for (var i = 0; i < slices.Count; i++)
            {
                foreach (var reason in analyses[i].DangerReasons)
                {
                    var snippet = slices[i].Text.Length > 160 ? slices[i].Text[..160] + "…" : slices[i].Text;
                    warnings.Add(new SqlDangerWarning(slices[i].Index, slices[i].StartLine, reason, snippet));
                }
            }

            if (warnings.Count > 0)
            {
                return new SqlExecuteResponse(
                    Succeeded: false,
                    RequiresConfirmation: true,
                    Mode: mode,
                    RolledBack: false,
                    TotalStatements: slices.Count,
                    SucceededStatements: 0,
                    TotalDurationMs: 0,
                    CacheRefreshed: false,
                    CacheWarnings: [],
                    Notice: "检测到高危语句，请确认后再执行。",
                    DangerWarnings: warnings,
                    Results: []);
            }
        }

        // 2. 在独立短连接上执行，隔离会话状态（不污染宿主连接池）
        var totalStart = timeProvider.GetUtcNow();
        var results = new List<SqlStatementResult>(slices.Count);
        var committedWriteCount = 0;
        var committedSummaries = new List<string>();
        var totalAffected = 0L;
        var allSucceeded = true;
        var rolledBack = false;
        string? notice = null;

        await using var conn = await accessor.OpenStandaloneAsync(ct).ConfigureAwait(false);
        var dialect = accessor.Dialect;

        var hasExplicitTxOrNoTx = analyses.Any(static a => a.IsTransactionControl || a.IsMaintenanceNoTx);
        var hasMySqlImplicitCommit = accessor.Engine == DbEngineKind.MySql && analyses.Any(static a => a.CausesMySqlImplicitCommit);
        var wrapTx = mode == "dry_run" || (mode == "execute" && req.UseTransaction && !req.ReadOnlyGuard && !hasExplicitTxOrNoTx && !hasMySqlImplicitCommit);
        if (mode == "execute" && req.UseTransaction && hasMySqlImplicitCommit)
        {
            notice = "脚本包含会触发 MySQL 隐式提交的 DDL 或维护语句，无法由外层事务整体回滚，已自动改按顺序直接执行。";
        }
        else if (mode == "execute" && req.UseTransaction && hasExplicitTxOrNoTx)
        {
            notice = "脚本自身包含事务控制或无事务维护命令，已跳过外层事务包裹直接顺序执行。";
        }

        var budget = new ResultBudget();
        DbTransaction? readOnlyTx = null;
        DbTransaction? tx = null;
        try
        {
            if (req.ReadOnlyGuard && mode == "execute")
            {
                readOnlyTx = await dialect.BeginNativeReadOnlyAsync(conn, ct).ConfigureAwait(false);
            }
            else if (wrapTx)
            {
                tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            }

            for (var i = 0; i < slices.Count; i++)
            {
                var slice = slices[i];
                var analysis = analyses[i];
                var sqlToRun = mode == "explain" ? dialect.BuildExplainSql(slice.Text) : slice.Text;
                var stmtStart = timeProvider.GetUtcNow();

                try
                {
                    var stmtResults = await ExecuteSingleAsync(conn, tx ?? readOnlyTx, slice, analysis, sqlToRun, maxRows, timeoutSec, budget, timeProvider, stmtStart, ct).ConfigureAwait(false);
                    results.AddRange(stmtResults);
                    if (!analysis.IsReadOnlyQuery && mode == "execute")
                    {
                        totalAffected += stmtResults.Sum(static r => Math.Max(0, r.AffectedRows));
                        committedSummaries.Add(analysis.SanitizedSummary);
                        if (!wrapTx)
                        {
                            committedWriteCount++;
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    allSucceeded = false;
                    var elapsed = Math.Max(0, (int)(timeProvider.GetUtcNow() - stmtStart).TotalMilliseconds);
                    var err = DboErrorFormatter.Format(ex, slice.Text);
                    results.Add(new SqlStatementResult(
                        slice.Index, slice.StartLine, analysis.Verb, analysis.IsReadOnlyQuery,
                        Succeeded: false, AffectedRows: 0, DurationMs: elapsed, Truncated: false,
                        Columns: [], Rows: [],
                        ErrorMessage: err.Message,
                        ErrorDetail: err.Detail,
                        SqlState: err.SqlState,
                        ErrorCode: err.ErrorCode,
                        ExceptionType: err.ExceptionType,
                        FailedSql: slice.Text));
                    break;
                }
            }

            if (mode == "dry_run")
            {
                if (tx is not null)
                {
                    await tx.RollbackAsync(ct).ConfigureAwait(false);
                }

                rolledBack = true;
                notice = "试运行完成并已回滚事务（注：部分数据库已分配的自增序号不会随回滚退回）。";
            }
            else if (tx is not null)
            {
                if (allSucceeded)
                {
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                    committedWriteCount = committedSummaries.Count;
                }
                else
                {
                    await tx.RollbackAsync(ct).ConfigureAwait(false);
                    rolledBack = true;
                    committedWriteCount = 0;
                    committedSummaries.Clear();
                }
            }
        }
        finally
        {
            if (tx is not null)
            {
                await tx.DisposeAsync().ConfigureAwait(false);
            }

            if (req.ReadOnlyGuard && mode == "execute")
            {
                try { await dialect.EndNativeReadOnlyAsync(conn, readOnlyTx, CancellationToken.None).ConfigureAwait(false); }
                catch { /* 独立连接即将释放 */ }
            }

            // 若在取消前已有非事务写提交，执行短超时兜底同步缓存与审计
            if (committedWriteCount > 0 && ct.IsCancellationRequested)
            {
                using var tailCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    if (settings.AutoInvalidateCacheOnWrite)
                    {
                        await cacheSync.SyncAfterWriteAsync(tailCts.Token).ConfigureAwait(false);
                    }

                    await cacheSync.WriteAuditAsync(
                        actor, "dbo.sql-execute", "dbo:sql", null, "SQL 控制台写入（部分提交）",
                        $"SQL 控制台在取消前已提交 {committedWriteCount} 条写语句（{string.Join("; ", committedSummaries.Take(8))}）。",
                        null, tailCts.Token).ConfigureAwait(false);
                }
                catch { /* 取消收尾最佳努力 */ }
            }
        }

        // 3. 只要有实际落盘写操作（包含非事务脚本部分成功），即刷新缓存并写入脱敏审计日志
        var cacheRefreshed = false;
        IReadOnlyList<string> cacheWarnings = [];
        var totalDurationMs = Math.Max(0, (int)(timeProvider.GetUtcNow() - totalStart).TotalMilliseconds);
        if (committedWriteCount > 0)
        {
            if (settings.AutoInvalidateCacheOnWrite)
            {
                var sync = await cacheSync.SyncAfterWriteAsync(ct).ConfigureAwait(false);
                cacheRefreshed = sync.Succeeded;
                cacheWarnings = sync.Warnings;
            }

            var auditSummary = $"SQL 控制台执行 {committedWriteCount} 条写语句（{string.Join("; ", committedSummaries.Take(8))}），影响 {totalAffected} 行，耗时 {totalDurationMs} ms。";
            var details = JsonSerializer.SerializeToElement(
                new SqlAuditDetail(committedWriteCount, totalAffected, totalDurationMs, allSucceeded, [.. committedSummaries.Take(20)]),
                DboJsonContext.Default.SqlAuditDetail);
            await cacheSync.WriteAuditAsync(actor, "dbo.sql-execute", "dbo:sql", null, "SQL 控制台写入", auditSummary, details, ct).ConfigureAwait(false);
        }

        return new SqlExecuteResponse(
            Succeeded: allSucceeded,
            RequiresConfirmation: false,
            Mode: mode,
            RolledBack: rolledBack,
            TotalStatements: slices.Count,
            SucceededStatements: results.Count(static r => r.Succeeded),
            TotalDurationMs: totalDurationMs,
            CacheRefreshed: cacheRefreshed,
            CacheWarnings: cacheWarnings,
            Notice: notice,
            DangerWarnings: [],
            Results: results);
    }

    private static async Task<List<SqlStatementResult>> ExecuteSingleAsync(
        DbConnection conn,
        DbTransaction? tx,
        SqlStatementSlice slice,
        SqlStatementAnalysis analysis,
        string sqlToRun,
        int maxRows,
        int timeoutSec,
        ResultBudget budget,
        TimeProvider timeProvider,
        DateTimeOffset stmtStart,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = timeoutSec;
        cmd.CommandText = sqlToRun;

        var list = new List<SqlStatementResult>(1);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var setIndex = 0;
        do
        {
            var cols = new List<SqlColumnMeta>(reader.FieldCount);
            for (var c = 0; c < reader.FieldCount; c++)
            {
                cols.Add(new SqlColumnMeta(reader.GetName(c), reader.GetDataTypeName(c)));
            }

            var rows = new List<IReadOnlyList<string?>>();
            var truncated = false;
            if (reader.FieldCount > 0)
            {
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    if (rows.Count >= maxRows || budget.RemainingRows <= 0 || budget.RemainingChars <= 0)
                    {
                        truncated = true;
                        break;
                    }

                    var row = new string?[reader.FieldCount];
                    for (var c = 0; c < reader.FieldCount; c++)
                    {
                        if (reader.IsDBNull(c))
                        {
                            row[c] = null;
                            continue;
                        }

                        var raw = reader.GetValue(c);
                        if (raw is byte[] bytes)
                        {
                            row[c] = $"[Binary · {bytes.Length} B]";
                            budget.RemainingChars -= row[c]!.Length;
                            continue;
                        }

                        var str = TableDataService.FormatScalarToString(raw);
                        var cell = str.Length > MaxCellChars ? str[..MaxCellChars] + $"…（已截断，共 {str.Length} 字符）" : str;
                        row[c] = cell;
                        budget.RemainingChars -= cell.Length;
                    }

                    rows.Add(row);
                    budget.RemainingRows--;
                }
            }

            var affected = reader.RecordsAffected >= 0 ? reader.RecordsAffected : rows.Count;
            var elapsed = Math.Max(0, (int)(timeProvider.GetUtcNow() - stmtStart).TotalMilliseconds);
            var verbLabel = setIndex == 0 ? analysis.Verb : $"{analysis.Verb} #{setIndex + 1}";
            if (setIndex == 0 || reader.FieldCount > 0 || reader.RecordsAffected >= 0)
            {
                list.Add(new SqlStatementResult(
                    Index: slice.Index,
                    StartLine: slice.StartLine,
                    Verb: verbLabel,
                    IsQuery: reader.FieldCount > 0,
                    Succeeded: true,
                    AffectedRows: affected,
                    DurationMs: elapsed,
                    Truncated: truncated,
                    Columns: cols,
                    Rows: rows));
            }

            setIndex++;
        } while (await reader.NextResultAsync(ct).ConfigureAwait(false));

        return list;
    }
}

internal sealed record SqlAuditDetail(
    int WriteStatements,
    long AffectedRows,
    int DurationMs,
    bool AllSucceeded,
    IReadOnlyList<string> StatementSummaries);
