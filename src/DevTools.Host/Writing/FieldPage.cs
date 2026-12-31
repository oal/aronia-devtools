using System.Globalization;
using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>An entry of a change of one field in many, as it is read for the review.</summary>
/// <param name="Value">The field's value that a step would write over, as the host's JSON.</param>
/// <param name="Enters">Whether the step brings a shared draft into the changeset, with all its fields.</param>
/// <param name="Why">Why it can't be part of the plan, or null.</param>
public sealed record FieldEntry(Guid Id, string Title, string? Locale, string Value, long Revision, bool Enters, string? Why, IReadOnlyList<string> Open);

/// <summary>What the review of one field in many entries shows. The demo draws its own with it.</summary>
public sealed class FieldPage(TypeInfo type, FieldInfo field, string? locale, Guid? changeset, string? text)
{
    /// <summary>What a review of this kind can't show.</summary>
    public const string Gap = "The entries are read once more right before the call, and nothing is sent if the field has changed in any of them. "
        + "A short gap remains: a change that comes after that reading is written over.";

    /// <summary>The most characters of one value in the review, which may have a thousand of them.</summary>
    private const int MostShown = 2000;

    /// <summary>The most old values that are counted. Each entry has its own value too, and the entries must come soon after.</summary>
    private const int MostValues = 8;

    private static readonly JsonDocumentOptions Deep = new() { MaxDepth = 1000 };
    private readonly List<Change> _out = [];
    private readonly Dictionary<Guid, List<Value>> _notes = [];
    private readonly List<Record> _warnings = [];

    public List<Guid> Out { get; } = [];

    public void TakeOut(FieldEntry entry, IReadOnlyList<string> why)
    {
        Out.Add(entry.Id);
        _out.Add(new Change(entry.Title, new Value("can't be set", Tone: Tone.Bad), Of(entry), []) { Notes = [.. why.Select(w => new Value(w, Tone: Tone.Bad))] });
    }

    /// <summary>The host's warnings, each with its entry. Who has an entry open is told already, and the host doesn't say which entry it is.</summary>
    public void Warn(IReadOnlyList<FieldEntry> steps, IReadOnlyList<JsonElement> warnings)
    {
        foreach (var warning in warnings)
        {
            var message = JsonValues.String(warning, "message") ?? JsonValues.String(warning, "code") ?? "";
            if (JsonValues.String(warning, "path") is { } path && path.StartsWith("/steps/", StringComparison.Ordinal) && Leading(path.AsSpan(7)) is { } index && index < steps.Count)
            {
                if (!_notes.TryGetValue(steps[index].Id, out var notes))
                {
                    _notes[steps[index].Id] = notes = [];
                }
                notes.Add(new Value(StepOf(message)?.Text ?? message, Tone: Tone.Attention));
            }
            else if (JsonValues.String(warning, "code") != "leasedBy" || steps.All(s => s.Open.Count == 0))
            {
                _warnings.Add(new Record(null, [new Value(message, Tone: Tone.Attention)]));
            }
        }
    }

    private EntryTarget Of(FieldEntry entry) => new(new EntryRef(entry.Id, type.Key, entry.Title), entry.Locale, changeset?.ToString());

    /// <param name="moved">What the list showed for the entries that have another value now.</param>
    public RecordDetail Draw(IReadOnlyList<FieldEntry> steps, int same, IReadOnlyDictionary<Guid, string?> moved, string json)
    {
        var all = type.Fields.Any(f => f.Localized);
        Fact Count(string label, int count, Tone tone = Tone.Plain) => new(label, new Value(count.ToString("N0", CultureInfo.InvariantCulture), count, tone));
        var facts = new List<Fact>
        {
            new("Field", new Value(field.Key)), new("New value", Words(text)),
            Count("Entries that change", steps.Count), Count("Entries that have it already", same),
        };
        if (all)
        {
            facts.Insert(1, new("Language", new Value(!field.Localized ? "All languages of each entry, which share this field" : locale ?? "The default language of each entry")));
        }
        void Some(string label, int count, Tone tone) { if (count > 0) { facts.Add(Count(label, count, tone)); } }
        Some("Changed since the list was read", steps.Count(s => moved.ContainsKey(s.Id)), Tone.Attention);
        Some("Open in the admin", steps.Count(s => s.Open.Count > 0), Tone.Attention);
        Some("Shared drafts that come along", steps.Count(s => s.Enters), Tone.Attention);
        Some("Entries that can't be part of it", _out.Count, Tone.Bad);

        var sections = new List<Section>();
        if (_out.Count > 0)
        {
            sections.Add(new ChangesSection("takeOut", "Can't be part of it", _out));
        }
        if (_warnings.Count > 0)
        {
            sections.Add(new RecordsSection("warnings", "Warnings", [new("message", ColumnKind.Text)], _warnings));
        }
        if (steps.Count > 0)
        {
            var before = steps.GroupBy(s => Plain(field, s.Value), StringComparer.Ordinal).OrderByDescending(g => g.Count()).ToList();
            sections.Add(new RecordsSection("from", "Values that are replaced", [new("value", ColumnKind.Text), new("entries", ColumnKind.Number)],
                [.. before.Take(MostValues).Select(g => new Record(null, [Words(Shown(field, g.First().Value)), new Value(g.Count().ToString("N0", CultureInfo.InvariantCulture), g.Count())]))]) { Total = before.Count });
            sections.Add(new ChangesSection("entries", "Entries", [.. steps.Select(s => new Change(s.Title, new Value("update"), Of(s), [new FieldChange(field.Key, Shown(field, s.Value), text)])
            {
                Notes = [.. Notes(s, moved)],
            })]) { Total = steps.Count });
        }
        return new RecordDetail("", $"Set {field.Key} in {steps.Count.ToString("N0", CultureInfo.InvariantCulture)} {(steps.Count == 1 ? "entry" : "entries")}", null, facts, sections, json) { Ordered = true };
    }

    private IEnumerable<Value> Notes(FieldEntry entry, IReadOnlyDictionary<Guid, string?> moved)
    {
        if (moved.TryGetValue(entry.Id, out var before))
        {
            yield return new Value($"It has changed since the list was read. It was {(before is null ? "empty" : before)} there.", Tone: Tone.Attention);
        }
        foreach (var open in entry.Open)
        {
            yield return new Value(open, Tone: Tone.Attention);
        }
        if (entry.Enters)
        {
            yield return new Value("The changeset has no draft of this part yet and it isn't published, so its shared draft is added as it is, with this change.", Tone: Tone.Attention);
        }
        foreach (var note in _notes.GetValueOrDefault(entry.Id) ?? [])
        {
            yield return note;
        }
    }

    private static Value Words(string? text) => text switch { null => new Value("no value", Tone: Tone.Quiet), "" => new Value("empty text", Tone: Tone.Quiet), _ => new Value(text) };

    /// <summary>Why it can't be run, or null when it can.</summary>
    public string? NothingToDo(int changing) => Out.Count > 0
        ? $"{(Out.Count == 1 ? "One entry" : $"{Out.Count:N0} entries")} can't be part of it, and it is all the entries or none. Take {(Out.Count == 1 ? "it" : "them")} out and check again."
        : changing == 0 ? "Every chosen entry has this value already." : null;

    // Values.

    /// <summary>Whether two values are the same. A reference is its entry: what the host adds to it, such as a title, is no part of the value.</summary>
    public static bool Is(FieldInfo field, string a, string b)
    {
        if (field.Editor == InputKind.Entry)
        {
            return Plain(field, a) == Plain(field, b);
        }
        using var left = JsonDocument.Parse(a, Deep);
        using var right = JsonDocument.Parse(b, Deep);
        try
        {
            return JsonElement.DeepEquals(left.RootElement, right.RootElement);
        }
        catch (InvalidOperationException)
        {
            // Half a surrogate pair, which has no text.
            return a == b;
        }
    }

    /// <summary>A value as text that is the same for the same value: ids for references, and otherwise its JSON written in one way.</summary>
    private static string Plain(FieldInfo field, string json)
    {
        using var value = JsonDocument.Parse(json, Deep);
        try
        {
            return field.Editor == InputKind.Entry && References(value.RootElement) is { } ids ? (field.Many ? "[" : "") + string.Join(",", ids) : JsonValues.Pretty(value.RootElement);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            // Text that isn't valid Unicode, which the host has from elsewhere.
            return json;
        }
    }

    /// <summary>The entries that a reference or a list of them names. Null when it is something else.</summary>
    internal static List<Guid>? References(JsonElement value)
    {
        var ids = new List<Guid>();
        foreach (var item in value.ValueKind == JsonValueKind.Array ? [.. value.EnumerateArray()] : new[] { value })
        {
            if ((item.ValueKind == JsonValueKind.String && Guid.TryParse(item.GetString(), out var id)) || (JsonValues.GuidOf(item, "id") is { } inside && (id = inside) != Guid.Empty))
            {
                ids.Add(id);
                continue;
            }
            return null;
        }
        return ids;
    }

    public static string? Shown(FieldInfo field, string json)
    {
        using var value = JsonDocument.Parse(json, Deep);
        string? text;
        try
        {
            text = field.Kind == "list" ? JsonValues.Summary(value.RootElement, field.Kind) : Workspace.DetailText(value.RootElement, field.Kind);
        }
        catch (InvalidOperationException)
        {
            text = json;
        }
        return text is { Length: > MostShown } ? $"{text[..MostShown]} … and {text.Length - MostShown:N0} more characters" : value.RootElement.ValueKind == JsonValueKind.Null ? null : text ?? "";
    }

    /// <summary>The host begins what it says of a step with <c>Step 3 (set 'the id'): </c>, which says less than the entry's title does.</summary>
    internal static (int Index, string Text)? StepOf(string message)
    {
        const string Start = "Step ", Middle = "'): ";
        return message.StartsWith(Start, StringComparison.Ordinal) && Leading(message.AsSpan(Start.Length)) is { } index && message.IndexOf(Middle, StringComparison.Ordinal) is > 0 and var end
            ? (index, message[(end + Middle.Length)..]) : null;
    }

    internal static int? Leading(ReadOnlySpan<char> text)
    {
        var end = 0;
        while (end < text.Length && char.IsAsciiDigit(text[end]))
        {
            end++;
        }
        return int.TryParse(text[..end], NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
    }
}
