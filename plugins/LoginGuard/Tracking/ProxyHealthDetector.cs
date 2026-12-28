using System.Net;
using System.Net.Sockets;

namespace NetPress.Plugins.LoginGuard.Tracking;

/// <summary>反向代理 / 真实客户端 IP 健康状态快照。</summary>
internal sealed record ProxyHealthStatus(
    bool Healthy,
    int SampleCount,
    double PrivateIpRatio,
    int DistinctUsers,
    double TopPublicIpUserRatio,
    string? TopPublicIp,
    string? Warning);

/// <summary>
/// 进程内反代配置自检：维护最近 200 条观测记录，检测大量私网/回环 IP 或多用户共享单一公网出口的典型反代未透传症状。
/// </summary>
internal sealed class ProxyHealthDetector
{
    private const int WindowSize = 200;
    private readonly object _lock = new();
    private readonly (long UserId, string Ip, bool IsPrivate)[] _ring = new (long, string, bool)[WindowSize];
    private int _index;
    private int _count;

    public void Observe(long userId, string ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return;
        var isPrivate = IsPrivateOrLoopback(ip);
        lock (_lock)
        {
            _ring[_index] = (userId, ip, isPrivate);
            _index = (_index + 1) % WindowSize;
            if (_count < WindowSize) _count++;
        }
    }

    public ProxyHealthStatus GetStatus()
    {
        (long UserId, string Ip, bool IsPrivate)[] snapshot;
        lock (_lock)
        {
            if (_count == 0)
            {
                return new ProxyHealthStatus(true, 0, 0, 0, 0, null, null);
            }

            snapshot = new (long, string, bool)[_count];
            Array.Copy(_ring, snapshot, _count);
        }

        var privateCount = 0;
        var users = new HashSet<long>();
        var publicIpUsers = new Dictionary<string, HashSet<long>>(StringComparer.Ordinal);

        foreach (var (userId, ip, isPrivate) in snapshot)
        {
            users.Add(userId);
            if (isPrivate)
            {
                privateCount++;
                continue;
            }

            if (!publicIpUsers.TryGetValue(ip, out var set))
            {
                set = [];
                publicIpUsers[ip] = set;
            }

            set.Add(userId);
        }

        var privateRatio = privateCount / (double)snapshot.Length;
        string? topIp = null;
        var topIpUserCount = 0;
        foreach (var (ip, set) in publicIpUsers)
        {
            if (set.Count > topIpUserCount)
            {
                topIpUserCount = set.Count;
                topIp = ip;
            }
        }

        var topRatio = users.Count > 0 ? topIpUserCount / (double)users.Count : 0;

        if (snapshot.Length >= 10 && privateRatio > 0.70)
        {
            return new ProxyHealthStatus(
                Healthy: false,
                SampleCount: snapshot.Length,
                PrivateIpRatio: Math.Round(privateRatio, 3),
                DistinctUsers: users.Count,
                TopPublicIpUserRatio: Math.Round(topRatio, 3),
                TopPublicIp: topIp,
                Warning: $"最近 {snapshot.Length} 次采集中有 {privateRatio:P0} 为私网或本机回环地址，地域类评分已自动暂停。请检查站点反向代理真实 IP 转发配置（启用 ASPNETCORE_FORWARDEDHEADERS_ENABLED 并配置受信任代理网段）。");
        }

        if (users.Count >= 5 && topRatio > 0.85 && topIp is not null)
        {
            return new ProxyHealthStatus(
                Healthy: false,
                SampleCount: snapshot.Length,
                PrivateIpRatio: Math.Round(privateRatio, 3),
                DistinctUsers: users.Count,
                TopPublicIpUserRatio: Math.Round(topRatio, 3),
                TopPublicIp: topIp,
                Warning: $"最近 {users.Count} 名活跃用户中有 {topRatio:P0} 共享同一来源地址 {topIp}，疑似反向代理或 CDN 未透传真实客户端地址，地域类评分已自动暂停。");
        }

        return new ProxyHealthStatus(
            Healthy: true,
            SampleCount: snapshot.Length,
            PrivateIpRatio: Math.Round(privateRatio, 3),
            DistinctUsers: users.Count,
            TopPublicIpUserRatio: Math.Round(topRatio, 3),
            TopPublicIp: topIp,
            Warning: null);
    }

    public static bool IsPrivateOrLoopback(string ipText)
    {
        if (!IPAddress.TryParse(ipText, out var addr)) return true;
        if (addr.IsIPv4MappedToIPv6) addr = addr.MapToIPv4();
        if (IPAddress.IsLoopback(addr)) return true;

        if (addr.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            addr.TryWriteBytes(b, out _);
            return b[0] == 10
                || b[0] == 127
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 100 && b[1] is >= 64 and <= 127)
                || b[0] == 0;
        }

        if (addr.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (addr.IsIPv6LinkLocal || addr.IsIPv6SiteLocal || addr.IsIPv6UniqueLocal)
            {
                return true;
            }

            return addr.Equals(IPAddress.IPv6Any);
        }

        return false;
    }
}
