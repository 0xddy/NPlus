using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NetPress.Media;
using NetPress.Plugins.CloudMedia.Settings;

namespace NetPress.Plugins.CloudMedia.Storage;

/// <summary>
/// 替换宿主 IFileStoreResolver：
/// - "local" 路由至 CloudHybridFileStore（保持 media_files.Storage="local" 不变）；
/// - 宿主或其它插件注册的具名存储（如静态配置 Media:S3 时的 "s3"）继续透明解析。
/// </summary>
internal sealed class CloudFileStoreResolver : IFileStoreResolver
{
    private readonly IServiceProvider _services;
    private readonly CloudHybridFileStore _hybridLocal;
    private readonly CloudMediaRuntimeState _runtime;
    private readonly string _hostDefaultName;

    public CloudFileStoreResolver(
        IServiceProvider services,
        CloudHybridFileStore hybridLocal,
        CloudMediaRuntimeState runtime,
        IConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(hybridLocal);
        ArgumentNullException.ThrowIfNull(runtime);
        _services = services;
        _hybridLocal = hybridLocal;
        _runtime = runtime;
        var configured = configuration?["Media:Storage"]?.Trim().ToLowerInvariant();
        _hostDefaultName = string.IsNullOrEmpty(configured) ? "local" : configured;
    }

    public IFileStore Default =>
        _runtime.Current.IsActiveDelivery || string.Equals(_hostDefaultName, "local", StringComparison.Ordinal)
            ? _hybridLocal
            : GetRequired(_hostDefaultName);

    public IFileStore GetRequired(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (string.Equals(name, "local", StringComparison.Ordinal))
        {
            return _hybridLocal;
        }

        var store = _services.GetKeyedService<IFileStore>(name);
        return store ?? throw new InvalidOperationException($"本站未注册文件使用的存储「{name}」。");
    }
}
