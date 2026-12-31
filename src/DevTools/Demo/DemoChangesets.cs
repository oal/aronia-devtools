using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Demo;

/// <summary>The made-up changesets as content is read through them. They are those of the list of changesets, and change the entries that it says.</summary>
public sealed class DemoChangesets(DemoContent content)
{
    private const int Count = 60;
    private static readonly string[] Endings = [" this winter", ", with new hours", " for the spring"];
    private readonly Dictionary<int, DemoView> _views = [];
    private readonly ConcurrentDictionary<int, string> _titles = [];
    private int _made;

    /// <summary>What has become of a changeset since: a state, or null when it is gone. The checks set it.</summary>
    public Dictionary<Guid, string?> Since { get; } = [];

    public static Guid IdOf(int i) => new($"0195f3b0-1a2b-7c3d-8e4f-{0x5a6b7c000000 + i * 0x10f1:x12}");

    // Two have the same title, and one has a title of two lines, as real ones may.
    public static string TitleOf(int i) => i switch { 14 => TitleOf(2), 8 => "Front page for the holidays\nand the first week of the new year", _ => DemoListings.ChangesetTitle(i) };

    public static bool IsFinished(string state) => state is "published" or "abandoned" or "discarded";

    /// <summary>Makes an empty one, as the first save on this machine does.</summary>
    public ChangesetChoice Make(string? title = null)
    {
        var i = Count + Interlocked.Increment(ref _made) - 1;
        if (title is not null) { _titles[i] = title; }
        return Choice(i);
    }

    private ChangesetChoice Choice(int i)
    {
        var id = IdOf(i);
        if (i >= Count)
        {
            var now = Since.GetValueOrDefault(id) ?? "open";
            return new(id, _titles.GetValueOrDefault(i, EditTarget.NewTitle), now, "Ines Moe", true, new(2026, 12, 29, 15, 0, 0, TimeSpan.Zero)) { Finished = IsFinished(now) };
        }
        var state = Since.GetValueOrDefault(id) ?? DemoListings.ChangesetState(i).Text!;
        var owner = DemoListings.ChangesetOwner(i);
        return new(id, TitleOf(i), state == "conflicts" ? "open" : state, owner, owner == "Ines Moe", DemoListings.ChangesetUpdated(i)) { Finished = IsFinished(state), UsedByCli = i == 7 };
    }

    public ChangesetList List() => new([.. Enumerable.Range(0, Count + _made).Where(i => !Gone(i)).Select(Choice).Where(c => !c.Finished)], false);

    private bool Gone(int i) => Since.TryGetValue(IdOf(i), out var state) && state is null;

    private int Index(Guid id) => Enumerable.Range(0, Count + _made).Where(i => IdOf(i) == id && !Gone(i)).DefaultIfEmpty(-1).First() is >= 0 and var i ? i
        : throw new DevToolsException(Failure.NotFound, $"There is no changeset '{id}'.") { ChangesetGone = true };

    public ChangesetChoice Get(Guid id) => Choice(Index(id)) with { Entries = View(id).Parts };

    public DemoView View(Guid id)
    {
        var i = Index(id);
        lock (_views) { return _views.TryGetValue(i, out var view) ? view : _views[i] = new(content, i, Endings[i % 3], i >= Count); }
    }
}

/// <summary>What one changeset has of the entries: other titles, and drafts that it has nothing of.</summary>
public sealed class DemoView
{
    private readonly string _ending;
    private readonly DemoContent _content;
    public int Index { get; }
    /// <summary>Replaced and never changed, since the window reads it while a save adds to it.</summary>
    public IReadOnlyDictionary<Guid, ChangesetPart> Parts { get; private set; }
    private readonly Dictionary<Guid, ChangesetPart> _made = [];
    private readonly ConcurrentDictionary<(Guid Entry, string Key), (string Json, long Revision)> _saved = [];
    // The entries that were made here, by type, the languages that entries got here, and what those languages have of their own.
    private readonly ConcurrentDictionary<string, int[]> _rows = [];
    private readonly ConcurrentDictionary<Guid, string[]> _languages = [];
    private readonly ConcurrentDictionary<(Guid Entry, string Language, string Key), (string Json, long Revision)> _own = [];
    private long _revision = 1;

    /// <summary>Counts the saves in this changeset, of all its entries.</summary>
    public long Revision => Interlocked.Read(ref _revision);
    public long RevisionOf(Guid entry, string key, string? language = null) =>
        Own(entry, key, language) ? _own.TryGetValue((entry, language!, key), out var own) ? own.Revision : 0 : _saved.TryGetValue((entry, key), out var saved) ? saved.Revision : 0;

    /// <summary>The rows of the type's entries that were made here.</summary>
    public int[] Made(string type) => _rows.GetValueOrDefault(type) ?? [];

    /// <summary>Makes an entry, or gives it a language. Only what is written stands in it.</summary>
    public void Make(DemoType type, int row, string language, JsonObject fields)
    {
        var id = type.Id(row);
        lock (_made) { Parts = new Dictionary<Guid, ChangesetPart>(Parts) { [id] = ChangesetPart.Creates }; }
        _languages[id] = [language];
        foreach (var (key, value) in fields) { Save(id, key, value?.ToJsonString() ?? "null"); }
        _rows.AddOrUpdate(type.Key, [row], (_, rows) => [.. rows, row]);
    }

    public void AddLanguage(Guid entry, IReadOnlyList<string> has, string language, JsonObject fields)
    {
        Add(entry);
        _languages[entry] = [.. Languages(entry, has), language];
        _new[(entry, language)] = true;
        foreach (var (key, value) in fields) { Save(entry, key, value?.ToJsonString() ?? "null", language); }
    }
    private readonly ConcurrentDictionary<(Guid, string), bool> _new = [];
    public IReadOnlyList<string> Languages(Guid entry, IReadOnlyList<string> has) => _languages.GetValueOrDefault(entry) ?? has;

    /// <summary>Whether the language was added here and the field is one that it has of its own. The made-up host has the same text in the languages it began with.</summary>
    private bool Own(Guid entry, string key, string? language) =>
        language is not null && !_new.IsEmpty && _new.ContainsKey((entry, language)) && _content.Find(entry).Type.Info.Fields.Any(f => f.Key == key && f.Localized);

    /// <summary>Adds an entry with nothing changed.</summary>
    public void Add(Guid entry)
    {
        lock (_made) { if (!Parts.ContainsKey(entry)) { Parts = new Dictionary<Guid, ChangesetPart>(Parts) { [entry] = ChangesetPart.Changes }; } }
    }

    public void Save(Guid entry, string key, string json, string? language = null)
    {
        Add(entry);
        // A host takes Markdown, and keeps the document that it makes of it.
        if (JsonNode.Parse(json) is JsonObject { Count: 1 } text && text["markdown"] is JsonValue markdown) { json = DemoValue.Document(markdown.GetValue<string>()); }
        var saved = (json, Interlocked.Increment(ref _revision));
        if (Own(entry, key, language)) { _own[(entry, language!, key)] = saved; } else { _saved[(entry, key)] = saved; }
    }

    /// <summary>The value that was saved here since. False for one that is as it was.</summary>
    public bool Has(Guid entry, string key, out string json, string? language = null)
    {
        json = "";
        if (Own(entry, key, language)) { json = _own.TryGetValue((entry, language!, key), out var own) ? own.Json : "null"; return true; }
        if (_saved.IsEmpty || !_saved.TryGetValue((entry, key), out var saved)) { return false; }
        json = saved.Json;
        return true;
    }

    /// <summary>The entries that a saved value refers to.</summary>
    public IReadOnlyList<EntryRef> Refs(string json) => JsonNode.Parse(json) switch
    {
        JsonArray all => [.. all.Select(One).OfType<EntryRef>()],
        JsonValue one when One(one) is { } entry => [entry],
        _ => [],
    };

    private EntryRef? One(JsonNode? id)
    {
        if (id is not JsonValue value || !value.TryGetValue<string>(out var text) || !Guid.TryParse(text, out var guid)) { return null; }
        var (type, row) = _content.Find(guid);
        return new(guid, type.Key, Title(type, row));
    }

    public string? Text(Values field, string json) => field is References ? Refs(json) is { Count: > 0 } refs ? string.Join(", ", refs.Select(r => r.Title)) : null
        : field.Kind == ColumnKind.Number && double.TryParse(json, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number.ToString("#,0.######", System.Globalization.CultureInfo.InvariantCulture) : DemoValue.Text(json);

    public DemoView(DemoContent content, int index, string ending, bool empty = false)
    {
        (Index, _ending, _content, Parts) = (index, ending, content, _made);
        if (empty) { return; }
        for (var n = 0; n < Math.Min(200, DemoListings.ChangeCount(index)); n++)
        {
            var (type, row) = DemoListings.Changed(index, n);
            _made[content[type].Id(row % content[type].Count)] = (n % 7) switch { 3 => ChangesetPart.Unpublishes, 6 => ChangesetPart.Deletes, _ => ChangesetPart.Changes };
        }
        // Some at the start of the list too, where they are seen.
        for (var row = 0; row < Math.Min(200, content["article"].Count) && DemoListings.ChangeCount(index) > 0; row++) { if ((row + index) % 9 == 4) { _made.TryAdd(content["article"].Id(row), row % 5 == 4 ? ChangesetPart.Unpublishes : ChangesetPart.Changes); } }
    }

    /// <summary>Whether it had a draft from the start. Those have another title.</summary>
    private bool Drafted(DemoType type, int row) => _made.TryGetValue(type.Id(row), out var part) && part == ChangesetPart.Changes;
    private bool Changes(DemoType type, int row) => Parts.TryGetValue(type.Id(row), out var part) && part is ChangesetPart.Changes or ChangesetPart.Creates;
    public string Title(DemoType type, int row, string? language = null) => Has(type.Id(row), type.Fields[0].Key, out var saved, language) ? DemoValue.Text(saved) ?? "(untitled)"
        : type.Title(row) + (Drafted(type, row) ? _ending : "");
    public string Status(DemoType type, int row) => type.Status(row) is var s && s == "published" && Changes(type, row) ? "changed" : s;
    public bool FromSharedDraft(DemoType type, int row) => type.Status(row) == "draft" && row % 3 != 0 && !Parts.ContainsKey(type.Id(row));

    /// <param name="asked">The language that was asked for, or null for the entry's first.</param>
    public EntryDetail Of(DemoType type, int row, EntryDetail d, string? asked = null)
    {
        var (first, languages) = (d.Locales, Languages(d.Id, d.Locales));
        // What the made-up host offers elsewhere writes to the shared draft.
        d = d with { FromSharedDraft = FromSharedDraft(type, row), Actions = [], Locales = languages, Locale = asked ?? languages[0] };
        if (!Changes(type, row)) { return d; }
        var added = languages.Contains(d.Locale) && !first.Contains(d.Locale);
        var title = Title(type, row, d.Locale);
        var json = (JsonObject)JsonNode.Parse(d.Json)!;
        var values = (JsonObject)json["fields"]!;
        if (Drafted(type, row)) { values[d.Fields[0].Key] = title; }
        var fields = d.Fields.ToList();
        fields[0] = fields[0] with { Text = title, Raw = values[d.Fields[0].Key]?.ToJsonString() ?? "null" };
        for (var i = 0; i < fields.Count; i++)
        {
            if (!Has(d.Id, fields[i].Key, out var saved, d.Locale)) { continue; }
            values[fields[i].Key] = JsonNode.Parse(saved);
            var field = type.Find(fields[i].Key)!;
            fields[i] = fields[i] with { Text = Text(field, saved), Refs = field is References ? Refs(saved) : [], Raw = saved, Markdown = field.Kind == ColumnKind.Rich ? FieldValues.MarkdownFor(saved) : null };
        }
        return d with
        {
            Title = title, Status = Status(type, row), Json = Indented(json), Fields = fields,
            Changes = [.. fields.Zip(d.Fields).Where(p => p.First.Text != p.Second.Text).Select(p => new FieldChange(p.First.Key, added && type.Info.Fields.Any(f => f.Key == p.First.Key && f.Localized) ? null : p.Second.Text, p.First.Text))],
        };
    }

    private static string Indented(JsonObject json)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new() { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })) { json.WriteTo(w); }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }
}
