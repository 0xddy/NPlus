namespace NetPress.Plugins.LoginGuard.Data;

/// <summary>登录与活跃采样流水行。</summary>
internal sealed class LoginEventRow
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public string EventType { get; set; } = LoginGuardIds.EventTypes.Sample;
    public string AuthMethod { get; set; } = LoginGuardIds.AuthMethods.Cookie;
    public string Ip { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public string UaFamily { get; set; } = "";
    public string CountryCode { get; set; } = "";
    public string CountryName { get; set; } = "";
    public string Province { get; set; } = "";
    public string City { get; set; } = "";
    public string District { get; set; } = "";
    public string Isp { get; set; } = "";
    public int? Asn { get; set; }
    public string AsnOrg { get; set; } = "";
    public string NetworkType { get; set; } = LoginGuardIds.NetworkTypes.Unknown;
    public string RegionKey { get; set; } = "";
    public string ProvinceKey { get; set; } = "";
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public DateTime OccurredAt { get; set; }
}

/// <summary>每用户一行风险汇总画像（带乐观并发 version 防止后台旧重算覆盖人工核查）。</summary>
internal sealed class RiskProfileRow
{
    public long UserId { get; set; }
    public long Version { get; set; } = 1;
    public int RiskScore { get; set; }
    public string RiskLevel { get; set; } = LoginGuardIds.RiskLevels.Normal;
    public string SummaryReason { get; set; } = "";
    public string EvidenceJson { get; set; } = "{}";
    public string HomeRegion { get; set; } = "";
    public int RecentRegions { get; set; }
    public int RecentProvinces { get; set; }
    public int RecentDevices { get; set; }
    public int RecentConcurrentHits { get; set; }
    public string LastIp { get; set; } = "";
    public string LastRegion { get; set; } = "";
    public DateTime? LastActiveAt { get; set; }
    public DateTime? RiskResetAt { get; set; }
    public bool IsWhitelisted { get; set; }
    public string ReviewNote { get; set; } = "";
    public long? ReviewedBy { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public DateTime? AlertedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>管理员人工研判与处置留痕行。</summary>
internal sealed class ReviewLogRow
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public string Action { get; set; } = "";
    public int ScoreSnapshot { get; set; }
    public string ReasonSnapshot { get; set; } = "";
    public DateTime? LockUntil { get; set; }
    public bool IsPermanent { get; set; }
    public string Note { get; set; } = "";
    public long OperatorId { get; set; }
    public string OperatorName { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}
