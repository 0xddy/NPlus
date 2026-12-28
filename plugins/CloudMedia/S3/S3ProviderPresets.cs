namespace NetPress.Plugins.CloudMedia.S3;

/// <summary>内置 7 大 S3 兼容云厂商预设。</summary>
internal sealed record S3ProviderPreset(
    string Id,
    string Name,
    string EndpointTemplate,
    string DefaultRegion,
    bool ForcePathStyle,
    bool UseChunkEncoding,
    bool DisablePayloadSigning,
    bool DisableDefaultChecksumValidation,
    bool SupportsConditionalPut,
    string DefaultAcl,
    string Hint);

internal static class S3ProviderPresets
{
    public const string CloudflareR2 = "cloudflare-r2";
    public const string AwsS3 = "aws-s3";
    public const string AliyunOss = "aliyun-oss";
    public const string TencentCos = "tencent-cos";
    public const string QiniuKodo = "qiniu-kodo";
    public const string Minio = "minio";
    public const string CustomS3 = "custom-s3";

    public static IReadOnlyList<S3ProviderPreset> All { get; } =
    [
        new(
            CloudflareR2,
            "Cloudflare R2",
            "https://<account-id>.r2.cloudflarestorage.com",
            "auto",
            ForcePathStyle: true,
            UseChunkEncoding: false,
            DisablePayloadSigning: true,
            DisableDefaultChecksumValidation: true,
            SupportsConditionalPut: true,
            DefaultAcl: "none",
            Hint: "请填写 R2 的 S3 API 服务端点与绑定的公开自定义域名，地域保持 auto，对象访问权限保持不发送。"),
        new(
            AwsS3,
            "Amazon S3",
            "",
            "us-east-1",
            ForcePathStyle: false,
            UseChunkEncoding: true,
            DisablePayloadSigning: false,
            DisableDefaultChecksumValidation: false,
            SupportsConditionalPut: true,
            DefaultAcl: "none",
            Hint: "服务端点留空即可按地域自动解析标准 AWS S3 地址，建议配合 CloudFront 域名对外交付。"),
        new(
            AliyunOss,
            "阿里云 OSS",
            "https://oss-<region>.aliyuncs.com",
            "cn-hangzhou",
            ForcePathStyle: false,
            UseChunkEncoding: false,
            DisablePayloadSigning: false,
            DisableDefaultChecksumValidation: true,
            SupportsConditionalPut: false,
            DefaultAcl: "none",
            Hint: "阿里云 OSS S3 兼容接口需使用虚拟主机风格（关闭路径风格），地域填写 cn-hangzhou 等区域代码。"),
        new(
            TencentCos,
            "腾讯云 COS",
            "https://cos.<region>.myqcloud.com",
            "ap-guangzhou",
            ForcePathStyle: false,
            UseChunkEncoding: false,
            DisablePayloadSigning: false,
            DisableDefaultChecksumValidation: true,
            SupportsConditionalPut: false,
            DefaultAcl: "none",
            Hint: "存储桶名称需包含 APPID 后缀（例如 mybucket-1250000000），服务端点填对应地域的 cos.<region>.myqcloud.com。"),
        new(
            QiniuKodo,
            "七牛云 Kodo",
            "https://s3.<region>.qiniucs.com",
            "cn-east-1",
            ForcePathStyle: false,
            UseChunkEncoding: false,
            DisablePayloadSigning: false,
            DisableDefaultChecksumValidation: true,
            SupportsConditionalPut: false,
            DefaultAcl: "none",
            Hint: "服务端点使用七牛 S3 兼容域名（如 https://s3.cn-east-1.qiniucs.com），公开访问域名填绑定的 CDN 域名。"),
        new(
            Minio,
            "MinIO / 自建 S3",
            "https://<host>:<port>",
            "us-east-1",
            ForcePathStyle: true,
            UseChunkEncoding: false,
            DisablePayloadSigning: false,
            DisableDefaultChecksumValidation: true,
            SupportsConditionalPut: false,
            DefaultAcl: "none",
            Hint: "自建 MinIO 通常需开启路径风格；公开访问域名可指向反向代理对外暴露的存储桶路径。"),
        new(
            CustomS3,
            "通用 S3 协议 / Backblaze B2",
            "https://<s3-endpoint>",
            "us-east-1",
            ForcePathStyle: true,
            UseChunkEncoding: false,
            DisablePayloadSigning: false,
            DisableDefaultChecksumValidation: true,
            SupportsConditionalPut: false,
            DefaultAcl: "none",
            Hint: "适用于 Backblaze B2、华为云 OBS、Wasabi、Ceph RGW 等任意标准 S3 兼容对象存储。"),
    ];

    public static bool IsKnown(string? id) =>
        !string.IsNullOrWhiteSpace(id) && All.Any(p => string.Equals(p.Id, id, StringComparison.Ordinal));

    public static S3ProviderPreset GetOrDefault(string? id) =>
        All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal)) ?? All[0];
}
