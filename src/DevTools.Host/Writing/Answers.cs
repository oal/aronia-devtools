using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// Draws the answer of any operation as a record: warnings first, then <c>changes</c> and <c>items</c>, then every other list and object under its own
/// name. Single values are facts under the names they have in the JSON. What isn't drawn is in <see cref="RecordDetail.Json"/>, which has the whole answer.
/// Public for the demo, which draws its made-up answers the same way.
/// </summary>
public static class Answers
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
            return title == Adopt.Name && Adoption.Draw(title, answer) is { } adoption ? adoption : Draw(title, answer);
        }
        catch (InvalidOperationException)
        {
            // Text that isn't valid Unicode can't be drawn. An answer must never be lost for that: the call was carried out.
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
                RecordReader.AddFact(facts, property.Name, property.Value.ValueKind == JsonValueKind.Array ? null : Cell(property.Name, property.Value));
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
                    Total = RecordReader.Int(answer, "total"),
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
        return new RecordDetail("", title, null, facts, sections, JsonValues.Pretty(answer));
    }

    private static JsonElement? List(JsonElement answer, string name) =>
        answer.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list : null;

    /// <summary>An object's values, one in each row. Those that are null or empty are left out.</summary>
    private static RecordsSection Parts(string name, JsonElement part) =>
        new(name, name, [new("name", ColumnKind.Text), new("value", ColumnKind.Text)],
            [.. Cells(part).Select(c => (c.Name, Value: Cell(c.Name, c.Value))).Where(c => c.Value?.Text is { Length: > 0 }).Select(c => new Record(null, [new Value(c.Name), c.Value!]))]);

    /// <summary>A single value, or a short list on one line. Null for an object, an empty list and null.</summary>
    private static Value? Cell(string name, JsonElement value, Tone tone = Tone.Plain) => value.ValueKind switch
    {
        JsonValueKind.True or JsonValueKind.False => RecordReader.YesNo(value.GetBoolean(), tone),
        JsonValueKind.Number => new Value(value.GetRawText(), JsonValues.Number(value) ?? double.NaN, tone),
        JsonValueKind.String when IsTime(name) && JsonValues.Ticks(value) is not 0 and var ticks => RecordReader.Time(ticks, tone),
        JsonValueKind.String => new Value(value.GetString(), double.NaN, tone),
        JsonValueKind.Array when Line(value) is { Length: > 0 } line => new Value(line, double.NaN, tone),
        _ => null,
    };

    /// <summary>What a list holds, by the name of each, such as <c>en, nb</c>. A long one ends with how many more there are.</summary>
    private static string Line(JsonElement list)
    {
        const int Shown = 10;
        var names = list.EnumerateArray().Take(Shown).Select(i => i.ValueKind == JsonValueKind.Object ? Named(i) : JsonValues.ValueText(i) ?? "null");
        var more = list.GetArrayLength() - Shown;
        return string.Join(", ", names) + (more > 0 ? $" and {more} more" : "");
        static string Named(JsonElement item) => First(item, "path", "locale", "title", "name", "key", "type", "id") ?? JsonValues.Compact(item, 60);
    }

    private static bool IsTime(string name) => name == "at" || name.EndsWith("At", StringComparison.Ordinal);

    /// <summary>A row for each item, and a column for each name that holds a single value in any of them.</summary>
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

    /// <summary>An item's values by name. An item that is a value itself is under <c>value</c>. The last of two with one name counts, as in <see cref="JsonElement"/>.</summary>
    private static IEnumerable<(string Name, JsonElement Value)> Cells(JsonElement item) =>
        item.ValueKind == JsonValueKind.Object
            ? item.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Select(g => (g.Key, g.Last().Value))
            : [("value", item)];

    /// <summary>What an entry write changed is a list of fields, drawn as one change. Any other change is drawn by itself.</summary>
    private static ChangesSection Changes(JsonElement list)
    {
        var fields = new List<FieldChange>();
        var others = new List<Change>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object && JsonValues.String(item, "path") is { } path
                && (item.TryGetProperty("before", out _) || item.TryGetProperty("after", out _)))
            {
                fields.Add(new FieldChange(JsonValues.String(item, "locale") is { Length: > 0 } locale ? $"[{locale}] {path}" : path, Side(item, "before"), Side(item, "after")));
                continue;
            }
            var title = First(item, "title", "name", "path", "key", "type", "entry", "id") ?? JsonValues.Compact(item, 200);
            others.Add(new Change(title, new Value(First(item, "action", "kind", "outcome") ?? "change"), null, []));
        }
        if (fields.Count > 0)
        {
            others.Insert(0, new Change("Fields", new Value("update"), null, fields));
        }
        return new ChangesSection("changes", "Changes", others);
    }

    private static string? Side(JsonElement change, string name) => change.TryGetProperty(name, out var value) ? JsonValues.ValueText(value) : null;

    private static string? First(JsonElement item, params string[] names) =>
        item.ValueKind == JsonValueKind.String ? item.GetString() : names.Select(n => JsonValues.String(item, n)).FirstOrDefault(t => !string.IsNullOrEmpty(t));
}
