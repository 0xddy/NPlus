using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetPress.Plugins.CloudMedia.Admin;
using NetPress.Plugins.CloudMedia.S3;
using NetPress.Plugins.CloudMedia.Settings;
using NetPress.Plugins.CloudMedia.Sync;

namespace NetPress.Plugins.CloudMedia.Settings;

/// <summary>全量 System.Text.Json 源生成上下文（零反射缓存，确保 ALC 安全卸载）。</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(CloudMediaSettings))]
[JsonSerializable(typeof(CloudMediaSettingsUpdate))]
[JsonSerializable(typeof(CloudMediaEnvOverrides))]
[JsonSerializable(typeof(S3ProviderPreset))]
[JsonSerializable(typeof(ConnectionTestStep))]
[JsonSerializable(typeof(ConnectionTestResult))]
[JsonSerializable(typeof(SyncBatchJobPayload))]
[JsonSerializable(typeof(SyncRunPayload))]
[JsonSerializable(typeof(ApiErrorResponse))]
[JsonSerializable(typeof(SyncRunDto))]
[JsonSerializable(typeof(SyncErrorDto))]
[JsonSerializable(typeof(CloudObjectDto))]
[JsonSerializable(typeof(OverviewResponse))]
[JsonSerializable(typeof(SettingsResponse))]
[JsonSerializable(typeof(StartSyncRequest))]
[JsonSerializable(typeof(RetryErrorsRequest))]
[JsonSerializable(typeof(RetryErrorsResponse))]
[JsonSerializable(typeof(BucketImportRequest))]
[JsonSerializable(typeof(SingleMediaActionResponse))]
[JsonSerializable(typeof(PagedResult<CloudObjectDto>))]
[JsonSerializable(typeof(PagedResult<SyncErrorDto>))]
[JsonSerializable(typeof(SyncRunsResponse))]
[JsonSerializable(typeof(BucketObjectView))]
[JsonSerializable(typeof(BucketBrowseResponse))]
[JsonSerializable(typeof(ObjectTextPreviewDto))]
internal sealed partial class CloudMediaJsonContext : JsonSerializerContext
{
    internal static CloudMediaJsonContext Relaxed => RelaxedHolder.Instance;

    private static class RelaxedHolder
    {
        internal static readonly CloudMediaJsonContext Instance = new(new JsonSerializerOptions(Default.Options)
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }
}
