using System.Text;
using NetPress.Plugins.Dbo.Engine;

namespace NetPress.Plugins.Dbo.Sql;

internal readonly record struct SqlStatementSlice(int Index, int StartLine, string Text);

/// <summary>
/// 零依赖流式 SQL 词法切分器（按数据库方言启用对应词法特性）：
/// - MySQL：# 行注释、单引号反斜杠转义、CREATE [DEFINER=...] TRIGGER ... BEGIN ... END;
/// - PostgreSQL：E'...' 转义串、$tag$...$tag$ 美元引用块、不把 #> / #>> 误判为注释
/// - SQLite：标准 '' 转义、CREATE TRIGGER ... BEGIN ... END;
/// </summary>
internal static class SqlStatementSplitter
{
    public const int DefaultMaxStatementChars = 2 * 1024 * 1024;

    public static IReadOnlyList<SqlStatementSlice> Split(
        string sql,
        DbEngineKind engine = DbEngineKind.Sqlite,
        int maxStatementChars = DefaultMaxStatementChars)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return [];
        }

        using var reader = new StringReader(sql);
        return [.. SplitStream(reader, engine, maxStatementChars)];
    }

    public static IEnumerable<SqlStatementSlice> SplitStream(
        TextReader reader,
        DbEngineKind engine = DbEngineKind.Sqlite,
        int maxStatementChars = DefaultMaxStatementChars)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var allowBackslashInNormalString = engine == DbEngineKind.MySql;
        var allowHashComment = engine == DbEngineKind.MySql;
        var allowDollarQuote = engine == DbEngineKind.PostgreSql;
        var allowPgEscapeString = engine == DbEngineKind.PostgreSql;

        var buf = new StringBuilder(512);
        var wordBuf = new StringBuilder(32);
        var line = 1;
        var stmtStartLine = 1;
        var stmtIndex = 0;
        var hasCode = false;

        // 触发器 BEGIN...END 跟踪（兼容 SQLite CREATE [TEMP] TRIGGER 与 MySQL CREATE [DEFINER=...] TRIGGER）
        var stmtWordCount = 0;
        var sawCreateAtStart = false;
        var isTriggerStmt = false;
        var triggerBeginDepth = 0;
        var lastFlushedWord = "";

        var inSingle = false;
        var singleAllowsBackslash = false;
        var inDouble = false;
        var inBacktick = false;
        var inLineComment = false;
        var blockCommentDepth = 0;
        string? dollarTag = null;

        int nextChar = reader.Read();
        while (nextChar != -1)
        {
            var ch = (char)nextChar;
            var peek = reader.Peek();
            var next = peek == -1 ? '\0' : (char)peek;

            void Append(char c)
            {
                if (buf.Length >= maxStatementChars)
                {
                    throw new InvalidOperationException($"单条 SQL 语句长度超过上限（{maxStatementChars:N0} 字符）。");
                }

                buf.Append(c);
            }

            void FlushWord()
            {
                if (wordBuf.Length == 0)
                {
                    return;
                }

                var w = wordBuf.ToString().ToUpperInvariant();
                wordBuf.Clear();
                lastFlushedWord = w;
                stmtWordCount++;

                if (!isTriggerStmt)
                {
                    if (stmtWordCount == 1 && w == "CREATE")
                    {
                        sawCreateAtStart = true;
                    }
                    else if (sawCreateAtStart && w == "TRIGGER" && stmtWordCount <= 12)
                    {
                        isTriggerStmt = true;
                    }
                }
                else
                {
                    if (w is "BEGIN" or "CASE")
                    {
                        triggerBeginDepth++;
                    }
                    else if (w == "END" && triggerBeginDepth > 0)
                    {
                        triggerBeginDepth--;
                    }
                }
            }

            if (inLineComment)
            {
                Append(ch);
                if (ch == '\n')
                {
                    inLineComment = false;
                    line++;
                }

                nextChar = reader.Read();
                continue;
            }

            if (blockCommentDepth > 0)
            {
                Append(ch);
                if (ch == '/' && next == '*')
                {
                    Append((char)reader.Read());
                    blockCommentDepth++;
                }
                else if (ch == '*' && next == '/')
                {
                    Append((char)reader.Read());
                    blockCommentDepth--;
                }
                else if (ch == '\n')
                {
                    line++;
                }

                nextChar = reader.Read();
                continue;
            }

            if (dollarTag is not null)
            {
                Append(ch);
                if (ch == '\n')
                {
                    line++;
                }
                else if (ch == '$' && EndsWithTag(buf, dollarTag))
                {
                    dollarTag = null;
                }

                nextChar = reader.Read();
                continue;
            }

            if (inSingle)
            {
                Append(ch);
                if (ch == '\n')
                {
                    line++;
                }
                else if (singleAllowsBackslash && ch == '\\' && peek != -1)
                {
                    var escaped = (char)reader.Read();
                    Append(escaped);
                    if (escaped == '\n') line++;
                }
                else if (ch == '\'')
                {
                    if (next == '\'')
                    {
                        Append((char)reader.Read());
                    }
                    else
                    {
                        inSingle = false;
                        singleAllowsBackslash = false;
                    }
                }

                nextChar = reader.Read();
                continue;
            }

            if (inDouble)
            {
                Append(ch);
                if (ch == '\n')
                {
                    line++;
                }
                else if (ch == '"')
                {
                    if (next == '"')
                    {
                        Append((char)reader.Read());
                    }
                    else
                    {
                        inDouble = false;
                    }
                }

                nextChar = reader.Read();
                continue;
            }

            if (inBacktick)
            {
                Append(ch);
                if (ch == '\n')
                {
                    line++;
                }
                else if (ch == '`')
                {
                    if (next == '`')
                    {
                        Append((char)reader.Read());
                    }
                    else
                    {
                        inBacktick = false;
                    }
                }

                nextChar = reader.Read();
                continue;
            }

            // Normal 状态
            if (ch == '-' && next == '-')
            {
                FlushWord();
                Append(ch);
                Append((char)reader.Read());
                inLineComment = true;
                nextChar = reader.Read();
                continue;
            }

            if (allowHashComment && ch == '#')
            {
                FlushWord();
                Append(ch);
                inLineComment = true;
                nextChar = reader.Read();
                continue;
            }

            if (ch == '/' && next == '*')
            {
                FlushWord();
                Append(ch);
                Append((char)reader.Read());
                blockCommentDepth = 1;
                nextChar = reader.Read();
                continue;
            }

            if (ch == '\'')
            {
                var precededByE = wordBuf.Length == 1 && (wordBuf[0] is 'E' or 'e');
                FlushWord();
                if (!hasCode) { hasCode = true; stmtStartLine = line; }
                Append(ch);
                inSingle = true;
                singleAllowsBackslash = allowBackslashInNormalString || (allowPgEscapeString && precededByE);
                nextChar = reader.Read();
                continue;
            }

            if (ch == '"')
            {
                FlushWord();
                if (!hasCode) { hasCode = true; stmtStartLine = line; }
                Append(ch);
                inDouble = true;
                nextChar = reader.Read();
                continue;
            }

            if (ch == '`')
            {
                FlushWord();
                if (!hasCode) { hasCode = true; stmtStartLine = line; }
                Append(ch);
                inBacktick = true;
                nextChar = reader.Read();
                continue;
            }

            // PG $tag$ 美元引用探测（仅 PostgreSQL 启用）
            if (allowDollarQuote && ch == '$' && (next == '$' || char.IsLetter(next) || next == '_'))
            {
                FlushWord();
                if (!hasCode) { hasCode = true; stmtStartLine = line; }
                var tagBuilder = new StringBuilder("$");
                var consumed = new StringBuilder("$");
                var closed = false;
                while (reader.Peek() != -1)
                {
                    var tc = (char)reader.Read();
                    consumed.Append(tc);
                    if (tc == '$')
                    {
                        tagBuilder.Append('$');
                        closed = true;
                        break;
                    }

                    if (!char.IsLetterOrDigit(tc) && tc != '_' || tagBuilder.Length > 32)
                    {
                        break;
                    }

                    tagBuilder.Append(tc);
                }

                foreach (var c in consumed.ToString())
                {
                    Append(c);
                    if (c == '\n') line++;
                }

                if (closed)
                {
                    dollarTag = tagBuilder.ToString();
                }

                nextChar = reader.Read();
                continue;
            }

            if (ch == ';')
            {
                FlushWord();
                if (isTriggerStmt && triggerBeginDepth > 0)
                {
                    Append(ch);
                }
                else
                {
                    var trimmed = buf.ToString().Trim();
                    buf.Clear();
                    if (hasCode && trimmed.Length > 0)
                    {
                        yield return new SqlStatementSlice(++stmtIndex, stmtStartLine, trimmed);
                    }

                    hasCode = false;
                    stmtWordCount = 0;
                    sawCreateAtStart = false;
                    isTriggerStmt = false;
                    triggerBeginDepth = 0;
                    lastFlushedWord = "";
                }

                nextChar = reader.Read();
                continue;
            }

            if (char.IsLetterOrDigit(ch) || ch == '_')
            {
                if (!hasCode) { hasCode = true; stmtStartLine = line; }
                wordBuf.Append(ch);
                Append(ch);
            }
            else
            {
                FlushWord();
                if (ch == '\n')
                {
                    line++;
                }
                else if (!char.IsWhiteSpace(ch) && !hasCode)
                {
                    hasCode = true;
                    stmtStartLine = line;
                }

                Append(ch);
            }

            nextChar = reader.Read();
        }

        var tail = buf.ToString().Trim();
        if (hasCode && tail.Length > 0)
        {
            yield return new SqlStatementSlice(++stmtIndex, stmtStartLine, tail);
        }
    }

    private static bool EndsWithTag(StringBuilder sb, string tag)
    {
        if (sb.Length < tag.Length)
        {
            return false;
        }

        var offset = sb.Length - tag.Length;
        for (var i = 0; i < tag.Length; i++)
        {
            if (sb[offset + i] != tag[i])
            {
                return false;
            }
        }

        return true;
    }
}
