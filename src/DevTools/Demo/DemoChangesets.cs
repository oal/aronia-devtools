using Aronia.DevTools.Core;

namespace Aronia.DevTools.Demo;

/// <summary>The made-up changesets as content is read through them. They are those of the list of changesets, and change the entries that it says.</summary>
public sealed class DemoChangesets(DemoContent content)
{
    private const int Count = 60;
    private static readonly string[] Endings = [" this winter", ", with new hours", " for the spring"];
    private readonly Dictionary<int, DemoView> _views = [];

    /// <summary>What has become of a changeset since: a state, or null when it is gone. The checks set it.</summary>
    public Dictionary<Guid, string?> Since { get; } = [];

    public static Guid IdOf(int i) => new($"0195f3b0-1a2b-7c3d-8e4f-{0x5a6b7c000000 + i * 0x10f1:x12}");

    // Two have the same title, and one has a title of two lines, as real ones may.
    public static string TitleOf(int i) => i switch { 14 => TitleOf(2), 8 => "Front page for the holidays\nand the first week of the new year", _ => DemoListings.ChangesetTitle(i) };

    public static bool IsFinished(string state) => state is "published" or "abandoned" or "discarded";

    private ChangesetChoice Choice(int i)
    {
        var id = IdOf(i);
        var state = Since.GetValueOrDefault(id) ?? DemoListings.ChangesetState(i).Text!;
        var owner = DemoListings.ChangesetOwner(i);
        return new(id, TitleOf(i), state == "conflicts" ? "open" : state, owner, owner == "Ines Moe", DemoListings.ChangesetUpdated(i)) { Finished = IsFinished(state), UsedByCli = i == 7 };
    }

    public ChangesetList List() => new([.. Enumerable.Range(0, Count).Where(i => !Gone(i)).Select(Choice).Where(c => !c.Finished)], false);

    private bool Gone(int i) => Since.TryGetValue(IdOf(i), out var state) && state is null;

    private int Index(Guid id) => Enumerable.Range(0, Count).Where(i => IdOf(i) == id && !Gone(i)).DefaultIfEmpty(-1).First() is >= 0 and var i ? i
        : throw new DevToolsException(Failure.NotFound, $"There is no changeset '{id}'.") { ChangesetGone = true };

    public ChangesetChoice Get(Guid id) => Choice(Index(id)) with { Entries = View(id).Parts };

    public DemoView View(Guid id)
    {
        var i = Index(id);
        lock (_views) { return _views.TryGetValue(i, out var view) ? view : _views[i] = new(content, i, Endings[i % 3]); }
    }
}

/// <summary>What one changeset has of the entries: other titles, and drafts that it has nothing of.</summary>
public sealed class DemoView
{
    private readonly string _ending;
    public int Index { get; }
    public Dictionary<Guid, ChangesetPart> Parts { get; } = [];

    public DemoView(DemoContent content, int index, string ending)
    {
        (Index, _ending) = (index, ending);
        for (var n = 0; n < Math.Min(200, DemoListings.ChangeCount(index)); n++)
        {
            var (type, row) = DemoListings.Changed(index, n);
            Parts[content[type].Id(row % content[type].Count)] = (n % 7) switch { 3 => ChangesetPart.Unpublishes, 6 => ChangesetPart.Deletes, _ => ChangesetPart.Changes };
        }
        // Some at the start of the list too, where they are seen.
        for (var row = 0; row < Math.Min(200, content["article"].Count) && DemoListings.ChangeCount(index) > 0; row++) { if ((row + index) % 9 == 4) { Parts.TryAdd(content["article"].Id(row), row % 5 == 4 ? ChangesetPart.Unpublishes : ChangesetPart.Changes); } }
    }

    private bool Changes(DemoType type, int row) => Parts.TryGetValue(type.Id(row), out var part) && part == ChangesetPart.Changes;
    public string Title(DemoType type, int row) => type.Title(row) + (Changes(type, row) ? _ending : "");
    public string Status(DemoType type, int row) => type.Status(row) is var s && s == "published" && Changes(type, row) ? "changed" : s;
    public bool FromSharedDraft(DemoType type, int row) => type.Status(row) == "draft" && row % 3 != 0 && !Parts.ContainsKey(type.Id(row));

    public EntryDetail Of(DemoType type, int row, EntryDetail d)
    {
        // What the made-up host offers elsewhere writes to the shared draft.
        d = d with { FromSharedDraft = FromSharedDraft(type, row), Actions = [] };
        if (!Changes(type, row)) { return d; }
        var title = Title(type, row);
        return d with
        {
            Title = title, Status = Status(type, row), Json = d.Json.Replace(d.Title, title),
            Fields = [d.Fields[0] with { Text = title }, .. d.Fields.Skip(1)], Changes = [new(d.Fields[0].Key, d.Title, title)],
        };
    }
}
