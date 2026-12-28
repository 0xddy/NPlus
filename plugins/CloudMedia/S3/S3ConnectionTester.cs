using System.Diagnostics;
using System.Text;
using NetPress.Plugins.CloudMedia.Settings;
using NetPress.Plugins.CloudMedia.Storage;

namespace NetPress.Plugins.CloudMedia.S3;

internal sealed record ConnectionTestStep(string Key, string Title, string Status, long ElapsedMs, string Message);

internal sealed record ConnectionTestResult(
    bool Passed,
    bool HasWarnings,
    string SampleLocalPath,
    string SampleRemoteKey,
    string SamplePublicUrl,
    IReadOnlyList<ConnectionTestStep> Steps);

/// <summary>一键 5 步连通性与交付诊断器。</summary>
internal sealed class S3ConnectionTester(IS3ClientFactory clientFactory, HttpClient? httpClient = null) : IDisposable
{
    private readonly HttpClient _http = httpClient ?? CreateHttpClient();
    private readonly bool _ownsHttp = httpClient is null;

    public async Task<ConnectionTestResult> RunAsync(CloudMediaSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var steps = new List<ConnectionTestStep>(5);
        var sampleLocalPath = "2026/12/sample-image.jpg";
        var sampleRemoteKey = CloudKeyBuilder.BuildRemoteKey(sampleLocalPath, settings);
        var samplePublicUrl = CloudKeyBuilder.BuildPublicUrl(settings.PublicBaseUrl, sampleRemoteKey);

        // Step 1: 参数校验
        var sw = Stopwatch.StartNew();
        if (!settings.HasConnectionConfigured)
        {
            steps.Add(new("config", "参数与端点校验", "fail", sw.ElapsedMilliseconds, "连接信息不完整，请填写 Bucket、Access Key、Secret Key、Endpoint 与公开访问域名。"));
            return new(false, false, sampleLocalPath, sampleRemoteKey, samplePublicUrl, steps);
        }

        steps.Add(new("config", "参数与端点校验", "pass", sw.ElapsedMilliseconds, $"厂商：{S3ProviderPresets.GetOrDefault(settings.Provider).Name}，Bucket：{settings.Bucket}，Region：{settings.Region}。"));

        var probeFileName = $".cloud-media-probe-{Guid.NewGuid():N}.txt";
        var probeKey = string.IsNullOrEmpty(settings.KeyPrefix) ? probeFileName : $"{settings.KeyPrefix}/{probeFileName}";
        var probeBody = $"netpress-cloud-media-probe:{Guid.NewGuid():N}";
        var probeBytes = Encoding.UTF8.GetBytes(probeBody);

        using var client = clientFactory.CreateTransientClient(settings);

        // Step 2: 写入探测
        sw.Restart();
        var uploaded = false;
        try
        {
            using var ms = new MemoryStream(probeBytes, writable: false);
            var put = await client.PutAsync(
                probeKey,
                ms,
                new S3PutOptions("text/plain; charset=utf-8", settings.CacheControl, null, ConditionalCreate: false),
                cancellationToken).ConfigureAwait(false);
            uploaded = put.Created;
            steps.Add(new("write", "鉴权与写入测试（PutObject）", "pass", sw.ElapsedMilliseconds, $"写入成功（Key：{probeKey}，ETag：{put.ETag}）。"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            steps.Add(new("write", "鉴权与写入测试（PutObject）", "fail", sw.ElapsedMilliseconds, $"写入失败：{ExplainS3Error(ex)}"));
            return new(false, false, sampleLocalPath, sampleRemoteKey, samplePublicUrl, steps);
        }

        try
        {
            // Step 3: 元数据与读取探测
            sw.Restart();
            try
            {
                var head = await client.HeadAsync(probeKey, cancellationToken).ConfigureAwait(false);
                if (!head.Exists || head.SizeBytes != probeBytes.Length)
                {
                    steps.Add(new("read", "元数据与读取测试（Head/Get）", "fail", sw.ElapsedMilliseconds, "写入后未能在云端检索到匹配的探针对象。"));
                    return new(false, false, sampleLocalPath, sampleRemoteKey, samplePublicUrl, steps);
                }

                await using var readStream = await client.OpenReadAsync(probeKey, cancellationToken).ConfigureAwait(false);
                if (readStream is null)
                {
                    steps.Add(new("read", "元数据与读取测试（Head/Get）", "fail", sw.ElapsedMilliseconds, "GetObject 返回空流。"));
                    return new(false, false, sampleLocalPath, sampleRemoteKey, samplePublicUrl, steps);
                }

                using var reader = new StreamReader(readStream, Encoding.UTF8);
                var actual = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                if (!string.Equals(actual, probeBody, StringComparison.Ordinal))
                {
                    steps.Add(new("read", "元数据与读取测试（Head/Get）", "fail", sw.ElapsedMilliseconds, "读取内容与写入探针不一致。"));
                    return new(false, false, sampleLocalPath, sampleRemoteKey, samplePublicUrl, steps);
                }

                steps.Add(new("read", "元数据与读取测试（Head/Get）", "pass", sw.ElapsedMilliseconds, $"读取校验通过（{head.SizeBytes} 字节）。"));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                steps.Add(new("read", "元数据与读取测试（Head/Get）", "fail", sw.ElapsedMilliseconds, $"读取失败：{ExplainS3Error(ex)}"));
                return new(false, false, sampleLocalPath, sampleRemoteKey, samplePublicUrl, steps);
            }

            // Step 4: 公开交付域名可达性探测
            sw.Restart();
            var probePublicUrl = CloudKeyBuilder.BuildPublicUrl(settings.PublicBaseUrl, probeKey);
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, probePublicUrl);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    var text = await ReadPrefixAsync(resp.Content, 2048, timeoutCts.Token).ConfigureAwait(false);
                    if (string.Equals(text, probeBody, StringComparison.Ordinal))
                    {
                        steps.Add(new("delivery", "公开交付域名可达性（CDN）", "pass", sw.ElapsedMilliseconds, $"公开访问返回 200 且内容一致（{probePublicUrl}）。"));
                    }
                    else
                    {
                        steps.Add(new("delivery", "公开交付域名可达性（CDN）", "warn", sw.ElapsedMilliseconds, $"域名返回 {(int)resp.StatusCode}，但响应内容与探针不符，请检查回源路径或前缀映射。"));
                    }
                }
                else
                {
                    steps.Add(new("delivery", "公开交付域名可达性（CDN）", "warn", sw.ElapsedMilliseconds, $"公开域名返回 HTTP {(int)resp.StatusCode}（{probePublicUrl}），请确认桶公开读策略或 CDN 域名绑定已生效。"));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                steps.Add(new("delivery", "公开交付域名可达性（CDN）", "warn", sw.ElapsedMilliseconds, $"无法通过公开域名访问探针（{ex.Message}），内网环境或 DNS 尚未生效时可忽略。"));
            }

            // Step 5: 删除清理探测
            sw.Restart();
            try
            {
                await client.DeleteAsync(probeKey, cancellationToken).ConfigureAwait(false);
                uploaded = false;
                steps.Add(new("delete", "清理探测对象（DeleteObject）", "pass", sw.ElapsedMilliseconds, "探针对象已成功删除，存储桶保持整洁。"));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                steps.Add(new("delete", "清理探测对象（DeleteObject）", "fail", sw.ElapsedMilliseconds, $"删除失败（请检查 DeleteObject 权限）：{ExplainS3Error(ex)}"));
                return new(false, steps.Any(static s => s.Status == "warn"), sampleLocalPath, sampleRemoteKey, samplePublicUrl, steps);
            }
        }
        finally
        {
            if (uploaded)
            {
                try
                {
                    await client.DeleteAsync(probeKey, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // 尽力清理探针。
                }
            }
        }

        var hasWarnings = steps.Any(static s => s.Status == "warn");
        return new(true, hasWarnings, sampleLocalPath, sampleRemoteKey, samplePublicUrl, steps);
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
        };
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(6),
        };
    }

    private static async Task<string> ReadPrefixAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[maxBytes];
        var total = 0;
        while (total < maxBytes)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, maxBytes - total), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return Encoding.UTF8.GetString(buffer, 0, total);
    }

    private static string ExplainS3Error(Exception ex)
    {
        var msg = ex.Message;
        if (msg.Contains("AccessControlListNotSupported", StringComparison.OrdinalIgnoreCase))
        {
            return "当前存储桶不支持 ACL 头，请将「对象 ACL」设为「不发送（none）」。";
        }
        if (msg.Contains("SignatureDoesNotMatch", StringComparison.OrdinalIgnoreCase))
        {
            return "签名不匹配，请核对 SecretAccessKey、Region、Path-Style 及 ChunkEncoding 兼容开关。";
        }
        if (msg.Contains("NoSuchBucket", StringComparison.OrdinalIgnoreCase))
        {
            return "指定的 Bucket 不存在或与 Endpoint 所在地域不匹配。";
        }
        if (msg.Contains("AccessDenied", StringComparison.OrdinalIgnoreCase))
        {
            return "凭证权限不足（AccessDenied），请确认授权了 PutObject / GetObject / DeleteObject / ListBucket。";
        }

        return msg.Length > 240 ? msg[..240] : msg;
    }
}
