using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace PersonalTracker.Application.Common;

/// <summary>
/// Validation, sanitization, plain-text extraction and conversion helpers for structured ProseMirror rich text documents.
/// </summary>
public static partial class RichTextContent
{
    public const int MaxSerializedChars = 250_000;
    private const int MaxDepth = 32;

    private static readonly HashSet<string> AllowedNodeTypes = new(StringComparer.Ordinal)
    {
        "doc",
        "paragraph",
        "text",
        "heading",
        "bullet_list",
        "ordered_list",
        "list_item",
        "task_list",
        "task_item",
        "blockquote",
        "hard_break",
        "horizontal_rule",
        "code_block",
        "image",
        "table",
        "table_row",
        "table_cell",
        "table_header"
    };

    private static readonly HashSet<string> AllowedMarkTypes = new(StringComparer.Ordinal)
    {
        "strong",
        "em",
        "u",
        "s",
        "code",
        "link",
        "sup",
        "sub"
    };

    private static readonly HashSet<string> BlockNodeTypes = new(StringComparer.Ordinal)
    {
        "paragraph",
        "heading",
        "list_item",
        "task_item",
        "blockquote",
        "code_block",
        "horizontal_rule"
    };

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"[ \t]+\n|\n[ \t]+")]
    private static partial Regex LineEdgeSpacesRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ExcessiveNewlinesRegex();

    public static bool IsRichTextDocument(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object
        && e.TryGetProperty("type", out var t)
        && t.ValueKind == JsonValueKind.String
        && t.GetString() == "doc";

    public static bool HasMeaningfulContent(JsonElement e)
    {
        if (e.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return false;
        if (e.ValueKind == JsonValueKind.String)
            return !string.IsNullOrWhiteSpace(StripHtmlToPlainText(e.GetString()!));

        if (!IsRichTextDocument(e)) return false;
        return NodeHasContent(e, 0);
    }

    public static string? ToPlainTextOrString(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.String) return e.GetString();
        if (IsRichTextDocument(e))
        {
            var text = ExtractPlainText(e);
            return text.Length > 0 ? text : null;
        }
        return null;
    }

    public static string ExtractPlainText(JsonElement e)
    {
        if (e.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return string.Empty;
        if (e.ValueKind == JsonValueKind.String)
            return StripHtmlToPlainText(e.GetString() ?? string.Empty);

        if (e.ValueKind != JsonValueKind.Object) return string.Empty;

        var sb = new StringBuilder();
        AppendNodeText(e, sb, 0);
        var raw = LineEdgeSpacesRegex().Replace(sb.ToString(), "\n");
        raw = ExcessiveNewlinesRegex().Replace(raw, "\n\n");
        return raw.Trim();
    }

    public static JsonElement? NormalizeAndValidate(JsonElement value, out string? error)
    {
        error = null;

        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;

        // Support plain text / serialized JSON string input (from imports or field type conversions).
        if (value.ValueKind == JsonValueKind.String)
        {
            var rawText = value.GetString() ?? string.Empty;
            var trimmed = rawText.Trim();
            if (trimmed.Length == 0) return null;

            if (trimmed.StartsWith('{') && TryParseDocJson(trimmed, out var parsedDoc))
                return ValidateDocElement(parsedDoc, out error);

            var clean = StripHtmlToPlainText(rawText);
            if (string.IsNullOrWhiteSpace(clean)) return null;
            return WrapPlainTextAsDoc(clean, out error);
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            error = "Rich text value must be a structured document.";
            return null;
        }

        return ValidateDocElement(value, out error);
    }

    private static JsonElement? ValidateDocElement(JsonElement doc, out string? error)
    {
        error = null;

        if (!IsRichTextDocument(doc))
        {
            error = "Rich text document must have type 'doc'.";
            return null;
        }

        var rawLength = doc.GetRawText().Length;
        if (rawLength > MaxSerializedChars)
        {
            error = $"Rich text content is too large (maximum {MaxSerializedChars:N0} characters of structured data).";
            return null;
        }

        var sanitized = SanitizeNode(doc, 0, out error);
        if (error is not null || sanitized is null) return null;

        var serialized = JsonSerializer.SerializeToElement(sanitized, JsonDefaults.Options);
        return HasMeaningfulContent(serialized) ? serialized : null;
    }

    private static Dictionary<string, object?>? SanitizeNode(JsonElement node, int depth, out string? error)
    {
        error = null;
        if (depth > MaxDepth)
        {
            error = "Rich text document nesting is too deep.";
            return null;
        }

        if (node.ValueKind != JsonValueKind.Object
            || !node.TryGetProperty("type", out var typeProp)
            || typeProp.ValueKind != JsonValueKind.String)
        {
            error = "Invalid rich text node structure.";
            return null;
        }

        var nodeType = typeProp.GetString()!;
        if (!AllowedNodeTypes.Contains(nodeType))
        {
            error = $"Unsupported rich text element '{nodeType}'.";
            return null;
        }

        var output = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = nodeType
        };

        if (node.TryGetProperty("text", out var textProp))
        {
            if (textProp.ValueKind != JsonValueKind.String)
            {
                error = "Rich text text node must contain a string.";
                return null;
            }
            output["text"] = textProp.GetString();
        }

        if (node.TryGetProperty("attrs", out var attrsProp) && attrsProp.ValueKind == JsonValueKind.Object)
        {
            var attrs = SanitizeNodeAttrs(nodeType, attrsProp, out error);
            if (error is not null) return null;
            if (attrs is { Count: > 0 }) output["attrs"] = attrs;
        }

        if (node.TryGetProperty("marks", out var marksProp) && marksProp.ValueKind == JsonValueKind.Array)
        {
            var marks = SanitizeMarks(marksProp, out error);
            if (error is not null) return null;
            if (marks.Count > 0) output["marks"] = marks;
        }

        if (node.TryGetProperty("content", out var contentProp))
        {
            if (contentProp.ValueKind != JsonValueKind.Array)
            {
                error = "Rich text node content must be an array.";
                return null;
            }

            var children = new List<Dictionary<string, object?>>();
            foreach (var child in contentProp.EnumerateArray())
            {
                var sanitizedChild = SanitizeNode(child, depth + 1, out error);
                if (error is not null || sanitizedChild is null) return null;
                children.Add(sanitizedChild);
            }
            if (children.Count > 0 || nodeType == "doc")
                output["content"] = children;
        }
        else if (nodeType == "doc")
        {
            error = "Rich text document must include content.";
            return null;
        }

        return output;
    }

    private static Dictionary<string, object?>? SanitizeNodeAttrs(string nodeType, JsonElement attrs, out string? error)
    {
        error = null;
        var clean = new Dictionary<string, object?>(StringComparer.Ordinal);

        switch (nodeType)
        {
            case "heading":
                if (attrs.TryGetProperty("level", out var lvl) && lvl.TryGetInt32(out var level))
                    clean["level"] = Math.Clamp(level, 1, 3);
                else
                    clean["level"] = 1;
                break;

            case "ordered_list":
                if (attrs.TryGetProperty("order", out var orderProp) && orderProp.TryGetInt32(out var order) && order > 0)
                    clean["order"] = order;
                break;

            case "task_item":
                var isChecked = attrs.TryGetProperty("checked", out var chk) && chk.ValueKind == JsonValueKind.True;
                clean["checked"] = isChecked;
                break;

            case "image":
                if (!attrs.TryGetProperty("src", out var srcProp) || srcProp.ValueKind != JsonValueKind.String)
                {
                    error = "Image node must specify a valid source URL.";
                    return null;
                }
                var src = srcProp.GetString()!.Trim();
                if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    error = "Base64 images are not allowed in rich text fields.";
                    return null;
                }
                if (!IsSafeUrl(src, allowMailto: false))
                {
                    error = "Rich text images must use http, https, or stored relative URLs.";
                    return null;
                }
                clean["src"] = src;
                if (attrs.TryGetProperty("alt", out var altProp) && altProp.ValueKind == JsonValueKind.String)
                    clean["alt"] = altProp.GetString();
                if (attrs.TryGetProperty("title", out var titleProp) && titleProp.ValueKind == JsonValueKind.String)
                    clean["title"] = titleProp.GetString();
                if (attrs.TryGetProperty("width", out var widthProp) && widthProp.ValueKind == JsonValueKind.String)
                    clean["width"] = widthProp.GetString();
                break;

            case "paragraph":
                if (attrs.TryGetProperty("align", out var alignProp) && alignProp.ValueKind == JsonValueKind.String)
                {
                    var a = alignProp.GetString();
                    if (a is "left" or "center" or "right" or "justify") clean["align"] = a;
                }
                break;
        }

        return clean;
    }

    private static List<Dictionary<string, object?>> SanitizeMarks(JsonElement marks, out string? error)
    {
        error = null;
        var result = new List<Dictionary<string, object?>>();

        foreach (var mark in marks.EnumerateArray())
        {
            if (mark.ValueKind != JsonValueKind.Object
                || !mark.TryGetProperty("type", out var typeProp)
                || typeProp.ValueKind != JsonValueKind.String)
            {
                error = "Invalid rich text mark.";
                return [];
            }

            var markType = typeProp.GetString()!;
            if (!AllowedMarkTypes.Contains(markType)) continue;

            var entry = new Dictionary<string, object?>(StringComparer.Ordinal) { ["type"] = markType };
            if (markType == "link")
            {
                if (!mark.TryGetProperty("attrs", out var attrsProp)
                    || attrsProp.ValueKind != JsonValueKind.Object
                    || !attrsProp.TryGetProperty("href", out var hrefProp)
                    || hrefProp.ValueKind != JsonValueKind.String)
                {
                    error = "Links must contain a valid destination URL.";
                    return [];
                }

                var href = hrefProp.GetString()!.Trim();
                if (!IsSafeUrl(href, allowMailto: true))
                {
                    error = "Links must use http://, https://, mailto:, or a relative path.";
                    return [];
                }

                var linkAttrs = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["href"] = href,
                    ["target"] = "_blank"
                };
                if (attrsProp.TryGetProperty("title", out var titleProp) && titleProp.ValueKind == JsonValueKind.String)
                    linkAttrs["title"] = titleProp.GetString();
                entry["attrs"] = linkAttrs;
            }

            result.Add(entry);
        }

        return result;
    }

    private static bool IsSafeUrl(string url, bool allowMailto)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 2048) return false;
        if (url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal)) return true;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is "http" or "https") return true;
        return allowMailto && uri.Scheme == "mailto";
    }

    private static bool NodeHasContent(JsonElement node, int depth)
    {
        if (depth > MaxDepth || node.ValueKind != JsonValueKind.Object) return false;

        if (node.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String)
        {
            var nodeType = t.GetString();
            if (nodeType == "text" && node.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                return !string.IsNullOrWhiteSpace(txt.GetString());
            if (nodeType is "image" or "horizontal_rule")
                return true;
        }

        if (node.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in content.EnumerateArray())
                if (NodeHasContent(child, depth + 1)) return true;
        }

        return false;
    }

    private static void AppendNodeText(JsonElement node, StringBuilder sb, int depth)
    {
        if (depth > MaxDepth || node.ValueKind != JsonValueKind.Object) return;

        var nodeType = node.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
            ? t.GetString()
            : null;

        if (nodeType == "text" && node.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
        {
            sb.Append(txt.GetString());
            return;
        }

        if (nodeType == "hard_break")
        {
            sb.Append('\n');
            return;
        }

        if (node.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in content.EnumerateArray())
                AppendNodeText(child, sb, depth + 1);
        }

        if (nodeType is not null && BlockNodeTypes.Contains(nodeType))
        {
            if (sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
        }
    }

    private static JsonElement WrapPlainTextAsDoc(string text, out string? error)
    {
        error = null;
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var paragraphs = lines.Select(line =>
        {
            if (string.IsNullOrEmpty(line))
                return new Dictionary<string, object?> { ["type"] = "paragraph" };

            return new Dictionary<string, object?>
            {
                ["type"] = "paragraph",
                ["content"] = new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["type"] = "text",
                        ["text"] = line
                    }
                }
            };
        }).ToList();

        var doc = new Dictionary<string, object?>
        {
            ["type"] = "doc",
            ["content"] = paragraphs
        };

        var el = JsonSerializer.SerializeToElement(doc, JsonDefaults.Options);
        if (el.GetRawText().Length > MaxSerializedChars)
            error = $"Rich text content is too large (maximum {MaxSerializedChars:N0} characters of structured data).";
        return el;
    }

    private static string StripHtmlToPlainText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var noTags = HtmlTagRegex().Replace(raw, " ");
        var decoded = WebUtility.HtmlDecode(noTags);
        return string.Join(' ', decoded.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static bool TryParseDocJson(string raw, out JsonElement element)
    {
        element = default;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (!IsRichTextDocument(doc.RootElement)) return false;
            element = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
