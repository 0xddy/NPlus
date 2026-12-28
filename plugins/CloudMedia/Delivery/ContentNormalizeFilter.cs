using System.Text.Json;
using System.Text.Json.Nodes;
using NetPress.Blocks;
using NetPress.Contents;
using NetPress.Contents.Fields;
using NetPress.Media;
using NetPress.Plugins.CloudMedia.Settings;
using NetPress.Plugins.CloudMedia.Storage;
using NetPress.Sites;

namespace NetPress.Plugins.CloudMedia.Delivery;

/// <summary>
/// ContentHooks.Normalize：内容正式保存前将云端/CDN 链接规范化回站内标准路径。
/// 严格区分 FieldTypes.Url / FeaturedImageUrl（本站绝对地址）与区块/富文本（相对 /media/...）。
/// </summary>
internal sealed class ContentNormalizeFilter(
    CloudMediaRuntimeState runtime,
    CloudObjectIndex index,
    ISiteInfo siteInfo,
    IContentTypeRegistry contentTypes)
{
    public ContentDraft Apply(ContentDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (string.Equals(draft.Type, MediaContentType.Name, StringComparison.Ordinal))
        {
            return draft;
        }

        var settings = runtime.Current;
        if (!settings.NormalizeUrlsOnSave || !settings.HasConnectionConfigured || index.Count == 0)
        {
            return draft;
        }

        var siteUrl = siteInfo.Current.Url;
        var mediaPublicPath = runtime.MediaPublicPath;
        var changed = false;

        // 1. FeaturedImageUrl（宿主要求绝对 HTTP/HTTPS URL）
        var featuredImageUrl = draft.FeaturedImageUrl;
        if (!string.IsNullOrWhiteSpace(featuredImageUrl))
        {
            var normalizedFeatured = MediaUrlRewriter.NormalizeSingleUrlToCanonical(
                featuredImageUrl,
                mediaPublicPath,
                siteUrl,
                requireAbsolute: true,
                settings,
                index);
            if (!string.Equals(normalizedFeatured, featuredImageUrl, StringComparison.Ordinal))
            {
                featuredImageUrl = normalizedFeatured;
                changed = true;
            }
        }

        // 2. 自定义声明字段（Url 保持绝对地址，RichText 规范为相对路径）
        var fields = draft.Fields;
        var typeDef = contentTypes.Find(draft.Type);
        if (typeDef is not null && draft.Fields.Count > 0)
        {
            Dictionary<string, JsonElement>? updatedFields = null;
            foreach (var fieldDef in typeDef.Fields)
            {
                if (!draft.Fields.TryGetValue(fieldDef.Name, out var elem) || elem.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var raw = elem.GetString();
                if (string.IsNullOrEmpty(raw))
                {
                    continue;
                }

                string? rewritten = fieldDef.Type switch
                {
                    FieldTypes.Url => MediaUrlRewriter.NormalizeSingleUrlToCanonical(
                        raw, mediaPublicPath, siteUrl, requireAbsolute: true, settings, index),
                    FieldTypes.RichText => MediaUrlRewriter.NormalizeHtmlToCanonical(
                        raw, mediaPublicPath, siteUrl, settings, index),
                    _ => null,
                };

                if (rewritten is not null && !string.Equals(rewritten, raw, StringComparison.Ordinal))
                {
                    updatedFields ??= draft.Fields.ToDictionary(StringComparer.Ordinal);
                    updatedFields[fieldDef.Name] = ToStringElement(rewritten);
                    changed = true;
                }
            }

            if (updatedFields is not null)
            {
                fields = updatedFields;
            }
        }

        // 3. 正文区块树（递归遍历所有 Block.Attrs 与 Children）
        var body = draft.Body;
        if (!body.IsEmpty)
        {
            var normalizedBlocks = NormalizeBlocks(body.Blocks, mediaPublicPath, siteUrl, settings, out var blocksChanged);
            if (blocksChanged)
            {
                body = new BlockTree
                {
                    Version = body.Version,
                    Blocks = normalizedBlocks,
                    IgnoredHookedBlocks = body.IgnoredHookedBlocks,
                };
                changed = true;
            }
        }

        return changed
            ? draft with { FeaturedImageUrl = featuredImageUrl, Fields = fields, Body = body }
            : draft;
    }

    private IReadOnlyList<Block> NormalizeBlocks(
        IReadOnlyList<Block> blocks,
        string mediaPublicPath,
        string siteUrl,
        CloudMediaSettings settings,
        out bool anyChanged)
    {
        anyChanged = false;
        if (blocks.Count == 0)
        {
            return blocks;
        }

        List<Block>? copy = null;
        for (var i = 0; i < blocks.Count; i++)
        {
            var original = blocks[i];
            if (original.Type is "core/code" or "core/preformatted")
            {
                if (copy is not null)
                {
                    copy.Add(original);
                }

                continue;
            }

            var blockChanged = false;
            var attrs = original.Attrs;
            if (attrs is { ValueKind: JsonValueKind.Object } objElem)
            {
                var normalizedAttrs = NormalizeAttrsObject(objElem, mediaPublicPath, siteUrl, settings, out var attrsChanged);
                if (attrsChanged)
                {
                    attrs = normalizedAttrs;
                    blockChanged = true;
                }
            }

            var children = NormalizeBlocks(original.Children, mediaPublicPath, siteUrl, settings, out var childrenChanged);
            if (childrenChanged)
            {
                blockChanged = true;
            }

            if (blockChanged)
            {
                if (copy is null)
                {
                    copy = new List<Block>(blocks.Count);
                    for (var j = 0; j < i; j++)
                    {
                        copy.Add(blocks[j]);
                    }
                }

                copy.Add(new Block
                {
                    Id = original.Id,
                    Name = original.Name,
                    Visibility = original.Visibility,
                    Type = original.Type,
                    Attrs = attrs,
                    NeedsReview = original.NeedsReview,
                    Version = original.Version,
                    Children = children,
                    Bindings = original.Bindings,
                    IgnoredHookedBlocks = original.IgnoredHookedBlocks,
                });
                anyChanged = true;
            }
            else if (copy is not null)
            {
                copy.Add(original);
            }
        }

        return copy ?? blocks;
    }

    private JsonElement NormalizeAttrsObject(
        JsonElement element,
        string mediaPublicPath,
        string siteUrl,
        CloudMediaSettings settings,
        out bool changed)
    {
        changed = false;
        var rawJson = element.GetRawText();
        if (!MayContainCloudBase(rawJson, settings))
        {
            return element;
        }

        var node = JsonNode.Parse(rawJson);
        if (node is null)
        {
            return element;
        }

        if (!RewriteNodeRecursive(node, mediaPublicPath, siteUrl, settings))
        {
            return element;
        }

        changed = true;
        using var doc = JsonDocument.Parse(node.ToJsonString());
        return doc.RootElement.Clone();
    }

    private bool RewriteNodeRecursive(JsonNode node, string mediaPublicPath, string siteUrl, CloudMediaSettings settings)
    {
        var changed = false;
        if (node is JsonObject obj)
        {
            var keys = obj.Select(static kv => kv.Key).ToArray();
            foreach (var key in keys)
            {
                var child = obj[key];
                if (child is null)
                {
                    continue;
                }

                if (child is JsonValue val && val.TryGetValue<string>(out var str) && !string.IsNullOrEmpty(str))
                {
                    var rewritten = RewriteBlockString(str, mediaPublicPath, siteUrl, settings);
                    if (!string.Equals(rewritten, str, StringComparison.Ordinal))
                    {
                        obj[key] = JsonValue.Create(rewritten);
                        changed = true;
                    }
                }
                else if (RewriteNodeRecursive(child, mediaPublicPath, siteUrl, settings))
                {
                    changed = true;
                }
            }
        }
        else if (node is JsonArray arr)
        {
            for (var i = 0; i < arr.Count; i++)
            {
                var child = arr[i];
                if (child is null)
                {
                    continue;
                }

                if (child is JsonValue val && val.TryGetValue<string>(out var str) && !string.IsNullOrEmpty(str))
                {
                    var rewritten = RewriteBlockString(str, mediaPublicPath, siteUrl, settings);
                    if (!string.Equals(rewritten, str, StringComparison.Ordinal))
                    {
                        arr[i] = JsonValue.Create(rewritten);
                        changed = true;
                    }
                }
                else if (RewriteNodeRecursive(child, mediaPublicPath, siteUrl, settings))
                {
                    changed = true;
                }
            }
        }

        return changed;
    }

    private string RewriteBlockString(string value, string mediaPublicPath, string siteUrl, CloudMediaSettings settings)
    {
        if (value.Contains('<', StringComparison.Ordinal))
        {
            return MediaUrlRewriter.NormalizeHtmlToCanonical(value, mediaPublicPath, siteUrl, settings, index);
        }

        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return MediaUrlRewriter.NormalizeSingleUrlToCanonical(
                value, mediaPublicPath, siteUrl, requireAbsolute: false, settings, index);
        }

        return value;
    }

    private static bool MayContainCloudBase(string rawJson, CloudMediaSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.PublicBaseUrl)
            && rawJson.Contains(settings.PublicBaseUrl, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var known in settings.KnownBaseUrls)
        {
            if (!string.IsNullOrWhiteSpace(known) && rawJson.Contains(known, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static JsonElement ToStringElement(string value)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(value, BlockTreeJsonContext.Default.String));
        return doc.RootElement.Clone();
    }
}
