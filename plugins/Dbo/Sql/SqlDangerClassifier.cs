using System.Text;
using NetPress.Plugins.Dbo.Engine;

namespace NetPress.Plugins.Dbo.Sql;

internal sealed record SqlStatementAnalysis(
    string Verb,
    bool IsReadOnlyQuery,
    bool IsDdl,
    bool IsTransactionControl,
    bool IsMaintenanceNoTx,
    bool IsDryRunAllowed,
    bool CausesMySqlImplicitCommit,
    IReadOnlyList<string> DangerReasons,
    string SanitizedSummary);

/// <summary>
/// 轻量 SQL 静态分类器：
/// 负责操作风险提示（DROP / TRUNCATE / 无 WHERE 的 DELETE 或 UPDATE）、事务/试运行兼容性判定及脱敏审计摘要。
/// </summary>
internal static class SqlDangerClassifier
{
    public static SqlStatementAnalysis Analyze(string sql, DbEngineKind engine = DbEngineKind.Sqlite)
    {
        var tokens = ExtractTopLevelTokens(sql, engine);
        if (tokens.Count == 0)
        {
            return new SqlStatementAnalysis("EMPTY", true, false, false, false, true, false, [], "EMPTY");
        }

        var first = tokens[0].Text.ToUpperInvariant();
        var second = tokens.Count > 1 ? tokens[1].Text.ToUpperInvariant() : "";
        var allUpper = tokens.Select(static t => t.Text.ToUpperInvariant()).ToList();

        var isTxControl = first is "BEGIN" or "COMMIT" or "ROLLBACK" or "END" or "SAVEPOINT" or "RELEASE"
            || (first == "START" && second == "TRANSACTION")
            || (first == "PRAGMA" && second == "FOREIGN_KEYS");

        var isMaintNoTx = first is "VACUUM" or "REINDEX";

        var isDdl = first is "CREATE" or "ALTER" or "DROP" or "TRUNCATE" or "RENAME";

        var causesMySqlImplicitCommit = isDdl
            || first is "OPTIMIZE" or "ANALYZE" or "REPAIR" or "LOCK" or "UNLOCK" or "GRANT" or "REVOKE";

        var hasCteWrite = first == "WITH" && allUpper.Any(static w => w is "INSERT" or "UPDATE" or "DELETE" or "MERGE");
        var isExplainAnalyze = first == "EXPLAIN" && allUpper.Contains("ANALYZE");
        var isPragmaWrite = first == "PRAGMA" && sql.Contains('=', StringComparison.Ordinal);

        var isReadOnly = !isTxControl && !isMaintNoTx && !isDdl && !hasCteWrite && !isExplainAnalyze && !isPragmaWrite
            && first is "SELECT" or "WITH" or "SHOW" or "DESCRIBE" or "DESC" or "EXPLAIN" or "PRAGMA" or "VALUES";

        var isDryRunAllowed = !isTxControl && !isMaintNoTx && !isDdl && !isExplainAnalyze && !isPragmaWrite
            && first is "SELECT" or "WITH" or "INSERT" or "UPDATE" or "DELETE" or "REPLACE";

        var dangers = new List<string>();
        if (first == "DROP")
        {
            dangers.Add($"包含高危删除结构语句（DROP {second}）");
        }
        else if (first == "TRUNCATE")
        {
            dangers.Add("包含高危清空表语句（TRUNCATE）");
        }
        else if (first == "DELETE")
        {
            if (!HasTopLevelWhere(tokens))
            {
                dangers.Add("DELETE 语句缺少 WHERE 条件，将删除整张表的所有记录");
            }
        }
        else if (first == "UPDATE")
        {
            if (!HasTopLevelWhere(tokens))
            {
                dangers.Add("UPDATE 语句缺少 WHERE 条件，将覆盖整张表的所有记录");
            }
        }
        else if (first == "ALTER" && allUpper.Contains("DROP"))
        {
            dangers.Add("ALTER 语句包含 DROP 操作，可能永久丢失列或约束数据");
        }
        else if (hasCteWrite && !HasTopLevelWhere(tokens) && (allUpper.Contains("DELETE") || allUpper.Contains("UPDATE")))
        {
            dangers.Add("CTE 写语句缺少顶层 WHERE 条件，请确认影响范围");
        }

        var summary = BuildSanitizedSummary(first, second, tokens);
        return new SqlStatementAnalysis(
            Verb: first,
            IsReadOnlyQuery: isReadOnly,
            IsDdl: isDdl,
            IsTransactionControl: isTxControl,
            IsMaintenanceNoTx: isMaintNoTx,
            IsDryRunAllowed: isDryRunAllowed,
            CausesMySqlImplicitCommit: causesMySqlImplicitCommit,
            DangerReasons: dangers,
            SanitizedSummary: summary);
    }

    private static bool HasTopLevelWhere(List<(string Text, int Depth)> tokens) =>
        tokens.Any(static t => t.Depth == 0 && t.Text.Equals("WHERE", StringComparison.OrdinalIgnoreCase));

    private static string BuildSanitizedSummary(string first, string second, List<(string Text, int Depth)> tokens)
    {
        // 只保留动词与目标对象标识符，不落盘任何字面量，防止密码/令牌明文进审计日志
        string? target = null;
        for (var i = 0; i < tokens.Count - 1; i++)
        {
            var w = tokens[i].Text.ToUpperInvariant();
            if (w is "FROM" or "INTO" or "UPDATE" or "TABLE" or "VIEW" or "INDEX" or "TRIGGER" or "TRUNCATE")
            {
                var next = tokens[i + 1].Text;
                if (next.Equals("IF", StringComparison.OrdinalIgnoreCase) && i + 3 < tokens.Count)
                {
                    continue;
                }

                if (next.Equals("EXISTS", StringComparison.OrdinalIgnoreCase) && i + 2 < tokens.Count)
                {
                    target = tokens[i + 2].Text;
                    break;
                }

                target = next;
                break;
            }
        }

        return target is not null
            ? $"{first} {target}"
            : (string.IsNullOrEmpty(second) ? first : $"{first} {second}");
    }

    private static List<(string Text, int Depth)> ExtractTopLevelTokens(string sql, DbEngineKind engine)
    {
        var allowHashComment = engine == DbEngineKind.MySql;
        var allowBackslash = engine == DbEngineKind.MySql;
        var allowDollarQuote = engine == DbEngineKind.PostgreSql;
        var allowPgEscapeString = engine == DbEngineKind.PostgreSql;

        var list = new List<(string, int)>();
        var depth = 0;
        var i = 0;
        var n = sql.Length;
        var word = new StringBuilder();

        void Flush()
        {
            if (word.Length > 0)
            {
                list.Add((word.ToString(), depth));
                word.Clear();
            }
        }

        while (i < n)
        {
            var c = sql[i];
            var next = i + 1 < n ? sql[i + 1] : '\0';

            // 跳过注释（# 仅 MySQL 视为行注释，PG 的 #> / #>> JSON 运算符保持原样）
            if ((c == '-' && next == '-') || (allowHashComment && c == '#'))
            {
                Flush();
                while (i < n && sql[i] != '\n') i++;
                continue;
            }

            if (c == '/' && next == '*')
            {
                Flush();
                i += 2;
                var cd = 1;
                while (i < n && cd > 0)
                {
                    if (sql[i] == '/' && i + 1 < n && sql[i + 1] == '*') { cd++; i += 2; }
                    else if (sql[i] == '*' && i + 1 < n && sql[i + 1] == '/') { cd--; i += 2; }
                    else i++;
                }

                continue;
            }

            // 跳过 PG $tag$...$tag$ 美元引用块
            if (allowDollarQuote && c == '$' && (next == '$' || char.IsLetter(next) || next == '_'))
            {
                var endTag = i + 1;
                while (endTag < n && endTag - i <= 32 && (char.IsLetterOrDigit(sql[endTag]) || sql[endTag] == '_'))
                {
                    endTag++;
                }

                if (endTag < n && sql[endTag] == '$')
                {
                    Flush();
                    var tag = sql[i..(endTag + 1)];
                    var closeIdx = sql.IndexOf(tag, endTag + 1, StringComparison.Ordinal);
                    i = closeIdx >= 0 ? closeIdx + tag.Length : n;
                    continue;
                }
            }

            // 跳过单引号字符串字面量（按方言决定是否支持反斜杠转义）
            if (c == '\'')
            {
                var useBackslash = allowBackslash || (allowPgEscapeString && word.Length == 1 && (word[0] is 'E' or 'e'));
                Flush();
                i++;
                while (i < n)
                {
                    if (useBackslash && sql[i] == '\\' && i + 1 < n) { i += 2; continue; }
                    if (sql[i] == '\'')
                    {
                        if (i + 1 < n && sql[i + 1] == '\'') { i += 2; continue; }
                        i++;
                        break;
                    }

                    i++;
                }

                continue;
            }

            // 引号标识符提取为词（用于获取目标表名）
            if (c is '"' or '`')
            {
                Flush();
                var quote = c;
                i++;
                var ident = new StringBuilder();
                while (i < n)
                {
                    if (sql[i] == quote)
                    {
                        if (i + 1 < n && sql[i + 1] == quote) { ident.Append(quote); i += 2; continue; }
                        i++;
                        break;
                    }

                    ident.Append(sql[i++]);
                }

                if (ident.Length > 0)
                {
                    list.Add((ident.ToString(), depth));
                }

                continue;
            }

            if (c == '(') { Flush(); depth++; i++; continue; }
            if (c == ')') { Flush(); if (depth > 0) depth--; i++; continue; }

            if (char.IsLetterOrDigit(c) || c == '_')
            {
                word.Append(c);
            }
            else
            {
                Flush();
            }

            i++;
        }

        Flush();
        return list;
    }
}
