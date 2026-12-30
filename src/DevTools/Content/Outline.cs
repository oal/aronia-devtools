using System.Text;
using System.Text.Json;

namespace Aronia.DevTools;

/// <summary>Components and objects as indented lines, without the brackets, quotes and commas. The JSON part has the value as the host gave it.</summary>
public static class Outline
{
    /// <summary>The same text when it isn't a JSON object or list.</summary>
    public static string Of(string text)
    {
        if (text.AsSpan().TrimStart() is not ['{' or '[', ..]) { return text; }
        try
        {
            using var json = JsonDocument.Parse(text);
            var to = new StringBuilder();
            Write(to, json.RootElement, 0);
            return to.ToString().Trim('\n');
        }
        // A long value may be cut, and is then no longer JSON.
        catch (JsonException) { return text; }
    }

    private static void Line(StringBuilder to, int depth, string text)
    {
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n')) { to.Append(' ', depth * 2).Append(line).Append('\n'); }
    }

    private static void Write(StringBuilder to, JsonElement value, int depth)
    {
        if (Short(value) is { } text) { Line(to, depth, text); return; }
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                if (Short(item) is { } line) { Line(to, depth, line); continue; }
                // Objects without a type have nothing else that tells where the next one starts.
                if (item.ValueKind == JsonValueKind.Object && !IsComponent(item)) { Line(to, depth, "-"); Write(to, item, depth + 1); } else { Write(to, item, depth); }
            }
            return;
        }
        if (IsComponent(value))
        {
            var (type, key) = (String(value, "type"), String(value, "key"));
            Line(to, depth, type is null ? $"({key})" : key is null ? type : $"{type} ({key})");
            Write(to, value.GetProperty("fields"), depth + 1);
            return;
        }
        foreach (var p in value.EnumerateObject())
        {
            if (Short(p.Value) is { } line && !line.Contains('\n')) { Line(to, depth, $"{p.Name}: {line}"); }
            else { Line(to, depth, p.Name + ":"); Write(to, p.Value, depth + 1); }
        }
    }

    private static bool IsComponent(JsonElement v) => v.ValueKind == JsonValueKind.Object && (String(v, "type") ?? String(v, "key")) is not null && v.TryGetProperty("fields", out var f) && f.ValueKind == JsonValueKind.Object;
    private static string? String(JsonElement v, string name) => v.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    /// <summary>What fits without lines of its own: plain values, rich text as its text, and a reference as what it refers to.</summary>
    private static string? Short(JsonElement v)
    {
        switch (v.ValueKind)
        {
            case JsonValueKind.String: return v.GetString() is { Length: > 0 } s ? s : "empty text";
            case JsonValueKind.Array: return v.GetArrayLength() == 0 ? "none" : null;
            case JsonValueKind.Object:
                if (IsComponent(v)) { return null; }
                if (String(v, "type") is not { } type) { return v.EnumerateObject().Any() ? null : "empty"; }
                if (type == "doc" && v.TryGetProperty("content", out var content)) { var text = new StringBuilder(); Words(text, content); return text.ToString().Trim() is { Length: > 0 } words ? words : "empty text"; }
                if (String(v, "id") is not { } id) { return null; }
                var title = v.TryGetProperty("sys", out var sys) && sys.ValueKind == JsonValueKind.Object ? String(sys, "title") : null;
                return $"{type} {title ?? id}";
            default: return v.GetRawText();
        }
    }

    private static void Words(StringBuilder to, JsonElement nodes)
    {
        if (nodes.ValueKind != JsonValueKind.Array) { return; }
        foreach (var node in nodes.EnumerateArray())
        {
            if (node.ValueKind != JsonValueKind.Object) { continue; }
            if (String(node, "text") is { } text) { to.Append(text); continue; }
            if (String(node, "type") == "hardBreak") { to.Append('\n'); }
            if (!node.TryGetProperty("content", out var inner)) { continue; }
            Words(to, inner);
            if (to.Length > 0 && to[^1] != '\n') { to.Append('\n'); }
        }
    }
}
