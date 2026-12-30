using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Demo;

/// <summary>
/// Draws an answer as the host's Answers.Read does: warnings first, then changes and items, then every other list and
/// object under its own name. Single values are facts under the names they have in the JSON.
/// </summary>
internal static class DemoAnswers
{
    private const string More = "This is one page, and the host has more. Its 'next' is the cursor for the next call.";

    public static RecordDetail Read(string title, string json)
    {
        using var document = JsonDocument.Parse(json);
        return Read(title, document.RootElement);
    }

    public static RecordDetail Read(string title, JsonElement answer)
    {
        try
        {
            return Draw(title, answer);
        }
        catch (InvalidOperationException)
        {
            return new RecordDetail("", title, null, [], [], answer.GetRawText());
        }
    }

    private static RecordDetail Draw(string title, JsonElement answer)
    {
        var facts = new List<Fact>();
        var sections = new List<Section>();
        if (answer.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in answer.EnumerateObject())
            {
                AddFact(facts, property.Name, property.Value.ValueKind == JsonValueKind.Array ? null : Cell(property.Name, property.Value));
            }
            if (List(answer, "warnings") is { } warnings && warnings.GetArrayLength() > 0)
            {
                sections.Add(Records("warnings", "Warnings", warnings, Tone.Attention));
            }
            var more = answer.TryGetProperty("next", out var next) && next.ValueKind is not (JsonValueKind.Null or JsonValueKind.False);
            if (List(answer, "changes") is { } changes)
            {
                sections.Add(Changes(changes) with { Note = more ? More : changes.GetArrayLength() == 0 ? "No changes." : null });
            }
            if (List(answer, "items") is { } items)
            {
                sections.Add(Records("items", "Items", items, Tone.Plain) with
                {
                    Total = Int(answer, "total"),
                    Note = more ? More : items.GetArrayLength() == 0 ? "No items." : null,
                });
            }
            foreach (var property in answer.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.Array && property.Name is not ("warnings" or "changes" or "items") && property.Value.GetArrayLength() > 0)
                {
                    sections.Add(Records(property.Name, property.Name, property.Value, Tone.Plain));
                }
                else if (property.Value.ValueKind == JsonValueKind.Object && Parts(property.Name, property.Value) is { Records.Count: > 0 } parts)
                {
                    sections.Add(parts);
                }
            }
        }
        return new RecordDetail("", title, null, facts, sections, Pretty(answer));
    }

    private static JsonElement? List(JsonElement answer, string name) =>
        answer.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list : null;

    private static RecordsSection Parts(string name, JsonElement part) =>
        new(name, name, [new("name", ColumnKind.Text), new("value", ColumnKind.Text)],
            [.. Cells(part).Select(c => (c.Name, Value: Cell(c.Name, c.Value))).Where(c => c.Value?.Text is { Length: > 0 }).Select(c => new Record(null, [new Value(c.Name), c.Value!]))]);

    private static Value? Cell(string name, JsonElement value, Tone tone = Tone.Plain) => value.ValueKind switch
    {
        JsonValueKind.True or JsonValueKind.False => new Value(value.GetBoolean() ? "yes" : "no", double.NaN, tone),
        JsonValueKind.Number => new Value(value.GetRawText(), value.TryGetDouble(out var number) ? number : double.NaN, tone),
        JsonValueKind.String when IsTime(name) && Ticks(value) is not 0 and var ticks => new Value(Time(ticks), ticks, tone),
        JsonValueKind.String => new Value(value.GetString(), double.NaN, tone),
        JsonValueKind.Array when Line(value) is { Length: > 0 } line => new Value(line, double.NaN, tone),
        _ => null,
    };

    private static string Line(JsonElement list)
    {
        const int Shown = 10;
        var names = list.EnumerateArray().Take(Shown).Select(i => i.ValueKind == JsonValueKind.Object ? Named(i) : ValueText(i) ?? "null");
        var more = list.GetArrayLength() - Shown;
        return string.Join(", ", names) + (more > 0 ? $" and {more} more" : "");
        static string Named(JsonElement item) => First(item, "path", "locale", "title", "name", "key", "type", "id") ?? Compact(item, 60);
    }

    private static bool IsTime(string name) => name == "at" || name.EndsWith("At", StringComparison.Ordinal);

    private static RecordsSection Records(string key, string title, JsonElement list, Tone tone)
    {
        var columns = new List<RecordColumn>();
        foreach (var item in list.EnumerateArray())
        {
            foreach (var (name, value) in Cells(item))
            {
                if (Cell(name, value) is not null && !columns.Exists(c => c.Key == name))
                {
                    columns.Add(new RecordColumn(name, value.ValueKind switch
                    {
                        JsonValueKind.Number => ColumnKind.Number,
                        JsonValueKind.True or JsonValueKind.False => ColumnKind.Boolean,
                        _ => IsTime(name) ? ColumnKind.Date : ColumnKind.Text,
                    }));
                }
            }
        }
        var records = new List<Record>();
        foreach (var item in list.EnumerateArray())
        {
            var cells = Cells(item).ToDictionary(c => c.Name, c => Cell(c.Name, c.Value, tone), StringComparer.Ordinal);
            records.Add(new Record(null, [.. columns.Select(c => cells.GetValueOrDefault(c.Key) ?? new Value(null))]));
        }
        return new RecordsSection(key, title, columns, records);
    }

    private static IEnumerable<(string Name, JsonElement Value)> Cells(JsonElement item) =>
        item.ValueKind == JsonValueKind.Object
            ? item.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Select(g => (g.Key, g.Last().Value))
            : [("value", item)];

    private static ChangesSection Changes(JsonElement list)
    {
        var fields = new List<FieldChange>();
        var others = new List<Change>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object && Str(item, "path") is { } path
                && (item.TryGetProperty("before", out _) || item.TryGetProperty("after", out _)))
            {
                fields.Add(new FieldChange(Str(item, "locale") is { Length: > 0 } locale ? $"[{locale}] {path}" : path, Side(item, "before"), Side(item, "after")));
                continue;
            }
            var title = First(item, "title", "name", "path", "key", "type", "entry", "id") ?? Compact(item, 200);
            others.Add(new Change(title, new Value(First(item, "action", "kind", "outcome") ?? "change"), null, []));
        }
        if (fields.Count > 0)
        {
            others.Insert(0, new Change("Fields", new Value("update"), null, fields));
        }
        return new ChangesSection("changes", "Changes", others);
    }

    private static string? Side(JsonElement change, string name) => change.TryGetProperty(name, out var value) ? ValueText(value) : null;

    private static string? First(JsonElement item, params string[] names) =>
        item.ValueKind == JsonValueKind.String ? item.GetString() : names.Select(n => Str(item, n)).FirstOrDefault(t => !string.IsNullOrEmpty(t));

    private static string? Str(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? Int(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;

    private static void AddFact(List<Fact> facts, string label, Value? value)
    {
        if (value?.Text is { Length: > 0 })
        {
            facts.Add(new Fact(label, value));
        }
    }

    private static long Ticks(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } text)
        {
            return 0;
        }
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var offset)
            ? offset.UtcTicks
            : 0;
    }

    private static string Time(long ticks) =>
        new DateTime(ticks, DateTimeKind.Utc).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static string? ValueText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => Compact(value, 500),
    };

    private static string Compact(JsonElement value, int max)
    {
        var text = value.GetRawText();
        return text.Length <= max ? text : max <= 1 ? text[..max] : text[..(max - 1)] + "…";
    }

    private static string Pretty(JsonElement value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            value.WriteTo(writer);
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
