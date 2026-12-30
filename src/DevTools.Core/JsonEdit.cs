using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Aronia.DevTools.Core;

/// <summary>Changes inside a JSON value, each of which gives a new value. What isn't changed keeps its text, so a number stays as it was written.</summary>
public static class JsonEdit
{
    private static readonly JsonDocumentOptions Strict = new() { MaxDepth = 1000, AllowDuplicateProperties = false };
    private static readonly JsonWriterOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }, Indented = Compact with { Indented = true };

    /// <summary>Reads a JSON text. Two properties with one name are an error, since a form would keep only one of them.</summary>
    public static bool TryRead(string text, out JsonElement value, out string error)
    {
        try
        {
            using var document = JsonDocument.Parse(text, Strict);
            (value, error) = (document.RootElement.Clone(), "");
            return true;
        }
        catch (JsonException e)
        {
            (value, error) = (default, Said(text, e));
            return false;
        }
    }

    /// <summary>The reader's message without its technical ending, and with the line as an editor counts it.</summary>
    private static string Said(string text, JsonException e)
    {
        if (string.IsNullOrWhiteSpace(text)) { return "There is no JSON here."; }
        var message = e.Message;
        foreach (var end in (string[])[" LineNumber:", " Path:"]) { if (message.IndexOf(end, StringComparison.Ordinal) is > 0 and var at) { message = message[..at]; } }
        return e.LineNumber is { } line ? $"Line {(line + 1).ToString(CultureInfo.InvariantCulture)}: {message}" : message;
    }

    public static JsonElement Text(string text) => Write(w => w.WriteStringValue(text));
    public static JsonElement Bool(bool value) => Write(w => w.WriteBooleanValue(value));
    public static JsonElement Null { get; } = Write(w => w.WriteNullValue());
    public static JsonElement EmptyList { get; } = Write(w => { w.WriteStartArray(); w.WriteEndArray(); });
    public static JsonElement EmptyObject { get; } = Write(w => { w.WriteStartObject(); w.WriteEndObject(); });

    public static string Pretty(JsonElement value) => System.Text.Encoding.UTF8.GetString(Bytes(value.WriteTo, Indented));

    /// <summary>The property or item that a segment of a JSON Pointer names. Null when there is none.</summary>
    public static JsonElement? Step(JsonElement? value, string segment) => value switch
    {
        { ValueKind: JsonValueKind.Object } o => o.TryGetProperty(segment, out var found) ? found : null,
        { ValueKind: JsonValueKind.Array } a => int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i < a.GetArrayLength() ? a[i] : null,
        _ => null,
    };

    /// <summary>Puts a value at a path, or takes away what is there when it is null. An object on the way that doesn't exist is made, and one that nothing is put in isn't.</summary>
    public static JsonElement? Put(JsonElement? whole, ReadOnlySpan<string> path, JsonElement? value)
    {
        if (path.Length == 0) { return value; }
        var before = Step(whole, path[0]);
        var after = Put(before, path[1..], value);
        if (before is null && after is null) { return whole; }
        return whole is { ValueKind: JsonValueKind.Array } list ? WithItem(list, int.Parse(path[0], CultureInfo.InvariantCulture), after) : WithProperty(whole, path[0], after);
    }

    private static JsonElement WithProperty(JsonElement? whole, string key, JsonElement? value) => Write(w =>
    {
        w.WriteStartObject();
        var written = false;
        if (whole is { ValueKind: JsonValueKind.Object } o)
        {
            foreach (var p in o.EnumerateObject())
            {
                if (!p.NameEquals(key)) { w.WritePropertyName(p.Name); p.Value.WriteTo(w); }
                else if (!written && value is { } v) { w.WritePropertyName(key); v.WriteTo(w); written = true; }
            }
        }
        if (!written && value is { } added) { w.WritePropertyName(key); added.WriteTo(w); }
        w.WriteEndObject();
    });

    private static JsonElement WithItem(JsonElement list, int index, JsonElement? value) => Write(w =>
    {
        w.WriteStartArray();
        var i = 0;
        foreach (var item in list.EnumerateArray()) { if (i++ != index) { item.WriteTo(w); } else if (value is { } v) { v.WriteTo(w); } }
        if (index >= i && value is { } added) { added.WriteTo(w); }
        w.WriteEndArray();
    });

    private static JsonElement Write(Action<Utf8JsonWriter> write)
    {
        using var document = JsonDocument.Parse(Bytes(write, Compact), Strict with { AllowDuplicateProperties = true });
        return document.RootElement.Clone();
    }

    private static byte[] Bytes(Action<Utf8JsonWriter> write, JsonWriterOptions options)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, options with { MaxDepth = 1000 })) { write(w); }
        return stream.ToArray();
    }
}
