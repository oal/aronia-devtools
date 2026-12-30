using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Aronia.Explorer.Core;

namespace Aronia.Explorer.Host;

/// <summary>Reading Aronia's JSON answers without reflection, and turning values into short text.</summary>
internal static class JsonValues
{
    public static string? String(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static bool Bool(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    public static Guid? GuidOf(JsonElement obj, string name)
    {
        var text = String(obj, name);
        return text is not null && System.Guid.TryParse(text, out var id) ? id : null;
    }

    public static double? Number(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) ? number : null;

    /// <summary>A date or instant as UTC ticks; 0 when missing or unreadable.</summary>
    public static long Ticks(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return 0;
        }
        var text = value.GetString();
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var offset))
        {
            return offset.UtcTicks;
        }
        return 0;
    }

    public static long Ticks(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? Ticks(value) : 0;

    public static string? Scalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => Compact(value, 200),
    };

    public static string? LinkText(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return Scalar(value);
        }
        if (String(value, "url") is { Length: > 0 } url)
        {
            return url;
        }
        if (value.TryGetProperty("ref", out var target) && target.ValueKind == JsonValueKind.Object)
        {
            return RefTitle(target) ?? String(target, "id");
        }
        return String(value, "href");
    }

    public static string? RefTitle(JsonElement target) =>
        target.ValueKind == JsonValueKind.Object && target.TryGetProperty("sys", out var sys) && sys.ValueKind == JsonValueKind.Object
            ? String(sys, "title")
            : null;

    /// <summary>A direct reference (a ref or asset field): its id, type and title.</summary>
    public static EntryRef? DirectRef(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        var id = GuidOf(value, "id");
        var type = String(value, "type");
        if (id is null || type is null)
        {
            return null;
        }
        return new EntryRef(id.Value, type, RefTitle(value));
    }

    /// <summary>A refs or asset-list value: the references it holds.</summary>
    public static List<EntryRef> RefArray(JsonElement value)
    {
        var refs = new List<EntryRef>();
        if (value.ValueKind != JsonValueKind.Array)
        {
            return refs;
        }
        foreach (var item in value.EnumerateArray())
        {
            if (DirectRef(item) is { } direct)
            {
                refs.Add(direct);
            }
            else
            {
                refs.AddRange(AllRefs(item));
            }
        }
        return refs;
    }

    /// <summary>
    /// Every reference inside a value, at any depth: a ref or asset stub, or the target of an
    /// internal link, including inside components and plain objects.
    /// </summary>
    public static List<EntryRef> AllRefs(JsonElement value)
    {
        var result = new List<EntryRef>();
        var seen = new HashSet<(Guid, string)>();
        Walk(value);
        return result;

        void Walk(JsonElement node)
        {
            if (node.ValueKind == JsonValueKind.Object)
            {
                if (DirectRef(node) is { } direct && seen.Add((direct.Id, direct.Type)))
                {
                    result.Add(direct);
                }
                foreach (var property in node.EnumerateObject())
                {
                    Walk(property.Value);
                }
            }
            else if (node.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in node.EnumerateArray())
                {
                    Walk(item);
                }
            }
        }
    }

    /// <summary>Short one-line text for a cell, by the field's schema kind.</summary>
    public static string? Summary(JsonElement value, string fieldKind)
    {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }
        switch (fieldKind)
        {
            case "link":
                return LinkText(value);
            case "blob":
                if (value.ValueKind == JsonValueKind.Object)
                {
                    var name = String(value, "name");
                    var media = String(value, "mediaType");
                    return name is null ? Compact(value, 200) : media is null ? name : $"{name} ({media})";
                }
                return Scalar(value);
            case "components":
                if (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0)
                {
                    var types = new List<string>();
                    foreach (var item in value.EnumerateArray())
                    {
                        types.Add(String(item, "type") ?? "component");
                    }
                    return $"{types.Count} component{(types.Count == 1 ? "" : "s")}: {string.Join(", ", types)}";
                }
                return "0 components";
            case "objects":
                if (value.ValueKind == JsonValueKind.Array)
                {
                    return $"{value.GetArrayLength()} objects";
                }
                return Compact(value, 200);
            case "list":
                if (value.ValueKind == JsonValueKind.Array)
                {
                    return Truncate(string.Join(", ", value.EnumerateArray().Select(Scalar).Where(t => t is not null)), 200);
                }
                return Compact(value, 200);
            case "object":
            case "json":
            case "geo":
                return Compact(value, 200);
            default:
                if (value.ValueKind is JsonValueKind.String)
                {
                    return value.GetString();
                }
                if (value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                {
                    return value.GetRawText();
                }
                return NullIfEmpty(Compact(value, 200));
        }
    }

    private static string? NullIfEmpty(string text) => text.Length == 0 ? null : text;

    public static string Compact(JsonElement value, int max)
    {
        var raw = value.GetRawText();
        return Truncate(raw, max) ?? "";
    }

    public static string? Truncate(string? text, int max)
    {
        if (text is null || text.Length <= max)
        {
            return text;
        }
        return max <= 1 ? text[..max] : text[..(max - 1)] + "…";
    }

    /// <summary>The plain text of a rich-text document, up to <paramref name="max"/> characters (int.MaxValue: all of it).</summary>
    public static string RichText(JsonElement value, int max = int.MaxValue)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            return value.GetString() ?? "";
        }
        if (value.ValueKind != JsonValueKind.Object)
        {
            return "";
        }
        var text = new StringBuilder();
        Append(value, text, max);
        var result = text.ToString().Trim();
        return max == int.MaxValue ? result : Truncate(result, max) ?? "";
    }

    private static void Append(JsonElement node, StringBuilder text, int max)
    {
        if (text.Length > max)
        {
            return;
        }
        if (node.ValueKind == JsonValueKind.Object)
        {
            if (String(node, "type") == "hardBreak")
            {
                NewLine(text);
                return;
            }
            if (String(node, "text") is { } literal)
            {
                var limit = max == int.MaxValue ? int.MaxValue : max + 1;
                var take = (int)Math.Min(literal.Length, Math.Max(0L, (long)limit - text.Length));
                if (take > 0)
                {
                    text.Append(literal, 0, take);
                }
            }
            if (node.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in content.EnumerateArray())
                {
                    Append(child, text, max);
                    if (text.Length > max)
                    {
                        return;
                    }
                    if (IsBlock(child))
                    {
                        NewLine(text);
                    }
                }
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in node.EnumerateArray())
            {
                Append(child, text, max);
                if (text.Length > max)
                {
                    return;
                }
            }
        }
    }

    private static bool IsBlock(JsonElement node) =>
        String(node, "type") is "paragraph" or "heading" or "listItem" or "blockquote" or "codeBlock" or "tableRow" or "horizontalRule";

    private static void NewLine(StringBuilder text)
    {
        if (text.Length > 0 && text[^1] != '\n')
        {
            text.Append('\n');
        }
    }

    /// <summary>The JSON value indented, as the host's own answer for the detail panel.</summary>
    public static string Pretty(JsonElement value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            value.WriteTo(writer);
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>A value for a change (published or draft side): text as it is, rich text plain, references by title.</summary>
    public static string? ValueText(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }
        if (value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }
        if (value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
        {
            return value.GetRawText();
        }
        if (DirectRef(value) is { } direct)
        {
            return direct.Title ?? direct.Id.ToString();
        }
        if (value.ValueKind == JsonValueKind.Object && String(value, "type") == "doc")
        {
            return RichText(value);
        }
        return Compact(value, 500);
    }
}
