using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NetPress.Audit;
using NetPress.Caching;
using NetPress.Comments;
using NetPress.Contents;
using NetPress.Data;
using NetPress.Jobs;
using NetPress.Plugins;
using NetPress.Plugins.Dbo.Browser;
using NetPress.Plugins.Dbo.Cleanup;
using NetPress.Plugins.Dbo.Data;
using NetPress.Plugins.Dbo.Engine;
using NetPress.Plugins.Dbo.Settings;
using NetPress.Plugins.Dbo.Sql;
using NetPress.Plugins.Dbo.Transfer;
using NetPress.Settings;
using NetPress.Shells;
using Xunit;

namespace NetPress.Plugins.Dbo.Tests;

public sealed class DboIntegrationTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"np-dbo-test-{Guid.NewGuid():N}.db");
    private DboDbContext _db = null!;
    private FakeSettingStore _settingStore = null!;
    private FakeObjectCache _objectCache = null!;
    private FakeSharedCache _sharedCache = null!;
    private FakeAuditLog _auditLog = null!;
    private FakeContentStore _contentStore = null!;
    private FakeCommentStore _commentStore = null!;
    private FakeJobRegistry _jobRegistry = null!;
    private FakeJobQueue _jobQueue = null!;
    private DboConnectionAccessor _accessor = null!;
    private DboSettingsStore _dboSettings = null!;
    private TableOwnershipClassifier _classifier = null!;
    private DboCacheSynchronizer _cacheSync = null!;
    private CleanupService _cleanup = null!;
    private TableSchemaService _schemaSvc = null!;
    private TableDataService _dataSvc = null!;
    private DatabaseSearchService _searchSvc = null!;
    private SqlExecutionService _sqlSvc = null!;
    private ExportService _exportSvc = null!;
    private ImportService _importSvc = null!;

    private static readonly DboAuditActor AdminActor = new(1, "admin", "127.0.0.1");

    public async Task InitializeAsync()
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = _dbPath, Pooling = false }.ToString();
        var opts = new DbContextOptionsBuilder<DboDbContext>().UseSqlite(cs).Options;
        var ext = new PluginDbContextOptionsExtension(DboIds.Plugin);
        var optsBuilder = new DbContextOptionsBuilder<DboDbContext>();
        ((Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsBuilderInfrastructure)optsBuilder).AddOrUpdateExtension(ext);
        optsBuilder.UseSqlite(cs);
        _db = new DboDbContext(optsBuilder.Options);
        await _db.Database.MigrateAsync();

        await SeedCoreHostTablesAsync();

        _settingStore = new FakeSettingStore();
        _objectCache = new FakeObjectCache();
        _sharedCache = new FakeSharedCache();
        _auditLog = new FakeAuditLog();
        _contentStore = new FakeContentStore(_db);
        _commentStore = new FakeCommentStore(_db);
        _jobRegistry = new FakeJobRegistry();
        _jobQueue = new FakeJobQueue();

        _accessor = new DboConnectionAccessor(_db);
        _dboSettings = new DboSettingsStore(_settingStore);
        var descriptor = new ShellDescriptor { Version = 1, Plugins = [new PluginRef { Id = DboIds.Plugin, Version = NuGet.Versioning.SemanticVersion.Parse("1.0.0") }] };
        _classifier = new TableOwnershipClassifier(descriptor);
        _cacheSync = new DboCacheSynchronizer(NullLogger<DboCacheSynchronizer>.Instance, _objectCache, _sharedCache, null, _auditLog);
        var locks = new NoopDistributedLock();

        _cleanup = new CleanupService(
            _accessor, _dboSettings, _classifier, _cacheSync, locks, TimeProvider.System,
            NullLogger<CleanupService>.Instance, _contentStore, _commentStore, _jobRegistry, _jobQueue);
        _schemaSvc = new TableSchemaService(_accessor, _dboSettings, _classifier, _cacheSync);
        _dataSvc = new TableDataService(_accessor, _schemaSvc, _dboSettings, _cacheSync);
        _searchSvc = new DatabaseSearchService(_accessor, _classifier, TimeProvider.System);
        _sqlSvc = new SqlExecutionService(_accessor, _dboSettings, _cacheSync, TimeProvider.System);
        _exportSvc = new ExportService(_accessor, _schemaSvc, _cacheSync, locks, TimeProvider.System);
        _importSvc = new ImportService(_accessor, _schemaSvc, _dboSettings, _cacheSync, locks, TimeProvider.System);
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        ExportService.TryDeleteFile(_dbPath);
        ExportService.TryDeleteFile(_dbPath + "-wal");
        ExportService.TryDeleteFile(_dbPath + "-shm");
    }

    [Fact]
    public async Task Cleanup_ProtectsCommentRepliesEditorNotesScheduleWindowAndUsesVersionedDelete()
    {
        var scan = await _cleanup.ScanAsync(includeCautionAndOrphans: true, CancellationToken.None);
        Assert.Contains(scan.Items, static i => i.Id == "revisions" && i.Count == 2);
        Assert.Contains(scan.Items, static i => i.Id == "autosaves" && i.Count == 1);
        Assert.Contains(scan.Items, static i => i.Id == "spam_comments" && i.Count == 1); // 含正常回复的父评论(101)与编辑器批注(103)均排除
        Assert.Contains(scan.Items, static i => i.Id == "jobs" && i.Count == 1); // 周期刚完成的任务被 1 天窗保护
        Assert.Contains(scan.Items, static i => i.Id == "expired_tokens" && i.Count == 1);
        Assert.Contains(scan.Items, static i => i.Id == "oauth_prune");
        Assert.Single(scan.SuspectedOrphans);
        Assert.Equal("legacy.removed", scan.SuspectedOrphans[0].CandidateId);

        // 仅 dbo:cleanup 角色不能扫描 B 组或执行 B 组
        var cleanupOnlyScan = await _cleanup.ScanAsync(includeCautionAndOrphans: false, CancellationToken.None);
        Assert.DoesNotContain(cleanupOnlyScan.Items, static i => i.Group == "caution");
        Assert.Empty(cleanupOnlyScan.SuspectedOrphans);

        var res = await _cleanup.ExecuteCleanupAsync(
            ["revisions", "autosaves", "spam_comments", "jobs", "expired_tokens", "oauth_prune", "trashed_contents"],
            canManage: true,
            AdminActor,
            CancellationToken.None);

        Assert.True(res.Succeeded, string.Join(" | ", res.Results.Select(static r => $"{r.Id}:{r.Status}:{r.Message}")));
        // 垃圾父评论(101)下有正常回复(102)，已被 NOT EXISTS 候选过滤 + leafOnly 双重保护，仅删除叶子垃圾评论(100)
        var spamRes = res.Results.Single(static r => r.Id == "spam_comments");
        Assert.Equal(1, spamRes.Deleted);
        Assert.Equal(0, spamRes.Skipped);

        // 验证编辑器批注（id=103）和正常回复（id=102）均存活
        await using var b = await _accessor.BorrowAsync(CancellationToken.None);
        Assert.Equal(3, await SqliteDialect.ScalarLongAsync(b.Connection, "SELECT COUNT(*) FROM comments", CancellationToken.None));
        // 周期任务（id=202）存活
        Assert.Equal(1, await SqliteDialect.ScalarLongAsync(b.Connection, "SELECT COUNT(*) FROM jobs WHERE id = 202", CancellationToken.None));
        // OAuth 复用宿主任务入队
        Assert.Contains(DboIds.OAuthPruneJob, _jobQueue.EnqueuedTypes);
        // 回收站内容走版本化删除
        Assert.Contains(50L, _contentStore.VersionDeletedIds);
        Assert.True(_objectCache.ClearedCount > 0);
        Assert.True(_sharedCache.InvalidatedCount > 0);

        // 清理权限角色不能执行 VACUUM
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            _cleanup.ExecuteMaintenanceAsync("vacuum", null, canManage: false, AdminActor, CancellationToken.None));

        var maint = await _cleanup.ExecuteMaintenanceAsync("integrity_check", null, canManage: true, AdminActor, CancellationToken.None);
        Assert.True(maint.Succeeded);

        var cleanupRun = await _db.CleanupRuns.AsNoTracking().OrderBy(static r => r.Id).FirstAsync();
        Assert.Matches(@"[\u4e00-\u9fff]", cleanupRun.SummaryJson);
        Assert.DoesNotContain("\\u", cleanupRun.SummaryJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TableCrudSchemaRebuildAndCrossDbSearch_WorkEndToEnd()
    {
        // 1. 建表 + 建索引 + 插行 + 筛选查询 + 改行 + 删行
        var create = await _schemaSvc.CreateTableAsync(new CreateTableRequest(
            "demo_notes",
            [
                new ColumnSpecInput("id", "INTEGER", Nullable: false, PrimaryKey: true, AutoIncrement: true),
                new ColumnSpecInput("title", "TEXT", Nullable: false),
                new ColumnSpecInput("payload_json", "TEXT", Nullable: true),
            ]), AdminActor, CancellationToken.None);
        Assert.True(create.Succeeded);

        await _schemaSvc.CreateIndexAsync("demo_notes", new CreateIndexRequest("ix_demo_notes_title", ["title"]), AdminActor, CancellationToken.None);

        var insertVals = new Dictionary<string, JsonElement?>
        {
            ["title"] = JsonSerializer.SerializeToElement("Alpha Note"),
            ["payload_json"] = JsonSerializer.SerializeToElement("{\"k\":1}"),
        };
        var ins = await _dataSvc.InsertRowAsync("demo_notes", new RowInsertRequest(insertVals), AdminActor, CancellationToken.None);
        Assert.Equal(1, ins.AffectedRows);

        var query = await _dataSvc.QueryRowsAsync("demo_notes", new RowQueryRequest(Search: "Alpha"), CancellationToken.None);
        Assert.Equal(1, query.TotalRows);
        var rowPk = query.Rows[0].PrimaryKeys;

        await _dataSvc.UpdateRowAsync("demo_notes", new RowUpdateRequest(rowPk, null, new Dictionary<string, JsonElement?>
        {
            ["title"] = JsonSerializer.SerializeToElement("Beta Note"),
        }), AdminActor, CancellationToken.None);

        // 全库列级搜索
        var search = await _searchSvc.SearchAsync(new DatabaseSearchRequest("Beta Note"), CancellationToken.None);
        var hit = Assert.Single(search.Hits, static h => h.TableName == "demo_notes");
        Assert.Contains("title", hit.MatchedColumns);

        // 敏感列默认掩码，显式 reveal 才明文
        var maskedUsers = await _dataSvc.QueryRowsAsync("users", new RowQueryRequest(RevealSensitive: false), CancellationToken.None);
        Assert.True(maskedUsers.Rows[0].Cells["password_hash"].IsMasked);
        var plainUsers = await _dataSvc.QueryRowsAsync("users", new RowQueryRequest(RevealSensitive: true), CancellationToken.None);
        Assert.Equal("HASH_ABC", plainUsers.Rows[0].Cells["password_hash"].Value);

        // SQLite 简单表修改列类型：直接走安全重建执行器（事务外关外键 + foreign_key_check + 恢复），级联子表记录 0 丢失！
        await _sqlSvc.ExecuteAsync(new SqlExecuteRequest(
            "CREATE TABLE fk_parent (id INTEGER PRIMARY KEY, code TEXT NOT NULL); CREATE TABLE fk_child (id INTEGER PRIMARY KEY, parent_id INTEGER NOT NULL REFERENCES fk_parent(id) ON DELETE CASCADE); INSERT INTO fk_parent VALUES (1, 'P1'); INSERT INTO fk_child VALUES (10, 1);",
            Confirmed: true), AdminActor, CancellationToken.None);

        var alterPreview = await _schemaSvc.AlterColumnAsync("fk_parent", "code", new ColumnMutationRequest(
            new ColumnSpecInput("code", "VARCHAR(64)", Nullable: false), PreviewOnly: true), AdminActor, CancellationToken.None);
        Assert.False(alterPreview.RequiresManualRebuild);
        Assert.Contains("PRAGMA foreign_keys = OFF;", alterPreview.RebuildScript);

        var alterExec = await _schemaSvc.AlterColumnAsync("fk_parent", "code", new ColumnMutationRequest(
            new ColumnSpecInput("code", "VARCHAR(64)", Nullable: false), PreviewOnly: false), AdminActor, CancellationToken.None);
        Assert.True(alterExec.Succeeded);

        var parentAfter = await _schemaSvc.GetTableSchemaAsync("fk_parent", CancellationToken.None);
        Assert.Equal("VARCHAR(64)", parentAfter.Columns.Single(static c => c.Name == "code").DataType);

        await using var b = await _accessor.BorrowAsync(CancellationToken.None);
        Assert.Equal(1, await SqliteDialect.ScalarLongAsync(b.Connection, "SELECT COUNT(*) FROM fk_child WHERE id = 10", CancellationToken.None));

        // 复杂表（带外键/CHECK/生成列）禁止自动简化重建，防止静默丢失约束！
        await _sqlSvc.ExecuteAsync(new SqlExecuteRequest(
            "CREATE TABLE complex_tbl (id INTEGER PRIMARY KEY, parent_id INTEGER REFERENCES fk_parent(id), score INTEGER CHECK(score >= 0), doubled INTEGER GENERATED ALWAYS AS (score * 2) STORED);",
            Confirmed: true), AdminActor, CancellationToken.None);
        var complexPlan = await _schemaSvc.AlterColumnAsync("complex_tbl", "score", new ColumnMutationRequest(
            new ColumnSpecInput("score", "BIGINT", Nullable: true)), AdminActor, CancellationToken.None);
        Assert.True(complexPlan.RequiresManualRebuild);
        Assert.Null(complexPlan.RebuildScript);
    }

    [Fact]
    public async Task Regression_CompositePkCopyCommentsJsonBinaryAndAutosaveProtectedDrafts()
    {
        // 1. 联合主键绝不错误生成单列 UNIQUE，复制后同一 content_id 可关联多个 term_id
        await _sqlSvc.ExecuteAsync(new SqlExecuteRequest(
            "CREATE TABLE content_terms_demo (content_id INTEGER NOT NULL, term_id INTEGER NOT NULL, PRIMARY KEY (content_id, term_id)); INSERT INTO content_terms_demo VALUES (1, 10), (1, 20);",
            Confirmed: true), AdminActor, CancellationToken.None);
        var compSchema = await _schemaSvc.GetTableSchemaAsync("content_terms_demo", CancellationToken.None);
        Assert.False(compSchema.Columns.Single(static c => c.Name == "content_id").IsUnique);
        await _schemaSvc.CopyTableAsync("content_terms_demo", new CopyTableRequest("content_terms_copy", CopyData: true), AdminActor, CancellationToken.None);
        await using (var b = await _accessor.BorrowAsync(CancellationToken.None))
        {
            Assert.Equal(2, await SqliteDialect.ScalarLongAsync(b.Connection, "SELECT COUNT(*) FROM content_terms_copy WHERE content_id = 1", CancellationToken.None));
        }

        // 2. comments.body 绝不能误判为 JSON 列；contents.body 才是 JSON 列
        var commentsSchema = await _schemaSvc.GetTableSchemaAsync("comments", CancellationToken.None);
        Assert.False(commentsSchema.Columns.Single(static c => c.Name == "body").IsJson);
        var contentsSchema = await _schemaSvc.GetTableSchemaAsync("contents", CancellationToken.None);
        Assert.True(contentsSchema.Columns.Single(static c => c.Name == "body").IsJson);

        // 3. BLOB 占位符禁止写回，CSV/JSON 二进制与负数无损往返
        await _sqlSvc.ExecuteAsync(new SqlExecuteRequest(
            "CREATE TABLE bin_demo (id INTEGER PRIMARY KEY, label TEXT NOT NULL, amount REAL NOT NULL, payload BLOB);",
            Confirmed: true), AdminActor, CancellationToken.None);
        var origBytes = new byte[] { 0x00, 0xFF, 0x10, 0xAB };
        await _dataSvc.InsertRowAsync("bin_demo", new RowInsertRequest(new Dictionary<string, JsonElement?>
        {
            ["id"] = JsonSerializer.SerializeToElement(1),
            ["label"] = JsonSerializer.SerializeToElement("first"),
            ["amount"] = JsonSerializer.SerializeToElement(-12.5),
            ["payload"] = JsonSerializer.SerializeToElement("0x00FF10AB"),
        }), AdminActor, CancellationToken.None);

        // 提交占位符给二进制列必须报错，仅修改普通列时原 BLOB 字节完全保真
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _dataSvc.UpdateRowAsync("bin_demo", new RowUpdateRequest(
                new Dictionary<string, string?> { ["id"] = "1" },
                null,
                new Dictionary<string, JsonElement?> { ["payload"] = JsonSerializer.SerializeToElement("[Binary · 4 B]") }),
                AdminActor, CancellationToken.None));

        await _dataSvc.UpdateRowAsync("bin_demo", new RowUpdateRequest(
            new Dictionary<string, string?> { ["id"] = "1" },
            null,
            new Dictionary<string, JsonElement?> { ["label"] = JsonSerializer.SerializeToElement("中文标签") }),
            AdminActor, CancellationToken.None);

        using var jsonOut = new MemoryStream();
        await _exportSvc.WriteTableExportAsync(jsonOut, new TableExportRequest("bin_demo", Format: "json"), AdminActor, CancellationToken.None);
        var jsonText = Encoding.UTF8.GetString(jsonOut.ToArray());
        Assert.Contains("中文标签", jsonText, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u4E2D", jsonText, StringComparison.OrdinalIgnoreCase);

        var (readBytes, _) = await _dataSvc.ReadBlobCellAsync("bin_demo", new RowBlobRequest("payload", new Dictionary<string, string?> { ["id"] = "1" }), CancellationToken.None);
        Assert.Equal(origBytes, readBytes);

        // CSV 导出防公式注入绝不破坏负数 -12.5，且重导入到新表保持 BLOB 类型与真实字节
        using var csvOut = new MemoryStream();
        await _exportSvc.WriteTableExportAsync(csvOut, new TableExportRequest("bin_demo", Format: "csv", IncludeBom: false, PreventCsvFormula: true), AdminActor, CancellationToken.None);
        var csvText = Encoding.UTF8.GetString(csvOut.ToArray());
        Assert.Contains("-12.5", csvText);
        Assert.DoesNotContain("'-12.5", csvText);
        Assert.Contains("0x00FF10AB", csvText);

        await _sqlSvc.ExecuteAsync(new SqlExecuteRequest(
            "CREATE TABLE bin_demo_imp (id INTEGER PRIMARY KEY, label TEXT NOT NULL, amount REAL NOT NULL, payload BLOB);",
            Confirmed: true), AdminActor, CancellationToken.None);
        csvOut.Position = 0;
        var csvImp = await _importSvc.ExecuteTabularImportAsync(
            csvOut,
            new TabularImportOptions("bin_demo_imp", "csv", "insert", [new("id", "id"), new("label", "label"), new("amount", "amount"), new("payload", "payload")]),
            AdminActor, CancellationToken.None);
        Assert.True(csvImp.Succeeded);
        await using (var b = await _accessor.BorrowAsync(CancellationToken.None))
        {
            Assert.Equal("blob", await SqliteDialect.ScalarStringAsync(b.Connection, "SELECT typeof(payload) FROM bin_demo_imp WHERE id = 1", CancellationToken.None));
            Assert.Equal("real", await SqliteDialect.ScalarStringAsync(b.Connection, "SELECT typeof(amount) FROM bin_demo_imp WHERE id = 1", CancellationToken.None));
        }

        // 4. 老草稿若近期仍有自动保存，扫描/预览/清理均严格保护不误删！
        var old120 = DateTime.UtcNow.AddDays(-120).ToString("O");
        var recentAutosave = DateTime.UtcNow.AddHours(-2).ToString("O");
        await _sqlSvc.ExecuteAsync(new SqlExecuteRequest(
            $"INSERT INTO contents VALUES (90, 'post', 'draft', 'Active Old Draft', '{{}}', '{old120}', 1);"
            + $"INSERT INTO content_revisions VALUES (901, 90, 'autosave', 'recent work', '{recentAutosave}');"
            + $"INSERT INTO contents VALUES (91, 'post', 'draft', 'Truly Dead Draft', '{{}}', '{old120}', 1);",
            Confirmed: true), AdminActor, CancellationToken.None);

        var previews = await _cleanup.PreviewStaleDraftsAsync(CancellationToken.None);
        Assert.DoesNotContain(previews, static p => p.Id == 90);
        Assert.Contains(previews, static p => p.Id == 91);

        var draftClean = await _cleanup.ExecuteCleanupAsync(["stale_drafts"], canManage: true, AdminActor, CancellationToken.None);
        Assert.True(draftClean.Succeeded);
        await using (var b = await _accessor.BorrowAsync(CancellationToken.None))
        {
            Assert.Equal(1, await SqliteDialect.ScalarLongAsync(b.Connection, "SELECT COUNT(*) FROM contents WHERE id = 90", CancellationToken.None));
            Assert.Equal(0, await SqliteDialect.ScalarLongAsync(b.Connection, "SELECT COUNT(*) FROM contents WHERE id = 91", CancellationToken.None));
        }
    }

    [Fact]
    public async Task Regression_LargeTextSqlExportSplitsUnderLimitAndOrphanIdsUnify()
    {
        // 1. 大文本 SQL 导出按字符预算切批，避免单条 INSERT 超过导入器 2M 字符上限
        await _sqlSvc.ExecuteAsync(new SqlExecuteRequest(
            "CREATE TABLE big_docs (id INTEGER PRIMARY KEY, body TEXT NOT NULL);",
            Confirmed: true), AdminActor, CancellationToken.None);
        var chunk40k = new string('A', 40_000);
        for (var i = 1; i <= 35; i++)
        {
            await _dataSvc.InsertRowAsync("big_docs", new RowInsertRequest(new Dictionary<string, JsonElement?>
            {
                ["id"] = JsonSerializer.SerializeToElement(i),
                ["body"] = JsonSerializer.SerializeToElement(chunk40k),
            }), AdminActor, CancellationToken.None);
        }

        using var dump = new MemoryStream();
        await _exportSvc.WriteSqlDumpAsync(dump, new SqlExportRequest(Tables: ["big_docs"], IncludeStructure: true, IncludeData: true), AdminActor, CancellationToken.None);
        var sqlText = Encoding.UTF8.GetString(dump.ToArray());
        var slices = SqlStatementSplitter.Split(sqlText, DbEngineKind.Sqlite);
        Assert.True(slices.Count >= 3); // CREATE TABLE + 至少 2 批 INSERT（总正文 ~1.4MB > 1MB 批预算）
        Assert.All(slices, static s => Assert.True(s.Text.Length < SqlStatementSplitter.DefaultMaxStatementChars));

        // 2. 疑似残留插件：原始插件 ID（netpress.old-media）与迁移/数据表前缀（netpress_old_media）归并为同一候选
        await _sqlSvc.ExecuteAsync(new SqlExecuteRequest(
            "INSERT INTO plugin_documents VALUES (99, 'netpress.old-media', 'col', 'k', '{}');"
            + "CREATE TABLE __efmigrations_netpress_old_media (MigrationId TEXT PRIMARY KEY);"
            + "CREATE TABLE netpress_old_media_items (id INTEGER PRIMARY KEY);",
            Confirmed: true), AdminActor, CancellationToken.None);

        var scan = await _cleanup.ScanAsync(includeCautionAndOrphans: true, CancellationToken.None);
        var unified = Assert.Single(scan.SuspectedOrphans, static o => o.CandidateId == "netpress.old-media");
        Assert.Equal(1, unified.DocumentCount);
        Assert.Contains("netpress_old_media_items", unified.Tables);
        Assert.Contains("__efmigrations_netpress_old_media", unified.MigrationTables);
        Assert.DoesNotContain(scan.SuspectedOrphans, static o => o.CandidateId == "netpress_old_media");
    }

    [Fact]
    public async Task SqlConsole_ReadOnlyDryRunConfirmationAndStreamingTransferWork()
    {
        // 1. 高危 SQL 未确认拦截 409
        var needConfirm = await _sqlSvc.ExecuteAsync(new SqlExecuteRequest("DELETE FROM access_tokens"), AdminActor, CancellationToken.None);
        Assert.True(needConfirm.RequiresConfirmation);
        Assert.Single(needConfirm.DangerWarnings);

        // 2. 原生只读保护拦截写语句
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _sqlSvc.ExecuteAsync(new SqlExecuteRequest("UPDATE users SET user_name = 'x' WHERE id = 1", ReadOnlyGuard: true), AdminActor, CancellationToken.None));

        // 3. Dry-Run 回滚不落盘
        var dry = await _sqlSvc.ExecuteAsync(new SqlExecuteRequest("DELETE FROM access_tokens WHERE id = 1", Mode: "dry_run"), AdminActor, CancellationToken.None);
        Assert.True(dry.Succeeded);
        Assert.True(dry.RolledBack);
        await using (var b = await _accessor.BorrowAsync(CancellationToken.None))
        {
            Assert.Equal(2, await SqliteDialect.ScalarLongAsync(b.Connection, "SELECT COUNT(*) FROM access_tokens", CancellationToken.None));
        }

        // 4. 流式 SQL 导出 + SQLite Online Backup 一致性快照
        using var dumpStream = new MemoryStream();
        await _exportSvc.WriteSqlDumpAsync(dumpStream, new SqlExportRequest(Tables: ["users", "access_tokens"]), AdminActor, CancellationToken.None);
        var dumpText = Encoding.UTF8.GetString(dumpStream.ToArray());
        Assert.Contains("CREATE TABLE users", dumpText);
        Assert.Contains("INSERT INTO \"users\"", dumpText);

        var (snapPath, _) = await _exportSvc.CreateSqliteSnapshotAsync(AdminActor, CancellationToken.None);
        try
        {
            Assert.True(File.Exists(snapPath));
            await using var snapConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = snapPath, Pooling = false }.ToString());
            await snapConn.OpenAsync();
            Assert.Equal("ok", await SqliteDialect.ScalarStringAsync(snapConn, "PRAGMA integrity_check", CancellationToken.None));
        }
        finally
        {
            ExportService.TryDeleteFile(snapPath);
        }

        // 5. CSV 安全忽略重复 & 绝不吞 NOT NULL 错误
        await _sqlSvc.ExecuteAsync(new SqlExecuteRequest("CREATE TABLE imp_demo (id INTEGER PRIMARY KEY, name TEXT NOT NULL);", Confirmed: true), AdminActor, CancellationToken.None);
        await _sqlSvc.ExecuteAsync(new SqlExecuteRequest("INSERT INTO imp_demo VALUES (1, 'existing');", Confirmed: true), AdminActor, CancellationToken.None);

        const string csvDup = "id,name\n1,dup_ignored\n2,inserted_ok\n";
        using var csvStream = new MemoryStream(Encoding.UTF8.GetBytes(csvDup));
        var impOk = await _importSvc.ExecuteTabularImportAsync(
            csvStream,
            new TabularImportOptions("imp_demo", "csv", "ignore", [new("id", "id"), new("name", "name")]),
            AdminActor, CancellationToken.None);
        Assert.True(impOk.Succeeded);
        Assert.Equal(1, impOk.InsertedRows);
        Assert.Equal(1, impOk.SkippedRows);

        // 传 NULL 给 NOT NULL 列，ignore 模式绝不能静默吞掉！
        const string jsonNullViolation = """[{"id": 3, "name": null}]""";
        using var jsonStream = new MemoryStream(Encoding.UTF8.GetBytes(jsonNullViolation));
        var impFail = await _importSvc.ExecuteTabularImportAsync(
            jsonStream,
            new TabularImportOptions("imp_demo", "json", "ignore", [new("id", "id"), new("name", "name")]),
            AdminActor, CancellationToken.None);
        Assert.False(impFail.Succeeded);
        Assert.Equal(1, impFail.FailedRows);
    }

    [Fact]
    public async Task SqlExportReplay_RestoresSqliteFts5VirtualTableTriggersAndSearchability()
    {
        // 创建与宿主一致的外部内容 FTS5 虚表与同步触发器
        const string setupSql = """
            CREATE TABLE search_documents (content_id INTEGER PRIMARY KEY, title TEXT NOT NULL, body TEXT NOT NULL);
            CREATE VIRTUAL TABLE search_fts USING fts5(title, body, content='search_documents', content_rowid='content_id');
            CREATE TRIGGER search_fts_ai AFTER INSERT ON search_documents BEGIN
                INSERT INTO search_fts(rowid, title, body) VALUES (new.content_id, new.title, new.body);
            END;
            CREATE TRIGGER search_fts_au AFTER UPDATE ON search_documents BEGIN
                INSERT INTO search_fts(search_fts, rowid, title, body) VALUES('delete', old.content_id, old.title, old.body);
                INSERT INTO search_fts(rowid, title, body) VALUES (new.content_id, new.title, new.body);
            END;
            INSERT INTO search_documents VALUES (1, 'NetPress Guide', 'Welcome to NP-DBO');
            """;
        var setupRes = await _sqlSvc.ExecuteAsync(new SqlExecuteRequest(setupSql, Confirmed: true), AdminActor, CancellationToken.None);
        Assert.True(setupRes.Succeeded);

        // 模拟前端勾选 search_documents（未显式传 search_fts）：导出器自动补齐 FTS5 虚表依赖
        using var dumpStream = new MemoryStream();
        await _exportSvc.WriteSqlDumpAsync(
            dumpStream,
            new SqlExportRequest(Tables: ["search_documents"], IncludeStructure: true, IncludeData: true, IncludeTriggers: true),
            AdminActor,
            CancellationToken.None);
        var script = Encoding.UTF8.GetString(dumpStream.ToArray());
        Assert.Contains("CREATE VIRTUAL TABLE search_fts", script);
        Assert.Contains("VALUES('rebuild')", script);

        // 回放到全新空白 SQLite 库，验证检索与更新触发器均正常工作
        var replayPath = Path.Combine(Path.GetTempPath(), $"np-dbo-replay-{Guid.NewGuid():N}.db");
        try
        {
            await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = replayPath, Pooling = false }.ToString());
            await conn.OpenAsync();
            foreach (var slice in SqlStatementSplitter.Split(script))
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = slice.Text;
                await cmd.ExecuteNonQueryAsync();
            }

            Assert.Equal(1, await SqliteDialect.ScalarLongAsync(conn, "SELECT COUNT(*) FROM search_fts WHERE search_fts MATCH 'NetPress'", CancellationToken.None));
            await using (var upd = conn.CreateCommand())
            {
                upd.CommandText = "UPDATE search_documents SET body = 'UpdatedKeyword' WHERE content_id = 1";
                await upd.ExecuteNonQueryAsync();
            }

            Assert.Equal(1, await SqliteDialect.ScalarLongAsync(conn, "SELECT COUNT(*) FROM search_fts WHERE search_fts MATCH 'UpdatedKeyword'", CancellationToken.None));
        }
        finally
        {
            ExportService.TryDeleteFile(replayPath);
        }
    }

    [Fact]
    public async Task SqlImportModes_SingleTxRollsBackAndContinueOnErrorCountsPartialSuccess()
    {
        await _sqlSvc.ExecuteAsync(new SqlExecuteRequest("CREATE TABLE tx_demo (id INTEGER PRIMARY KEY, val TEXT NOT NULL);", Confirmed: true), AdminActor, CancellationToken.None);

        const string badScript = "INSERT INTO tx_demo VALUES (1, 'a'); INSERT INTO tx_demo VALUES (1, 'dup-fail'); INSERT INTO tx_demo VALUES (2, 'b');";
        using (var sr = new StringReader(badScript))
        {
            var singleTx = await _importSvc.ImportSqlAsync(sr, new SqlImportOptions(false, "single_transaction", "bad.sql"), AdminActor, CancellationToken.None);
            Assert.False(singleTx.Succeeded);
            Assert.True(singleTx.RolledBack);
        }

        await using (var b = await _accessor.BorrowAsync(CancellationToken.None))
        {
            Assert.Equal(0, await SqliteDialect.ScalarLongAsync(b.Connection, "SELECT COUNT(*) FROM tx_demo", CancellationToken.None));
        }

        using (var sr = new StringReader(badScript))
        {
            var cont = await _importSvc.ImportSqlAsync(sr, new SqlImportOptions(false, "continue_on_error", "bad.sql"), AdminActor, CancellationToken.None);
            Assert.False(cont.Succeeded);
            Assert.False(cont.RolledBack);
            Assert.Equal(2, cont.SucceededStatements);
            Assert.Equal(1, cont.FailedStatements);
        }

        await using (var b = await _accessor.BorrowAsync(CancellationToken.None))
        {
            Assert.Equal(2, await SqliteDialect.ScalarLongAsync(b.Connection, "SELECT COUNT(*) FROM tx_demo", CancellationToken.None));
        }
    }

    [Fact]
    public async Task ViewsTriggersTableOpsOrphanCleanupAndSavedQueries_WorkCleanly()
    {
        // 表复制、重命名、清空、删表
        await _schemaSvc.CopyTableAsync("users", new CopyTableRequest("users_bak", CopyData: true), AdminActor, CancellationToken.None);
        await _schemaSvc.RenameTableAsync("users_bak", new RenameTableRequest("users_bak2"), AdminActor, CancellationToken.None);
        await _schemaSvc.TruncateTableAsync("users_bak2", new TruncateTableRequest(ResetIdentity: false), AdminActor, CancellationToken.None);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _schemaSvc.DropTableAsync("users_bak2", new DropTableRequest("wrong_name"), AdminActor, CancellationToken.None));
        await _schemaSvc.DropTableAsync("users_bak2", new DropTableRequest("users_bak2"), AdminActor, CancellationToken.None);

        // 视图创建、列出、删除
        await _schemaSvc.SaveViewAsync(new SaveViewRequest("v_published_posts", "SELECT id, title FROM contents WHERE status = 'published'"), AdminActor, CancellationToken.None);
        var views = await _schemaSvc.ListObjectsAsync("views", null, null, null, CancellationToken.None);
        Assert.Contains(views.Views, static v => v.Name == "v_published_posts");
        await _schemaSvc.DropViewAsync("v_published_posts", AdminActor, CancellationToken.None);

        // 疑似残留插件清理（绝不能清理核心 owner 或已激活插件）
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _cleanup.CleanSuspectedOrphanAsync(new OrphanPluginCleanupRequest("netpress.identity", false, true, []), AdminActor, CancellationToken.None));
        var orphRes = await _cleanup.CleanSuspectedOrphanAsync(
            new OrphanPluginCleanupRequest("legacy.removed", DeleteDocuments: true, DeleteSettings: false, DropTables: []),
            AdminActor, CancellationToken.None);
        Assert.Equal(1, orphRes.DeletedDocuments);

        // 常用 SQL 片段 CRUD
        var savedSvc = new SavedQueryService(_accessor, TimeProvider.System);
        var created = await savedSvc.SaveAsync(new SaveQueryRequest(null, "查用户", "SELECT id, user_name FROM users;", "测试"), "admin", CancellationToken.None);
        Assert.True(created.Id > 0);
        Assert.Single(await savedSvc.ListAsync(CancellationToken.None));
        Assert.True(await savedSvc.DeleteAsync(created.Id, CancellationToken.None));
    }

    [Fact]
    public async Task SqlCompletionCatalog_ReturnsLiveTablesViewsAndColumnsExcludingShadows()
    {
        await _schemaSvc.SaveViewAsync(
            new SaveViewRequest("v_active_contents", "SELECT id, title FROM contents"),
            AdminActor,
            CancellationToken.None);

        await using var borrowed = await _accessor.BorrowAsync(CancellationToken.None);
        var catalog = await _accessor.Dialect.GetCompletionCatalogAsync(borrowed.Connection, CancellationToken.None);

        Assert.Equal("sqlite", catalog.Engine);
        Assert.DoesNotContain(catalog.Objects, static o => o.Name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase));

        var contents = Assert.Single(catalog.Objects, static o => o.Name == "contents");
        Assert.Equal("table", contents.Kind);
        Assert.Contains(contents.Columns, static c => c.Name == "id" && c.IsPrimaryKey);
        Assert.Contains(contents.Columns, static c => c.Name == "title");

        var view = Assert.Single(catalog.Objects, static o => o.Name == "v_active_contents");
        Assert.Equal("view", view.Kind);
        Assert.Contains(view.Columns, static c => c.Name == "id");
        Assert.Contains(view.Columns, static c => c.Name == "title");

        var json = JsonSerializer.Serialize(catalog, DboJsonContext.Default.SqlCompletionCatalog);
        Assert.Contains("\"v_active_contents\"", json, StringComparison.Ordinal);
        Assert.Contains("\"isPrimaryKey\":true", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SqlExecutionAndErrorFormatter_PreserveNativeDbDiagnosticsAndFailedSql()
    {
        // 1. SQL 控制台返回原生 SQLite 列不存在错误码、异常类型与失败语句
        var colRes = await _sqlSvc.ExecuteAsync(
            new SqlExecuteRequest("SELECT no_such_col FROM contents;"),
            AdminActor,
            CancellationToken.None);
        Assert.False(colRes.Succeeded);
        var colErr = Assert.Single(colRes.Results);
        Assert.False(colErr.Succeeded);
        Assert.Contains("no such column: no_such_col", colErr.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("1", colErr.ErrorCode);
        Assert.Equal("SQLITE_1", colErr.SqlState);
        Assert.Equal("SqliteException", colErr.ExceptionType);
        Assert.Contains("SELECT no_such_col FROM contents", colErr.FailedSql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no such column: no_such_col", colErr.ErrorDetail, StringComparison.OrdinalIgnoreCase);

        // 2. 主键冲突保留扩展错误码（19 / extended 1555）
        var pkRes = await _sqlSvc.ExecuteAsync(
            new SqlExecuteRequest("INSERT INTO contents (id, type, status, title, body, updated_at, version) VALUES (1, 'post', 'published', 'dup', '{}', '2026-01-01', 1);"),
            AdminActor,
            CancellationToken.None);
        Assert.False(pkRes.Succeeded);
        var pkErr = Assert.Single(pkRes.Results);
        Assert.Contains("19", pkErr.ErrorCode, StringComparison.Ordinal);
        Assert.Contains("1555", pkErr.ErrorCode, StringComparison.Ordinal);
        Assert.Equal("SqliteException", pkErr.ExceptionType);

        // 3. 外层包裹异常时保留内层原生 SqliteException 与 Data[FailedSqlDataKey]
        var inner = new SqliteException("SQLite Error 1: 'boom'", 1);
        inner.Data[DboErrorFormatter.FailedSqlDataKey] = "SELECT boom FROM nowhere;";
        var wrapped = new InvalidOperationException("wrapper context", inner);
        var fmt = DboErrorFormatter.Format(wrapped);
        Assert.True(fmt.IsDatabaseError);
        Assert.Equal("SqliteException", fmt.ExceptionType);
        Assert.Contains("boom", fmt.Message, StringComparison.Ordinal);
        Assert.Contains("wrapper context", fmt.Detail, StringComparison.Ordinal);
        Assert.Equal("SELECT boom FROM nowhere;", fmt.FailedSql);
    }

    private async Task SeedCoreHostTablesAsync()
    {
        var now = DateTime.UtcNow;
        var old30 = now.AddDays(-30).ToString("O");
        var recent = now.AddHours(-1).ToString("O");

        var ddl = $$"""
            CREATE TABLE users (id INTEGER PRIMARY KEY, user_name TEXT NOT NULL, password_hash TEXT NOT NULL);
            INSERT INTO users VALUES (1, 'admin', 'HASH_ABC');

            CREATE TABLE contents (id INTEGER PRIMARY KEY, type TEXT NOT NULL, status TEXT NOT NULL, title TEXT NOT NULL, body TEXT NOT NULL, updated_at TEXT NOT NULL, version INTEGER NOT NULL);
            INSERT INTO contents VALUES (1, 'post', 'published', 'Hello', '{"blocks":[]}', '{{recent}}', 1);
            INSERT INTO contents VALUES (50, 'post', 'trashed', 'Trashed Post', '{"blocks":[]}', '{{old30}}', 2);

            CREATE TABLE content_revisions (id INTEGER PRIMARY KEY, content_id INTEGER NOT NULL, kind TEXT NOT NULL, body TEXT NOT NULL, created_at TEXT NOT NULL);
            INSERT INTO content_revisions VALUES (1, 1, 'manual', 'rev1', '{{old30}}');
            INSERT INTO content_revisions VALUES (2, 1, 'manual', 'rev2', '{{old30}}');
            INSERT INTO content_revisions VALUES (3, 1, 'manual', 'rev3', '{{recent}}');
            INSERT INTO content_revisions VALUES (4, 1, 'manual', 'rev4', '{{recent}}');
            INSERT INTO content_revisions VALUES (5, 1, 'manual', 'rev5', '{{recent}}');
            INSERT INTO content_revisions VALUES (6, 1, 'manual', 'rev6', '{{recent}}');
            INSERT INTO content_revisions VALUES (7, 1, 'manual', 'rev7', '{{recent}}');
            INSERT INTO content_revisions VALUES (8, 1, 'autosave', 'auto-old', '{{old30}}');

            CREATE TABLE comments (id INTEGER PRIMARY KEY, content_id INTEGER NOT NULL, parent_id INTEGER REFERENCES comments(id) ON DELETE CASCADE, is_editor_note INTEGER NOT NULL DEFAULT 0, status TEXT NOT NULL, body TEXT NOT NULL, created_at TEXT NOT NULL, version INTEGER NOT NULL);
            INSERT INTO comments VALUES (100, 1, NULL, 0, 'spam', 'spam leaf', '{{old30}}', 1);
            INSERT INTO comments VALUES (101, 1, NULL, 0, 'spam', 'spam parent', '{{old30}}', 1);
            INSERT INTO comments VALUES (102, 1, 101, 0, 'approved', 'good reply', '{{recent}}', 1);
            INSERT INTO comments VALUES (103, 1, NULL, 1, 'spam', 'editor private note', '{{old30}}', 1);

            CREATE TABLE jobs (id INTEGER PRIMARY KEY, type TEXT NOT NULL, payload TEXT NOT NULL, status TEXT NOT NULL, schedule_key TEXT, run_at TEXT NOT NULL, completed_at TEXT);
            INSERT INTO jobs VALUES (201, 'mail.send', '{}', 'succeeded', NULL, '{{old30}}', '{{old30}}');
            INSERT INTO jobs VALUES (202, 'content.cleanup-trash', '{}', 'succeeded', '2026-12-25', '{{recent}}', '{{recent}}');

            CREATE TABLE access_tokens (id INTEGER PRIMARY KEY, name TEXT NOT NULL, hash TEXT NOT NULL, expires_at TEXT, revoked_at TEXT);
            INSERT INTO access_tokens VALUES (1, 'old-tok', 'H1', '{{old30}}', NULL);
            INSERT INTO access_tokens VALUES (2, 'active-tok', 'H2', '{{now.AddDays(30):O}}', NULL);

            CREATE TABLE oauth_tokens (id INTEGER PRIMARY KEY, payload TEXT, expiration_date TEXT, status TEXT);
            INSERT INTO oauth_tokens VALUES (1, 'p', '{{old30}}', 'valid');

            CREATE TABLE content_slug_history (id INTEGER PRIMARY KEY, content_id INTEGER NOT NULL, slug TEXT NOT NULL, changed_at TEXT NOT NULL);
            CREATE TABLE audit_log (id INTEGER PRIMARY KEY, at TEXT NOT NULL, details TEXT);
            CREATE TABLE plugin_states (id TEXT PRIMARY KEY, is_active INTEGER NOT NULL);
            INSERT INTO plugin_states VALUES ('netpress.dbo', 1);
            CREATE TABLE plugin_packages (id INTEGER PRIMARY KEY, plugin_id TEXT NOT NULL);
            CREATE TABLE plugin_documents (id INTEGER PRIMARY KEY, plugin_id TEXT NOT NULL, collection TEXT NOT NULL, key TEXT NOT NULL, json TEXT NOT NULL);
            INSERT INTO plugin_documents VALUES (1, 'legacy.removed', 'c', 'k', '{}');
            CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL, owner TEXT);
            INSERT INTO settings VALUES ('netpress.identity.oauth', '{}', 'netpress.identity');
            """;

        await _db.Database.OpenConnectionAsync();
        try
        {
            var conn = _db.Database.GetDbConnection();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = ddl;
            await cmd.ExecuteNonQueryAsync();
        }
        finally
        {
            await _db.Database.CloseConnectionAsync();
        }
    }

    private sealed class FakeSettingStore : ISettingStore
    {
        private readonly Dictionary<string, JsonElement> _map = new(StringComparer.Ordinal);
        public Task<JsonElement?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult(_map.TryGetValue(key, out var v) ? (JsonElement?)v : null);
        public Task<T?> GetAsync<T>(string key, JsonTypeInfo<T> typeInfo, CancellationToken ct = default) where T : class =>
            Task.FromResult(_map.TryGetValue(key, out var v) ? v.Deserialize(typeInfo) : null);
        public Task SaveAsync(string key, JsonElement value, string? owner = null, CancellationToken ct = default) { _map[key] = value.Clone(); return Task.CompletedTask; }
        public Task<bool> DeleteAsync(string key, CancellationToken ct = default) => Task.FromResult(_map.Remove(key));
    }

    private sealed class FakeObjectCache : IObjectCache
    {
        public int ClearedCount { get; private set; }
        public int Count => 0;
        public ValueTask<T> GetOrCreateAsync<T>(string key, Func<CancellationToken, ValueTask<T>> factory, IReadOnlyList<string> tags, TimeSpan? ttl = null, CancellationToken ct = default) => factory(ct);
        public void Remove(string key) { }
        public void RemoveByTag(string tag) { }
        public void Clear() => ClearedCount++;
    }

    private sealed class FakeSharedCache : ISharedObjectCacheControl
    {
        public string? Provider => "fake";
        public int InvalidatedCount { get; private set; }
        public ValueTask InvalidateAsync(CancellationToken ct = default) { InvalidatedCount++; return ValueTask.CompletedTask; }
    }

    private sealed class FakeAuditLog : IAuditLog
    {
        public List<AuditEntryDraft> Entries { get; } = [];
        public Task AppendAsync(AuditEntryDraft draft, CancellationToken ct = default) { Entries.Add(draft); return Task.CompletedTask; }
        public Task<AuditPage> QueryAsync(AuditQuery query, CancellationToken ct = default) => Task.FromResult(new AuditPage([], 1, 20, 0));
        public Task<IReadOnlyList<AuditActor>> ActorsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AuditActor>>([]);
    }

    private sealed class NoopDistributedLock : IDistributedLock
    {
        public Task<IAsyncDisposable> AcquireAsync(string name, CancellationToken ct = default) => Task.FromResult<IAsyncDisposable>(new Lease());
        private sealed class Lease : IAsyncDisposable { public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
    }

    private sealed class FakeContentStore(DboDbContext db) : IContentStore, IVersionedContentDeletion
    {
        public List<long> VersionDeletedIds { get; } = [];
        public async Task<bool> DeleteVersionAsync(long id, int expectedVersion, CancellationToken ct = default)
        {
            var conn = db.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM contents WHERE id = @id AND version = @v";
            SqliteDialect.Instance.AddParameter(cmd, "@id", id);
            SqliteDialect.Instance.AddParameter(cmd, "@v", expectedVersion);
            var n = await cmd.ExecuteNonQueryAsync(ct);
            if (n > 0) VersionDeletedIds.Add(id);
            return n > 0;
        }
        public Task<bool> DeleteAsync(long id, CancellationToken ct = default) => DeleteVersionAsync(id, 1, ct);
        public Task<ContentSaveResult> SaveAsync(ContentDraft draft, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Content?> GetAsync(long id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Content?> FindAsync(string type, string slug, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ContentPage> QueryAsync(ContentQuery query, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, int>> CountByStatusAsync(ContentQuery query, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Revision>> RevisionsAsync(long contentId, bool includeAutosaves = false, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Revision?> GetRevisionAsync(long revisionId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ContentSaveResult> RestoreAsync(long contentId, long revisionId, int version, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Revision> AutosaveAsync(ContentDraft draft, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Content?> FindBySlugHistoryAsync(IReadOnlyList<string> types, string slug, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeCommentStore(DboDbContext db) : ICommentStore, IVersionedCommentStore
    {
        public async Task<bool> DeleteVersionAsync(long id, int expectedVersion, string? expectedStatus = null, bool leafOnly = false, CancellationToken ct = default)
        {
            var conn = db.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
            if (leafOnly)
            {
                await using var childCmd = conn.CreateCommand();
                childCmd.CommandText = "SELECT COUNT(*) FROM comments WHERE parent_id = @id";
                SqliteDialect.Instance.AddParameter(childCmd, "@id", id);
                var children = Convert.ToInt64(await childCmd.ExecuteScalarAsync(ct));
                if (children > 0) return false;
            }
            await using var del = conn.CreateCommand();
            del.CommandText = "DELETE FROM comments WHERE id = @id AND version = @v AND (@s IS NULL OR status = @s) AND is_editor_note = 0";
            SqliteDialect.Instance.AddParameter(del, "@id", id);
            SqliteDialect.Instance.AddParameter(del, "@v", expectedVersion);
            SqliteDialect.Instance.AddParameter(del, "@s", expectedStatus);
            return await del.ExecuteNonQueryAsync(ct) > 0;
        }
        public Task<Comment> SetStatusVersionAsync(long id, int expectedVersion, string status, string? expectedStatus = null, CommentChangeOrigin origin = CommentChangeOrigin.Unknown, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CommentSaveResult> SaveAsync(CommentDraft draft, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Comment?> GetAsync(long id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CommentPage> QueryAsync(CommentQuery query, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<CommentNode>> TreeAsync(long contentId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<long, int>> CountsAsync(IReadOnlyList<long> contentIds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, int>> CountByStatusAsync(long? contentId = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Comment> SetStatusAsync(long id, string status, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(long id, CancellationToken ct = default) => DeleteVersionAsync(id, 1, null, false, ct);
    }

    private sealed class FakeJobRegistry : IJobRegistry
    {
        public string Name => "jobs";
        public bool IsFrozen => true;
        public IReadOnlyList<JobDefinition> All => [new(DboIds.OAuthPruneJob, typeof(FakeJobRegistry), null, "20 3 * * *", 3) { PluginId = "netpress.identity" }];
        public void Add<THandler, TPayload>(string type, int maxAttempts = 5) where THandler : IJobHandler<TPayload> { }
        public void AddRecurring<TJob>(string type, string cron, int maxAttempts = 3) where TJob : IJob { }
        public JobDefinition? Find(string type) => type == DboIds.OAuthPruneJob ? All[0] : null;
    }

    private sealed class FakeJobQueue : IJobQueue
    {
        public List<string> EnqueuedTypes { get; } = [];
        public Task<Job> EnqueueAsync(string type, JobEnqueueOptions? options = null, CancellationToken ct = default)
        {
            EnqueuedTypes.Add(type);
            return Task.FromResult(new Job { Id = 999, PluginId = "netpress.identity", Type = type, RunAt = DateTimeOffset.UtcNow, Attempts = 0, MaxAttempts = 3, Status = JobStatus.Pending, CreatedAt = DateTimeOffset.UtcNow });
        }
        public Task<Job> EnqueueAsync<TPayload>(string type, TPayload payload, JobEnqueueOptions? options = null, CancellationToken ct = default) => EnqueueAsync(type, options, ct);
        public Task<Job> EnqueueJsonAsync(string type, JsonElement payload, JobEnqueueOptions? options = null, CancellationToken ct = default) => EnqueueAsync(type, options, ct);
        public Task<Job?> GetAsync(long id, CancellationToken ct = default) => Task.FromResult<Job?>(null);
        public Task<JobPage> QueryAsync(JobQuery query, CancellationToken ct = default) => Task.FromResult(new JobPage([], 1, 50, 0));
        public Task<IReadOnlyDictionary<string, int>> CountsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<string, int>>(new Dictionary<string, int>());
        public Task<Job?> RetryAsync(long id, CancellationToken ct = default) => Task.FromResult<Job?>(null);
        public Task<bool> DeleteAsync(long id, CancellationToken ct = default) => Task.FromResult(false);
    }
}
