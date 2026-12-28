using System.Text.Json.Serialization;

namespace NetPress.Plugins.LoginGuard.Risk;

/// <summary>单条对比证据对（供后台左右高亮对照）。</summary>
internal sealed class RiskEvidencePair
{
    public long LeftEventId { get; set; }
    public long RightEventId { get; set; }
    public int GapMinutes { get; set; }
    public int? DistanceKm { get; set; }
    public string LeftLabel { get; set; } = "";
    public string RightLabel { get; set; } = "";
}

/// <summary>单个风险维度的得分明细与证据。</summary>
internal sealed class RiskDimensionEvidence
{
    public string Key { get; set; } = "";
    public string Title { get; set; } = "";
    public int Score { get; set; }
    public int MaxScore { get; set; }
    public string Summary { get; set; } = "";
    public List<RiskEvidencePair> EvidencePairs { get; set; } = [];
}

/// <summary>持久化在 profiles.evidence_json 中的完整证据链文档。</summary>
internal sealed class RiskEvidenceDocument
{
    public DateTime EvaluatedAt { get; set; }
    public DateTime WindowStart { get; set; }
    public DateTime WindowEnd { get; set; }
    public int TotalScore { get; set; }
    public bool GeoSuspendedByProxyWarning { get; set; }
    public List<RiskDimensionEvidence> Dimensions { get; set; } = [];
}

/// <summary>五维评分引擎的纯函数计算输出。</summary>
internal sealed record RiskEvaluationOutput(
    int Score,
    string Level,
    string SummaryReason,
    RiskEvidenceDocument Evidence,
    string HomeRegion,
    int RecentRegions,
    int RecentProvinces,
    int RecentDevices,
    int RecentConcurrentHits,
    string LastIp,
    string LastRegion,
    DateTime? LastActiveAt);

/// <summary>由 events 实时聚合的单用户设备矩阵行。</summary>
internal sealed class DeviceMatrixItem
{
    public string DeviceId { get; set; } = "";
    public string AuthMethod { get; set; } = "";
    public string UaFamily { get; set; } = "";
    public DateTime FirstSeenAt { get; set; }
    public DateTime LastSeenAt { get; set; }
    public string LastIp { get; set; } = "";
    public string LastRegion { get; set; } = "";
    public List<string> Regions { get; set; } = [];
    public int DistinctIpCount { get; set; }
    public bool HasHostingIp { get; set; }
    public int EventCount { get; set; }
}

/// <summary>由 events 实时聚合的单用户地域分布行。</summary>
internal sealed class RegionBreakdownItem
{
    public string Region { get; set; } = "";
    public string ProvinceKey { get; set; } = "";
    public int EventCount { get; set; }
    public int LoginCount { get; set; }
    public int DeviceCount { get; set; }
    public bool HasHosting { get; set; }
    public bool HasMobile { get; set; }
    public DateTime LastSeenAt { get; set; }
}

/// <summary>按需重算任务负载。</summary>
internal sealed class EvaluateUserJobPayload
{
    [JsonPropertyName("userId")]
    public long UserId { get; set; }
}
