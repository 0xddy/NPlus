using System.Text.Json.Serialization;
using NetPress.Plugins.CloudMedia.S3;

namespace NetPress.Plugins.CloudMedia.Settings;

/// <summary>被环境变量托管锁定的配置字段标记。</summary>
internal sealed record CloudMediaEnvOverrides(
    bool AccessKeyId,
    bool SecretAccessKey,
    bool Endpoint,
    bool Bucket,
    bool PublicBaseUrl);

/// <summary>Cloud Media 强类型持久化设置模型。</summary>
internal sealed class CloudMediaSettings
{
    public const string DefaultVersionedCacheControl = "public, max-age=31536000, immutable";
    public const string DefaultPlainCacheControl = "public, max-age=2592000";

    public long Version { get; set; } = 1;
    public bool Enabled { get; set; }

    public string Provider { get; set; } = S3ProviderPresets.CloudflareR2;
    public string Endpoint { get; set; } = "";
    public string Region { get; set; } = "auto";
    public string Bucket { get; set; } = "";
    public string AccessKeyId { get; set; } = "";
    public string ProtectedSecretAccessKey { get; set; } = "";

    [JsonIgnore]
    public string ResolvedSecretAccessKey { get; set; } = "";

    [JsonIgnore]
    public CloudMediaEnvOverrides EnvOverrides { get; set; } = new(false, false, false, false, false);

    public string KeyPrefix { get; set; } = "uploads";
    public string PublicBaseUrl { get; set; } = "";
    public List<string> KnownBaseUrls { get; set; } = [];

    public bool ForcePathStyle { get; set; } = true;
    public bool UseChunkEncoding { get; set; }
    public bool DisablePayloadSigning { get; set; } = true;
    public bool DisableDefaultChecksumValidation { get; set; } = true;
    public bool SupportsConditionalPut { get; set; } = true;
    public string ObjectAcl { get; set; } = CloudMediaIds.Acls.None;

    public bool AutoOffloadNewUploads { get; set; } = true;
    public bool KeepLocalCopy { get; set; } = true;
    public bool FallbackToLocalOnError { get; set; }
    public bool EnableObjectVersioning { get; set; } = true;
    public string CacheControl { get; set; } = DefaultVersionedCacheControl;

    public bool NormalizeUrlsOnSave { get; set; } = true;
    public bool RewriteDeliveryUrls { get; set; } = true;
    public bool RedirectMissingLocal { get; set; } = true;

    public bool DeleteRemoteOnMediaDelete { get; set; }
    public bool ProtectExternalObjectsOnDelete { get; set; } = true;

    [JsonIgnore]
    public bool HasConnectionConfigured =>
        !string.IsNullOrWhiteSpace(Bucket)
        && !string.IsNullOrWhiteSpace(AccessKeyId)
        && !string.IsNullOrWhiteSpace(ResolvedSecretAccessKey)
        && !string.IsNullOrWhiteSpace(PublicBaseUrl)
        && (string.Equals(Provider, S3ProviderPresets.AwsS3, StringComparison.Ordinal) || !string.IsNullOrWhiteSpace(Endpoint));

    [JsonIgnore]
    public bool IsActiveDelivery => Enabled && HasConnectionConfigured;

    [JsonIgnore]
    public bool IsActiveOffload => IsActiveDelivery && AutoOffloadNewUploads;

    public static CloudMediaSettings CreateDefault() => new();

    public CloudMediaSettings Clone() => new()
    {
        Version = Version,
        Enabled = Enabled,
        Provider = Provider,
        Endpoint = Endpoint,
        Region = Region,
        Bucket = Bucket,
        AccessKeyId = AccessKeyId,
        ProtectedSecretAccessKey = ProtectedSecretAccessKey,
        ResolvedSecretAccessKey = ResolvedSecretAccessKey,
        EnvOverrides = EnvOverrides,
        KeyPrefix = KeyPrefix,
        PublicBaseUrl = PublicBaseUrl,
        KnownBaseUrls = [.. KnownBaseUrls],
        ForcePathStyle = ForcePathStyle,
        UseChunkEncoding = UseChunkEncoding,
        DisablePayloadSigning = DisablePayloadSigning,
        DisableDefaultChecksumValidation = DisableDefaultChecksumValidation,
        SupportsConditionalPut = SupportsConditionalPut,
        ObjectAcl = ObjectAcl,
        AutoOffloadNewUploads = AutoOffloadNewUploads,
        KeepLocalCopy = KeepLocalCopy,
        FallbackToLocalOnError = FallbackToLocalOnError,
        EnableObjectVersioning = EnableObjectVersioning,
        CacheControl = CacheControl,
        NormalizeUrlsOnSave = NormalizeUrlsOnSave,
        RewriteDeliveryUrls = RewriteDeliveryUrls,
        RedirectMissingLocal = RedirectMissingLocal,
        DeleteRemoteOnMediaDelete = DeleteRemoteOnMediaDelete,
        ProtectExternalObjectsOnDelete = ProtectExternalObjectsOnDelete,
    };

    public string ConnectionFingerprint() =>
        string.Join(
            '|',
            Provider,
            Endpoint,
            Region,
            Bucket,
            AccessKeyId,
            ResolvedSecretAccessKey.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ForcePathStyle ? "1" : "0",
            DisableDefaultChecksumValidation ? "1" : "0",
            ProtectedSecretAccessKey);

    public static string MaskSecret(string secret)
    {
        if (string.IsNullOrEmpty(secret))
        {
            return "";
        }

        if (secret.Length <= 4)
        {
            return "****";
        }

        return "****" + secret[^4..];
    }

    /// <summary>规范化并校验 HTTP/HTTPS 基址（禁止含 UserInfo、Query 或 Fragment）。</summary>
    public static string NormalizeBaseUrl(string? raw, string fieldName, bool required)
    {
        var trimmed = (raw ?? "").Trim().TrimEnd('/');
        if (trimmed.Length == 0)
        {
            if (required)
            {
                throw new ArgumentException($"{fieldName} 不能为空。");
            }

            return "";
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || uri.UserInfo.Length > 0
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            throw new ArgumentException($"{fieldName} 必须是有效的 HTTP 或 HTTPS 地址（不能包含用户名密码、查询串或锚点）。");
        }

        return uri.AbsoluteUri.TrimEnd('/');
    }

    /// <summary>规范化对象键前缀（正斜杠、不以斜杠起止、不含 .. 或空段）。</summary>
    public static string NormalizeKeyPrefix(string? raw)
    {
        var trimmed = (raw ?? "").Replace('\\', '/').Trim().Trim('/');
        if (trimmed.Length == 0)
        {
            return "";
        }

        var segments = trimmed.Split('/');
        foreach (var seg in segments)
        {
            if (seg.Length == 0 || seg is "." or ".." || seg.Any(char.IsControl))
            {
                throw new ArgumentException($"路径前缀「{raw}」包含非法路径段。");
            }
        }

        return string.Join('/', segments);
    }
}
