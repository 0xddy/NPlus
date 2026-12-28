using System.Net;
using NetPress.Plugins.LoginGuard.Settings;

namespace NetPress.Plugins.LoginGuard.Geo;

/// <summary>三槽位 MMDB 级联 IP 解析门面。</summary>
internal sealed class IpGeoResolver(LoginGuardSettingsCache settingsCache) : IDisposable
{
    public MmdbSlotHolder GlobalCitySlot { get; } = new(MmdbSlotKind.GlobalCity, LoginGuardIds.MmdbSlots.GlobalCity);
    public MmdbSlotHolder CnPrecisionSlot { get; } = new(MmdbSlotKind.CnPrecision, LoginGuardIds.MmdbSlots.CnPrecision);
    public MmdbSlotHolder AsnSlot { get; } = new(MmdbSlotKind.Asn, LoginGuardIds.MmdbSlots.Asn);

    public MmdbSlotHolder HolderOf(string slot) => slot switch
    {
        LoginGuardIds.MmdbSlots.GlobalCity => GlobalCitySlot,
        LoginGuardIds.MmdbSlots.CnPrecision => CnPrecisionSlot,
        LoginGuardIds.MmdbSlots.Asn => AsnSlot,
        _ => throw new InvalidDataException($"未知的 IP 数据库槽位：{slot}"),
    };

    public GeoLocation Resolve(string? ipText)
    {
        if (!TryParsePublicAddress(ipText, out var address))
        {
            return GeoLocation.Empty;
        }

        return Diagnose(address, ipText!.Trim()).Merged;
    }

    public IpLookupDiagnostics Diagnose(string ipText)
    {
        if (!IPAddress.TryParse(ipText.Trim(), out var parsed))
        {
            throw new InvalidDataException($"无效的 IP 地址：{ipText}");
        }

        if (parsed.IsIPv4MappedToIPv6)
        {
            parsed = parsed.MapToIPv4();
        }

        return Diagnose(parsed, parsed.ToString());
    }

    private IpLookupDiagnostics Diagnose(IPAddress address, string displayIp)
    {
        var globalRec = GlobalCitySlot.Lookup(address);
        var cnRec = CnPrecisionSlot.Lookup(address);
        var asnRec = AsnSlot.Lookup(address);

        var merged = Merge(globalRec, cnRec, asnRec, settingsCache.Current.CustomHostingAsns);
        return new IpLookupDiagnostics(displayIp, merged, merged.DisplayRegion(), globalRec, cnRec, asnRec);
    }

    /// <summary>纯级联融合函数（供单元测试直接验证边界场景）。</summary>
    internal static GeoLocation Merge(
        SlotLookupRecord globalRec,
        SlotLookupRecord cnRec,
        SlotLookupRecord asnRec,
        IReadOnlyList<int>? customHostingAsns)
    {
        string countryCode = "";
        string countryName = "";
        string province = "";
        string city = "";
        string district = "";
        string isp = "";
        string rawNetType = "";
        double? lat = null;
        double? lon = null;

        if (cnRec.Hit && cnRec.IsMainlandChina)
        {
            countryCode = "CN";
            countryName = "中国";
            province = cnRec.Province;
            city = cnRec.City;
            district = cnRec.District;
            isp = cnRec.Isp;
            rawNetType = cnRec.RawNetworkType;

            // 经纬度一致性约束：仅当槽位 1 同样定位到同一省/市时借用其坐标，否则用内置地级市中心坐标。
            if (globalRec.Hit
                && globalRec.IsMainlandChina
                && globalRec.Latitude is not null
                && globalRec.Longitude is not null
                && IsSameCnLocation(province, city, globalRec.Province, globalRec.City))
            {
                lat = globalRec.Latitude;
                lon = globalRec.Longitude;
            }
            else
            {
                lat = cnRec.Latitude;
                lon = cnRec.Longitude;
            }
        }
        else if (globalRec.Hit)
        {
            countryCode = globalRec.CountryCode;
            countryName = globalRec.CountryName;
            province = globalRec.Province;
            city = globalRec.City;
            lat = globalRec.Latitude;
            lon = globalRec.Longitude;

            // 槽位 2 未判定为中国大陆但仍命中海外扁平库时，补充运营商信息。
            if (cnRec.Hit)
            {
                if (isp.Length == 0) isp = cnRec.Isp;
                if (rawNetType.Length == 0) rawNetType = cnRec.RawNetworkType;
            }
        }
        else if (cnRec.Hit)
        {
            countryCode = cnRec.CountryCode;
            countryName = cnRec.CountryName;
            province = cnRec.Province;
            city = cnRec.City;
            district = cnRec.District;
            isp = cnRec.Isp;
            rawNetType = cnRec.RawNetworkType;
            lat = cnRec.Latitude;
            lon = cnRec.Longitude;
        }

        var networkType = HostingAsnClassifier.Instance.Classify(
            asnRec.Asn,
            asnRec.AsnOrg,
            isp,
            rawNetType,
            customHostingAsns);

        var (provinceKey, regionKey) = BuildKeys(countryCode, province, city);

        return new GeoLocation
        {
            CountryCode = Truncate(countryCode, 8),
            CountryName = Truncate(countryName, 64),
            Province = Truncate(province, 64),
            City = Truncate(city, 64),
            District = Truncate(district, 64),
            Isp = Truncate(isp, 64),
            Asn = asnRec.Asn,
            AsnOrg = Truncate(asnRec.AsnOrg, 128),
            NetworkType = networkType,
            Latitude = lat,
            Longitude = lon,
            ProvinceKey = Truncate(provinceKey, 64),
            RegionKey = Truncate(regionKey, 128),
        };
    }

    private static bool IsSameCnLocation(string cnProv, string cnCity, string globalProv, string globalCity)
    {
        if (string.IsNullOrEmpty(cnProv) || string.IsNullOrEmpty(globalProv)) return false;
        if (!string.Equals(cnProv, globalProv, StringComparison.Ordinal)) return false;
        if (string.IsNullOrEmpty(cnCity) && string.IsNullOrEmpty(globalCity)) return true;
        return !string.IsNullOrEmpty(cnCity)
            && !string.IsNullOrEmpty(globalCity)
            && string.Equals(cnCity, globalCity, StringComparison.Ordinal);
    }

    private static (string ProvinceKey, string RegionKey) BuildKeys(string countryCode, string province, string city)
    {
        if (string.IsNullOrEmpty(countryCode))
        {
            return ("", "");
        }

        if (string.Equals(countryCode, "CN", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(province))
            {
                return ("", "");
            }

            var provKey = $"CN:{province}";
            var regKey = string.IsNullOrEmpty(city) ? provKey : $"CN:{province}:{city}";
            return (provKey, regKey);
        }

        var cc = countryCode.ToUpperInvariant();
        var sub = !string.IsNullOrEmpty(city) ? city : province;
        var overseasRegion = string.IsNullOrEmpty(sub) ? cc : $"{cc}:{sub}";
        return (cc, overseasRegion);
    }

    private static bool TryParsePublicAddress(string? ipText, out IPAddress address)
    {
        address = IPAddress.None;
        if (string.IsNullOrWhiteSpace(ipText)) return false;
        if (!IPAddress.TryParse(ipText.Trim(), out var parsed)) return false;
        if (parsed.IsIPv4MappedToIPv6) parsed = parsed.MapToIPv4();
        address = parsed;
        return true;
    }

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen];

    public void Dispose()
    {
        GlobalCitySlot.Dispose();
        CnPrecisionSlot.Dispose();
        AsnSlot.Dispose();
    }
}
