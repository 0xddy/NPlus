using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetPress.Plugins.Dbo.Admin;
using NetPress.Plugins.Dbo.Browser;
using NetPress.Plugins.Dbo.Cleanup;
using NetPress.Plugins.Dbo.Engine;
using NetPress.Plugins.Dbo.Sql;
using NetPress.Plugins.Dbo.Transfer;

namespace NetPress.Plugins.Dbo.Settings;

/// <summary>System.Text.Json 源生成上下文（覆盖全部配置与 API DTO，零运行时反射缓存）。</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(DboSettings))]
[JsonSerializable(typeof(DboErrorResponse))]
[JsonSerializable(typeof(MaintenanceExecuteRequest))]
[JsonSerializable(typeof(SearchRebuildDto))]
[JsonSerializable(typeof(CacheInvalidateResponse))]
[JsonSerializable(typeof(OverviewResponse))]
[JsonSerializable(typeof(CleanupScanReport))]
[JsonSerializable(typeof(CleanupExecuteRequest))]
[JsonSerializable(typeof(CleanupExecuteResult))]
[JsonSerializable(typeof(List<CleanupItemResult>))]
[JsonSerializable(typeof(OrphanPluginCleanupRequest))]
[JsonSerializable(typeof(OrphanPluginCleanupResult))]
[JsonSerializable(typeof(IReadOnlyList<StaleDraftPreviewItem>))]
[JsonSerializable(typeof(IReadOnlyList<CleanupRunSummaryDto>))]
[JsonSerializable(typeof(MaintenanceExecutionResult))]
[JsonSerializable(typeof(ObjectsListResponse))]
[JsonSerializable(typeof(DbTableSchema))]
[JsonSerializable(typeof(CreateTableRequest))]
[JsonSerializable(typeof(ColumnMutationRequest))]
[JsonSerializable(typeof(CreateIndexRequest))]
[JsonSerializable(typeof(RenameTableRequest))]
[JsonSerializable(typeof(CopyTableRequest))]
[JsonSerializable(typeof(TruncateTableRequest))]
[JsonSerializable(typeof(DropTableRequest))]
[JsonSerializable(typeof(SaveViewRequest))]
[JsonSerializable(typeof(DdlActionResult))]
[JsonSerializable(typeof(RowQueryRequest))]
[JsonSerializable(typeof(RowQueryResponse))]
[JsonSerializable(typeof(RowGetRequest))]
[JsonSerializable(typeof(RowEntryDto))]
[JsonSerializable(typeof(RowBlobRequest))]
[JsonSerializable(typeof(RowInsertRequest))]
[JsonSerializable(typeof(RowUpdateRequest))]
[JsonSerializable(typeof(RowDeleteRequest))]
[JsonSerializable(typeof(RowMutateResult))]
[JsonSerializable(typeof(DatabaseSearchRequest))]
[JsonSerializable(typeof(DatabaseSearchResponse))]
[JsonSerializable(typeof(SqlExecuteRequest))]
[JsonSerializable(typeof(SqlExecuteResponse))]
[JsonSerializable(typeof(SqlCompletionCatalog))]
[JsonSerializable(typeof(SqlAuditDetail))]
[JsonSerializable(typeof(IReadOnlyList<SqlTemplateItem>))]
[JsonSerializable(typeof(IReadOnlyList<SavedQueryDto>))]
[JsonSerializable(typeof(SavedQueryDto))]
[JsonSerializable(typeof(SaveQueryRequest))]
[JsonSerializable(typeof(SqlExportRequest))]
[JsonSerializable(typeof(TableExportRequest))]
[JsonSerializable(typeof(SqlImportResult))]
[JsonSerializable(typeof(TabularPreviewResponse))]
[JsonSerializable(typeof(TabularImportOptions))]
[JsonSerializable(typeof(List<TabularColumnMapping>))]
[JsonSerializable(typeof(TabularImportResult))]
internal sealed partial class DboJsonContext : JsonSerializerContext
{
    private static readonly JsonWriterOptions RelaxedWriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        MaxDepth = 64,
    };

    internal static DboJsonContext Relaxed => RelaxedHolder.Instance;

    internal static string SerializeElement(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Undefined)
        {
            return "null";
        }

        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, RelaxedWriterOptions))
        {
            element.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static class RelaxedHolder
    {
        internal static readonly DboJsonContext Instance = new(new JsonSerializerOptions(Default.Options)
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }
}
