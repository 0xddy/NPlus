using System.Buffers;
using System.Text;
using NetPress.Plugins.CloudMedia.Admin;
using NetPress.Plugins.CloudMedia.S3;
using NetPress.Plugins.CloudMedia.Settings;
using NetPress.Plugins.CloudMedia.Storage;

namespace NetPress.Plugins.CloudMedia.Sync;

internal enum PreviewKind
{
    None = 0,
    Image = 1,
    Text = 2,
    Audio = 3,
    Video = 4,
}

internal sealed record PreviewDescriptor(PreviewKind Kind, string ContentType, bool IsJson = false);

internal sealed record BinaryPreviewStream(Stream Content, string ContentType, long SizeBytes);

/// <summary>S3 对象在线安全预览器（图片 / 文本 / 音视频）。</summary>
internal sealed class CloudObjectPreviewer(CloudMediaRuntimeState runtime, IS3ClientFactory s3Factory)
{
    public const int MaxTextPreviewBytes = 256 * 1024;
    public const long MaxBinaryPreviewBytes = 25L * 1024 * 1024;

    public static PreviewDescriptor Classify(string key)
    {
        var ext = Path.GetExtension(key ?? "").ToLowerInvariant();
        return ext switch
        {
            ".png" => new(PreviewKind.Image, "image/png"),
            ".jpg" or ".jpeg" => new(PreviewKind.Image, "image/jpeg"),
            ".webp" => new(PreviewKind.Image, "image/webp"),
            ".gif" => new(PreviewKind.Image, "image/gif"),
            ".avif" => new(PreviewKind.Image, "image/avif"),
            ".bmp" => new(PreviewKind.Image, "image/bmp"),
            ".ico" => new(PreviewKind.Image, "image/x-icon"),
            ".svg" => new(PreviewKind.Image, "image/svg+xml"),

            ".json" => new(PreviewKind.Text, "application/json; charset=utf-8", IsJson: true),
            ".txt" or ".log" or ".ini" or ".conf" or ".env" or ".toml" => new(PreviewKind.Text, "text/plain; charset=utf-8"),
            ".md" or ".markdown" => new(PreviewKind.Text, "text/markdown; charset=utf-8"),
            ".xml" => new(PreviewKind.Text, "application/xml; charset=utf-8"),
            ".csv" or ".tsv" => new(PreviewKind.Text, "text/csv; charset=utf-8"),
            ".yml" or ".yaml" => new(PreviewKind.Text, "text/yaml; charset=utf-8"),
            ".css" => new(PreviewKind.Text, "text/css; charset=utf-8"),
            ".js" or ".mjs" or ".ts" => new(PreviewKind.Text, "text/javascript; charset=utf-8"),
            ".html" or ".htm" => new(PreviewKind.Text, "text/html; charset=utf-8"),
            ".sql" or ".sh" => new(PreviewKind.Text, "text/plain; charset=utf-8"),

            ".mp3" => new(PreviewKind.Audio, "audio/mpeg"),
            ".wav" => new(PreviewKind.Audio, "audio/wav"),
            ".ogg" => new(PreviewKind.Audio, "audio/ogg"),
            ".m4a" => new(PreviewKind.Audio, "audio/mp4"),
            ".aac" => new(PreviewKind.Audio, "audio/aac"),
            ".flac" => new(PreviewKind.Audio, "audio/flac"),

            ".mp4" => new(PreviewKind.Video, "video/mp4"),
            ".webm" => new(PreviewKind.Video, "video/webm"),
            ".mov" => new(PreviewKind.Video, "video/quicktime"),
            ".ogv" => new(PreviewKind.Video, "video/ogg"),

            _ => new(PreviewKind.None, "application/octet-stream"),
        };
    }

    public static string ValidateKey(string? rawKey)
    {
        var key = (rawKey ?? "").Replace('\\', '/').Trim().TrimStart('/');
        if (key.Length == 0 || key.EndsWith('/'))
        {
            throw new ArgumentException("请提供有效的文件路径。");
        }

        foreach (var seg in key.Split('/'))
        {
            if (seg.Length == 0 || seg is "." or ".." || seg.Any(char.IsControl))
            {
                throw new ArgumentException("文件路径包含非法片段。");
            }
        }

        return key;
    }

    public async Task<ObjectTextPreviewDto> ReadTextAsync(string? rawKey, CancellationToken cancellationToken = default)
    {
        var (settings, client, key, desc) = ResolveConfigured(rawKey);
        if (desc.Kind != PreviewKind.Text)
        {
            throw new ArgumentException("当前文件类型不支持文本预览。");
        }

        // 单次 Range GET（最多拉取 256 KB + 1 字节探测是否截断），省去先 HEAD 再 GET 的额外往返且不传输多余字节。
        var read = await client.OpenReadWithMetaAsync(key, maxByteEndInclusive: MaxTextPreviewBytes, cancellationToken: cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("云端存储桶中未找到该文件。");
        await using var stream = read.Content;

        var buffer = ArrayPool<byte>.Shared.Rent(MaxTextPreviewBytes + 1);
        try
        {
            var totalRead = 0;
            while (totalRead < MaxTextPreviewBytes + 1)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(totalRead, (MaxTextPreviewBytes + 1) - totalRead), cancellationToken).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }
                totalRead += n;
            }

            var truncated = totalRead > MaxTextPreviewBytes || read.TotalSizeBytes > MaxTextPreviewBytes;
            var usableLen = Math.Min(totalRead, MaxTextPreviewBytes);
            if (truncated)
            {
                usableLen = TrimTrailingIncompleteUtf8(buffer, usableLen);
            }

            var text = DecodeUtf8WithoutBom(buffer.AsSpan(0, usableLen));
            var slash = key.LastIndexOf('/');
            var fileName = slash >= 0 ? key[(slash + 1)..] : key;
            var publicUrl = string.IsNullOrWhiteSpace(settings.PublicBaseUrl)
                ? ""
                : CloudKeyBuilder.BuildPublicUrl(settings.PublicBaseUrl, key);

            return new ObjectTextPreviewDto(
                key,
                fileName,
                read.TotalSizeBytes > 0 ? read.TotalSizeBytes : usableLen,
                desc.ContentType,
                desc.IsJson,
                text,
                truncated,
                usableLen,
                read.LastModified,
                publicUrl);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async Task<BinaryPreviewStream> OpenBinaryAsync(string? rawKey, CancellationToken cancellationToken = default)
    {
        var (_, client, key, desc) = ResolveConfigured(rawKey);
        if (desc.Kind is not (PreviewKind.Image or PreviewKind.Audio or PreviewKind.Video))
        {
            throw new ArgumentException("当前文件类型不支持在线预览。");
        }

        var read = await client.OpenReadWithMetaAsync(key, cancellationToken: cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("云端存储桶中未找到该文件。");

        if (read.TotalSizeBytes > MaxBinaryPreviewBytes)
        {
            await read.Content.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException($"文件体积超过在线预览上限（{MaxBinaryPreviewBytes / (1024 * 1024)} MB），请直接打开公开链接查看。");
        }

        return new BinaryPreviewStream(read.Content, desc.ContentType, read.TotalSizeBytes);
    }

    private (CloudMediaSettings Settings, IS3ObjectClient Client, string Key, PreviewDescriptor Desc) ResolveConfigured(string? rawKey)
    {
        var settings = runtime.Current;
        if (!settings.HasConnectionConfigured)
        {
            throw new InvalidOperationException("云存储连接尚未配置完成，无法预览文件。");
        }

        var key = ValidateKey(rawKey);
        var desc = Classify(key);
        return (settings, s3Factory.GetActiveClient(settings), key, desc);
    }

    /// <summary>在 256 KB 截断边界回退最多 3 字节，避免截断多字节 UTF-8 字符产生乱码。</summary>
    private static int TrimTrailingIncompleteUtf8(byte[] buffer, int length)
    {
        if (length == 0)
        {
            return 0;
        }

        var idx = length - 1;
        while (idx >= Math.Max(0, length - 4) && (buffer[idx] & 0xC0) == 0x80)
        {
            idx--;
        }

        var lead = buffer[idx];
        var expected = lead switch
        {
            < 0x80 => 1,
            >= 0xC2 and <= 0xDF => 2,
            >= 0xE0 and <= 0xEF => 3,
            >= 0xF0 and <= 0xF4 => 4,
            _ => 1,
        };

        return length - idx < expected ? idx : length;
    }

    private static string DecodeUtf8WithoutBom(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            bytes = bytes[3..];
        }

        return Encoding.UTF8.GetString(bytes);
    }
}
