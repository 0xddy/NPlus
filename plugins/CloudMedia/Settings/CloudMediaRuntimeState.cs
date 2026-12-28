using Microsoft.Extensions.Configuration;

namespace NetPress.Plugins.CloudMedia.Settings;

/// <summary>配置乐观并发冲突异常（映射 HTTP 409）。</summary>
internal sealed class CloudMediaConflictException(string message) : Exception(message);

/// <summary>进程内不可变配置热快照：供热路径同步无锁读取。</summary>
internal sealed class CloudMediaRuntimeState
{
    private readonly Lock _gate = new();
    private volatile CloudMediaSettings _snapshot = CloudMediaSettings.CreateDefault();
    private volatile bool _loaded;

    public CloudMediaRuntimeState(IConfiguration? configuration = null)
    {
        var publicPath = configuration?["Media:PublicPath"];
        MediaPublicPath = NormalizePublicPath(publicPath);
        var maxSize = configuration?.GetValue<long?>("Media:MaxSize");
        MediaMaxSize = maxSize is > 0 ? maxSize.Value : CloudMediaIds.DefaultMediaMaxSize;
    }

    /// <summary>宿主媒体公开前缀（如 <c>/media</c>，不含尾斜杠）。</summary>
    public string MediaPublicPath { get; }

    /// <summary>宿主单文件上传大小上限（字节）。</summary>
    public long MediaMaxSize { get; }

    public CloudMediaSettings Current => _snapshot;

    public bool IsLoaded => _loaded;

    public void Update(CloudMediaSettings settings, bool force = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var copy = settings.Clone();
        lock (_gate)
        {
            if (!force && _loaded && copy.Version < _snapshot.Version)
            {
                return;
            }

            _snapshot = copy;
            _loaded = true;
        }
    }

    private static string NormalizePublicPath(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0)
        {
            return CloudMediaIds.DefaultMediaPublicPath;
        }

        if (!text.StartsWith('/'))
        {
            text = "/" + text;
        }

        text = text.TrimEnd('/');
        return text.Length == 0 ? CloudMediaIds.DefaultMediaPublicPath : text;
    }
}
