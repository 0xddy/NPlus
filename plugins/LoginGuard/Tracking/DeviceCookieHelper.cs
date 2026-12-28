using System.Buffers.Text;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;

namespace NetPress.Plugins.LoginGuard.Tracking;

/// <summary>轻量随机浏览器设备标识 Cookie（np_lg_did）读取、校验与单请求防重签发。</summary>
internal static class DeviceCookieHelper
{
    private const int TokenBytes = 16;
    private const int ExpectedLength = 22;

    public static string GetOrIssue(HttpContext http, bool issueIfMissing)
    {
        if (http.Items.TryGetValue(LoginGuardIds.HttpItemDeviceId, out var cached)
            && cached is string existing
            && IsValidDeviceId(existing))
        {
            return existing;
        }

        if (http.Request.Cookies.TryGetValue(LoginGuardIds.DeviceCookieName, out var raw)
            && IsValidDeviceId(raw))
        {
            http.Items[LoginGuardIds.HttpItemDeviceId] = raw;
            return raw;
        }

        if (!issueIfMissing)
        {
            return "";
        }

        var generated = GenerateDeviceId();
        http.Items[LoginGuardIds.HttpItemDeviceId] = generated;
        if (!http.Response.HasStarted)
        {
            http.Response.Cookies.Append(
                LoginGuardIds.DeviceCookieName,
                generated,
                new CookieOptions
                {
                    HttpOnly = true,
                    SameSite = SameSiteMode.Lax,
                    Path = "/",
                    IsEssential = true,
                    Secure = http.Request.IsHttps,
                    MaxAge = TimeSpan.FromDays(180),
                });
        }

        return generated;
    }

    public static string GenerateDeviceId()
    {
        Span<byte> bytes = stackalloc byte[TokenBytes];
        RandomNumberGenerator.Fill(bytes);
        return Base64Url.EncodeToString(bytes);
    }

    public static bool IsValidDeviceId(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != ExpectedLength)
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            var ok = (c is >= 'A' and <= 'Z')
                || (c is >= 'a' and <= 'z')
                || (c is >= '0' and <= '9')
                || c is '-' or '_';
            if (!ok) return false;
        }

        return true;
    }
}
