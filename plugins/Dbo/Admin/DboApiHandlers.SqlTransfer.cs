using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using NetPress.Plugins.Dbo.Engine;
using NetPress.Plugins.Dbo.Settings;
using NetPress.Plugins.Dbo.Sql;
using NetPress.Plugins.Dbo.Transfer;

namespace NetPress.Plugins.Dbo.Admin;

internal static partial class DboApi
{
    private static Task ExecuteSqlAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var req = await ReadJsonAsync(http, DboJsonContext.Default.SqlExecuteRequest).ConfigureAwait(false);
        if (req is null) return;
        var svc = http.RequestServices.GetRequiredService<SqlExecutionService>();
        var res = await svc.ExecuteAsync(req, DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
        var code = res.RequiresConfirmation ? StatusCodes.Status409Conflict : StatusCodes.Status200OK;
        await WriteJsonAsync(http, res, DboJsonContext.Default.SqlExecuteResponse, code).ConfigureAwait(false);
    });

    private static Task GetSqlCatalogAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var accessor = http.RequestServices.GetRequiredService<DboConnectionAccessor>();
        await using var borrowed = await accessor.BorrowAsync(http.RequestAborted).ConfigureAwait(false);
        var catalog = await accessor.Dialect.GetCompletionCatalogAsync(borrowed.Connection, http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, catalog, DboJsonContext.Default.SqlCompletionCatalog).ConfigureAwait(false);
    });

    private static Task GetSqlTemplatesAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var svc = http.RequestServices.GetRequiredService<SavedQueryService>();
        await WriteJsonAsync(http, svc.GetBuiltInTemplates(), DboJsonContext.Default.IReadOnlyListSqlTemplateItem).ConfigureAwait(false);
    });

    private static Task ListSavedQueriesAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var svc = http.RequestServices.GetRequiredService<SavedQueryService>();
        var list = await svc.ListAsync(http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, list, DboJsonContext.Default.IReadOnlyListSavedQueryDto).ConfigureAwait(false);
    });

    private static Task SaveQueryAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var req = await ReadJsonAsync(http, DboJsonContext.Default.SaveQueryRequest).ConfigureAwait(false);
        if (req is null) return;
        var svc = http.RequestServices.GetRequiredService<SavedQueryService>();
        var saved = await svc.SaveAsync(req, DboAuditActor.FromHttp(http).UserName, http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, saved, DboJsonContext.Default.SavedQueryDto).ConfigureAwait(false);
    });

    private static Task DeleteSavedQueryAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var id = long.Parse(RouteParam(http, "id"), CultureInfo.InvariantCulture);
        var svc = http.RequestServices.GetRequiredService<SavedQueryService>();
        var removed = await svc.DeleteAsync(id, http.RequestAborted).ConfigureAwait(false);
        if (!removed)
        {
            await WriteErrorAsync(http, StatusCodes.Status404NotFound, "not_found", "未找到该 SQL 片段。").ConfigureAwait(false);
            return;
        }

        http.Response.StatusCode = StatusCodes.Status204NoContent;
    });

    private static Task ExportSqlAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var req = await ReadJsonAsync(http, DboJsonContext.Default.SqlExportRequest).ConfigureAwait(false);
        if (req is null) return;

        var svc = http.RequestServices.GetRequiredService<ExportService>();
        var time = http.RequestServices.GetRequiredService<TimeProvider>();
        var stamp = time.GetUtcNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        http.Response.ContentType = "application/sql; charset=utf-8";
        http.Response.Headers.ContentDisposition = $"attachment; filename=\"netpress-db-{stamp}.sql\"";
        await svc.WriteSqlDumpAsync(http.Response.Body, req, DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
    });

    private static Task ExportTableAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var req = await ReadJsonAsync(http, DboJsonContext.Default.TableExportRequest).ConfigureAwait(false);
        if (req is null) return;

        var svc = http.RequestServices.GetRequiredService<ExportService>();
        var format = req.Format?.Trim().ToLowerInvariant() switch { "json" => "json", "sql" => "sql", _ => "csv" };
        var time = http.RequestServices.GetRequiredService<TimeProvider>();
        var stamp = time.GetUtcNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var safeTable = req.TableName.Replace("\"", "", StringComparison.Ordinal).Replace("/", "_", StringComparison.Ordinal);
        http.Response.ContentType = format switch
        {
            "json" => "application/json; charset=utf-8",
            "sql" => "application/sql; charset=utf-8",
            _ => "text/csv; charset=utf-8",
        };
        http.Response.Headers.ContentDisposition = $"attachment; filename=\"{safeTable}-{stamp}.{format}\"";
        await svc.WriteTableExportAsync(http.Response.Body, req, DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
    });

    private static Task ExportSqliteSnapshotAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var svc = http.RequestServices.GetRequiredService<ExportService>();
        var (tempPath, fileName) = await svc.CreateSqliteSnapshotAsync(DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
        try
        {
            http.Response.ContentType = "application/vnd.sqlite3";
            http.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
            await using var fs = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
            http.Response.ContentLength = fs.Length;
            await fs.CopyToAsync(http.Response.Body, http.RequestAborted).ConfigureAwait(false);
        }
        finally
        {
            ExportService.TryDeleteFile(tempPath);
        }
    });

    private static Task ImportSqlAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var maxBytes = await ApplyImportBodyLimitAsync(http).ConfigureAwait(false);
        var svc = http.RequestServices.GetRequiredService<ImportService>();
        var actor = DboAuditActor.FromHttp(http);

        if (http.Request.HasFormContentType)
        {
            var form = await http.Request.ReadFormAsync(http.RequestAborted).ConfigureAwait(false);
            var previewOnly = string.Equals(form["previewOnly"], "true", StringComparison.OrdinalIgnoreCase);
            var mode = form["mode"].ToString();
            var sqlText = form["sql"].ToString();
            var file = form.Files.GetFile("file");

            if (file is not null)
            {
                if (file.Length > maxBytes)
                {
                    throw new ArgumentException($"导入文件超过当前大小上限（{maxBytes / (1024 * 1024)} MB）。");
                }

                await using var stream = file.OpenReadStream();
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var res = await svc.ImportSqlAsync(reader, new SqlImportOptions(previewOnly, mode, file.FileName), actor, http.RequestAborted).ConfigureAwait(false);
                await WriteJsonAsync(http, res, DboJsonContext.Default.SqlImportResult).ConfigureAwait(false);
                return;
            }

            if (!string.IsNullOrWhiteSpace(sqlText))
            {
                using var reader = new StringReader(sqlText);
                var res = await svc.ImportSqlAsync(reader, new SqlImportOptions(previewOnly, mode, "pasted.sql"), actor, http.RequestAborted).ConfigureAwait(false);
                await WriteJsonAsync(http, res, DboJsonContext.Default.SqlImportResult).ConfigureAwait(false);
                return;
            }

            throw new ArgumentException("请上传 .sql 文件或粘贴 SQL 脚本。");
        }

        throw new ArgumentException("请使用 multipart/form-data 上传 .sql 文件或脚本内容。");
    });

    private static Task PreviewTabularImportAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var maxBytes = await ApplyImportBodyLimitAsync(http).ConfigureAwait(false);
        if (!http.Request.HasFormContentType)
        {
            throw new ArgumentException("请使用 multipart/form-data 上传 CSV 或 JSON 文件。");
        }

        var form = await http.Request.ReadFormAsync(http.RequestAborted).ConfigureAwait(false);
        var tableName = form["tableName"].ToString();
        var format = form["format"].ToString();
        var file = form.Files.GetFile("file") ?? throw new ArgumentException("请选择要导入的文件。");
        if (file.Length > maxBytes)
        {
            throw new ArgumentException($"导入文件超过当前大小上限（{maxBytes / (1024 * 1024)} MB）。");
        }

        if (string.IsNullOrWhiteSpace(format))
        {
            format = file.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "json" : "csv";
        }

        var svc = http.RequestServices.GetRequiredService<ImportService>();
        await using var stream = file.OpenReadStream();
        var preview = await svc.PreviewTabularAsync(stream, format, tableName, http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, preview, DboJsonContext.Default.TabularPreviewResponse).ConfigureAwait(false);
    });

    private static Task ExecuteTabularImportAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var maxBytes = await ApplyImportBodyLimitAsync(http).ConfigureAwait(false);
        if (!http.Request.HasFormContentType)
        {
            throw new ArgumentException("请使用 multipart/form-data 提交导入文件与映射配置。");
        }

        var form = await http.Request.ReadFormAsync(http.RequestAborted).ConfigureAwait(false);
        var tableName = form["tableName"].ToString();
        var format = form["format"].ToString();
        var conflictMode = form["conflictMode"].ToString();
        var mappingsJson = form["mappings"].ToString();
        var file = form.Files.GetFile("file") ?? throw new ArgumentException("请选择要导入的文件。");
        if (file.Length > maxBytes)
        {
            throw new ArgumentException($"导入文件超过当前大小上限（{maxBytes / (1024 * 1024)} MB）。");
        }

        var mappings = string.IsNullOrWhiteSpace(mappingsJson)
            ? []
            : JsonSerializer.Deserialize(mappingsJson, DboJsonContext.Default.ListTabularColumnMapping) ?? [];

        var svc = http.RequestServices.GetRequiredService<ImportService>();
        await using var stream = file.OpenReadStream();
        var result = await svc.ExecuteTabularImportAsync(
            stream,
            new TabularImportOptions(tableName, format, conflictMode, mappings, file.FileName),
            DboAuditActor.FromHttp(http),
            http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, result, DboJsonContext.Default.TabularImportResult).ConfigureAwait(false);
    });

    private static async Task<long> ApplyImportBodyLimitAsync(HttpContext http)
    {
        var store = http.RequestServices.GetRequiredService<DboSettingsStore>();
        var settings = await store.ReadAsync(http.RequestAborted).ConfigureAwait(false);
        var maxFileBytes = (long)settings.ImportMaxFileMb * 1024L * 1024L;
        var bodyFeature = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodyFeature is { IsReadOnly: false })
        {
            // 仅针对导入端点放宽 Kestrel 默认 30 MB 上限，并留 4 MB multipart 边界冗余
            bodyFeature.MaxRequestBodySize = maxFileBytes + 4L * 1024L * 1024L;
        }

        return maxFileBytes;
    }
}
