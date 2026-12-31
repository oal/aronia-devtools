using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Aronia.DevTools.Core;
using Xunit;

namespace Aronia.DevTools.Checks;

/// <summary>A small workspace of its own for the finder's checks, with answerable searches.</summary>
public sealed class FindEnvironments : IEnvironments
{
    public static readonly Uri Url = new("https://local.example.com/");
    public static readonly Guid One = Guid.Parse("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90");
    public static readonly Guid Two = Guid.Parse("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f91");
    public static readonly Guid Three = Guid.Parse("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f92");

    public FindWorkspace Workspace { get; } = new();

    public FindEnvironments(Func<string, string?, string?, CancellationToken, Task<FoundEntries>>? find = null)
    {
        Workspace.Find = find ?? ((_, _, _, _) => Task.FromResult(new FoundEntries([], null)));
    }

    public Task<IReadOnlyList<EnvironmentRef>> ListAsync(string? projectFolder, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<EnvironmentRef>>([new("local", Url, null, true)]);

    public Task<IWorkspace> OpenAsync(EnvironmentRef environment, CancellationToken ct) => Task.FromResult<IWorkspace>(Workspace);

    public Task SignInAsync(EnvironmentRef environment, bool admin, CancellationToken ct) => Task.CompletedTask;

    public static FoundEntry Entry(Guid id, string title, string type = "article", string locale = "en", string status = "published",
        string? url = "/articles/item", string? snippet = null) =>
        new(new EntryRef(id, type, title), locale, status, url, snippet);
}

public sealed class FindWorkspace : IWorkspace
{
    private readonly List<(string Text, string? Type, string? After)> _calls = [];
    private readonly Dictionary<Guid, FoundEntry> _known = [];
    private readonly TypeInfo _article = new("article", "Article", "entry", null, 0,
        [new FieldInfo("heading", "text", false, false)]);

    public Func<string, string?, string?, CancellationToken, Task<FoundEntries>> Find { get; set; } =
        (_, _, _, _) => Task.FromResult(new FoundEntries([], null));

    public IReadOnlyList<(string Text, string? Type, string? After)> Calls
    {
        get
        {
            lock (_calls) { return [.. _calls]; }
        }
    }

    public EnvironmentRef Environment { get; } = new("local", FindEnvironments.Url, null, true);
    public string EnvironmentKind => "development";
    public string HostVersion => "0.1.0";
    public string Actor => "Ada";
    public IReadOnlyList<string> Locales => ["en", "nb"];
    public IReadOnlyList<TypeInfo> Types => [_article];
    public IReadOnlyList<Site> Sites => [new("main", "Main"), new("docs", "Docs")];
    public (int Requests, double LastMilliseconds) Traffic => (0, 0);

    public Task<ITable> OpenAsync(string type, string? locale, CancellationToken ct, Guid? changeset = null) => Task.FromResult<ITable>(new FindTable(_article));
    public Task RefreshAsync(ITable table, CancellationToken ct) => Task.CompletedTask;

    public Task<EntryDetail> GetAsync(Guid id, string? locale, CancellationToken ct, Guid? changeset = null)
    {
        _known.TryGetValue(id, out var known);
        var entry = known ?? new FoundEntry(new EntryRef(id, "article", "Entry"), locale ?? "en", "published", "/articles/item", null);
        return Task.FromResult(new EntryDetail(id, entry.Entry.Type, locale ?? entry.Locale ?? "en", entry.Entry.Title ?? "Entry", entry.Status, entry.Url,
            ["en"], [new DetailField("heading", ColumnKind.Text, entry.Entry.Title ?? "Entry", [])], [], "{}"));
    }

    public Task<IReadOnlyList<Incoming>> ReferencesAsync(Guid id, CancellationToken ct, Guid? changeset = null) => Task.FromResult<IReadOnlyList<Incoming>>([]);
    public Task<IReadOnlyList<HistoryItem>> HistoryAsync(Guid id, CancellationToken ct) => Task.FromResult<IReadOnlyList<HistoryItem>>([]);

    public async Task<FoundEntries> FindAsync(string text, string? type, string? after, CancellationToken ct)
    {
        lock (_calls) { _calls.Add((text, type, after)); }
        var found = await Find(text, type, after, ct);
        lock (_known) { foreach (var entry in found.Entries) { _known[entry.Entry.Id] = entry; } }
        return found;
    }

    public Task<IReadOnlyList<Operation>> OperationsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Operation>>([]);
    public Task<Operation> OperationAsync(OperationCall call, CancellationToken ct) => throw new NotSupportedException();
    public Task<RecordDetail> ReadAsync(OperationCall call, CancellationToken ct) => throw new NotSupportedException();
    public Task<Review> CheckAsync(OperationCall call, CancellationToken ct) => throw new NotSupportedException();
    public Task<Outcome> RunAsync(Review review, string? typedName, CancellationToken ct, IProgress<string>? progress = null) => throw new NotSupportedException();
    public void Dispose() { }

    private sealed class FindTable(TypeInfo type) : ITable
    {
        public TypeInfo Type => type;
        public string? Locale => null;
        public IReadOnlyList<Column> Columns { get; } = [new FindColumn("heading", ColumnKind.Text), new FindColumn("status", ColumnKind.Status)];
        public int Count => 0;
        public Loading Loading { get; } = new(0, 0, true, false, null) { ListingDone = true };
        public event Action? Changed { add { } remove { } }
        public Guid Id(int row) => Guid.Empty;
        public string Title(int row) => "";
        public string Status(int row) => "draft";
        public int? RowOf(Guid id) => null;
    }

    private sealed class FindColumn(string key, ColumnKind kind) : Column(key, kind)
    {
        public override Cell State(int row) => Cell.Null;
        public override string? Text(int row) => null;
    }
}

public class FindChecks
{
    private static async Task<FindEntry> OpenFinder(Bed bed)
    {
        await bed.Ready();
        await bed.Press(PhysicalKey.F, Bed.Ctrl);
        Assert.True(bed.Window.Overlays.Open);
        var find = bed.Window.Overlays.GetVisualDescendants().OfType<FindEntry>().Single();
        Assert.True(find.Box.IsKeyboardFocusWithin);
        return find;
    }

    private static async Task ReplaceInOverlay(Bed bed, string text)
    {
        await bed.Press(PhysicalKey.A, Bed.Ctrl);
        await bed.Type(text);
    }

    [Fact]
    public Task The_overlay_finds_entries_from_anywhere_and_opens_one()
    {
        var env = new FindEnvironments((text, type, after, ct) => Task.FromResult(text == "harbour"
            ? new FoundEntries([
                FindEnvironments.Entry(FindEnvironments.One, "Harbour lights", locale: "en", status: "published", url: "/articles/harbour-lights", snippet: "The harbour lights shine over the water."),
                FindEnvironments.Entry(FindEnvironments.Two, "Ada", type: "author", locale: "nb", status: "changed", url: "/forfattere/ada", snippet: "Ada writes about the harbour."),
            ], null)
            : new FoundEntries([], null)));
        return TestApp.Run(async bed =>
        {
            var overlay = await OpenFinder(bed);
            Assert.Equal("Ctrl+F", bed.Window.Commands.Single(c => c.Title == "Find an entry").Keys);
            await bed.Type("harbour");
            Assert.Empty(env.Workspace.Calls);
            Assert.Equal("Searching", overlay.Message);
            Assert.Contains("Searching", bed.Texts(bed.Window.Overlays));
            await bed.Until(() => overlay.Entries.Count == 2, "the results");
            var texts = bed.Texts(bed.Window.Overlays);
            foreach (var expected in new[]
            {
                "Harbour lights", "article", "en", "published", "/articles/harbour-lights", "The harbour lights shine over the water.",
                "Ada", "author", "nb", "changed", "/forfattere/ada", "Ada writes about the harbour.",
            })
            {
                Assert.Contains(expected, texts);
            }
            Assert.Equal(0, overlay.Selected);
            await bed.Press(PhysicalKey.ArrowDown);
            Assert.Equal(1, overlay.Selected);
            await bed.Press(PhysicalKey.ArrowUp);
            Assert.Equal(0, overlay.Selected);
            await bed.Press(PhysicalKey.Enter);
            Assert.False(bed.Window.Overlays.Open);
            Assert.Equal(FindEnvironments.One, bed.Drawer.Current!.Id);
            await bed.Until(() => bed.Drawer.Pane?.Detail is not null, "the entry");
            Assert.Equal("Harbour lights", bed.Drawer.Pane!.Detail!.Title);
        }, environments: env, environment: FindEnvironments.Url);
    }

    [Fact]
    public Task An_older_answer_never_replaces_a_newer_one()
    {
        var first = new TaskCompletionSource<FoundEntries>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<FoundEntries>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokens = new Dictionary<string, CancellationToken>();
        var env = new FindEnvironments((text, type, after, ct) =>
        {
            lock (tokens) { tokens[text] = ct; }
            return text == "one" ? first.Task : second.Task;
        });
        return TestApp.Run(async bed =>
        {
            var overlay = await OpenFinder(bed);
            await bed.Type("one");
            await bed.Until(() => { lock (tokens) { return tokens.ContainsKey("one"); } }, "the first search");
            Assert.False(tokens["one"].IsCancellationRequested);
            await ReplaceInOverlay(bed, "two");
            lock (tokens)
            {
                Assert.True(tokens["one"].IsCancellationRequested);
            }
            await bed.Until(() => { lock (tokens) { return tokens.ContainsKey("two"); } }, "the second search");
            second.SetResult(new FoundEntries([FindEnvironments.Entry(FindEnvironments.Two, "Two")], null));
            await bed.Until(() => overlay.Entries.Count == 1 && overlay.Entries[0].Entry.Title == "Two", "the second answer");
            first.SetResult(new FoundEntries([FindEnvironments.Entry(FindEnvironments.One, "One")], null));
            await bed.Rest(40);
            Assert.Single(overlay.Entries);
            Assert.Equal("Two", overlay.Entries[0].Entry.Title);
        }, environments: env, environment: FindEnvironments.Url);
    }

    [Fact]
    public Task Loading_nothing_found_and_a_failure_show_its_hint()
    {
        var held = new TaskCompletionSource<FoundEntries>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mode = "slow";
        var env = new FindEnvironments((text, type, after, ct) => mode switch
        {
            "slow" => held.Task,
            "empty" => Task.FromResult(new FoundEntries([], null)),
            _ => Task.FromException<FoundEntries>(new DevToolsException(Failure.Refused, "The host said no.", "Ask for access.")),
        });
        return TestApp.Run(async bed =>
        {
            var overlay = await OpenFinder(bed);
            await bed.Type("slow");
            Assert.Equal("Searching", overlay.Message);
            Assert.Contains("Searching", bed.Texts(bed.Window.Overlays));
            held.SetResult(new FoundEntries([], null));
            await bed.Until(() => overlay.Message == "No entry matches." && env.Workspace.Calls.Count == 1, "nothing found");
            Assert.Contains("No entry matches.", bed.Texts(bed.Window.Overlays));
            mode = "empty";
            await ReplaceInOverlay(bed, "nothing");
            await bed.Until(() => env.Workspace.Calls.Count == 2, "the second search");
            mode = "fail";
            await ReplaceInOverlay(bed, "boom");
            await bed.Until(() => overlay.Message.Contains("Ask for access.", StringComparison.Ordinal), "the failure");
            var texts = bed.Texts(bed.Window.Overlays);
            Assert.Contains("The host said no.", texts);
            Assert.Contains("Ask for access.", texts);
            await bed.Press(PhysicalKey.Escape);
            Assert.False(bed.Window.Overlays.Open);
        }, environments: env, environment: FindEnvironments.Url);
    }

    [Fact]
    public Task Reaching_the_end_loads_the_next_page()
    {
        var env = new FindEnvironments((text, type, after, ct) => Task.FromResult(after is null
            ? new FoundEntries([FindEnvironments.Entry(FindEnvironments.One, "First"), FindEnvironments.Entry(FindEnvironments.Two, "Second")], "page-2")
            : new FoundEntries([FindEnvironments.Entry(FindEnvironments.Three, "Third")], null)));
        return TestApp.Run(async bed =>
        {
            var overlay = await OpenFinder(bed);
            await bed.Type("harbour");
            await bed.Until(() => overlay.Entries.Count == 2, "the first page");
            await bed.Press(PhysicalKey.ArrowDown);
            Assert.Equal(1, overlay.Selected);
            await bed.Press(PhysicalKey.ArrowDown);
            await bed.Until(() => overlay.Entries.Count == 3, "the second page");
            Assert.Equal(2, overlay.Selected);
            Assert.Equal("page-2", env.Workspace.Calls[^1].After);
            await bed.Press(PhysicalKey.Enter);
            Assert.Equal(FindEnvironments.Three, bed.Drawer.Current!.Id);
        }, environments: env, environment: FindEnvironments.Url);
    }

    [Fact]
    public Task The_same_list_is_a_picker_limited_to_a_type()
    {
        var env = new FindEnvironments((text, type, after, ct) => Task.FromResult(
            new FoundEntries([FindEnvironments.Entry(FindEnvironments.One, "Found article")], null)));
        return TestApp.Run(async bed =>
        {
            await bed.Ready();
            var pick = FindEntry.PickAsync(bed.Window, env.Workspace, "article", CancellationToken.None);
            Assert.True(bed.Window.Overlays.Open);
            var overlay = bed.Window.Overlays.GetVisualDescendants().OfType<FindEntry>().Single();
            await bed.Type("harbour");
            await bed.Until(() => overlay.Entries.Count == 1, "the result");
            Assert.Equal(("harbour", "article"), (env.Workspace.Calls[0].Text, env.Workspace.Calls[0].Type));
            await bed.Press(PhysicalKey.Enter);
            var picked = await pick;
            Assert.Equal(FindEnvironments.One, picked!.Entry.Id);
            Assert.False(bed.Window.Overlays.Open);

            var cancelled = FindEntry.PickAsync(bed.Window, env.Workspace, null, CancellationToken.None);
            await bed.Press(PhysicalKey.Escape);
            Assert.Null(await cancelled);
            Assert.False(bed.Window.Overlays.Open);

            // A click beside the card, and another card in its place, end it too.
            var beside = FindEntry.PickAsync(bed.Window, env.Workspace, null, CancellationToken.None);
            bed.Window.Overlays.Close();
            Assert.Null(await beside.WaitAsync(TimeSpan.FromSeconds(5)));
            var replaced = FindEntry.PickAsync(bed.Window, env.Workspace, null, CancellationToken.None);
            bed.Window.ShowShortcuts();
            Assert.Null(await replaced.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(bed.Window.Overlays.Open);
        }, environments: env, environment: FindEnvironments.Url);
    }

    [Fact]
    public Task AFullUrlWithNothingAtItSaysNoEntryHasThisAddress()
    {
        var env = new FindEnvironments((text, type, after, ct) => Task.FromResult(new FoundEntries([], null)));
        return TestApp.Run(async bed =>
        {
            var overlay = await OpenFinder(bed);
            await bed.Type("https://www.example.com/missing");
            await bed.Until(() => overlay.Message == "No entry has this address.", "the empty address");
            Assert.Contains("No entry has this address.", bed.Texts(bed.Window.Overlays));
        }, environments: env, environment: FindEnvironments.Url);
    }
}
