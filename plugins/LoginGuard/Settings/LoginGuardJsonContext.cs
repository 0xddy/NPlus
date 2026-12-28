using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetPress.Plugins.LoginGuard.Admin;
using NetPress.Plugins.LoginGuard.Geo;
using NetPress.Plugins.LoginGuard.Risk;
using NetPress.Plugins.LoginGuard.Tracking;

namespace NetPress.Plugins.LoginGuard.Settings;

/// <summary>Login Guard 全量 System.Text.Json 源生成上下文（覆盖设置、证据链、任务负载与后台 API DTO）。</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(LoginGuardSettings))]
[JsonSerializable(typeof(MmdbSlotConfig))]
[JsonSerializable(typeof(RiskEvidenceDocument))]
[JsonSerializable(typeof(RiskDimensionEvidence))]
[JsonSerializable(typeof(RiskEvidencePair))]
[JsonSerializable(typeof(DeviceMatrixItem))]
[JsonSerializable(typeof(RegionBreakdownItem))]
[JsonSerializable(typeof(EvaluateUserJobPayload))]
[JsonSerializable(typeof(GeoLocation))]
[JsonSerializable(typeof(SlotLookupRecord))]
[JsonSerializable(typeof(MmdbSlotStatus))]
[JsonSerializable(typeof(IpLookupDiagnostics))]
[JsonSerializable(typeof(ProxyHealthStatus))]
[JsonSerializable(typeof(OverviewResponse))]
[JsonSerializable(typeof(RiskQueueItemDto))]
[JsonSerializable(typeof(PagedResponse<RiskQueueItemDto>))]
[JsonSerializable(typeof(UserEvidenceDetailResponse))]
[JsonSerializable(typeof(EventTimelineItemDto))]
[JsonSerializable(typeof(PagedResponse<EventTimelineItemDto>))]
[JsonSerializable(typeof(ReviewLogDto))]
[JsonSerializable(typeof(PagedResponse<ReviewLogDto>))]
[JsonSerializable(typeof(LockUserRequest))]
[JsonSerializable(typeof(UnlockUserRequest))]
[JsonSerializable(typeof(DismissUserRequest))]
[JsonSerializable(typeof(WhitelistUserRequest))]
[JsonSerializable(typeof(SavePolicySettingsRequest))]
[JsonSerializable(typeof(UpdateMmdbSlotRequest))]
[JsonSerializable(typeof(SyncMmdbSlotRequest))]
[JsonSerializable(typeof(SyncMmdbSlotResponse))]
[JsonSerializable(typeof(SyncAllMmdbResponse))]
[JsonSerializable(typeof(MmdbLookupRequest))]
[JsonSerializable(typeof(MmdbLookupResponse))]
[JsonSerializable(typeof(MmdbOverviewResponse))]
[JsonSerializable(typeof(ActionResultResponse))]
[JsonSerializable(typeof(ErrorResponse))]
internal sealed partial class LoginGuardJsonContext : JsonSerializerContext
{
    internal static LoginGuardJsonContext Relaxed => RelaxedHolder.Instance;

    private static class RelaxedHolder
    {
        internal static readonly LoginGuardJsonContext Instance = new(new JsonSerializerOptions(Default.Options)
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }
}
