using System.Data.Common;
using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using MySql.Data.MySqlClient;
using Npgsql;

namespace NetPress.Plugins.Dbo.Engine;

internal sealed record FormattedDboError(
    string Message,
    string Detail,
    string? SqlState,
    string? ErrorCode,
    string ExceptionType,
    string? FailedSql,
    bool IsDatabaseError);

/// <summary>
/// 统一保留数据库原生异常诊断信息（SQLite / PostgreSQL / MySQL 错误码、SQLSTATE、Detail/Hint/Position 及完整异常链）。
/// </summary>
internal static class DboErrorFormatter
{
    public const string FailedSqlDataKey = "DboFailedSql";

    public static FormattedDboError Format(Exception ex, string? failedSql = null)
    {
        ArgumentNullException.ThrowIfNull(ex);

        var chain = FlattenChain(ex);
        var nativeDb = chain.OfType<DbException>().LastOrDefault();
        var effectiveSql = !string.IsNullOrWhiteSpace(failedSql)
            ? failedSql.Trim()
            : chain.Select(static e => e.Data[FailedSqlDataKey] as string).FirstOrDefault(static s => !string.IsNullOrWhiteSpace(s))?.Trim();

        string primaryMessage;
        string? sqlState = null;
        string? errorCode = null;
        var extras = new List<string>();

        switch (nativeDb)
        {
            case SqliteException sq:
                primaryMessage = sq.Message;
                sqlState = $"SQLITE_{sq.SqliteErrorCode}";
                errorCode = sq.SqliteExtendedErrorCode != sq.SqliteErrorCode
                    ? $"{sq.SqliteErrorCode} (extended {sq.SqliteExtendedErrorCode})"
                    : sq.SqliteErrorCode.ToString(CultureInfo.InvariantCulture);
                break;

            case PostgresException pg:
                primaryMessage = !string.IsNullOrWhiteSpace(pg.MessageText) ? pg.MessageText : pg.Message;
                sqlState = pg.SqlState;
                errorCode = pg.SqlState;
                if (!string.IsNullOrWhiteSpace(pg.Severity)) extras.Add($"Severity: {pg.Severity}");
                if (!string.IsNullOrWhiteSpace(pg.Detail)) extras.Add($"Detail: {pg.Detail}");
                if (!string.IsNullOrWhiteSpace(pg.Hint)) extras.Add($"Hint: {pg.Hint}");
                if (pg.Position > 0) extras.Add($"Position: {pg.Position}");
                if (!string.IsNullOrWhiteSpace(pg.Where)) extras.Add($"Where: {pg.Where}");
                if (!string.IsNullOrWhiteSpace(pg.SchemaName)) extras.Add($"Schema: {pg.SchemaName}");
                if (!string.IsNullOrWhiteSpace(pg.TableName)) extras.Add($"Table: {pg.TableName}");
                if (!string.IsNullOrWhiteSpace(pg.ColumnName)) extras.Add($"Column: {pg.ColumnName}");
                if (!string.IsNullOrWhiteSpace(pg.ConstraintName)) extras.Add($"Constraint: {pg.ConstraintName}");
                break;

            case MySqlException my:
                primaryMessage = my.Message;
                errorCode = my.Number.ToString(CultureInfo.InvariantCulture);
                sqlState = string.IsNullOrWhiteSpace(my.SqlState) ? null : my.SqlState;
                break;

            case { } dbEx:
                primaryMessage = dbEx.Message;
                sqlState = string.IsNullOrWhiteSpace(dbEx.SqlState) ? null : dbEx.SqlState;
                errorCode = dbEx.ErrorCode != 0 ? dbEx.ErrorCode.ToString(CultureInfo.InvariantCulture) : null;
                break;

            default:
                primaryMessage = ex.Message;
                break;
        }

        var primary = (Exception?)nativeDb ?? ex;
        var exceptionType = primary.GetType().Name;

        var sb = new StringBuilder();
        var tagParts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(sqlState)) tagParts.Add(sqlState);
        if (!string.IsNullOrWhiteSpace(errorCode) && !string.Equals(errorCode, sqlState, StringComparison.Ordinal))
        {
            tagParts.Add($"code={errorCode}");
        }

        if (tagParts.Count > 0)
        {
            sb.Append('[').Append(string.Join(" / ", tagParts)).Append("] ");
        }

        sb.Append(primaryMessage);

        foreach (var line in extras)
        {
            sb.Append('\n').Append(line);
        }

        // 保留包裹链与其它内层异常信息，避免丢弃上下文或底层原因
        var seenMessages = new HashSet<string>(StringComparer.Ordinal) { primaryMessage.Trim() };
        foreach (var item in chain)
        {
            if (ReferenceEquals(item, primary)) continue;
            var msg = item.Message?.Trim();
            if (string.IsNullOrEmpty(msg) || !seenMessages.Add(msg)) continue;
            sb.Append('\n').Append("Context: [").Append(item.GetType().Name).Append("] ").Append(msg);
        }

        if (!string.IsNullOrWhiteSpace(effectiveSql))
        {
            var sqlSnippet = effectiveSql.Length > 600 ? effectiveSql[..600] + "…" : effectiveSql;
            sb.Append('\n').Append("SQL: ").Append(sqlSnippet);
        }

        return new FormattedDboError(
            Message: primaryMessage,
            Detail: sb.ToString(),
            SqlState: sqlState,
            ErrorCode: errorCode,
            ExceptionType: exceptionType,
            FailedSql: effectiveSql,
            IsDatabaseError: nativeDb is not null);
    }

    public static string FormatSingleLine(Exception ex)
    {
        var fmt = Format(ex);
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(fmt.ErrorCode) || !string.IsNullOrWhiteSpace(fmt.SqlState))
        {
            var tag = !string.IsNullOrWhiteSpace(fmt.SqlState) && !string.IsNullOrWhiteSpace(fmt.ErrorCode) && fmt.SqlState != fmt.ErrorCode
                ? $"{fmt.SqlState} / code={fmt.ErrorCode}"
                : fmt.SqlState ?? fmt.ErrorCode!;
            parts.Add($"[{tag}]");
        }

        parts.Add(fmt.Message);

        var extra = fmt.Detail
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.StartsWith("SQL:", StringComparison.Ordinal) && !l.Contains(fmt.Message, StringComparison.Ordinal))
            .ToList();
        if (extra.Count > 0)
        {
            parts.Add($"({string.Join("; ", extra)})");
        }

        return string.Join(" ", parts);
    }

    private static List<Exception> FlattenChain(Exception root)
    {
        var list = new List<Exception>();
        var stack = new Stack<Exception>();
        stack.Push(root);
        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);

        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (!visited.Add(cur)) continue;
            list.Add(cur);

            if (cur is AggregateException agg)
            {
                for (var i = agg.InnerExceptions.Count - 1; i >= 0; i--)
                {
                    if (agg.InnerExceptions[i] is { } inner)
                    {
                        stack.Push(inner);
                    }
                }
            }
            else if (cur.InnerException is { } inner)
            {
                stack.Push(inner);
            }
        }

        return list;
    }
}
