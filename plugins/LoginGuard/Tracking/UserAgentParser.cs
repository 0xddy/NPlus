namespace NetPress.Plugins.LoginGuard.Tracking;

/// <summary>轻量无正则 User-Agent 终端家族解析器（提取 OS / 浏览器家族）。</summary>
internal static class UserAgentParser
{
    public static string ParseFamily(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent))
        {
            return "Unknown";
        }

        var ua = userAgent.Length > 512 ? userAgent[..512] : userAgent;

        var os = DetectOs(ua);
        var browser = DetectBrowser(ua);
        if (os == "Unknown" && browser == "Unknown")
        {
            return "Other";
        }

        return $"{os} / {browser}";
    }

    private static string DetectOs(string ua)
    {
        if (Contains(ua, "iPhone") || Contains(ua, "iPad") || Contains(ua, "iPod")) return "iOS";
        if (Contains(ua, "HarmonyOS")) return "HarmonyOS";
        if (Contains(ua, "Android")) return "Android";
        if (Contains(ua, "Windows NT") || Contains(ua, "Win64")) return "Windows";
        if (Contains(ua, "Macintosh") || Contains(ua, "Mac OS X")) return "macOS";
        if (Contains(ua, "CrOS")) return "ChromeOS";
        if (Contains(ua, "Linux")) return "Linux";
        return "Unknown";
    }

    private static string DetectBrowser(string ua)
    {
        if (Contains(ua, "MicroMessenger")) return "WeChat";
        if (Contains(ua, "QQ/")) return "QQ";
        if (Contains(ua, "Edg/") || Contains(ua, "EdgA/") || Contains(ua, "EdgiOS/")) return "Edge";
        if (Contains(ua, "OPR/") || Contains(ua, "Opera")) return "Opera";
        if (Contains(ua, "SamsungBrowser")) return "Samsung";
        if (Contains(ua, "Quark")) return "Quark";
        if (Contains(ua, "UCBrowser")) return "UC";
        if (Contains(ua, "Firefox/") || Contains(ua, "FxiOS/")) return "Firefox";
        if (Contains(ua, "Chrome/") || Contains(ua, "CriOS/")) return "Chrome";
        if (Contains(ua, "Safari/")) return "Safari";
        if (Contains(ua, "curl/") || Contains(ua, "python-") || Contains(ua, "HttpClient") || Contains(ua, "okhttp")) return "HTTP Client";
        return "Unknown";
    }

    private static bool Contains(string haystack, string needle) =>
        haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
}
