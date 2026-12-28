using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NetPress.Plugins.Dbo.Browser;
using NetPress.Plugins.Dbo.Engine;
using NetPress.Plugins.Dbo.Settings;

namespace NetPress.Plugins.Dbo.Admin;

internal static partial class DboApi
{
    private static Task ListObjectsAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var kind = http.Request.Query["kind"].ToString();
        var ownership = http.Request.Query["ownership"].ToString();
        var search = http.Request.Query["search"].ToString();
        var sort = http.Request.Query["sort"].ToString();

        var svc = http.RequestServices.GetRequiredService<TableSchemaService>();
        var res = await svc.ListObjectsAsync(kind, ownership, search, sort, http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, res, DboJsonContext.Default.ObjectsListResponse).ConfigureAwait(false);
    });

    private static Task CreateTableAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var req = await ReadJsonAsync(http, DboJsonContext.Default.CreateTableRequest).ConfigureAwait(false);
        if (req is null) return;
        var svc = http.RequestServices.GetRequiredService<TableSchemaService>();
        var res = await svc.CreateTableAsync(req, DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, res, DboJsonContext.Default.DdlActionResult).ConfigureAwait(false);
    });

    private static Task GetTableSchemaAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var svc = http.RequestServices.GetRequiredService<TableSchemaService>();
        var schema = await svc.GetTableSchemaAsync(RouteParam(http, "table"), http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, schema, DboJsonContext.Default.DbTableSchema).ConfigureAwait(false);
    });

    private static Task AddColumnAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var req = await ReadJsonAsync(http, DboJsonContext.Default.ColumnMutationRequest).ConfigureAwait(false);
        if (req is null) return;
        var svc = http.RequestServices.GetRequiredService<TableSchemaService>();
        var res = await svc.AddColumnAsync(RouteParam(http, "table"), req, DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, res, DboJsonContext.Default.DdlActionResult).ConfigureAwait(false);
    });

    private static Task AlterColumnAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var req = await ReadJsonAsync(http, DboJsonContext.Default.ColumnMutationRequest).ConfigureAwait(false);
        if (req is null) return;
        var svc = http.RequestServices.GetRequiredService<TableSchemaService>();
        var res = await svc.AlterColumnAsync(RouteParam(http, "table"), RouteParam(http, "column"), req, DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, res, DboJsonContext.Default.DdlActionResult).ConfigureAwait(false);
    });

    private static Task DropColumnAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var svc = http.RequestServices.GetRequiredService<TableSchemaService>();
        var res = await svc.DropColumnAsync(RouteParam(http, "table"), RouteParam(http, "column"), DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, res, DboJsonContext.Default.DdlActionResult).ConfigureAwait(false);
    });

    private static Task CreateIndexAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var req = await ReadJsonAsync(http, DboJsonContext.Default.CreateIndexRequest).ConfigureAwait(false);
        if (req is null) return;
        var svc = http.RequestServices.GetRequiredService<TableSchemaService>();
        var res = await svc.CreateIndexAsync(RouteParam(http, "table"), req, DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, res, DboJsonContext.Default.DdlActionResult).ConfigureAwait(false);
    });

    private static Task DropIndexAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var svc = http.RequestServices.GetRequiredService<TableSchemaService>();
        var res = await svc.DropIndexAsync(RouteParam(http, "table"), RouteParam(http, "index"), DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, res, DboJsonContext.Default.DdlActionResult).ConfigureAwait(false);
    });

    private static Task RenameTableAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var req = await ReadJsonAsync(http, DboJsonContext.Default.RenameTableRequest).ConfigureAwait(false);
        if (req is null) return;
        var svc = http.RequestServices.GetRequiredService<TableSchemaService>();
        var res = await svc.RenameTableAsync(RouteParam(http, "table"), req, DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, res, DboJsonContext.Default.DdlActionResult).ConfigureAwait(false);
    });

    private static Task CopyTableAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var req = await ReadJsonAsync(http, DboJsonContext.Default.CopyTableRequest).ConfigureAwait(false);
        if (req is null) return;
        var svc = http.RequestServices.GetRequiredService<TableSchemaService>();
        var res = await svc.CopyTableAsync(RouteParam(http, "table"), req, DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, res, DboJsonContext.Default.DdlActionResult).ConfigureAwait(false);
    });

    private static Task TruncateTableAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        TruncateTableRequest? req;
        if (http.Request.ContentLength is 0)
        {
            req = new TruncateTableRequest();
        }
        else
        {
            req = await ReadJsonAsync(http, DboJsonContext.Default.TruncateTableRequest).ConfigureAwait(false);
            if (req is null) return;
        }

        var svc = http.RequestServices.GetRequiredService<TableSchemaService>();
        var res = await svc.TruncateTableAsync(RouteParam(http, "table"), req, DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, res, DboJsonContext.Default.DdlActionResult).ConfigureAwait(false);
    });

    private static Task DropTableAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var req = await ReadJsonAsync(http, DboJsonContext.Default.DropTableRequest).ConfigureAwait(false);
        if (req is null) return;
        var svc = http.RequestServices.GetRequiredService<TableSchemaService>();
        var res = await svc.DropTableAsync(RouteParam(http, "table"), req, DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, res, DboJsonContext.Default.DdlActionResult).ConfigureAwait(false);
    });

    private static Task SaveViewAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var req = await ReadJsonAsync(http, DboJsonContext.Default.SaveViewRequest).ConfigureAwait(false);
        if (req is null) return;
        var svc = http.RequestServices.GetRequiredService<TableSchemaService>();
        var res = await svc.SaveViewAsync(req, DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, res, DboJsonContext.Default.DdlActionResult).ConfigureAwait(false);
    });

    private static Task DropViewAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var svc = http.RequestServices.GetRequiredService<TableSchemaService>();
        var res = await svc.DropViewAsync(RouteParam(http, "view"), DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, res, DboJsonContext.Default.DdlActionResult).ConfigureAwait(false);
    });

    private static Task DropTriggerAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var svc = http.RequestServices.GetRequiredService<TableSchemaService>();
        var res = await svc.DropTriggerAsync(RouteParam(http, "table"), RouteParam(http, "trigger"), DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, res, DboJsonContext.Default.DdlActionResult).ConfigureAwait(false);
    });

    private static Task QueryRowsAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var req = await ReadJsonAsync(http, DboJsonContext.Default.RowQueryRequest).ConfigureAwait(false);
        if (req is null) return;
        var svc = http.RequestServices.GetRequiredService<TableDataService>();
        var res = await svc.QueryRowsAsync(RouteParam(http, "table"), req, http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, res, DboJsonContext.Default.RowQueryResponse).ConfigureAwait(false);
    });

    private static Task GetSingleRowAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var req = await ReadJsonAsync(http, DboJsonContext.Default.RowGetRequest).ConfigureAwait(false);
        if (req is null) return;
        var svc = http.RequestServices.GetRequiredService<TableDataService>();
        var res = await svc.GetSingleRowAsync(RouteParam(http, "table"), req, http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, res, DboJsonContext.Default.RowEntryDto).ConfigureAwait(false);
    });

    private static Task DownloadBlobCellAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var req = await ReadJsonAsync(http, DboJsonContext.Default.RowBlobRequest).ConfigureAwait(false);
        if (req is null) return;
        var svc = http.RequestServices.GetRequiredService<TableDataService>();
        await svc.StreamBlobCellAsync(RouteParam(http, "table"), req, http.Response, http.RequestAborted).ConfigureAwait(false);
    });

    private static Task InsertRowAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var req = await ReadJsonAsync(http, DboJsonContext.Default.RowInsertRequest).ConfigureAwait(false);
        if (req is null) return;
        var svc = http.RequestServices.GetRequiredService<TableDataService>();
        var res = await svc.InsertRowAsync(RouteParam(http, "table"), req, DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, res, DboJsonContext.Default.RowMutateResult).ConfigureAwait(false);
    });

    private static Task UpdateRowAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var req = await ReadJsonAsync(http, DboJsonContext.Default.RowUpdateRequest).ConfigureAwait(false);
        if (req is null) return;
        var svc = http.RequestServices.GetRequiredService<TableDataService>();
        var res = await svc.UpdateRowAsync(RouteParam(http, "table"), req, DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, res, DboJsonContext.Default.RowMutateResult).ConfigureAwait(false);
    });

    private static Task DeleteRowsAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var req = await ReadJsonAsync(http, DboJsonContext.Default.RowDeleteRequest).ConfigureAwait(false);
        if (req is null) return;
        var svc = http.RequestServices.GetRequiredService<TableDataService>();
        var res = await svc.DeleteRowsAsync(RouteParam(http, "table"), req, DboAuditActor.FromHttp(http), http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, res, DboJsonContext.Default.RowMutateResult).ConfigureAwait(false);
    });

    private static Task SearchDatabaseAsync(HttpContext http) => GuardAsync(http, async () =>
    {
        var req = await ReadJsonAsync(http, DboJsonContext.Default.DatabaseSearchRequest).ConfigureAwait(false);
        if (req is null) return;
        var svc = http.RequestServices.GetRequiredService<DatabaseSearchService>();
        var res = await svc.SearchAsync(req, http.RequestAborted).ConfigureAwait(false);
        await WriteJsonAsync(http, res, DboJsonContext.Default.DatabaseSearchResponse).ConfigureAwait(false);
    });
}
