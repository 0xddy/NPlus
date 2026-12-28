using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using NetPress.Plugins.LoginGuard.Settings;
using NetPress.Users;

namespace NetPress.Plugins.LoginGuard.Tracking;

/// <summary>
/// 零阻塞分析钩子接入层：仅在主线程做纯内存提取、固定窗口去重与 TryWrite 入队，绝不执行任何 DB/网络/磁盘 I/O。
/// </summary>
internal sealed class ActivityCollector(
    ActivityIngestionQueue queue,
    ActivityDeduplicator deduplicator,
    LoginGuardSettingsCache settingsCache,
    IHttpContextAccessor httpContextAccessor,
    TimeProvider clock,
    ILogger<ActivityCollector> logger)
{
    public void CaptureSignIn(UserSignedIn args)
    {
        try
        {
            if (!settingsCache.IsInitialized)
            {
                return;
            }

            var settings = settingsCache.Current;
            if (!settings.Enabled || args.UserId <= 0)
            {
                return;
            }

            var http = httpContextAccessor.HttpContext;
            var ip = NormalizeIp(args.Ip) ?? NormalizeIp(http?.Connection.RemoteIpAddress) ?? "";
            var ua = Truncate(http?.Request.Headers.UserAgent.ToString() ?? "", 512);
            var isToken = string.Equals(args.Method, SignInMethods.Token, StringComparison.OrdinalIgnoreCase)
                || (http is not null && IsTokenAuthenticated(http));
            var authMethod = isToken ? LoginGuardIds.AuthMethods.Token : LoginGuardIds.AuthMethods.Cookie;

            var deviceId = isToken
                ? BuildApiDeviceId(ua)
                : (http is not null ? DeviceCookieHelper.GetOrIssue(http, issueIfMissing: true) : "");

            var item = new CapturedActivity(
                args.UserId,
                LoginGuardIds.EventTypes.Login,
                authMethod,
                Truncate(ip, 45),
                Truncate(deviceId, 64),
                ua,
                clock.GetUtcNow().UtcDateTime);

            queue.TryEnqueue(in item);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Login Guard 捕获登录事件失败，已跳过且不影响主登录流程。");
        }
    }

    public void CaptureAuthenticatedRequest(HttpContext http)
    {
        try
        {
            if (!settingsCache.IsInitialized)
            {
                return;
            }

            var settings = settingsCache.Current;
            if (!settings.Enabled
                || http.User.Identity?.IsAuthenticated != true
                || ShouldSkipPath(http.Request.Path))
            {
                return;
            }

            var userId = http.User.GetUserId();
            if (userId is not > 0)
            {
                return;
            }

            var ip = NormalizeIp(http.Connection.RemoteIpAddress) ?? "";
            var ua = Truncate(http.Request.Headers.UserAgent.ToString(), 512);
            var isToken = IsTokenAuthenticated(http);
            var authMethod = isToken ? LoginGuardIds.AuthMethods.Token : LoginGuardIds.AuthMethods.Cookie;
            var deviceId = isToken
                ? BuildApiDeviceId(ua)
                : DeviceCookieHelper.GetOrIssue(http, issueIfMissing: true);

            var nowUtc = clock.GetUtcNow().UtcDateTime;
            var interval = TimeSpan.FromMinutes(Math.Clamp(settings.SampleIntervalMinutes, 5, 60));
            if (!deduplicator.TryAcquire(userId.Value, deviceId, ip, nowUtc, interval))
            {
                return;
            }

            var item = new CapturedActivity(
                userId.Value,
                LoginGuardIds.EventTypes.Sample,
                authMethod,
                Truncate(ip, 45),
                Truncate(deviceId, 64),
                ua,
                nowUtc);

            queue.TryEnqueue(in item);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Login Guard 捕获请求采样失败，已跳过且不影响主请求流程。");
        }
    }

    internal static bool ShouldSkipPath(PathString path)
    {
        var value = path.Value;
        if (string.IsNullOrEmpty(value)) return false;

        return value.StartsWith("/_plugins/", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("/_themes/", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("/_content/", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("/_framework/", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("/assets/", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("/media/", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("/api/netpress.login-guard/", StringComparison.OrdinalIgnoreCase)
            || value.Equals("/health", StringComparison.OrdinalIgnoreCase)
            || value.Equals("/favicon.ico", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsTokenAuthenticated(HttpContext http) =>
        http.User.HasClaim(static c => c.Type == NetPressClaims.TokenId || c.Type == NetPressClaims.OAuthClientId);

    internal static string BuildApiDeviceId(string ua)
    {
        var family = UserAgentParser.ParseFamily(ua);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(family));
        return "api:" + Convert.ToHexStringLower(hash.AsSpan(0, 6));
    }

    internal static string? NormalizeIp(IPAddress? address)
    {
        if (address is null) return null;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        else if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0)
        {
            address = new IPAddress(address.GetAddressBytes());
        }

        var text = address.ToString();
        return text.Length is > 0 and <= 45 ? text : null;
    }

    internal static string? NormalizeIp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.Contains(',', StringComparison.Ordinal)) return null;
        if (IPAddress.TryParse(trimmed, out var parsed))
        {
            return NormalizeIp(parsed);
        }

        if ((trimmed.Contains('.', StringComparison.Ordinal) || trimmed.StartsWith('['))
            && IPEndPoint.TryParse(trimmed, out var ep))
        {
            return NormalizeIp(ep.Address);
        }

        return null;
    }

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen];
}
