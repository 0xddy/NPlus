namespace NetPress.Plugins.LoginGuard.Geo;

/// <summary>三个独立 MMDB 槽位枚举。</summary>
internal enum MmdbSlotKind
{
    GlobalCity = 0,
    CnPrecision = 1,
    Asn = 2,
}

/// <summary>标准化 IP 定位融合结果。</summary>
internal sealed record GeoLocation
{
    public static readonly GeoLocation Empty = new();

    public string CountryCode { get; init; } = "";
    public string CountryName { get; init; } = "";
    public string Province { get; init; } = "";
    public string City { get; init; } = "";
    public string District { get; init; } = "";
    public string Isp { get; init; } = "";
    public int? Asn { get; init; }
    public string AsnOrg { get; init; } = "";
    public string NetworkType { get; init; } = LoginGuardIds.NetworkTypes.Unknown;
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public string RegionKey { get; init; } = "";
    public string ProvinceKey { get; init; } = "";

    public string DisplayRegion()
    {
        if (string.Equals(CountryCode, "CN", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(Province) && !string.IsNullOrEmpty(City) && !string.Equals(Province, City, StringComparison.Ordinal))
            {
                return string.IsNullOrEmpty(District) ? $"{Province}·{City}" : $"{Province}·{City}·{District}";
            }

            if (!string.IsNullOrEmpty(Province))
            {
                return string.IsNullOrEmpty(District) ? Province : $"{Province}·{District}";
            }

            return "中国";
        }

        var parts = new List<string>(3);
        if (!string.IsNullOrEmpty(CountryName)) parts.Add(CountryName);
        else if (!string.IsNullOrEmpty(CountryCode)) parts.Add(CountryCode);
        if (!string.IsNullOrEmpty(Province) && !parts.Any(p => string.Equals(p, Province, StringComparison.OrdinalIgnoreCase))) parts.Add(Province);
        if (!string.IsNullOrEmpty(City) && !parts.Any(p => string.Equals(p, City, StringComparison.OrdinalIgnoreCase))) parts.Add(City);
        return parts.Count == 0 ? "未知" : string.Join("·", parts);
    }
}

/// <summary>单个槽位的原始解析结果。</summary>
internal sealed record SlotLookupRecord
{
    public bool Hit { get; init; }
    public bool IsMainlandChina { get; init; }
    public string CountryCode { get; init; } = "";
    public string CountryName { get; init; } = "";
    public string Province { get; init; } = "";
    public string City { get; init; } = "";
    public string District { get; init; } = "";
    public string Isp { get; init; } = "";
    public string RawNetworkType { get; init; } = "";
    public int? Asn { get; init; }
    public string AsnOrg { get; init; } = "";
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
}

/// <summary>单个槽位运行态状态快照（供后台展示与诊断）。</summary>
internal sealed record MmdbSlotStatus(
    string Slot,
    bool Enabled,
    string Mode,
    string Format,
    bool Loaded,
    string EffectivePath,
    string ExternalPath,
    string ManagedFileName,
    string RemoteUrl,
    string DefaultRemoteUrl,
    bool AutoUpdate,
    int UpdateIntervalDays,
    DateTimeOffset? LastSyncAt,
    string LastSyncStatus,
    string LastSyncMessage,
    string DatabaseType,
    int IpVersion,
    DateTimeOffset? BuildDate,
    long? FileSizeBytes,
    DateTimeOffset? LoadedAt,
    string SampleCheckSummary,
    string? LastError);

/// <summary>后台 IP 诊断沙盒返回结果。</summary>
internal sealed record IpLookupDiagnostics(
    string QueryIp,
    GeoLocation Merged,
    string DisplayRegion,
    SlotLookupRecord GlobalCity,
    SlotLookupRecord CnPrecision,
    SlotLookupRecord Asn);
