using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;

namespace Aronia.DevTools.Core;

/// <summary>
/// What an editor needs to show a field and what it holds, and the way between the editor's text or choice and the
/// JSON a host takes, for every field kind. Rich text uses Aronia's own Markdown parser and writer (copied by
/// scripts/copy-cli.sh); Markdown is shown only when it reads back as the same document.
/// </summary>
public static class FieldValues
{
    /// <summary>The most a JSON value may nest, as in <see cref="JsonEdit"/> and Aronia's stored JSON.</summary>
    public const int MaxJsonDepth = 1000;

    /// <summary>The most characters a text or Markdown value may have and still be edited here.</summary>
    public const int MaxTextLength = 200_000;

    private static readonly JsonDocumentOptions Strict = new() { MaxDepth = MaxJsonDepth, AllowDuplicateProperties = false };
    private static readonly JsonDocumentOptions Reading = new() { MaxDepth = MaxJsonDepth };
    private static readonly JsonWriterOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly string[] TimeFormats = ["HH:mm", "HH:mm:ss", "HH:mm:ss.FFFFFFF"];

    // What each kind gets.

    /// <summary>
    /// The editor control for a field kind, reusing the form's <see cref="InputKind"/> where it fits. A kind this
    /// version doesn't know is JSON, never a guess. A list gets its item's editor.
    /// </summary>
    public static InputKind EditorOf(string kind, string? itemKind = null, string? format = null)
    {
        if (kind == "list")
        {
            return EditorOf(itemKind ?? "", null, format);
        }
        return kind switch
        {
            "text" or "slug" => InputKind.Text,
            "number" => format is "int32" or "int64" ? InputKind.Integer : InputKind.Number,
            "decimal" => InputKind.Number,
            "boolean" => InputKind.Switch,
            "enum" => InputKind.Choice,
            "date" or "time" or "instant" => InputKind.Time,
            "richText" => InputKind.Text,
            "ref" or "refs" or "asset" => InputKind.Entry,
            "blob" => InputKind.File,
            _ => InputKind.Json,
        };
    }

    /// <summary>
    /// Why a field is read-only whatever its value, as one short sentence, or null when it can be edited. Computed and
    /// retired fields, a field the model marks read-only, and the drawer's own
    /// system rows (url, place, visibility and end time), which change through their own operations.
    /// </summary>
    public static string? ReadOnlyReason(string kind, bool computed = false, bool retired = false, bool readOnly = false)
    {
        if (computed)
        {
            return "Computed values are read-only.";
        }
        if (retired)
        {
            return "This field is retired, so it is read-only.";
        }
        switch (kind)
        {
            case "url":
                return "The address is set by the page's route.";
            case "place":
                return "The place is changed by moving the page.";
            case "visibility":
                return "Who may read it is changed with its own operation.";
            case "publishUntil" or "endTime":
                return "The end time is changed with its own operation.";
        }
        if (readOnly)
        {
            return "The model marks this field as read-only.";
        }
        return null;
    }

    /// <summary>
    /// Why a value is too long to edit, as one short sentence, or null when it may be edited. A text of more than
    /// <see cref="MaxTextLength"/> characters, or rich text whose Markdown is that long, is read-only.
    /// </summary>
    public static string? TooLongToEdit(string? raw, string kind)
    {
        if (raw is null)
        {
            return null;
        }
        var tooLong = $"This text is over {MaxTextLength.ToString("N0", CultureInfo.InvariantCulture)} characters, so it is read-only.";
        if (kind == "richText")
        {
            if (MarkdownFor(raw) is { Text: null, Reason: { } reason } && reason.StartsWith("This text is over ", StringComparison.Ordinal))
            {
                return reason;
            }
            return LongText(raw) ? tooLong : null;
        }
        return LongText(raw) ? tooLong : null;
    }

    private static bool LongText(string raw)
    {
        if (!TryReadJson(raw, out var value, out _) || value.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        return value.GetString() is { Length: > MaxTextLength };
    }

    // Rich text as Markdown.

    /// <summary>
    /// Rich text as Markdown, only when the Markdown reads back as the same document once what a host adds on reading
    /// (a link's resolved url and reference stub, an embedded component's sys) is set aside. Otherwise its text is null
    /// and its reason is one short sentence. Null when raw is null or JSON null.
    /// </summary>
    public static FieldMarkdown? MarkdownFor(string? raw)
    {
        if (raw is null)
        {
            return null;
        }
        if (!TryNode(raw, out var node))
        {
            return new FieldMarkdown(null, "This value isn't readable JSON, so it can't be shown as Markdown.");
        }
        if (node is null)
        {
            return null;
        }
        if (node is not JsonObject doc)
        {
            return new FieldMarkdown(null, "This value isn't a rich-text document, so it can't be shown as Markdown.");
        }
        if (TextOf(doc["type"]) != "doc")
        {
            return new FieldMarkdown(null, "This value isn't a rich-text document, so it can't be shown as Markdown.");
        }
        string markdown;
        try
        {
            markdown = MarkdownWriter.Write(doc, new MarkdownWriteOptions { InternalLinksAsRefs = true });
        }
        catch (MarkdownTooLargeException)
        {
            return new FieldMarkdown(null, $"This text is over {MaxTextLength.ToString("N0", CultureInfo.InvariantCulture)} characters, so it can't be edited as Markdown.");
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException)
        {
            return new FieldMarkdown(null, "Markdown would not read back as this text's document, so it is edited as JSON.");
        }
        if (markdown.Length > MaxTextLength)
        {
            return new FieldMarkdown(null, $"This text is over {MaxTextLength.ToString("N0", CultureInfo.InvariantCulture)} characters, so it can't be edited as Markdown.");
        }
        MarkdownResult parsed;
        try
        {
            parsed = Markdown.ToRichText(markdown);
        }
        catch (MarkdownTooLargeException)
        {
            return new FieldMarkdown(null, "This text is too large to be written as Markdown, so it is edited as JSON.");
        }
        if (Same(NormalizeDocument(doc), NormalizeDocument(parsed.Document)))
        {
            return new FieldMarkdown(markdown, null);
        }
        return new FieldMarkdown(null, WhyNotMarkdown(doc));
    }

    /// <summary>
    /// Sets aside what a host adds to a rich-text value when it reads it: an internal link's resolved url, the type
    /// and sys of its reference (reduced to the id), and an embedded component's sys. Everything else is compared as
    /// it is, so a real difference in text, marks, attributes or structure is never hidden.
    /// </summary>
    private static JsonNode? NormalizeDocument(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
            {
                var copy = new JsonObject();
                foreach (var (name, value) in obj)
                {
                    copy[name] = NormalizeDocument(value);
                }
                if (TextOf(copy["type"]) == "component" && copy["attrs"] is JsonObject attrs)
                {
                    attrs.Remove("sys");
                }
                if (copy["marks"] is JsonArray marks)
                {
                    foreach (var mark in marks.OfType<JsonObject>())
                    {
                        if (TextOf(mark["type"]) == "link" && mark["attrs"] is JsonObject link)
                        {
                            NormalizeLink(link);
                        }
                    }
                }
                return copy;
            }
            case JsonArray array:
            {
                var copy = new JsonArray();
                foreach (var item in array)
                {
                    copy.Add(NormalizeDocument(item));
                }
                return copy;
            }
            case JsonValue value:
                return value.DeepClone();
            default:
                return null;
        }
    }

    private static void NormalizeLink(JsonObject attrs)
    {
        if (TextOf(attrs["kind"]) != "internal")
        {
            return;
        }
        attrs.Remove("url");
        attrs.Remove("locale");
        if (attrs["ref"] is JsonObject reference && TextOf(reference["id"]) is { } id)
        {
            attrs["ref"] = Guid.TryParse(id, out var parsed) ? parsed.ToString() : id;
        }
        else if (attrs["ref"] is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.GetValue<string>() is { } text)
        {
            attrs["ref"] = Guid.TryParse(text, out var parsed) ? parsed.ToString() : text;
        }
    }

    /// <summary>One short sentence for why Markdown didn't read back as the document.</summary>
    private static string WhyNotMarkdown(JsonObject doc)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        Walk(doc);
        if (found.Contains("underline")) { return "Markdown can't keep underline, subscript or superscript in this text."; }
        if (found.Contains("headingId")) { return "Markdown can't keep heading ids in this text."; }
        if (found.Contains("table")) { return "Markdown can't keep table spans, widths or alignment in this text."; }
        if (found.Contains("newTab")) { return "Markdown can't keep links that open in a new tab in this text."; }
        if (found.Contains("component")) { return "Markdown can't keep the components in this text."; }
        if (found.Contains("link")) { return "Markdown can't keep a link in this text."; }
        return "Markdown would not read back as this text's document, so it is edited as JSON.";

        void Walk(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                if (TextOf(obj["type"]) is "underline" or "subscript" or "superscript")
                {
                    found.Add("underline");
                }
                if (TextOf(obj["type"]) == "link" && obj["attrs"] is JsonObject link)
                {
                    if (TextOf(link["kind"]) == "external" && TextOf(link["href"]) is { } href && !Markdown.IsSafeHref(href))
                    {
                        found.Add("link");
                    }
                    if (link["newTab"] is JsonValue newTab && newTab.GetValueKind() == JsonValueKind.True)
                    {
                        found.Add("newTab");
                    }
                }
                if (TextOf(obj["type"]) == "heading" && obj["attrs"] is JsonObject heading && heading.ContainsKey("id"))
                {
                    found.Add("headingId");
                }
                if (TextOf(obj["type"]) is "tableHeader" or "tableCell" && obj["attrs"] is JsonObject cell && cell.Count > 0)
                {
                    found.Add("table");
                }
                if (TextOf(obj["type"]) == "component" && obj["attrs"] is JsonObject component
                    && (component["ref"] is not null || component["sys"] is JsonObject sys && sys["ref"] is not null))
                {
                    found.Add("component");
                }
                foreach (var (_, child) in obj)
                {
                    Walk(child);
                }
            }
            else if (node is JsonArray array)
            {
                foreach (var item in array)
                {
                    Walk(item);
                }
            }
        }
    }

    // Reading a field's value as text.

    /// <summary>
    /// The text an editor holds for a field's raw JSON: the string for text kinds, the exact number for a number,
    /// true or false, an entry's id for a reference, and Markdown for rich text when it reads back as the same
    /// document (otherwise the raw JSON, which is how it is edited). Null when the value is JSON null or absent.
    /// </summary>
    public static string? Text(FieldInfo field, string? raw)
    {
        if (raw is null)
        {
            return null;
        }
        if (field.Kind == "richText")
        {
            var markdown = MarkdownFor(raw);
            return markdown is null ? null : markdown.Text ?? raw;
        }
        if (field.Kind == "list")
        {
            // A list's controls take one item each; see ItemTexts.
            return raw;
        }
        if (!TryReadJson(raw, out var value, out _))
        {
            return raw;
        }
        return TextOf(field, value);
    }

    private static string? TextOf(FieldInfo field, JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }
        switch (field.Kind)
        {
            case "text" or "slug" or "enum" or "date" or "time" or "instant":
                return value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
            case "decimal":
                return value.ValueKind switch
                {
                    JsonValueKind.String => value.GetString(),
                    JsonValueKind.Number => value.GetRawText(),
                    _ => value.GetRawText(),
                };
            case "number":
                return value.ValueKind == JsonValueKind.Number ? value.GetRawText() : value.GetRawText();
            case "boolean":
                return value.ValueKind switch
                {
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    _ => value.GetRawText(),
                };
            case "ref" or "asset":
                return ReferenceId(value) ?? value.GetRawText();
            case "refs":
                return value.ValueKind == JsonValueKind.Array ? string.Join(", ", value.EnumerateArray().Select(ReferenceId).Where(id => id is not null)) : value.GetRawText();
            default:
                return value.GetRawText();
        }
    }

    /// <summary>The items of a list field as its item editor shows them, one per item.</summary>
    public static IReadOnlyList<string?> ItemTexts(FieldInfo field, string? raw)
    {
        if (raw is null || !TryReadJson(raw, out var value, out _) || value.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        var item = ItemOf(field);
        var texts = new List<string?>(value.GetArrayLength());
        foreach (var element in value.EnumerateArray())
        {
            texts.Add(TextOf(item, element));
        }
        return texts;
    }

    private static FieldInfo ItemOf(FieldInfo field) => field with { Kind = field.ItemKind ?? "", Many = false, ItemKind = null };

    // From the editor back to JSON.

    /// <summary>
    /// Whether a field's value is edited as JSON here: a JSON editor's kind, a file, or rich text that has a value
    /// which can't be Markdown. A null rich text value starts empty in the Markdown editor, since null is a separate choice.
    /// </summary>
    public static bool EditedAsJson(FieldInfo field, DetailField? value) =>
        field.Kind == "richText"
            ? value?.Markdown is { Text: null, Reason: not null }
            : field.Editor is InputKind.Json or InputKind.File || field.Kind is "json" or "object" or "objects" or "component" or "components" or "link" or "geo" or "list" or "blob";

    /// <summary>Reads an editor's text into the JSON to send, choosing Markdown or JSON for rich text from the value shown.</summary>
    public static bool TryRead(FieldInfo field, DetailField value, string? text, out string json, out string error) =>
        TryRead(field, text, EditedAsJson(field, value), out json, out error);

    /// <summary>
    /// Reads an editor's text into the JSON to send. Null text is the separate null choice and gives <c>"null"</c>.
    /// Empty text of a text kind gives <c>""</c>. A text that can't be the kind is refused with a clear sentence.
    /// With <paramref name="asJson"/>, the text is strict JSON: a property given twice, half a surrogate pair and
    /// nesting past <see cref="MaxJsonDepth"/> are errors.
    /// </summary>
    public static bool TryRead(FieldInfo field, string? text, bool asJson, out string json, out string error)
    {
        if (text is null)
        {
            (json, error) = ("null", "");
            return true;
        }
        if (asJson || field.Kind is "json" or "object" or "objects" or "component" or "components" or "link" or "geo" or "list" or "blob")
        {
            return ReadJson(field, text, out json, out error);
        }
        return ReadByKind(field, text, out json, out error);
    }

    /// <summary>Reads one item of a list field into JSON, one per editor control.</summary>
    public static bool TryReadItems(FieldInfo field, IReadOnlyList<string?> texts, out string json, out string error)
    {
        var item = ItemOf(field);
        var items = new List<string>(texts.Count);
        foreach (var text in texts)
        {
            if (text is null)
            {
                (json, error) = ("", "An item in the list can't be null.");
                return false;
            }
            if (!ReadByKind(item, text, out var one, out error))
            {
                json = "";
                return false;
            }
            items.Add(one);
        }
        json = "[" + string.Join(",", items) + "]";
        error = "";
        return true;
    }

    private static bool ReadByKind(FieldInfo field, string text, out string json, out string error)
    {
        switch (field.Kind)
        {
            case "text":
            case "slug":
            case "enum":
                return TryQuote(text, out json, out error);
            case "number":
                return ReadNumber(text, out json, out error);
            case "decimal":
                return ReadDecimal(text, out json, out error);
            case "boolean":
                return ReadBoolean(text, out json, out error);
            case "date":
                return ReadDate(text, out json, out error);
            case "time":
                return ReadTime(text, out json, out error);
            case "instant":
                return ReadInstant(text, out json, out error);
            case "richText":
                return ReadMarkdown(text, out json, out error);
            case "ref":
            case "asset":
                return ReadId(text, out json, out error);
            case "refs":
                return ReadIds(text, out json, out error);
            default:
                return ReadJson(field, text, out json, out error);
        }
    }

    private static bool TryQuote(string text, out string json, out string error)
    {
        if (HasLoneSurrogate(text))
        {
            (json, error) = ("", "The text has half of a surrogate pair.");
            return false;
        }
        (json, error) = (JsonEdit.Text(text).GetRawText(), "");
        return true;
    }

    private static bool ReadNumber(string text, out string json, out string error)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0 || !TryReadJson(trimmed, out var value, out _) || value.ValueKind != JsonValueKind.Number)
        {
            (json, error) = ("", "Write a number, such as 42.");
            return false;
        }
        if (!value.TryGetDouble(out var number) || !double.IsFinite(number))
        {
            (json, error) = ("", "This number is too large.");
            return false;
        }
        (json, error) = (value.GetRawText(), "");
        return true;
    }

    private static bool ReadDecimal(string text, out string json, out string error)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0 || !IsDecimalText(trimmed))
        {
            (json, error) = ("", "Write a decimal number without an exponent, such as 19.99.");
            return false;
        }
        return TryQuote(trimmed, out json, out error);
    }

    /// <summary>The same text Aronia's decimal field takes: no exponent, no leading zeros, and every digit kept.</summary>
    private static bool IsDecimalText(string text)
    {
        var at = text.Length > 0 && text[0] == '-' ? 1 : 0;
        if (at >= text.Length)
        {
            return false;
        }
        if (text[at] == '0')
        {
            at++;
        }
        else if (text[at] is >= '1' and <= '9')
        {
            while (at < text.Length && char.IsAsciiDigit(text[at]))
            {
                at++;
            }
        }
        else
        {
            return false;
        }
        if (at == text.Length)
        {
            return true;
        }
        if (text[at] != '.')
        {
            return false;
        }
        at++;
        var digits = at;
        while (at < text.Length && char.IsAsciiDigit(text[at]))
        {
            at++;
        }
        return at == text.Length && at > digits;
    }

    private static bool ReadBoolean(string text, out string json, out string error)
    {
        var trimmed = text.Trim();
        if (trimmed is "true" or "false")
        {
            (json, error) = (trimmed, "");
            return true;
        }
        (json, error) = ("", "Write true or false.");
        return false;
    }

    private static bool ReadDate(string text, out string json, out string error)
    {
        var trimmed = text.Trim();
        if (DateOnly.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            return TryQuote(trimmed, out json, out error);
        }
        (json, error) = ("", "Write a date as YYYY-MM-DD, such as 2027-03-01.");
        return false;
    }

    private static bool ReadTime(string text, out string json, out string error)
    {
        var trimmed = text.Trim();
        if (TimeOnly.TryParseExact(trimmed, TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            var formatted = time.ToString(time.Ticks % TimeSpan.TicksPerSecond == 0 ? "HH':'mm':'ss" : "HH':'mm':'ss'.'FFFFFFF", CultureInfo.InvariantCulture);
            return TryQuote(formatted, out json, out error);
        }
        (json, error) = ("", "Write a time as HH:mm:ss, such as 09:30:00.");
        return false;
    }

    private static bool ReadInstant(string text, out string json, out string error)
    {
        var trimmed = text.Trim();
        if (HasOffset(trimmed) && trimmed.Contains('T', StringComparison.OrdinalIgnoreCase)
            && DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var instant))
        {
            var utc = instant.UtcDateTime;
            var formatted = utc.ToString(utc.Ticks % TimeSpan.TicksPerSecond == 0 ? "yyyy'-'MM'-'dd'T'HH':'mm':'ss'Z'" : "yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'FFFFFFF'Z'", CultureInfo.InvariantCulture);
            return TryQuote(formatted, out json, out error);
        }
        (json, error) = ("", "Write an instant with an offset, such as 2027-03-01T09:30:00Z.");
        return false;
    }

    private static bool HasOffset(string text) =>
        text.EndsWith('Z') || text.EndsWith('z')
        || (text.Length >= 6 && text[^6] is '+' or '-' && text[^3] == ':'
            && char.IsAsciiDigit(text[^5]) && char.IsAsciiDigit(text[^4]) && char.IsAsciiDigit(text[^2]) && char.IsAsciiDigit(text[^1]));

    private static bool ReadMarkdown(string text, out string json, out string error)
    {
        if (HasLoneSurrogate(text))
        {
            (json, error) = ("", "The text has half of a surrogate pair.");
            return false;
        }
        if (text.Length > MaxTextLength)
        {
            (json, error) = ("", $"This Markdown is {text.Length.ToString("N0", CultureInfo.InvariantCulture)} characters; at most {MaxTextLength.ToString("N0", CultureInfo.InvariantCulture)} are taken in one value.");
            return false;
        }
        try
        {
            var parsed = Markdown.ToRichText(text);
            (json, error) = (WriteJson(w => parsed.Document.WriteTo(w)), "");
            return true;
        }
        catch (MarkdownTooLargeException e)
        {
            (json, error) = ("", e.Message);
            return false;
        }
    }

    /// <summary>
    /// What the text says in Markdown that rich text can't hold, one sentence for each kind, with the line of the first. A save goes through and leaves it out
    /// or keeps it as plain text, so the person must see this before.
    /// </summary>
    public static IReadOnlyList<string> MarkdownNotes(string text)
    {
        MarkdownResult parsed;
        try
        {
            parsed = Markdown.ToRichText(text);
        }
        catch (MarkdownTooLargeException)
        {
            // Reading it as the value says so.
            return [];
        }
        return [.. parsed.Unsupported.Select(kind =>
        {
            var line = parsed.Issues.FirstOrDefault(i => i.Kind == kind)?.Line;
            var what = kind switch
            {
                "directive" => "A component that isn't well formed or at the top level is kept as text",
                "html" => "HTML is kept as text or left out",
                "image" => "An image is left out. Use a component for it",
                "keyLink" => "A link to a key only works in a plan. Link with aronia: and the entry's id",
                "nesting" => "Something is nested too deep, and is kept as text",
                "tableAlignment" => "The alignment of a table's columns is left out",
                "unsafeLink" => "A link with an unsafe address is left out",
                _ => $"Something isn't supported ({kind})",
            };
            return line is { } at ? $"Line {at.ToString(CultureInfo.InvariantCulture)}: {what}." : $"{what}.";
        })];
    }

    private static bool ReadId(string text, out string json, out string error)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            (json, error) = ("", "Choose an entry.");
            return false;
        }
        if (!Guid.TryParse(trimmed, out var id))
        {
            (json, error) = ("", "Write an entry id, such as 0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90.");
            return false;
        }
        return TryQuote(id.ToString(), out json, out error);
    }

    private static bool ReadIds(string text, out string json, out string error)
    {
        var ids = new List<string>();
        foreach (var part in text.Split([',', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = part.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }
            if (!Guid.TryParse(trimmed, out var id))
            {
                (json, error) = ("", $"'{trimmed}' isn't an entry id.");
                return false;
            }
            ids.Add(id.ToString());
        }
        (json, error) = ("[" + string.Join(",", ids.Select(id => JsonEdit.Text(id).GetRawText())) + "]", "");
        return true;
    }

    /// <summary>
    /// Reads strict JSON for a field edited as JSON: one property per name, whole surrogate pairs, and nesting no
    /// deeper than <see cref="MaxJsonDepth"/>. Numbers keep every digit as they were written.
    /// </summary>
    public static bool TryReadJson(string text, out JsonElement value, out string error)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "There is no JSON here.";
            return false;
        }
        if (HasLoneSurrogate(text))
        {
            error = "The JSON has half of a surrogate pair.";
            return false;
        }
        byte[] bytes;
        try
        {
            bytes = StrictUtf8.GetBytes(text);
        }
        catch (EncoderFallbackException)
        {
            error = "The JSON has half of a surrogate pair.";
            return false;
        }
        // A \u escape can write half a pair, which JsonDocument only refuses when the text is read.
        if (bytes.AsSpan().IndexOf("\\u"u8) >= 0)
        {
            try
            {
                var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = MaxJsonDepth, AllowMultipleValues = false });
                while (reader.Read())
                {
                    if (reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName && reader.ValueIsEscaped
                        && reader.ValueSpan.IndexOf("\\u"u8) >= 0)
                    {
                        reader.GetString();
                    }
                }
            }
            catch (InvalidOperationException)
            {
                error = "The JSON has half of a surrogate pair.";
                return false;
            }
            catch (JsonException e)
            {
                error = Said(e);
                return false;
            }
        }
        try
        {
            using var document = JsonDocument.Parse(bytes, Strict);
            value = document.RootElement.Clone();
            error = "";
            return true;
        }
        catch (JsonException e)
        {
            error = Said(e);
            return false;
        }
    }

    private static bool ReadJson(FieldInfo field, string text, out string json, out string error)
    {
        if (!TryReadJson(text, out var value, out error))
        {
            json = "";
            return false;
        }
        if (ShapeProblem(field.Kind, value) is { } problem)
        {
            (json, error) = ("", problem);
            return false;
        }
        (json, error) = (value.GetRawText(), "");
        return true;
    }

    private static string? ShapeProblem(string kind, JsonElement value) => kind switch
    {
        "text" or "slug" or "enum" => value.ValueKind == JsonValueKind.String ? null : "This field takes text.",
        "number" => value.ValueKind == JsonValueKind.Number ? null : "This field takes a number.",
        "decimal" => value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? null : "This field takes a decimal number.",
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False ? null : "This field takes true or false.",
        "date" or "time" or "instant" => value.ValueKind == JsonValueKind.String ? null : "This field takes a date or time as text.",
        "list" or "refs" or "objects" or "components" => value.ValueKind == JsonValueKind.Array ? null : "This field takes a list.",
        "object" or "link" or "geo" or "blob" or "component" => value.ValueKind == JsonValueKind.Object ? null : "This field takes a JSON object.",
        "ref" or "asset" => value.ValueKind is JsonValueKind.Object or JsonValueKind.String ? null : "This field takes an entry id or a reference object.",
        "richText" => value.ValueKind == JsonValueKind.Object && value.TryGetProperty("type", out var type)
            && type.ValueKind == JsonValueKind.String && type.GetString() == "doc"
            ? null
            : "Rich text must be a document with \"type\": \"doc\".",
        _ => null,
    };

    private static string Said(JsonException e)
    {
        var message = e.Message;
        foreach (var end in (string[])[" LineNumber:", " Path:"])
        {
            if (message.IndexOf(end, StringComparison.Ordinal) is > 0 and var at)
            {
                message = message[..at];
            }
        }
        return e.LineNumber is { } line ? $"Line {(line + 1).ToString(CultureInfo.InvariantCulture)}: {message}" : message;
    }

    private static bool HasLoneSurrogate(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                {
                    return true;
                }
                i++;
            }
            else if (char.IsLowSurrogate(text[i]))
            {
                return true;
            }
        }
        return false;
    }

    // Whether an editor's text differs from the value it was opened with.

    /// <summary>
    /// Whether the editor's text is a change from the value it was opened with, choosing Markdown or JSON for rich
    /// text from the value shown. Unchanged text is never a change, so opening a value and saving sends nothing.
    /// </summary>
    public static bool Changed(FieldInfo field, DetailField value, string? text) =>
        Changed(field, value.Raw, text, EditedAsJson(field, value));

    /// <summary>The same, from the raw JSON directly.</summary>
    public static bool Changed(FieldInfo field, string? raw, string? text, bool asJson)
    {
        if (text is null)
        {
            return raw is not null && !IsNull(raw);
        }
        if (raw is null)
        {
            return true;
        }
        if (asJson ? text == raw : field.Kind != "richText" && text == Text(field, raw))
        {
            // Nothing was typed. The host may write a value in another way than this does, or hold one that this can't read.
            return false;
        }
        if (!TryRead(field, text, asJson, out var json, out _))
        {
            // Something is typed that can't be saved yet; the editor shows the error.
            return true;
        }
        if (IsNull(raw))
        {
            return !IsNull(json);
        }
        if (IsNull(json))
        {
            return true;
        }
        if (field.Kind == "richText")
        {
            return !SameRichText(raw, json);
        }
        if (field.Kind is "ref" or "asset")
        {
            return !string.Equals(ReferenceIdOf(raw), ReferenceIdOf(json), StringComparison.Ordinal);
        }
        if (field.Kind == "refs")
        {
            return !SameIds(raw, json);
        }
        if (field.Kind == "decimal")
        {
            return !string.Equals(DecimalKey(raw), DecimalKey(json), StringComparison.Ordinal);
        }
        if (field.Kind == "blob")
        {
            return !SameFile(raw, json);
        }
        return !SameJson(raw, json);
    }

    /// <summary>Whether two values of a <c>blob</c> field are the same. What the host says of a file (its type, size and address) isn't part of the value.</summary>
    public static bool SameFile(string left, string right)
    {
        if (!TryNode(left, out var a) || !TryNode(right, out var b))
        {
            return false;
        }
        return a is JsonObject one && b is JsonObject other && TextOf(one["sha256"]) is { } sha
            ? sha == TextOf(other["sha256"]) && Same(one["name"], other["name"]) && Same(one["focalPoint"], other["focalPoint"])
            : Same(a, b);
    }

    /// <summary>A decimal's digits as written, whether the host sent it as a string or a number.</summary>
    private static string? DecimalKey(string json)
    {
        if (!TryReadJson(json, out var value, out _))
        {
            return null;
        }
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    /// <summary>Whether the list's item texts are a change from the value it was opened with.</summary>
    public static bool ChangedItems(FieldInfo field, string? raw, IReadOnlyList<string?> texts)
    {
        if (raw is null)
        {
            return texts.Count > 0;
        }
        if (!IsNull(raw) && texts.SequenceEqual(ItemTexts(field, raw)))
        {
            return false;
        }
        if (!TryReadItems(field, texts, out var json, out _))
        {
            return true;
        }
        if (IsNull(raw))
        {
            return !IsNull(json);
        }
        return !SameJson(raw, json);
    }

    private static bool SameRichText(string raw, string json)
    {
        if (!TryNode(raw, out var left) || !TryNode(json, out var right))
        {
            return false;
        }
        return Same(NormalizeDocument(left), NormalizeDocument(right));
    }

    private static bool SameJson(string left, string right)
    {
        if (!TryNode(left, out var a) || !TryNode(right, out var b))
        {
            return false;
        }
        return Same(a, b);
    }

    private static bool SameIds(string left, string right)
    {
        if (!TryReadJson(left, out var a, out _) || !TryReadJson(right, out var b, out _)
            || a.ValueKind != JsonValueKind.Array || b.ValueKind != JsonValueKind.Array || a.GetArrayLength() != b.GetArrayLength())
        {
            return false;
        }
        var first = a.EnumerateArray().ToList();
        var second = b.EnumerateArray().ToList();
        for (var i = 0; i < first.Count; i++)
        {
            if (!string.Equals(ReferenceId(first[i]), ReferenceId(second[i]), StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static string? ReferenceIdOf(string json) =>
        TryReadJson(json, out var value, out _) ? ReferenceId(value) : null;

    private static string? ReferenceId(JsonElement value)
    {
        string? text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Object when value.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String => idElement.GetString(),
            _ => null,
        };
        if (text is null)
        {
            return null;
        }
        return Guid.TryParse(text, out var id) ? id.ToString() : text;
    }

    private static bool IsNull(string raw)
    {
        if (!TryReadJson(raw, out var value, out _))
        {
            return false;
        }
        return value.ValueKind == JsonValueKind.Null;
    }

    private static bool TryNode(string json, out JsonNode? node)
    {
        try
        {
            node = JsonNode.Parse(json, documentOptions: Reading);
            return true;
        }
        catch (JsonException)
        {
            node = null;
            return false;
        }
    }

    private static bool Same(JsonNode? left, JsonNode? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }
        if (left is JsonObject leftObject && right is JsonObject rightObject)
        {
            if (leftObject.Count != rightObject.Count)
            {
                return false;
            }
            foreach (var (name, value) in leftObject)
            {
                if (!rightObject.TryGetPropertyValue(name, out var other) || !Same(value, other))
                {
                    return false;
                }
            }
            return true;
        }
        if (left is JsonArray leftArray && right is JsonArray rightArray)
        {
            if (leftArray.Count != rightArray.Count)
            {
                return false;
            }
            for (var i = 0; i < leftArray.Count; i++)
            {
                if (!Same(leftArray[i], rightArray[i]))
                {
                    return false;
                }
            }
            return true;
        }
        if (left is JsonValue leftValue && right is JsonValue rightValue)
        {
            var leftKind = leftValue.GetValueKind();
            if (leftKind != rightValue.GetValueKind())
            {
                return false;
            }
            return leftKind switch
            {
                JsonValueKind.String => string.Equals(leftValue.GetValue<string>(), rightValue.GetValue<string>(), StringComparison.Ordinal),
                // Compare a number's written digits, not a rounded double, so very large numbers are never taken as equal.
                JsonValueKind.Number => string.Equals(leftValue.ToJsonString(), rightValue.ToJsonString(), StringComparison.Ordinal),
                _ => true,
            };
        }
        return false;
    }

    private static string? TextOf(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    private static string WriteJson(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, Compact))
        {
            write(writer);
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    // A field key in a patch.

    /// <summary>
    /// Whether a field key can be a top-level field in an Aronia patch. Field keys are C# property names in camelCase:
    /// Aronia's model generator takes <c>^[a-z][A-Za-z0-9]{0,63}$</c> (ModelParser.KeyPattern), and its patch parser
    /// reads a dot as the next segment (Drafts.SegmentPattern, EntryWrites.TopField). A key with a dot or bracket can't be
    /// a top-level field.
    /// </summary>
    public static bool IsPatchKey(string? key)
    {
        if (key is null || key.Length == 0 || key.Length > 64 || key[0] is < 'a' or > 'z')
        {
            return false;
        }
        foreach (var ch in key)
        {
            if (ch is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9')))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// The key for a top-level field in a patch (<c>set</c> or a plan's <c>set</c>): the field's own key, unchanged.
    /// Aronia reads a dot in a patch key as a path (<c>a.b</c> is field <c>a</c>, field <c>b</c> inside it) and has no
    /// escape for a dot, so a key such as <c>a.b</c> can never address a top-level field. This refuses it rather than
    /// send a write to another field.
    /// </summary>
    public static string PatchKey(string key) =>
        IsPatchKey(key)
            ? key
            : throw new ArgumentException($"'{key}' isn't a top-level field key: the host reads a dot or a bracket in it as a path.", nameof(key));
}
