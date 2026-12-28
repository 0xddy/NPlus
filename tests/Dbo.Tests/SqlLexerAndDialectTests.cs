using NetPress.Data;
using NetPress.Plugins.Dbo.Engine;
using NetPress.Plugins.Dbo.Sql;
using NetPress.Plugins.Dbo.Transfer;
using Xunit;

namespace NetPress.Plugins.Dbo.Tests;

public sealed class SqlLexerAndDialectTests
{
    [Fact]
    public void Splitter_HandlesQuotesCommentsDollarQuotesAndTriggersByDialect()
    {
        const string sqliteScript = """
            -- 顶部注释
            SELECT 'a;b''c', 'trail\', "col;1" FROM t1;
            /* 外层 /* 嵌套注释 ; */ 结束 */
            CREATE TRIGGER tr_fts_ai AFTER INSERT ON search_documents BEGIN
                INSERT INTO search_fts(rowid, title) VALUES (new.content_id, new.title);
                UPDATE stats SET cnt = cnt + 1;
            END;
            DELETE FROM temp_items WHERE id = 1;
            """;

        var sqliteSlices = SqlStatementSplitter.Split(sqliteScript, DbEngineKind.Sqlite);
        Assert.Equal(3, sqliteSlices.Count);
        Assert.StartsWith("-- 顶部注释", sqliteSlices[0].Text);
        Assert.Contains("'trail\\'", sqliteSlices[0].Text);
        Assert.Contains("CREATE TRIGGER tr_fts_ai", sqliteSlices[1].Text);
        Assert.Contains("UPDATE stats SET cnt = cnt + 1;", sqliteSlices[1].Text);
        Assert.StartsWith("DELETE FROM temp_items", sqliteSlices[2].Text);

        // PostgreSQL：支持 $tag$ 美元引用与 E'...' 转义，且绝不把 JSON 运算符 #> / #>> 误判为行注释
        const string pgScript = """
            SELECT body #>> '{meta,title}' FROM contents WHERE slug = 'a;b';
            CREATE FUNCTION foo() RETURNS void AS $body$
            BEGIN
                PERFORM 1;
                PERFORM 2;
            END;
            $body$ LANGUAGE plpgsql;
            """;
        var pgSlices = SqlStatementSplitter.Split(pgScript, DbEngineKind.PostgreSql);
        Assert.Equal(2, pgSlices.Count);
        Assert.Contains("#>>", pgSlices[0].Text);
        Assert.Contains("$body$", pgSlices[1].Text);

        // MySQL：支持 # 行注释、\' 反斜杠转义及 CREATE DEFINER=... TRIGGER ... BEGIN ... END;
        const string mysqlScript = """
            # MySQL 注释 ;
            SELECT 'it\'s;ok' FROM t1;
            CREATE DEFINER=`root`@`localhost` TRIGGER tr_my AFTER INSERT ON t1 FOR EACH ROW BEGIN
                INSERT INTO log VALUES (NEW.id);
            END;
            """;
        var mysqlSlices = SqlStatementSplitter.Split(mysqlScript, DbEngineKind.MySql);
        Assert.Equal(2, mysqlSlices.Count);
        Assert.Contains("CREATE DEFINER=", mysqlSlices[1].Text);
    }

    [Fact]
    public void DangerClassifier_DetectsDestructiveSqlMySqlImplicitCommitAndPgOperators()
    {
        var drop = SqlDangerClassifier.Analyze("DROP TABLE contents");
        Assert.NotEmpty(drop.DangerReasons);
        Assert.False(drop.IsReadOnlyQuery);
        Assert.False(drop.IsDryRunAllowed);
        Assert.True(drop.CausesMySqlImplicitCommit);

        // PostgreSQL #> / #>> JSON 运算符不被吞成注释，仍识别 WHERE 条件
        var pgUpdateWithJsonWhere = SqlDangerClassifier.Analyze(
            "UPDATE contents SET title = 'x' WHERE body #>> '{a,b}' = '1'",
            DbEngineKind.PostgreSql);
        Assert.Empty(pgUpdateWithJsonWhere.DangerReasons);

        var delNoWhere = SqlDangerClassifier.Analyze("DELETE FROM users");
        Assert.Single(delNoWhere.DangerReasons);
        Assert.True(delNoWhere.IsDryRunAllowed);

        var delWithWhere = SqlDangerClassifier.Analyze("DELETE FROM users WHERE email = 'secret@example.com'");
        Assert.Empty(delWithWhere.DangerReasons);
        Assert.DoesNotContain("secret@example.com", delWithWhere.SanitizedSummary);
        Assert.Equal("DELETE users", delWithWhere.SanitizedSummary);

        var updNoWhere = SqlDangerClassifier.Analyze("UPDATE users SET password_hash = 'super-secret'");
        Assert.Single(updNoWhere.DangerReasons);
        Assert.DoesNotContain("super-secret", updNoWhere.SanitizedSummary);

        var selectWithDropLiteral = SqlDangerClassifier.Analyze("SELECT 'DROP TABLE users' AS note FROM contents");
        Assert.Empty(selectWithDropLiteral.DangerReasons);
        Assert.True(selectWithDropLiteral.IsReadOnlyQuery);

        var cteWrite = SqlDangerClassifier.Analyze("WITH doomed AS (SELECT id FROM jobs) DELETE FROM jobs WHERE id IN (SELECT id FROM doomed)");
        Assert.False(cteWrite.IsReadOnlyQuery);

        var explainAnalyze = SqlDangerClassifier.Analyze("EXPLAIN ANALYZE SELECT * FROM contents");
        Assert.False(explainAnalyze.IsReadOnlyQuery);
    }

    [Fact]
    public void Dialects_QuoteAndFormatAcrossAllThreeEngines()
    {
        Assert.Equal(DbEngineKind.PostgreSql, DboConnectionAccessor.DetectEngine(PluginColumnTypes.PostgreSqlProvider));
        Assert.Equal(DbEngineKind.MySql, DboConnectionAccessor.DetectEngine(PluginColumnTypes.MySqlProvider));
        Assert.Equal(DbEngineKind.Sqlite, DboConnectionAccessor.DetectEngine("Microsoft.EntityFrameworkCore.Sqlite"));

        Assert.Equal("\"a\"\"b\"", SqliteDialect.Instance.QuoteIdentifier("a\"b"));
        Assert.Equal("`a``b`", MySqlDialect.Instance.QuoteIdentifier("a`b"));
        Assert.Equal("\"public\".\"contents\"", PostgresDialect.Instance.QuoteTable("contents", "public"));

        // 三库统一使用 ! 作为 LIKE 转义符
        Assert.Contains("ESCAPE '!'", SqliteDialect.Instance.FormatLikePredicate("\"title\"", "@kw", true));
        Assert.Contains("ILIKE @kw ESCAPE '!'", PostgresDialect.Instance.FormatLikePredicate("\"title\"", "@kw", true));
        Assert.Contains("LOWER(CAST(`title` AS CHAR)) LIKE LOWER(@kw) ESCAPE '!'", MySqlDialect.Instance.FormatLikePredicate("`title`", "@kw", true));

        // 体积估算：PG 用 pg_column_size，SQLite 用 BLOB 字节数，MySQL 用 OCTET_LENGTH
        Assert.Contains("pg_column_size", PostgresDialect.Instance.ColumnByteLengthExpression("\"body\""));
        Assert.Contains("CAST(\"body\" AS BLOB)", SqliteDialect.Instance.ColumnByteLengthExpression("\"body\""));
        Assert.Contains("OCTET_LENGTH", MySqlDialect.Instance.ColumnByteLengthExpression("`body`"));

        // 触发器删除与 MySQL 清空表保留/重置自增语义
        Assert.Equal("DROP TRIGGER IF EXISTS \"tr_x\" ON \"contents\";", PostgresDialect.Instance.BuildDropTriggerSql("contents", "tr_x"));
        Assert.Equal("DROP TRIGGER IF EXISTS \"tr_x\";", SqliteDialect.Instance.BuildDropTriggerSql("contents", "tr_x"));
        Assert.Equal("DROP TRIGGER IF EXISTS `tr_x`;", MySqlDialect.Instance.BuildDropTriggerSql("contents", "tr_x"));
        Assert.Equal(["DELETE FROM `posts`;"], MySqlDialect.Instance.BuildTruncateTableSql("posts", resetIdentity: false));
        Assert.Equal(["TRUNCATE TABLE `posts`;"], MySqlDialect.Instance.BuildTruncateTableSql("posts", resetIdentity: true));

        // 未知数据库提供程序严格报错，不静默降级为 SQLite
        Assert.Throws<NotSupportedException>(() => DboConnectionAccessor.DetectEngine("Unknown.Provider"));
    }

    [Fact]
    public void CsvReader_HandlesQuotedNewlinesEscapedQuotesAndRejectsUnclosedQuote()
    {
        const string csv = "id,bio\r\n1,\"hello\n\"\"world\"\"\"\r\n2,plain\n";
        using var reader = new StringReader(csv);
        var h = ImportService.ReadNextCsvRow(reader);
        var r1 = ImportService.ReadNextCsvRow(reader);
        var r2 = ImportService.ReadNextCsvRow(reader);
        var eof = ImportService.ReadNextCsvRow(reader);

        Assert.Equal(["id", "bio"], h);
        Assert.Equal(["1", "hello\n\"world\""], r1);
        Assert.Equal(["2", "plain"], r2);
        Assert.Null(eof);

        // 文件末尾未闭合引号必须抛出格式错误
        using var badReader = new StringReader("id,bio\n1,\"unclosed quote");
        Assert.NotNull(ImportService.ReadNextCsvRow(badReader));
        Assert.Throws<ArgumentException>(() => ImportService.ReadNextCsvRow(badReader));
    }

    [Fact]
    public void OwnershipClassifier_DistinguishesCoreSystemActiveDisabledAndSuspectedOrphan()
    {
        var classifier = new TableOwnershipClassifier();
        var ctx = new TableOwnershipClassifier.OwnershipContext(
            ActivePlugins: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "netpress.cloud-media" },
            KnownStatePlugins: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "netpress.login-guard" },
            InstalledPackages: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            PrefixToPluginIds: new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["netpress_cloud_media_"] = ["netpress.cloud-media"],
                ["netpress_login_guard_"] = ["netpress.login-guard"],
            },
            MigrationPrefixes: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "acme_old_" });

        Assert.Equal("core", classifier.Classify("contents", "table", ctx).Ownership);
        Assert.Equal("system", classifier.Classify("__netpress_public_output_revision", "table", ctx).Ownership);
        Assert.Equal("system", classifier.Classify("search_fts_data", "shadow", ctx).Ownership);
        Assert.Equal("plugin_active", classifier.Classify("netpress_cloud_media_objects", "table", ctx).Ownership);
        Assert.Equal("plugin_disabled", classifier.Classify("netpress_login_guard_events", "table", ctx).Ownership);
        Assert.Equal("plugin_suspected_orphan", classifier.Classify("acme_old_items", "table", ctx).Ownership);
        Assert.Equal("custom", classifier.Classify("my_temp_table", "table", ctx).Ownership);
    }
}
