using System.Globalization;
using System.Net;
using MaxMind.Db;

namespace NetPress.Plugins.LoginGuard.Geo;

/// <summary>
/// 显式 MMDB 格式解析适配器：支持 GeoLite2-City、GeoCN（含 uint32 与字符串 division_code 及明文变体）、
/// 纯真扁平 MMDB 与 GeoLite2-ASN，并提供样本探测辅助校验。
/// </summary>
internal static class MmdbSchemaAdapter
{
    private static readonly IPAddress[] ProbeIpv4Addresses =
    [
        IPAddress.Parse("223.5.5.5"),
        IPAddress.Parse("114.114.114.114"),
        IPAddress.Parse("8.8.8.8"),
        IPAddress.Parse("1.1.1.1"),
    ];

    private static readonly IPAddress[] ProbeIpv6Addresses =
    [
        IPAddress.Parse("2400:3200::1"),
        IPAddress.Parse("2001:4860:4860::8888"),
    ];

    public static SlotLookupRecord Parse(string format, Dictionary<string, object>? raw)
    {
        if (raw is null || raw.Count == 0)
        {
            return new SlotLookupRecord { Hit = false };
        }

        return format switch
        {
            LoginGuardIds.MmdbFormats.GeoIp2City => ParseGeoIp2City(raw),
            LoginGuardIds.MmdbFormats.GeoCn => ParseGeoCn(raw),
            LoginGuardIds.MmdbFormats.FlatCn => ParseFlatCn(raw),
            LoginGuardIds.MmdbFormats.GeoIp2Asn => ParseGeoIp2Asn(raw),
            _ => new SlotLookupRecord { Hit = false },
        };
    }

    public static (string Summary, bool FormatMismatch) ProbeSampleCompatibility(Reader reader, string format)
    {
        var v4Hits = 0;
        var v6Hits = 0;
        var validParsed = 0;

        foreach (var ip in ProbeIpv4Addresses)
        {
            var raw = reader.Find<Dictionary<string, object>>(ip);
            if (raw is null) continue;
            v4Hits++;
            if (Parse(format, raw).Hit) validParsed++;
        }

        if (reader.Metadata.IPVersion >= 6)
        {
            foreach (var ip in ProbeIpv6Addresses)
            {
                try
                {
                    var raw = reader.Find<Dictionary<string, object>>(ip);
                    if (raw is null) continue;
                    v6Hits++;
                    if (Parse(format, raw).Hit) validParsed++;
                }
                catch
                {
                    // 部分仅 IPv4 声明不严谨的第三方库在查询 IPv6 时忽略即可。
                }
            }
        }

        if (v4Hits + v6Hits == 0)
        {
            return ("样本未命中（可能是局部库或自定义网段库）", false);
        }

        if (validParsed == 0)
        {
            return ($"样本命中 {v4Hits + v6Hits} 条但未匹配所选格式 {format}，请核对槽位格式设置", true);
        }

        return ($"IPv4 命中 {v4Hits}/{ProbeIpv4Addresses.Length}，IPv6 命中 {v6Hits}/{ProbeIpv6Addresses.Length}，格式校验通过", false);
    }

    private static SlotLookupRecord ParseGeoIp2City(Dictionary<string, object> raw)
    {
        var countryDict = GetDict(raw, "country") ?? GetDict(raw, "registered_country");
        var iso = GetString(countryDict, "iso_code").ToUpperInvariant();
        var countryName = GetLocalizedName(countryDict);

        var province = "";
        if (raw.TryGetValue("subdivisions", out var subObj) && subObj is IList<object> subs && subs.Count > 0 && subs[0] is IDictionary<string, object> sub0)
        {
            province = GetLocalizedName(sub0);
        }

        var cityDict = GetDict(raw, "city");
        var city = GetLocalizedName(cityDict);

        var locDict = GetDict(raw, "location");
        var lat = GetDouble(locDict, "latitude");
        var lon = GetDouble(locDict, "longitude");

        var isMainland = string.Equals(iso, "CN", StringComparison.OrdinalIgnoreCase);
        if (isMainland)
        {
            province = CnDivisionTable.NormalizeProvinceName(province);
            city = CnDivisionTable.NormalizeCityName(city);
            if (string.IsNullOrEmpty(countryName)) countryName = "中国";
        }

        var hit = iso.Length > 0 || countryName.Length > 0 || province.Length > 0 || city.Length > 0;
        return new SlotLookupRecord
        {
            Hit = hit,
            IsMainlandChina = isMainland,
            CountryCode = iso,
            CountryName = countryName,
            Province = province,
            City = city,
            Latitude = lat,
            Longitude = lon,
        };
    }

    private static SlotLookupRecord ParseGeoCn(Dictionary<string, object> raw)
    {
        var isp = GetString(raw, "isp");
        var netType = GetString(raw, "type");
        if (netType.Length == 0) netType = GetString(raw, "net");
        if (netType.Length == 0) netType = GetString(raw, "net_type");

        var province = CnDivisionTable.NormalizeProvinceName(GetString(raw, "province"));
        var city = CnDivisionTable.NormalizeCityName(GetString(raw, "city"));
        var district = GetString(raw, "districts");
        if (district.Length == 0) district = GetString(raw, "district");

        double? lat = null;
        double? lon = null;
        var isMainland = false;

        if (raw.TryGetValue("division_code", out var rawCode) && CnDivisionTable.Instance.TryResolveCode(rawCode, out var resolved))
        {
            isMainland = true;
            if (province.Length == 0) province = resolved.Province;
            if (city.Length == 0) city = resolved.City;
            if (district.Length == 0) district = resolved.District;
            lat = resolved.Latitude;
            lon = resolved.Longitude;
        }
        else if (province.Length > 0 && CnDivisionTable.Instance.IsMainlandProvince(province))
        {
            isMainland = true;
            if (CnDivisionTable.Instance.TryGetCoordinates(province, city, out var cLat, out var cLon))
            {
                lat = cLat;
                lon = cLon;
            }
        }

        if (!isMainland)
        {
            return new SlotLookupRecord { Hit = false };
        }

        return new SlotLookupRecord
        {
            Hit = true,
            IsMainlandChina = true,
            CountryCode = "CN",
            CountryName = "中国",
            Province = province,
            City = city,
            District = district,
            Isp = isp,
            RawNetworkType = netType,
            Latitude = lat,
            Longitude = lon,
        };
    }

    private static SlotLookupRecord ParseFlatCn(Dictionary<string, object> raw)
    {
        var countryCode = GetString(raw, "country_code").ToUpperInvariant();
        var country = GetString(raw, "country");
        var province = GetString(raw, "province");
        var city = GetString(raw, "city");
        var district = GetString(raw, "district");
        if (district.Length == 0) district = GetString(raw, "districts");
        var isp = GetString(raw, "isp");
        var netType = GetString(raw, "net_type");
        if (netType.Length == 0) netType = GetString(raw, "type");
        var lat = GetDouble(raw, "latitude");
        var lon = GetDouble(raw, "longitude");

        var isMainland = false;
        var explicitNonCn = countryCode.Length > 0 && !string.Equals(countryCode, "CN", StringComparison.OrdinalIgnoreCase);
        var normProv = CnDivisionTable.NormalizeProvinceName(province);

        if (!explicitNonCn
            && normProv.Length > 0
            && CnDivisionTable.Instance.IsMainlandProvince(normProv)
            && (countryCode.Length == 0
                || string.Equals(countryCode, "CN", StringComparison.OrdinalIgnoreCase)
                || string.Equals(country, "中国", StringComparison.Ordinal)))
        {
            isMainland = true;
            countryCode = "CN";
            country = "中国";
            province = normProv;
            city = CnDivisionTable.NormalizeCityName(city);
            if (lat is null || lon is null)
            {
                if (CnDivisionTable.Instance.TryGetCoordinates(province, city, out var cLat, out var cLon))
                {
                    lat = cLat;
                    lon = cLon;
                }
            }
        }

        var hit = countryCode.Length > 0 || country.Length > 0 || province.Length > 0 || city.Length > 0;
        return new SlotLookupRecord
        {
            Hit = hit,
            IsMainlandChina = isMainland,
            CountryCode = countryCode,
            CountryName = country,
            Province = province,
            City = city,
            District = district,
            Isp = isp,
            RawNetworkType = netType,
            Latitude = lat,
            Longitude = lon,
        };
    }

    private static SlotLookupRecord ParseGeoIp2Asn(Dictionary<string, object> raw)
    {
        var asn = GetInt(raw, "autonomous_system_number");
        var org = GetString(raw, "autonomous_system_organization");

        // 顺带兼容类似 "AS13335" 的简洁 ASN 字段。
        if (asn is null && raw.TryGetValue("asn", out var rawAsn))
        {
            asn = ParseAsnValue(rawAsn);
        }

        if (org.Length == 0)
        {
            org = GetString(raw, "as_name");
        }

        return new SlotLookupRecord
        {
            Hit = asn is not null || org.Length > 0,
            Asn = asn,
            AsnOrg = org,
        };
    }

    private static IDictionary<string, object>? GetDict(IDictionary<string, object>? parent, string key) =>
        parent is not null && parent.TryGetValue(key, out var val) && val is IDictionary<string, object> dict
            ? dict
            : null;

    private static string GetLocalizedName(IDictionary<string, object>? node)
    {
        var names = GetDict(node, "names");
        if (names is null) return "";
        var zh = GetString(names, "zh-CN");
        if (zh.Length > 0) return zh;
        var en = GetString(names, "en");
        if (en.Length > 0) return en;
        foreach (var value in names.Values)
        {
            if (value is string s && !string.IsNullOrWhiteSpace(s))
            {
                return s.Trim();
            }
        }

        return "";
    }

    private static string GetString(IDictionary<string, object>? dict, string key) =>
        dict is not null && dict.TryGetValue(key, out var val) && val is string s
            ? s.Trim()
            : "";

    private static double? GetDouble(IDictionary<string, object>? dict, string key)
    {
        if (dict is null || !dict.TryGetValue(key, out var val) || val is null) return null;
        return val switch
        {
            double d when double.IsFinite(d) => d,
            float f when float.IsFinite(f) => f,
            decimal m => (double)m,
            int i => i,
            long l => l,
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed) => parsed,
            _ => null,
        };
    }

    private static int? GetInt(IDictionary<string, object>? dict, string key)
    {
        if (dict is null || !dict.TryGetValue(key, out var val) || val is null) return null;
        return ParseAsnValue(val);
    }

    private static int? ParseAsnValue(object val) => val switch
    {
        int i when i > 0 => i,
        uint u when u is > 0 and <= int.MaxValue => (int)u,
        long l when l is > 0 and <= int.MaxValue => (int)l,
        ulong ul when ul is > 0 and <= int.MaxValue => (int)ul,
        string s => ParseAsnString(s),
        _ => null,
    };

    private static int? ParseAsnString(string raw)
    {
        var span = raw.AsSpan().Trim();
        if (span.StartsWith("AS", StringComparison.OrdinalIgnoreCase))
        {
            span = span[2..];
        }

        return int.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : null;
    }
}
