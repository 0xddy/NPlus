using System.Net;
using System.Net.Sockets;

namespace NetPress.Plugins.LoginGuard.Geo;

/// <summary>单次远程 MMDB 拉取结果。</summary>
internal sealed record MmdbDownloadResult(
    bool NotModified,
    string? ETag,
    string? LastModified,
    long BytesWritten,
    Uri FinalUri);

/// <summary>
/// 远程 MMDB 安全下载器：
/// - 校验每一跳 URL 仅允许公网 HTTP(S)，禁止私网/回环/链路本地/ULA 及元数据地址；
/// - 直连时在 ConnectCallback 内校验 DNS 解析结果并将 Socket 绑定到已验公网 IP（防 DNS 重绑定）；
/// - 自动兼容宿主 HTTP(S)_PROXY 出口代理；
/// - 支持 GitHub Releases 多跳 302、ETag / Last-Modified 条件请求（304 跳过重下）与 200 MB 流式落盘硬上限。
/// </summary>
internal sealed class MmdbRemoteDownloader : IDisposable
{
    private const int MaxRedirects = 8;
    private static readonly TimeSpan TransferTimeout = TimeSpan.FromMinutes(5);

    private readonly HttpClient _client;
    private readonly TimeProvider _clock;

    public MmdbRemoteDownloader(TimeProvider clock)
        : this(CreateDefaultHandler(), clock)
    {
    }

    internal MmdbRemoteDownloader(HttpMessageHandler handler, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
        _client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("NetPress-LoginGuard/1.0");
    }

    private static SocketsHttpHandler CreateDefaultHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = true,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        MaxResponseHeadersLength = 32,
        ConnectCallback = ConnectAsync,
    };

    /// <summary>显式校验远程地址格式与公网网络边界（拦截私网/回环/链路本地/内网域名）。</summary>
    public static Uri ValidateUrl(string? rawUrl)
    {
        var trimmed = (rawUrl ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            throw new InvalidDataException("请填写有效的远程数据库下载地址（http:// 或 https://）。");
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            throw new InvalidDataException("远程下载地址格式无效，请填写完整的 http:// 或 https:// 地址。");
        }

        if (uri.Scheme is not ("https" or "http"))
        {
            throw new InvalidDataException("远程下载地址仅支持 http:// 或 https:// 协议。");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new InvalidDataException("远程下载地址不允许包含用户名或密码凭据。");
        }

        var host = uri.DnsSafeHost.Trim().TrimEnd('.');
        if (string.IsNullOrEmpty(host))
        {
            throw new InvalidDataException("远程下载地址缺少有效的主机名。");
        }

        if (IsBlockedHostName(host))
        {
            throw new InvalidDataException($"远程下载地址命中受限内网主机名：{host}");
        }

        if (IPAddress.TryParse(host, out var ip) && !IsPublicUnicastAddress(ip))
        {
            throw new InvalidDataException($"远程下载地址命中非公网 IP 地址：{host}");
        }

        return uri;
    }

    /// <summary>将包含查询参数或凭据的远程地址脱敏为仅含协议、主机与路径的形式。</summary>
    public static string SanitizeForDisplay(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return "";
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri)) return "";
        var authority = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        return $"{uri.Scheme}://{authority}{uri.AbsolutePath}";
    }

    public async Task<MmdbDownloadResult> DownloadToFileAsync(
        string rawUrl,
        string destinationPath,
        string? ifNoneMatch,
        string? ifModifiedSince,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        var current = ValidateUrl(rawUrl);
        using var timeoutCts = new CancellationTokenSource(TransferTimeout, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        var ct = linked.Token;

        var visited = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                if (!visited.Add(current.AbsoluteUri))
                {
                    throw new InvalidDataException("远程下载地址发生重定向循环。");
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                if (!string.IsNullOrWhiteSpace(ifNoneMatch))
                {
                    request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
                }

                if (!string.IsNullOrWhiteSpace(ifModifiedSince))
                {
                    request.Headers.TryAddWithoutValidation("If-Modified-Since", ifModifiedSince);
                }

                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    return new MmdbDownloadResult(
                        NotModified: true,
                        ETag: response.Headers.ETag?.ToString() ?? ifNoneMatch,
                        LastModified: response.Content.Headers.LastModified?.ToString("R") ?? ifModifiedSince,
                        BytesWritten: 0,
                        FinalUri: current);
                }

                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                {
                    if (hop == MaxRedirects)
                    {
                        throw new InvalidDataException("远程下载地址重定向次数过多。");
                    }

                    var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                    next = ValidateUrl(next.AbsoluteUri);
                    if (string.Equals(current.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(next.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException("远程下载地址拒绝从 HTTPS 降级重定向到 HTTP。");
                    }

                    current = next;
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new InvalidDataException($"远程下载失败（HTTP {(int)response.StatusCode} {response.ReasonPhrase}）。");
                }

                if (response.Content.Headers.ContentLength is { } contentLength && contentLength > maxBytes)
                {
                    throw new InvalidDataException($"远程文件超过 {maxBytes / (1024 * 1024)} MB 上限。");
                }

                var totalWritten = 0L;
                await using (var remoteStream = await response.Content.ReadAsStreamAsync(ct))
                await using (var fs = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await remoteStream.ReadAsync(buffer, ct)) > 0)
                    {
                        totalWritten += read;
                        if (totalWritten > maxBytes)
                        {
                            throw new InvalidDataException($"远程文件超过 {maxBytes / (1024 * 1024)} MB 上限。");
                        }

                        await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                    }

                    await fs.FlushAsync(ct);
                }

                return new MmdbDownloadResult(
                    NotModified: false,
                    ETag: response.Headers.ETag?.ToString(),
                    LastModified: response.Content.Headers.LastModified?.ToString("R"),
                    BytesWritten: totalWritten,
                    FinalUri: current);
            }

            throw new InvalidDataException("远程下载地址重定向次数过多。");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidDataException("远程下载超时，请检查服务器网络或更换更快的镜像地址。");
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidDataException($"无法连接远程地址：{ex.Message}", ex);
        }
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var targetUri = context.InitialRequestMessage?.RequestUri;
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;

        // 若目标地址经由宿主显式配置的出站 HTTP(S) 代理访问，允许连向该代理端点（目标 URL 自身已通过 ValidateUrl 校验）。
        var viaSystemProxy = IsConnectingToSystemProxy(targetUri, host, port);

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
        }

        var candidates = viaSystemProxy
            ? addresses
            : addresses.Where(IsPublicUnicastAddress).ToArray();

        if (candidates.Length == 0)
        {
            throw new HttpRequestException($"远程下载地址主机 {host} 解析到了非公网地址，已被安全策略拦截。");
        }

        Exception? lastError = null;
        foreach (var address in candidates)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(address, port, cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                socket.Dispose();
                lastError = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw lastError ?? new HttpRequestException($"无法连接到远程主机 {host}:{port}。");
    }

    private static bool IsConnectingToSystemProxy(Uri? targetUri, string connectHost, int connectPort)
    {
        if (targetUri is null) return false;
        var proxy = HttpClient.DefaultProxy;
        if (proxy is null || proxy.IsBypassed(targetUri)) return false;

        var proxyUri = proxy.GetProxy(targetUri);
        if (proxyUri is null || proxyUri == targetUri) return false;

        return string.Equals(proxyUri.DnsSafeHost, connectHost, StringComparison.OrdinalIgnoreCase)
            && proxyUri.Port == connectPort;
    }

    private static bool IsBlockedHostName(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase);

    /// <summary>仅放行公网可路由单播 IPv4 / IPv6，阻止回环、RFC1918 私网、CGNAT、链路本地、ULA 与组播地址。</summary>
    internal static bool IsPublicUnicastAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.Broadcast))
        {
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b[0] is 0 or 10 or 127) return false; // 0.0.0.0/8, 10.0.0.0/8, 127.0.0.0/8
            if (b[0] == 100 && b[1] is >= 64 and <= 127) return false; // 100.64.0.0/10 CGNAT
            if (b[0] == 169 && b[1] == 254) return false; // 169.254.0.0/16 link-local / cloud metadata
            if (b[0] == 172 && b[1] is >= 16 and <= 31) return false; // 172.16.0.0/12
            if (b[0] == 192 && b[1] == 168) return false; // 192.168.0.0/16
            if (b[0] == 192 && b[1] == 0 && b[2] is 0 or 2) return false; // IETF protocol / TEST-NET-1
            if (b[0] == 198 && b[1] is 18 or 19) return false; // 198.18.0.0/15 benchmark
            if (b[0] >= 224) return false; // multicast / reserved
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.IsIPv6UniqueLocal)
            {
                return false;
            }

            var b = ip.GetAddressBytes();
            // 排除未指定 / 保留前缀（仅允许公网全球单播 2000::/3 等非保留段）。
            if ((b[0] & 0xE0) != 0x20)
            {
                return false;
            }

            return true;
        }

        return false;
    }

    public void Dispose() => _client.Dispose();
}
