using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using NetPress.Api;
using NetPress.Plugins.Dbo.Engine;
using NetPress.Plugins.Dbo.Settings;
using NetPress.Users;

namespace NetPress.Plugins.Dbo.Admin;

internal sealed record DboErrorResponse(
    string Code,
    string Message,
    string? Detail = null,
    string? Title = null,
    string? SqlState = null,
    string? ErrorCode = null,
    string? ExceptionType = null,
    string? FailedSql = null);

/// <summary>
/// NP-DBO 后台 REST API（原生 RequestDelegate + 源生成 JSON，严格权限控制与 Cache-Control: no-store）。
/// </summary>
internal static partial class DboApi
{
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        // 概览、清理与维护（共享 cleanup / manage 的端点采用 .RequireCapability() + 端点内 OR 校验）
        endpoints.MapGet("/overview", GetOverviewAsync).RequireCapability();
        endpoints.MapGet("/cleanup/scan", ScanCleanupAsync).RequireCapability();
        endpoints.MapGet("/cleanup/preview/stale-drafts", PreviewStaleDraftsAsync).RequireCapability(DboIds.Manage);
        endpoints.MapPost("/cleanup/execute", ExecuteCleanupAsync).RequireCapability();
        endpoints.MapPost("/cleanup/orphan-plugin", CleanOrphanPluginAsync).RequireCapability(DboIds.Manage);
        endpoints.MapPost("/maintenance/execute", ExecuteMaintenanceAsync).RequireCapability();
        endpoints.MapPost("/maintenance/rebuild-search", RebuildSearchIndexAsync).RequireCapability(DboIds.Manage);
        endpoints.MapPost("/cache/invalidate", InvalidateCacheAsync).RequireCapability();
        endpoints.MapGet("/runs", GetRecentRunsAsync).RequireCapability();

        // 设置（仅 dbo:manage）
        endpoints.MapGet("/settings", GetSettingsAsync).RequireCapability(DboIds.Manage);
        endpoints.MapPut("/settings", SaveSettingsAsync).RequireCapability(DboIds.Manage);

        // 数据表、视图、触发器与表结构（仅 dbo:manage）
        endpoints.MapGet("/objects", ListObjectsAsync).RequireCapability(DboIds.Manage);
        endpoints.MapPost("/tables", CreateTableAsync).RequireCapability(DboIds.Manage);
        endpoints.MapGet("/tables/{table}/schema", GetTableSchemaAsync).RequireCapability(DboIds.Manage);
        endpoints.MapPost("/tables/{table}/columns", AddColumnAsync).RequireCapability(DboIds.Manage);
        endpoints.MapPut("/tables/{table}/columns/{column}", AlterColumnAsync).RequireCapability(DboIds.Manage);
        endpoints.MapDelete("/tables/{table}/columns/{column}", DropColumnAsync).RequireCapability(DboIds.Manage);
        endpoints.MapPost("/tables/{table}/indexes", CreateIndexAsync).RequireCapability(DboIds.Manage);
        endpoints.MapDelete("/tables/{table}/indexes/{index}", DropIndexAsync).RequireCapability(DboIds.Manage);
        endpoints.MapPost("/tables/{table}/rename", RenameTableAsync).RequireCapability(DboIds.Manage);
        endpoints.MapPost("/tables/{table}/copy", CopyTableAsync).RequireCapability(DboIds.Manage);
        endpoints.MapPost("/tables/{table}/truncate", TruncateTableAsync).RequireCapability(DboIds.Manage);
        endpoints.MapDelete("/tables/{table}", DropTableAsync).RequireCapability(DboIds.Manage);
        endpoints.MapPost("/views", SaveViewAsync).RequireCapability(DboIds.Manage);
        endpoints.MapDelete("/views/{view}", DropViewAsync).RequireCapability(DboIds.Manage);
        endpoints.MapDelete("/tables/{table}/triggers/{trigger}", DropTriggerAsync).RequireCapability(DboIds.Manage);

        // 单表数据浏览与 CRUD（仅 dbo:manage）
        endpoints.MapPost("/tables/{table}/rows/query", QueryRowsAsync).RequireCapability(DboIds.Manage);
        endpoints.MapPost("/tables/{table}/rows/get", GetSingleRowAsync).RequireCapability(DboIds.Manage);
        endpoints.MapPost("/tables/{table}/rows/blob", DownloadBlobCellAsync).RequireCapability(DboIds.Manage);
        endpoints.MapPost("/tables/{table}/rows", InsertRowAsync).RequireCapability(DboIds.Manage);
        endpoints.MapPut("/tables/{table}/rows", UpdateRowAsync).RequireCapability(DboIds.Manage);
        endpoints.MapDelete("/tables/{table}/rows", DeleteRowsAsync).RequireCapability(DboIds.Manage);

        // 全库搜索（仅 dbo:manage）
        endpoints.MapPost("/search", SearchDatabaseAsync).RequireCapability(DboIds.Manage);

        // SQL 控制台与常用片段（仅 dbo:manage）
        endpoints.MapPost("/sql/execute", ExecuteSqlAsync).RequireCapability(DboIds.Manage);
        endpoints.MapGet("/sql/catalog", GetSqlCatalogAsync).RequireCapability(DboIds.Manage);
        endpoints.MapGet("/sql/templates", GetSqlTemplatesAsync).RequireCapability(DboIds.Manage);
        endpoints.MapGet("/sql/saved", ListSavedQueriesAsync).RequireCapability(DboIds.Manage);
        endpoints.MapPost("/sql/saved", SaveQueryAsync).RequireCapability(DboIds.Manage);
        endpoints.MapDelete("/sql/saved/{id:long}", DeleteSavedQueryAsync).RequireCapability(DboIds.Manage);

        // 流式导入与导出（仅 dbo:manage）
        endpoints.MapPost("/transfer/export/sql", ExportSqlAsync).RequireCapability(DboIds.Manage);
        endpoints.MapPost("/transfer/export/table", ExportTableAsync).RequireCapability(DboIds.Manage);
        endpoints.MapPost("/transfer/export/sqlite-snapshot", ExportSqliteSnapshotAsync).RequireCapability(DboIds.Manage);
        endpoints.MapPost("/transfer/import/sql", ImportSqlAsync).RequireCapability(DboIds.Manage);
        endpoints.MapPost("/transfer/import/tabular/preview", PreviewTabularImportAsync).RequireCapability(DboIds.Manage);
        endpoints.MapPost("/transfer/import/tabular/execute", ExecuteTabularImportAsync).RequireCapability(DboIds.Manage);
    }

    private static void NoStore(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        http.Response.Headers.Pragma = "no-cache";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
    }

    private static async Task<(bool Allowed, bool CanManage)> CheckCleanupOrManageAsync(HttpContext http)
    {
        var checker = http.RequestServices.GetRequiredService<ICapabilityChecker>();
        if (await checker.HasAsync(http.User, DboIds.Manage, http.RequestAborted).ConfigureAwait(false))
        {
            return (true, true);
        }

        if (await checker.HasAsync(http.User, DboIds.Cleanup, http.RequestAborted).ConfigureAwait(false))
        {
            return (true, false);
        }

        return (false, false);
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpContext http, JsonTypeInfo<T> typeInfo)
    {
        try
        {
            return await JsonSerializer.DeserializeAsync(http.Request.Body, typeInfo, http.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "invalid_json", "请求 JSON 格式无效。", ex.Message).ConfigureAwait(false);
            return default;
        }
    }

    private static Task WriteJsonAsync<T>(HttpContext http, T value, JsonTypeInfo<T> typeInfo, int statusCode = StatusCodes.Status200OK)
    {
        http.Response.StatusCode = statusCode;
        http.Response.ContentType = "application/json; charset=utf-8";
        var relaxed = (JsonTypeInfo<T>)(DboJsonContext.Relaxed.GetTypeInfo(typeof(T)) ?? typeInfo);
        return JsonSerializer.SerializeAsync(http.Response.Body, value, relaxed, http.RequestAborted);
    }

    private static Task WriteErrorAsync(
        HttpContext http,
        int statusCode,
        string code,
        string message,
        string? detail = null,
        string? sqlState = null,
        string? errorCode = null,
        string? exceptionType = null,
        string? failedSql = null) =>
        WriteJsonAsync(
            http,
            new DboErrorResponse(
                code,
                message,
                detail ?? message,
                Title: message,
                SqlState: sqlState,
                ErrorCode: errorCode,
                ExceptionType: exceptionType,
                FailedSql: failedSql),
            DboJsonContext.Default.DboErrorResponse,
            statusCode);

    private static async Task GuardAsync(HttpContext http, Func<Task> action)
    {
        NoStore(http);
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            var fmt = DboErrorFormatter.Format(ex);
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "bad_request", fmt.Message, fmt.Detail, fmt.SqlState, fmt.ErrorCode, fmt.ExceptionType, fmt.FailedSql).ConfigureAwait(false);
        }
        catch (FormatException ex)
        {
            var fmt = DboErrorFormatter.Format(ex);
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "bad_request", fmt.Message, fmt.Detail, fmt.SqlState, fmt.ErrorCode, fmt.ExceptionType, fmt.FailedSql).ConfigureAwait(false);
        }
        catch (OverflowException ex)
        {
            var fmt = DboErrorFormatter.Format(ex);
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "bad_request", fmt.Message, fmt.Detail, fmt.SqlState, fmt.ErrorCode, fmt.ExceptionType, fmt.FailedSql).ConfigureAwait(false);
        }
        catch (KeyNotFoundException ex)
        {
            await WriteErrorAsync(http, StatusCodes.Status404NotFound, "not_found", ex.Message).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException ex)
        {
            await WriteErrorAsync(http, StatusCodes.Status403Forbidden, "forbidden", ex.Message).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            var fmt = DboErrorFormatter.Format(ex);
            var status = fmt.IsDatabaseError ? StatusCodes.Status400BadRequest : StatusCodes.Status409Conflict;
            var code = fmt.IsDatabaseError ? "db_error" : "conflict";
            await WriteErrorAsync(http, status, code, fmt.Message, fmt.Detail, fmt.SqlState, fmt.ErrorCode, fmt.ExceptionType, fmt.FailedSql).ConfigureAwait(false);
        }
        catch (DbException ex)
        {
            var fmt = DboErrorFormatter.Format(ex);
            await WriteErrorAsync(http, StatusCodes.Status400BadRequest, "db_error", fmt.Message, fmt.Detail, fmt.SqlState, fmt.ErrorCode, fmt.ExceptionType, fmt.FailedSql).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            var fmt = DboErrorFormatter.Format(ex);
            await WriteErrorAsync(http, StatusCodes.Status504GatewayTimeout, "timeout", fmt.Message, fmt.Detail, fmt.SqlState, fmt.ErrorCode, fmt.ExceptionType, fmt.FailedSql).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (http.Response.HasStarted) throw;
            var fmt = DboErrorFormatter.Format(ex);
            var status = fmt.IsDatabaseError ? StatusCodes.Status400BadRequest : StatusCodes.Status500InternalServerError;
            var code = fmt.IsDatabaseError ? "db_error" : "internal_error";
            await WriteErrorAsync(http, status, code, fmt.Message, fmt.Detail, fmt.SqlState, fmt.ErrorCode, fmt.ExceptionType, fmt.FailedSql).ConfigureAwait(false);
        }
    }

    private static string RouteParam(HttpContext http, string key) =>
        Uri.UnescapeDataString(http.Request.RouteValues[key]?.ToString() ?? "");
}
