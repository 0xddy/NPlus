using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Microsoft.Extensions.Logging;
using NetPress.Plugins.CloudMedia.Settings;

namespace NetPress.Plugins.CloudMedia.S3;

/// <summary>S3 客户端工厂与热切换管理器（负责创建、缓存与卸载时安全释放 IAmazonS3）。</summary>
internal interface IS3ClientFactory : IDisposable
{
    IS3ObjectClient GetActiveClient(CloudMediaSettings settings);

    IS3ObjectClient CreateTransientClient(CloudMediaSettings settings);

    void Invalidate();
}

internal sealed class S3ClientFactory(ILogger<S3ClientFactory> logger) : IS3ClientFactory
{
    private readonly Lock _gate = new();
    private readonly List<IS3ObjectClient> _retired = [];
    private string? _cachedFingerprint;
    private IS3ObjectClient? _cachedClient;
    private bool _disposed;

    public IS3ObjectClient GetActiveClient(CloudMediaSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var fp = settings.ConnectionFingerprint();
        lock (_gate)
        {
            if (_cachedClient is not null && string.Equals(_cachedFingerprint, fp, StringComparison.Ordinal))
            {
                return _cachedClient;
            }

            var created = CreateClientCore(settings);
            if (_cachedClient is not null)
            {
                _retired.Add(_cachedClient);
            }

            _cachedClient = created;
            _cachedFingerprint = fp;
            return created;
        }
    }

    public IS3ObjectClient CreateTransientClient(CloudMediaSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);
        return CreateClientCore(settings);
    }

    public void Invalidate()
    {
        lock (_gate)
        {
            if (_cachedClient is not null)
            {
                _retired.Add(_cachedClient);
                _cachedClient = null;
                _cachedFingerprint = null;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            DisposeQuietly(_cachedClient);
            _cachedClient = null;
            _cachedFingerprint = null;

            foreach (var old in _retired)
            {
                DisposeQuietly(old);
            }

            _retired.Clear();
        }
    }

    internal static AmazonS3Config BuildConfig(CloudMediaSettings settings)
    {
        var config = new AmazonS3Config
        {
            ForcePathStyle = settings.ForcePathStyle,
            Timeout = TimeSpan.FromSeconds(30),
            MaxErrorRetry = 2,
        };

        if (settings.DisableDefaultChecksumValidation)
        {
            config.RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED;
            config.ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED;
        }

        if (!string.IsNullOrWhiteSpace(settings.Endpoint))
        {
            config.ServiceURL = settings.Endpoint;
            config.AuthenticationRegion = string.IsNullOrWhiteSpace(settings.Region) ? "us-east-1" : settings.Region;
        }
        else
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(
                string.IsNullOrWhiteSpace(settings.Region) ? "us-east-1" : settings.Region);
        }

        return config;
    }

    private AwsS3ObjectClient CreateClientCore(CloudMediaSettings settings)
    {
        if (!settings.HasConnectionConfigured)
        {
            throw new InvalidOperationException("云存储连接尚未配置完整（请检查 Bucket、AccessKey、SecretKey、Endpoint 与公开访问域名）。");
        }

        var config = BuildConfig(settings);
        var credentials = new BasicAWSCredentials(settings.AccessKeyId, settings.ResolvedSecretAccessKey);
        var client = new AmazonS3Client(credentials, config);
        return new AwsS3ObjectClient(client, settings.Clone(), logger);
    }

    private void DisposeQuietly(IS3ObjectClient? client)
    {
        if (client is null)
        {
            return;
        }

        try
        {
            client.Dispose();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "释放旧 S3 客户端时发生可忽略异常。");
        }
    }
}
