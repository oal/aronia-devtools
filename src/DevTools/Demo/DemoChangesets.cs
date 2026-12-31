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
    private long _revision = 1;

    /// <summary>Counts the saves in this changeset, of all its entries.</summary>
    public long Revision => Interlocked.Read(ref _revision);
    public long RevisionOf(Guid entry, string key) => _saved.TryGetValue((entry, key), out var saved) ? saved.Revision : 0;

    /// <summary>Adds an entry with nothing changed.</summary>
    public void Add(Guid entry)
    {
        lock (_made) { if (!Parts.ContainsKey(entry)) { Parts = new Dictionary<Guid, ChangesetPart>(Parts) { [entry] = ChangesetPart.Changes }; } }
    }

    public void Save(Guid entry, string key, string json)
    {
        Add(entry);
        // A host takes Markdown, and keeps the document that it makes of it.
        if (JsonNode.Parse(json) is JsonObject { Count: 1 } text && text["markdown"] is JsonValue markdown) { json = DemoValue.Document(markdown.GetValue<string>()); }
        _saved[(entry, key)] = (json, Interlocked.Increment(ref _revision));
    }

    /// <summary>The value that was saved here since. False for one that is as it was.</summary>
    public bool Has(Guid entry, string key, out string json)
    {
        json = "";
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
    private bool Changes(DemoType type, int row) => Parts.TryGetValue(type.Id(row), out var part) && part == ChangesetPart.Changes;
    public string Title(DemoType type, int row) => _saved.TryGetValue((type.Id(row), type.Fields[0].Key), out var saved) ? DemoValue.Text(saved.Json) ?? "(untitled)"
        : type.Title(row) + (Drafted(type, row) ? _ending : "");
    public string Status(DemoType type, int row) => type.Status(row) is var s && s == "published" && Changes(type, row) ? "changed" : s;
    public bool FromSharedDraft(DemoType type, int row) => type.Status(row) == "draft" && row % 3 != 0 && !Parts.ContainsKey(type.Id(row));

    public EntryDetail Of(DemoType type, int row, EntryDetail d)
    {
        // What the made-up host offers elsewhere writes to the shared draft.
        d = d with { FromSharedDraft = FromSharedDraft(type, row), Actions = [] };
        if (!Changes(type, row)) { return d; }
        var title = Title(type, row);
        var json = (JsonObject)JsonNode.Parse(d.Json)!;
        var values = (JsonObject)json["fields"]!;
        if (Drafted(type, row)) { values[d.Fields[0].Key] = title; }
        var fields = d.Fields.ToList();
        fields[0] = fields[0] with { Text = title, Raw = values[d.Fields[0].Key]!.ToJsonString() };
        for (var i = 0; i < fields.Count; i++)
        {
            if (!Has(d.Id, fields[i].Key, out var saved)) { continue; }
            values[fields[i].Key] = JsonNode.Parse(saved);
            var field = type.Find(fields[i].Key)!;
            fields[i] = fields[i] with { Text = Text(field, saved), Refs = field is References ? Refs(saved) : [], Raw = saved, Markdown = field.Kind == ColumnKind.Rich ? FieldValues.MarkdownFor(saved) : null };
        }
        return d with
        {
            Title = title, Status = Status(type, row), Json = Indented(json), Fields = fields,
            Changes = [.. fields.Zip(d.Fields).Where(p => p.First.Text != p.Second.Text).Select(p => new FieldChange(p.First.Key, p.Second.Text, p.First.Text))],
        };
    }

    private static string Indented(JsonObject json)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new() { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })) { json.WriteTo(w); }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }
}
