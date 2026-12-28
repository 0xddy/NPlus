using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetPress.Plugins.LoginGuard.Geo;

/// <summary>基于内置与自定义 ASN 清单、组织关键字及 MMDB 网络类型推断网络属性。</summary>
internal sealed class HostingAsnClassifier
{
    private readonly FrozenSet<int> _builtInHostingAsns;
    private readonly string[] _hostingKeywords;

    public static HostingAsnClassifier Instance { get; } = LoadEmbedded();

    private HostingAsnClassifier(HostingResource data)
    {
        _builtInHostingAsns = data.Asns.ToFrozenSet();
        _hostingKeywords = [.. data.Keywords.Where(static k => !string.IsNullOrWhiteSpace(k)).Select(static k => k.Trim())];
    }

    public string Classify(int? asn, string? asnOrg, string? isp, string? rawNetworkType, IReadOnlyList<int>? customHostingAsns)
    {
        if (asn is { } number)
        {
            if (_builtInHostingAsns.Contains(number))
            {
                return LoginGuardIds.NetworkTypes.Hosting;
            }

            if (customHostingAsns is { Count: > 0 })
            {
                for (var i = 0; i < customHostingAsns.Count; i++)
                {
                    if (customHostingAsns[i] == number)
                    {
                        return LoginGuardIds.NetworkTypes.Hosting;
                    }
                }
            }
        }

        if (ContainsHostingKeyword(asnOrg) || ContainsHostingKeyword(isp) || ContainsHostingKeyword(rawNetworkType))
        {
            return LoginGuardIds.NetworkTypes.Hosting;
        }

        var net = rawNetworkType?.Trim() ?? "";
        if (net.Length > 0)
        {
            if (net.Contains("mobile", StringComparison.OrdinalIgnoreCase)
                || net.Contains("cellular", StringComparison.OrdinalIgnoreCase)
                || net.Contains("基站", StringComparison.Ordinal)
                || net.Contains("移动网络", StringComparison.Ordinal)
                || net.Contains("蜂窝", StringComparison.Ordinal))
            {
                return LoginGuardIds.NetworkTypes.Mobile;
            }

            if (net.Contains("residential", StringComparison.OrdinalIgnoreCase)
                || net.Contains("broadband", StringComparison.OrdinalIgnoreCase)
                || net.Contains("家宽", StringComparison.Ordinal)
                || net.Contains("宽带", StringComparison.Ordinal)
                || net.Contains("固网", StringComparison.Ordinal))
            {
                return LoginGuardIds.NetworkTypes.Residential;
            }
        }

        // 注意：GeoCN IPv4 仅有 isp（如「电信」「移动」），不能把「移动」ISP 粗暴等同于移动基站。
        // 明确固网宽带描述才归为 residential，其余保留 unknown。
        if (!string.IsNullOrWhiteSpace(isp)
            && (isp.Contains("宽带", StringComparison.Ordinal)
                || isp.Contains("家宽", StringComparison.Ordinal)
                || isp.Contains("长城", StringComparison.Ordinal)
                || isp.Contains("鹏博士", StringComparison.Ordinal)))
        {
            return LoginGuardIds.NetworkTypes.Residential;
        }

        return LoginGuardIds.NetworkTypes.Unknown;
    }

    private bool ContainsHostingKeyword(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var keyword in _hostingKeywords)
        {
            if (text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static HostingAsnClassifier LoadEmbedded()
    {
        using var stream = typeof(HostingAsnClassifier).Assembly.GetManifestResourceStream(
            "NetPress.Plugins.LoginGuard.Resources.hosting-asns.json")
            ?? throw new InvalidOperationException("缺少内嵌资源 hosting-asns.json。");
        var data = JsonSerializer.Deserialize(stream, HostingResourceJsonContext.Default.HostingResource)
            ?? throw new InvalidOperationException("内嵌资源 hosting-asns.json 解析失败。");
        return new HostingAsnClassifier(data);
    }
}

internal sealed class HostingResource
{
    [JsonPropertyName("asns")]
    public List<int> Asns { get; set; } = [];

    [JsonPropertyName("keywords")]
    public List<string> Keywords { get; set; } = [];
}

[JsonSerializable(typeof(HostingResource))]
internal sealed partial class HostingResourceJsonContext : JsonSerializerContext;
