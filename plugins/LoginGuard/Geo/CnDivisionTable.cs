using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetPress.Plugins.LoginGuard.Geo;

/// <summary>中国大陆 GB/T 2260 精简行政区划码表与地级市中心坐标表。</summary>
internal sealed class CnDivisionTable
{
    private readonly FrozenDictionary<string, ProvinceEntry> _provincesByCode;
    private readonly FrozenDictionary<string, CityEntry> _citiesByCode;
    private readonly FrozenDictionary<string, string> _districtsByCode;
    private readonly FrozenDictionary<string, (double Lat, double Lon)> _coordsByCityName;
    private readonly FrozenDictionary<string, (double Lat, double Lon)> _coordsByProvinceName;
    private readonly FrozenSet<string> _mainlandProvinceNames;

    public static CnDivisionTable Instance { get; } = LoadEmbedded();

    private CnDivisionTable(DivisionResource data)
    {
        var provinces = new Dictionary<string, ProvinceEntry>(StringComparer.Ordinal);
        var coordsByProvince = new Dictionary<string, (double, double)>(StringComparer.Ordinal);
        var mainlandNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (code, entry) in data.Provinces)
        {
            var normalizedName = NormalizeProvinceName(entry.Name);
            var item = new ProvinceEntry(normalizedName, entry.Municipality, entry.Lat, entry.Lon);
            provinces[code] = item;
            coordsByProvince[normalizedName] = (entry.Lat, entry.Lon);
            mainlandNames.Add(normalizedName);
        }

        var cities = new Dictionary<string, CityEntry>(StringComparer.Ordinal);
        var coordsByCity = new Dictionary<string, (double, double)>(StringComparer.Ordinal);

        foreach (var (code, entry) in data.Cities)
        {
            var normalizedCity = NormalizeCityName(entry.Name);
            cities[code] = new CityEntry(normalizedCity, entry.Lat, entry.Lon);
            coordsByCity.TryAdd(normalizedCity, (entry.Lat, entry.Lon));
        }

        _provincesByCode = provinces.ToFrozenDictionary(StringComparer.Ordinal);
        _citiesByCode = cities.ToFrozenDictionary(StringComparer.Ordinal);
        _districtsByCode = data.Districts.ToFrozenDictionary(StringComparer.Ordinal);
        _coordsByCityName = coordsByCity.ToFrozenDictionary(StringComparer.Ordinal);
        _coordsByProvinceName = coordsByProvince.ToFrozenDictionary(StringComparer.Ordinal);
        _mainlandProvinceNames = mainlandNames.ToFrozenSet(StringComparer.Ordinal);
    }

    public bool TryResolveCode(object? rawCode, out ResolvedCnDivision result)
    {
        result = default;
        if (!TryFormatSixDigitCode(rawCode, out var code))
        {
            return false;
        }

        var provCode = code[..2];
        if (!_provincesByCode.TryGetValue(provCode, out var prov))
        {
            return false;
        }

        var cityCode = code[..4];
        string city;
        double lat;
        double lon;

        if (prov.Municipality)
        {
            city = prov.Name;
            lat = prov.Lat;
            lon = prov.Lon;
        }
        else if (code.EndsWith("0000", StringComparison.Ordinal))
        {
            city = "";
            lat = prov.Lat;
            lon = prov.Lon;
        }
        else if (_citiesByCode.TryGetValue(cityCode, out var cityEntry))
        {
            city = cityEntry.Name;
            lat = cityEntry.Lat;
            lon = cityEntry.Lon;
        }
        else
        {
            city = "";
            lat = prov.Lat;
            lon = prov.Lon;
        }

        _districtsByCode.TryGetValue(code, out var district);
        result = new ResolvedCnDivision(prov.Name, city, district ?? "", lat, lon);
        return true;
    }

    public bool IsMainlandProvince(string? province)
    {
        if (string.IsNullOrWhiteSpace(province)) return false;
        return _mainlandProvinceNames.Contains(NormalizeProvinceName(province));
    }

    public bool TryGetCoordinates(string? province, string? city, out double lat, out double lon)
    {
        if (!string.IsNullOrWhiteSpace(city))
        {
            var normCity = NormalizeCityName(city);
            if (_coordsByCityName.TryGetValue(normCity, out var c))
            {
                lat = c.Lat;
                lon = c.Lon;
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(province))
        {
            var normProv = NormalizeProvinceName(province);
            if (_coordsByProvinceName.TryGetValue(normProv, out var p))
            {
                lat = p.Lat;
                lon = p.Lon;
                return true;
            }
        }

        lat = 0;
        lon = 0;
        return false;
    }

    /// <summary>兼容 uint32 / int / long / string 类型的 GeoCN division_code。</summary>
    public static bool TryFormatSixDigitCode(object? raw, out string sixDigit)
    {
        sixDigit = "";
        if (raw is null) return false;

        long numeric;
        switch (raw)
        {
            case uint u:
                numeric = u;
                break;
            case int i:
                numeric = i;
                break;
            case long l:
                numeric = l;
                break;
            case ulong ul when ul <= 999_999:
                numeric = (long)ul;
                break;
            case ushort us:
                numeric = us;
                break;
            case string s:
                var trimmed = s.Trim();
                if (trimmed.Length == 0 || !long.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out numeric))
                {
                    return false;
                }
                break;
            default:
                return false;
        }

        if (numeric <= 0 || numeric > 999_999)
        {
            return false;
        }

        // 部分源给出 2 位省码或 4 位市码，按右侧补零到 6 位。
        if (numeric < 100) numeric *= 10_000;
        else if (numeric < 10_000) numeric *= 100;

        sixDigit = numeric.ToString("D6", CultureInfo.InvariantCulture);
        return true;
    }

    public static string NormalizeProvinceName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var s = name.Trim();
        ReadOnlySpan<string> suffixes =
        [
            "壮族自治区", "回族自治区", "维吾尔自治区", "自治区", "特别行政区", "省", "市",
        ];
        foreach (var suffix in suffixes)
        {
            if (s.Length > suffix.Length && s.EndsWith(suffix, StringComparison.Ordinal))
            {
                return s[..^suffix.Length];
            }
        }

        return s;
    }

    public static string NormalizeCityName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var s = name.Trim();
        ReadOnlySpan<string> suffixes =
        [
            "土家族苗族自治州", "藏族羌族自治州", "哈萨克自治州", "朝鲜族自治州", "白族自治州", "回族自治州", "自治州", "地区", "市", "盟",
        ];
        foreach (var suffix in suffixes)
        {
            if (s.Length > suffix.Length && s.EndsWith(suffix, StringComparison.Ordinal))
            {
                return s[..^suffix.Length];
            }
        }

        return s;
    }

    private static CnDivisionTable LoadEmbedded()
    {
        using var stream = typeof(CnDivisionTable).Assembly.GetManifestResourceStream(
            "NetPress.Plugins.LoginGuard.Resources.cn-divisions.json")
            ?? throw new InvalidOperationException("缺少内嵌资源 cn-divisions.json。");
        var data = JsonSerializer.Deserialize(stream, DivisionResourceJsonContext.Default.DivisionResource)
            ?? throw new InvalidOperationException("内嵌资源 cn-divisions.json 解析失败。");
        return new CnDivisionTable(data);
    }

    private readonly record struct ProvinceEntry(string Name, bool Municipality, double Lat, double Lon);
    private readonly record struct CityEntry(string Name, double Lat, double Lon);
}

internal readonly record struct ResolvedCnDivision(string Province, string City, string District, double Latitude, double Longitude);

internal sealed class DivisionResource
{
    [JsonPropertyName("provinces")]
    public Dictionary<string, ProvinceJson> Provinces { get; set; } = [];

    [JsonPropertyName("cities")]
    public Dictionary<string, CityJson> Cities { get; set; } = [];

    [JsonPropertyName("districts")]
    public Dictionary<string, string> Districts { get; set; } = [];
}

internal sealed class ProvinceJson
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("municipality")]
    public bool Municipality { get; set; }

    [JsonPropertyName("lat")]
    public double Lat { get; set; }

    [JsonPropertyName("lon")]
    public double Lon { get; set; }
}

internal sealed class CityJson
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("lat")]
    public double Lat { get; set; }

    [JsonPropertyName("lon")]
    public double Lon { get; set; }
}

[JsonSerializable(typeof(DivisionResource))]
internal sealed partial class DivisionResourceJsonContext : JsonSerializerContext;
