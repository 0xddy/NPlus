using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NetPress.Plugins.CloudMedia.S3;
using NetPress.Settings;

namespace NetPress.Plugins.CloudMedia.Settings;

/// <summary>配置更新请求（由后台 API 传入）。</summary>
internal sealed record CloudMediaSettingsUpdate(
    long? Version,
    bool Enabled,
    string Provider,
    string Endpoint,
    string Region,
    string Bucket,
    string AccessKeyId,
    string? SecretAccessKey,
    string KeyPrefix,
    string PublicBaseUrl,
    IReadOnlyList<string>? KnownBaseUrls,
    bool ForcePathStyle,
    bool UseChunkEncoding,
    bool DisablePayloadSigning,
    bool DisableDefaultChecksumValidation,
    bool SupportsConditionalPut,
    string ObjectAcl,
    bool AutoOffloadNewUploads,
    bool KeepLocalCopy,
    bool FallbackToLocalOnError,
    bool EnableObjectVersioning,
    string CacheControl,
    bool NormalizeUrlsOnSave,
    bool RewriteDeliveryUrls,
    bool RedirectMissingLocal,
    bool DeleteRemoteOnMediaDelete,
    bool ProtectExternalObjectsOnDelete);

/// <summary>基于 ISettingStore 的加密配置读写、分布式锁内乐观锁与环境变量覆写。</summary>
internal sealed class CloudMediaSettingsStore
{
    private readonly ISettingStore _store;
    private readonly IDistributedLock _locks;
    private readonly IDataProtector _protector;
    private readonly CloudMediaRuntimeState _runtime;
    private readonly IConfiguration? _configuration;
    private readonly ILogger<CloudMediaSettingsStore> _logger;

    public CloudMediaSettingsStore(
        ISettingStore store,
        IDistributedLock locks,
        IDataProtectionProvider dataProtection,
        CloudMediaRuntimeState runtime,
        ILogger<CloudMediaSettingsStore> logger,
        IConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(locks);
        ArgumentNullException.ThrowIfNull(dataProtection);
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        _locks = locks;
        _protector = dataProtection.CreateProtector(CloudMediaIds.SecretProtectionPurpose);
        _runtime = runtime;
        _logger = logger;
        _configuration = configuration;
    }

    public async Task<CloudMediaSettings> ReadAsync(CancellationToken cancellationToken = default)
    {
        var persisted = await ReadPersistedAsync(cancellationToken).ConfigureAwait(false);
        var effective = ApplyEnvOverrides(persisted.Clone());
        _runtime.Update(effective);
        return effective;
    }

    public async Task<CloudMediaSettings> SaveAsync(
        CloudMediaSettingsUpdate update,
        Func<CloudMediaSettings, CloudMediaSettings, CancellationToken, Task>? validateTransition = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        await using var lease = await _locks.AcquireAsync(CloudMediaIds.SettingsLock, cancellationToken).ConfigureAwait(false);

        // 先保留未经环境变量覆写的持久化原始副本，防止把环境变量值写回数据库覆盖原值。
        var persisted = await ReadPersistedAsync(cancellationToken).ConfigureAwait(false);
        var currentEffective = ApplyEnvOverrides(persisted.Clone());

        if (update.Version is > 0 && currentEffective.Version != update.Version.Value)
        {
            throw new CloudMediaConflictException("配置已被其他管理员修改，请刷新页面后重试。");
        }

        var nextEffective = BuildValidatedDraft(currentEffective, update, isTestOnly: false);
        if (validateTransition is not null)
        {
            await validateTransition(currentEffective, nextEffective, cancellationToken).ConfigureAwait(false);
        }

        nextEffective.Version = currentEffective.Version + 1;

        var persistModel = nextEffective.Clone();
        if (currentEffective.EnvOverrides.AccessKeyId)
        {
            persistModel.AccessKeyId = persisted.AccessKeyId;
        }
        if (currentEffective.EnvOverrides.SecretAccessKey)
        {
            persistModel.ProtectedSecretAccessKey = persisted.ProtectedSecretAccessKey;
        }
        if (currentEffective.EnvOverrides.Endpoint)
        {
            persistModel.Endpoint = persisted.Endpoint;
        }
        if (currentEffective.EnvOverrides.Bucket)
        {
            persistModel.Bucket = persisted.Bucket;
        }
        if (currentEffective.EnvOverrides.PublicBaseUrl)
        {
            persistModel.PublicBaseUrl = persisted.PublicBaseUrl;
        }

        var element = JsonSerializer.SerializeToElement(persistModel, CloudMediaJsonContext.Default.CloudMediaSettings);
        await _store.SaveAsync(CloudMediaIds.SettingsKey, element, owner: CloudMediaIds.Plugin, cancellationToken).ConfigureAwait(false);

        var finalEffective = ApplyEnvOverrides(persistModel.Clone());
        finalEffective.ResolvedSecretAccessKey = currentEffective.EnvOverrides.SecretAccessKey
            ? currentEffective.ResolvedSecretAccessKey
            : nextEffective.ResolvedSecretAccessKey;
        _runtime.Update(finalEffective, force: true);
        return finalEffective;
    }

    /// <summary>将前端草稿构建为可直接用于测试连接的有效配置（不落盘）。</summary>
    public async Task<CloudMediaSettings> BuildTestSettingsAsync(
        CloudMediaSettingsUpdate? draft,
        CancellationToken cancellationToken = default)
    {
        var persisted = await ReadPersistedAsync(cancellationToken).ConfigureAwait(false);
        var currentEffective = ApplyEnvOverrides(persisted.Clone());
        if (draft is null)
        {
            return currentEffective;
        }

        var candidate = BuildValidatedDraft(currentEffective, draft, isTestOnly: true);
        return ApplyEnvOverrides(candidate);
    }

    private async Task<CloudMediaSettings> ReadPersistedAsync(CancellationToken cancellationToken)
    {
        var saved = await _store.GetAsync(
            CloudMediaIds.SettingsKey,
            CloudMediaJsonContext.Default.CloudMediaSettings,
            cancellationToken).ConfigureAwait(false);
        var model = saved is null ? CloudMediaSettings.CreateDefault() : saved.Clone();
        NormalizeLoaded(model);
        model.ResolvedSecretAccessKey = UnprotectSecret(model.ProtectedSecretAccessKey);
        return model;
    }

    private CloudMediaSettings BuildValidatedDraft(CloudMediaSettings current, CloudMediaSettingsUpdate update, bool isTestOnly)
    {
        var provider = S3ProviderPresets.IsKnown(update.Provider) ? update.Provider : S3ProviderPresets.CustomS3;
        var env = current.EnvOverrides;

        var endpoint = env.Endpoint
            ? current.Endpoint
            : CloudMediaSettings.NormalizeBaseUrl(
                update.Endpoint,
                "Endpoint",
                required: (update.Enabled || isTestOnly) && !string.Equals(provider, S3ProviderPresets.AwsS3, StringComparison.Ordinal));

        var publicBaseUrl = env.PublicBaseUrl
            ? current.PublicBaseUrl
            : CloudMediaSettings.NormalizeBaseUrl(
                update.PublicBaseUrl,
                "公开访问域名（PublicBaseUrl）",
                required: update.Enabled || isTestOnly);

        var bucket = env.Bucket ? current.Bucket : (update.Bucket ?? "").Trim();
        var accessKeyId = env.AccessKeyId ? current.AccessKeyId : (update.AccessKeyId ?? "").Trim();
        var region = (update.Region ?? "").Trim();
        if (region.Length == 0)
        {
            region = S3ProviderPresets.GetOrDefault(provider).DefaultRegion;
        }

        string resolvedSecret;
        string protectedSecret;
        if (env.SecretAccessKey)
        {
            resolvedSecret = current.ResolvedSecretAccessKey;
            protectedSecret = current.ProtectedSecretAccessKey;
        }
        else
        {
            resolvedSecret = (update.SecretAccessKey ?? "").Trim();
            protectedSecret = resolvedSecret.Length > 0 ? _protector.Protect(resolvedSecret) : "";
        }

        if (update.Enabled || isTestOnly)
        {
            if (bucket.Length == 0)
            {
                throw new ArgumentException("Bucket 名称不能为空。");
            }
            if (accessKeyId.Length == 0)
            {
                throw new ArgumentException("Access Key ID 不能为空。");
            }
            if (resolvedSecret.Length == 0)
            {
                throw new ArgumentException("Secret Access Key 不能为空。");
            }
            if (!string.Equals(provider, S3ProviderPresets.AwsS3, StringComparison.Ordinal) && endpoint.Length == 0)
            {
                throw new ArgumentException("非 Amazon S3 厂商必须填写 Endpoint 地址。");
            }
            if (publicBaseUrl.Length == 0)
            {
                throw new ArgumentException("公开访问域名（PublicBaseUrl）不能为空。");
            }
        }

        var keyPrefix = CloudMediaSettings.NormalizeKeyPrefix(update.KeyPrefix);
        var acl = CloudMediaIds.Acls.IsKnown(update.ObjectAcl) ? update.ObjectAcl : CloudMediaIds.Acls.None;
        var cacheControl = SanitizeHeaderValue(update.CacheControl, 180);
        if (cacheControl.Length == 0)
        {
            cacheControl = update.EnableObjectVersioning
                ? CloudMediaSettings.DefaultVersionedCacheControl
                : CloudMediaSettings.DefaultPlainCacheControl;
        }

        var knownBases = NormalizeKnownBases(update.KnownBaseUrls ?? current.KnownBaseUrls, current.PublicBaseUrl, publicBaseUrl);

        return new CloudMediaSettings
        {
            Version = current.Version,
            Enabled = update.Enabled,
            Provider = provider,
            Endpoint = endpoint,
            Region = region,
            Bucket = bucket,
            AccessKeyId = accessKeyId,
            ProtectedSecretAccessKey = protectedSecret,
            ResolvedSecretAccessKey = resolvedSecret,
            EnvOverrides = env,
            KeyPrefix = keyPrefix,
            PublicBaseUrl = publicBaseUrl,
            KnownBaseUrls = knownBases,
            ForcePathStyle = update.ForcePathStyle,
            UseChunkEncoding = update.UseChunkEncoding,
            DisablePayloadSigning = update.DisablePayloadSigning,
            DisableDefaultChecksumValidation = update.DisableDefaultChecksumValidation,
            SupportsConditionalPut = update.SupportsConditionalPut,
            ObjectAcl = acl,
            AutoOffloadNewUploads = update.AutoOffloadNewUploads,
            KeepLocalCopy = update.KeepLocalCopy,
            FallbackToLocalOnError = update.FallbackToLocalOnError,
            EnableObjectVersioning = update.EnableObjectVersioning,
            CacheControl = cacheControl,
            NormalizeUrlsOnSave = update.NormalizeUrlsOnSave,
            RewriteDeliveryUrls = update.RewriteDeliveryUrls,
            RedirectMissingLocal = update.RedirectMissingLocal,
            DeleteRemoteOnMediaDelete = update.DeleteRemoteOnMediaDelete,
            ProtectExternalObjectsOnDelete = update.ProtectExternalObjectsOnDelete,
        };
    }

    private CloudMediaSettings ApplyEnvOverrides(CloudMediaSettings model)
    {
        if (_configuration is null)
        {
            model.EnvOverrides = new(false, false, false, false, false);
            return model;
        }

        var envAk = ReadEnv("CloudMedia:AccessKeyId");
        var envSk = ReadEnv("CloudMedia:SecretAccessKey");
        var envEp = ReadEnv("CloudMedia:Endpoint");
        var envBucket = ReadEnv("CloudMedia:Bucket");
        var envPublic = ReadEnv("CloudMedia:PublicBaseUrl");

        if (envAk is not null) model.AccessKeyId = envAk;
        if (envSk is not null) model.ResolvedSecretAccessKey = envSk;
        if (envEp is not null) model.Endpoint = SafeNormalizeUrl(envEp, model.Endpoint);
        if (envBucket is not null) model.Bucket = envBucket;
        if (envPublic is not null) model.PublicBaseUrl = SafeNormalizeUrl(envPublic, model.PublicBaseUrl);

        model.EnvOverrides = new(
            AccessKeyId: envAk is not null,
            SecretAccessKey: envSk is not null,
            Endpoint: envEp is not null,
            Bucket: envBucket is not null,
            PublicBaseUrl: envPublic is not null);
        return model;
    }

    private string? ReadEnv(string key)
    {
        var value = _configuration?[key]?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static string SafeNormalizeUrl(string raw, string fallback)
    {
        try
        {
            return CloudMediaSettings.NormalizeBaseUrl(raw, "环境变量 URL", required: false);
        }
        catch (ArgumentException)
        {
            return fallback;
        }
    }

    private string UnprotectSecret(string protectedValue)
    {
        if (string.IsNullOrWhiteSpace(protectedValue))
        {
            return "";
        }

        try
        {
            return _protector.Unprotect(protectedValue);
        }
        catch (CryptographicException ex)
        {
            _logger.LogWarning(ex, "无法解密已保存的 Cloud Media SecretAccessKey，可能密钥环已轮换，请重新输入并保存。");
            return "";
        }
    }

    private static void NormalizeLoaded(CloudMediaSettings model)
    {
        model.Version = Math.Max(1, model.Version);
        model.Provider = S3ProviderPresets.IsKnown(model.Provider) ? model.Provider : S3ProviderPresets.CloudflareR2;
        model.Region = string.IsNullOrWhiteSpace(model.Region) ? S3ProviderPresets.GetOrDefault(model.Provider).DefaultRegion : model.Region.Trim();
        model.Bucket = (model.Bucket ?? "").Trim();
        model.AccessKeyId = (model.AccessKeyId ?? "").Trim();
        model.ProtectedSecretAccessKey = (model.ProtectedSecretAccessKey ?? "").Trim();
        model.Endpoint = SafeNormalizeUrl(model.Endpoint ?? "", "");
        model.PublicBaseUrl = SafeNormalizeUrl(model.PublicBaseUrl ?? "", "");
        model.ObjectAcl = CloudMediaIds.Acls.IsKnown(model.ObjectAcl) ? model.ObjectAcl : CloudMediaIds.Acls.None;
        model.KnownBaseUrls ??= [];
        try
        {
            model.KeyPrefix = CloudMediaSettings.NormalizeKeyPrefix(model.KeyPrefix);
        }
        catch (ArgumentException)
        {
            model.KeyPrefix = "";
        }

        if (string.IsNullOrWhiteSpace(model.CacheControl))
        {
            model.CacheControl = model.EnableObjectVersioning
                ? CloudMediaSettings.DefaultVersionedCacheControl
                : CloudMediaSettings.DefaultPlainCacheControl;
        }
    }

    private static List<string> NormalizeKnownBases(IEnumerable<string> rawList, string previousBase, string currentBase)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? value)
        {
            var normalized = SafeNormalizeUrl(value ?? "", "");
            if (normalized.Length == 0 || string.Equals(normalized, currentBase, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (seen.Add(normalized) && result.Count < CloudMediaIds.MaxKnownBaseUrls)
            {
                result.Add(normalized);
            }
        }

        if (!string.IsNullOrWhiteSpace(previousBase) && !string.Equals(previousBase, currentBase, StringComparison.OrdinalIgnoreCase))
        {
            TryAdd(previousBase);
        }

        foreach (var item in rawList)
        {
            TryAdd(item);
        }

        return result;
    }

    private static string SanitizeHeaderValue(string? value, int maxLength)
    {
        var text = (value ?? "").Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal).Trim();
        return text.Length > maxLength ? text[..maxLength] : text;
    }
}
