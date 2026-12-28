using System.Data;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MySql.Data.MySqlClient;
using NetPress.Data;
using NetPress.Plugins.Dbo.Data;
using Npgsql;

namespace NetPress.Plugins.Dbo.Engine;

/// <summary>
/// 统一探测数据库引擎、安全借用 EF 托管连接，以及为 SQL 控制台/导入/维护提供独立短连接。
/// </summary>
internal sealed class DboConnectionAccessor
{
    private const string SqliteProvider = "Microsoft.EntityFrameworkCore.Sqlite";

    private readonly DboDbContext _db;

    public DboConnectionAccessor(DboDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        _db = db;
        Engine = DetectEngine(db.Database.ProviderName);
        Dialect = Engine switch
        {
            DbEngineKind.PostgreSql => PostgresDialect.Instance,
            DbEngineKind.MySql => MySqlDialect.Instance,
            _ => SqliteDialect.Instance,
        };
    }

    public DbEngineKind Engine { get; }
    public IDboDialect Dialect { get; }
    public DboDbContext DbContext => _db;

    public static DbEngineKind DetectEngine(string? providerName) => providerName switch
    {
        PluginColumnTypes.PostgreSqlProvider => DbEngineKind.PostgreSql,
        PluginColumnTypes.MySqlProvider => DbEngineKind.MySql,
        SqliteProvider => DbEngineKind.Sqlite,
        _ => throw new NotSupportedException($"NP-DBO 不支持的数据库提供程序：{providerName ?? "(null)"}"),
    };

    /// <summary>
    /// 借用 EF 托管连接（绝不 Dispose，仅在本次负责打开时关闭；自动透传当前 EF 事务）。
    /// </summary>
    public async Task<BorrowedConnection> BorrowAsync(CancellationToken ct)
    {
        var conn = _db.Database.GetDbConnection();
        var shouldClose = conn.State != ConnectionState.Open;
        if (shouldClose)
        {
            await _db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        }

        return new BorrowedConnection(_db, conn, shouldClose);
    }

    /// <summary>
    /// 创建独立短生命周期连接，用于 SQL 控制台、导入、维护（如 VACUUM）及 SQLite 备份，避免污染宿主连接池会话状态。
    /// </summary>
    public async Task<DbConnection> OpenStandaloneAsync(CancellationToken ct)
    {
        var cs = _db.Database.GetConnectionString()
            ?? throw new InvalidOperationException("当前数据库连接字符串不可用。");

        DbConnection connection = Engine switch
        {
            DbEngineKind.PostgreSql => new NpgsqlConnection(cs),
            DbEngineKind.MySql => CreateCleanMySqlConnection(cs),
            _ => CreateIsolatedSqliteConnection(cs),
        };

        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            if (Engine == DbEngineKind.Sqlite)
            {
                await using var pragma = connection.CreateCommand();
                pragma.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA foreign_keys = ON;";
                await pragma.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public string GetRequiredConnectionString() =>
        _db.Database.GetConnectionString()
        ?? throw new InvalidOperationException("当前数据库连接字符串不可用。");

    private static SqliteConnection CreateIsolatedSqliteConnection(string connectionString)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString)
        {
            Pooling = false,
        };
        return new SqliteConnection(builder.ConnectionString);
    }

    private static MySqlConnection CreateCleanMySqlConnection(string connectionString)
    {
        var builder = new MySqlConnectionStringBuilder(connectionString)
        {
            ConnectionReset = true,
            AllowUserVariables = true,
        };
        return new MySqlConnection(builder.ConnectionString);
    }
}

/// <summary>EF 连接安全借用句柄：退出作用域时仅在本次打开过连接时关闭。</summary>
internal sealed class BorrowedConnection(DboDbContext db, DbConnection connection, bool shouldClose) : IAsyncDisposable
{
    public DbConnection Connection { get; } = connection;

    public DbCommand CreateCommand(string sql, int timeoutSeconds = 30)
    {
        var cmd = Connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = timeoutSeconds;
        if (db.Database.CurrentTransaction is { } tx)
        {
            cmd.Transaction = tx.GetDbTransaction();
        }

        return cmd;
    }

    public async ValueTask DisposeAsync()
    {
        if (shouldClose && Connection.State != ConnectionState.Closed)
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }
}
