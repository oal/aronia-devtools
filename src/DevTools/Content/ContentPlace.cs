using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>Content: the query line, the grid under it, the types in the sidebar and the entry drawer.</summary>
public sealed class ContentPlace : IPlace, IEntries
{
    private readonly IFrame _frame;
    private readonly Editing _editing;
    private readonly GridView _view = new();
    private readonly QueryLine _line;
    private readonly TypeList _types;
    private readonly PageList _pages = new();
    private readonly Grid _side;
    private readonly Tap _typesTab, _pagesTab;
    private readonly Drawer _drawer;
    private readonly Runner _runner;
    private readonly TextBlock _count = Ui.Text("", 13, Ui.Ink, FontWeight.SemiBold), _more = Ui.Text("", 13, Ui.Ink2), _columnsLabel = Ui.Text("Columns", 12.5, Ui.Ink2), _localeLabel = Ui.Text("", 12.5, Ui.Ink2);
    private readonly Border _progress = new() { Height = 2, Background = Ui.Accent, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Border _over = new() { IsVisible = false };
    private readonly Tap _columnsTap, _localeTap, _setTap, _clearTap, _newTap;
    private readonly DrawerDock _work;
    private readonly DockState _dock;
    private readonly Control _summary;
    private readonly BulkPane _bulk;
    // The first for a field in many entries, and the second for something new.
    private readonly ReviewedCall _call, _making;
    // The form for something new, and the review or the outcome over it or over the list.
    private NewPage? _new;
    private Control? _cover;
    // The call that the cover belongs to. The person can have gone on to another list since.
    private ReviewedCall? _covering;
    // What covers the whole place: a review, or what came of one.
    private readonly Border _page = new() { IsVisible = false };
    private readonly List<Command> _commands;
    private readonly Dictionary<Guid, EntryDetail> _known = [];
    private readonly Queue<Guid> _oldest = [];

    private IWorkspace? _workspace;
    private HostSettings _host = new();
    private CancellationTokenSource _open = new();
    private TypeInfo? _type;
    private string? _locale, _problem;
    private bool _reading, _refreshing;
    private int _told;
    private Answer? _answer;
    private Action? _changed;
    // An entry that another place sent the person to. It stays in the drawer until they choose one here.
    private EntryTarget? _visit;
    private bool _showing;
    private ChangesetChoice? _through;
    private string? _as;
    // Where the person was in the list before it was read through another changeset, until the same rows are there again.
    private Left? _left;
    private sealed record Left(Guid Selected, Guid Top, double Past, double X, int Lane, bool Seen);
    // The rows that were picked then, which come back as they are read.
    private IReadOnlyList<Guid>? _pickAgain;
    private HashSet<int> _pickedAgain = [];
    private TaskCompletionSource _picksBack = new();

    /// <summary>The place under the grid: for the entry when the person has it open, and for setting a field in many.</summary>
    private sealed class DockState(Settings settings) : IDrawerState
    {
        private readonly IDrawerState _entry = settings;
        public bool Bulk { get; set; }
        public bool Open { get => _entry.Open || Bulk; set => _entry.Open = value; }
        public bool Right { get => _entry.Right; set => _entry.Right = value; }
        public double Height { get => _entry.Height; set => _entry.Height = value; }
        public double Width { get => _entry.Width; set => _entry.Width = value; }
    }

    /// <summary>The host said that the changeset with this id isn't there.</summary>
    public event Action<Guid>? ChangesetGone;
    /// <summary>Content is read again, so what is known of the changeset may be no older than this.</summary>
    public event Action<TimeSpan>? Reads;
    /// <summary>Whether an entry can be read through the changeset that a link names.</summary>
    public Func<bool>? CanReadThrough { get; set; }
    /// <summary>Whether it couldn't be read which entries the changeset has something of.</summary>
    public Func<bool>? Unmarked { get; set; }

    public string Title => "Content";
    public string Icon => Ui.Entry;
    public bool NeedsEnvironment => true;
    public Control View { get; }
    public Control? Side => _side;
    public string? Subject => _type?.Key;
    public GridSurface Grid => _view.Surface;
    public QueryLine Line => _line;
    public Drawer Drawer => _drawer;
    public TypeList Types => _types;
    public PageList Pages => _pages;
    public Runner Runner => _runner;
    public ITable? Table { get; private set; }
    public bool Busy => _runner.Busy || _reading || _refreshing;
    public string Summary => _count.Text + _more.Text;
    /// <summary>Setting one field in the picked entries, while it is open.</summary>
    public BulkPane? Bulk => _dock.Bulk ? _bulk : null;
    /// <summary>The call that the person looks at the review of, or what came of it.</summary>
    public ReviewedCall Reviewing => _cover is null ? _new is null ? _call : _making : _covering!;
    /// <summary>The form for a new entry or language, while it is open.</summary>
    public NewPage? New => _new;
    /// <summary>What covers the grid: a failure, or that nothing matches.</summary>
    public Notice? Notice => _over.IsVisible ? _over.Child as Notice : null;

    public ContentPlace(IFrame frame, Editing editing)
    {
        (_frame, _editing) = (frame, editing);
        Help = new(frame.Overlays, types => _workspace is { } w ? FindEntry.PickOfAsync(_frame, w, types, CancellationToken.None) : Task.FromResult<FoundEntry?>(null)) { Upload = use => _frame.Upload(use: use) };
        _editing.Changed += edit => _drawer!.Edited(edit);
        _call = new(frame, page => Cover(page, _call), () => _bulk!.Tell());
        _bulk = new(frame, editing, Grid, Help, _call, () => CloseBulk(), Written, () => _pickAgain is null ? Task.CompletedTask : _picksBack.Task);
        _making = new(frame, page => Cover(page, _making), () => _new?.Tell());
        _editing.Learned += Learn;
        // The refresh reads it, and the drawer with it.
        _editing.Unread += edit => { _known.Remove(edit.Id); RefreshAll(); };
        _editing.Wrote += () => { _outdated.UnionWith(_read); if (_type is not null) { _outdated.Remove((_type.Key, _locale, _through?.Id)); } };
        _runner = new(OnAnswer);
        _line = new((text, caret) => _workspace is null ? [] : Suggest.For(_workspace.Types, FirstWord(text).Equals(_type?.Key, StringComparison.OrdinalIgnoreCase) ? Table : null, text, caret));
        _types = new(t => { CloseNew(false); _line.Set(Swap(t.Key)); Remember(); Grid.Focus(); });
        _drawer = new(this,
        [
            new("Show in grid", (s, _) => Go($"{s.Type} id:{s.Id}")),
            new("Copy id", (s, _) => Copy(s.Id.ToString(), "the id")),
            // An entry with its locale, as the CLI and the API take it.
            new("Copy ref", (s, d) => Copy(Reference(s, d), "the reference")),
            new("Add a language", (_, d) => AddLanguage(d!, null), (_, d) => d is not null && _editing.Off is null && Lacks(d).Count > 0),
            new("Open its page", (_, d) => _frame.Browse(new Uri(d!.Url!)), (_, d) => Uri.TryCreate(d?.Url, UriKind.Absolute, out var page) && page.Scheme is "http" or "https"),
        ], Turn, CloseDrawer, actions => Actions.Button(_frame, actions));

        (_typesTab, _pagesTab) = (TabOf("Types", false), TabOf("Pages", true));
        var tabs = Ui.Across(2, _typesTab, _pagesTab).Margin(9, 7, 8, 0);
        tabs.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.KeyModifiers != KeyModifiers.None) { return; }
            if (e.Key is Key.Left or Key.Right) { ShowPages(!_host.Pages); (_host.Pages ? _pagesTab : _typesTab).Focus(NavigationMethod.Directional); e.Handled = true; }
            else if (e.Key == Key.Down && _host.Pages) { _pages.Surface.Focus(NavigationMethod.Directional); e.Handled = true; }
        });
        _side = Ui.Cells("*", "Auto,*", tabs.At(), _types.At(0, 1), _pages.At(0, 1));
        _pages.Opened += OpenPage;
        _pages.Left += () => Grid.Focus();
        _pages.Answered += () => _frame.Update();
        _pages.SignedOut += e => _frame.SignedOut(e);
        _pages.ChangesetGone += id => ChangesetGone?.Invoke(id);
        _drawer.Moved += () => _pages.Mark(DrawerOpen ? _drawer.Current?.Id : null);

        _line.Changed += OnLine;
        _line.Left += () => { Remember(); Grid.Focus(); };
        Grid.GotFocus += (_, _) => Remember();
        Grid.SelectionChanged += () => { if (_showing && (_visit is not null || _left is not null || Stays())) { return; } if (DrawerOpen) { ShowSelected(); } };
        Grid.PickedChanged += () =>
        {
            if (_picks || Grid.Picks) { _picks = Grid.Picks; Say(); }
            // The same rows come back in a moment.
            if (_dock!.Bulk && _left is null && _pickAgain is null && Grid.Table is not null) { _bulk.Picked(); }
        };
        Grid.Opened += key =>
        {
            if (_dock!.Bulk) { _bulk.Enter(); }
            else if (!DrawerOpen) { OpenDrawer(); } else if (key == Key.Space) { CloseDrawer(); } else if (_drawer.Pane?.Editor is null && Grid.SelectedColumn is { } c) { _drawer.Pane?.EnterField(FieldOf(c)); } else { _drawer.Pane?.Enter(); }
        };
        // The host is asked for what the person looks at once the page rests, and a page that is still moving isn't looked at.
        _rest.Tick += (_, _) => { _rest.Stop(); Prefer(); };
        Grid.Scrolled += () => { if (Grid.ScrollY != _restedAt) { _restedAt = Grid.ScrollY; _rest.Stop(); } if (Table is not null) { _rest.Start(); } };
        _second.Tick += (_, _) => Say();
        Grid.SortClicked += Sort;
        Grid.FacetClicked += (c, term) => Edit(c.Key, term);
        Grid.Followed += (c, row) => FollowCell(c, row);
        Grid.HeaderMenu += HeaderMenu;
        Grid.ColumnsChanged += OnColumns;
        Grid.Copied += Copy;

        _localeTap = new(_localeLabel, ChooseLocale, "Locale", new(7, 2));
        _columnsTap = new(Ui.Across(6, Ui.Icon(Ui.Columns, Ui.Ink2, 14), _columnsLabel), ChooseColumns, "Columns", new(7, 2));
        _setTap = new Tap(Ui.Text("Set a field", 12.5, Ui.Accent, FontWeight.SemiBold), SetField, "Set a field in the selected entries", new(8, 2)) { Edge = Ui.LineStrong, Rest = Ui.Surface };
        ToolTip.SetTip(_setTap, "Set a field in the selected entries (F2)");
        _clearTap = new Tap(Ui.Text("Clear", 12.5, Ui.Ink2), () => { Grid.Unpick(); Grid.Focus(); }, "Clear the selection", new(7, 2));
        ToolTip.SetTip(_clearTap, "Clear the selection (Escape)");
        _newTap = new Tap(Ui.Across(5, Ui.Icon("M8,3.5 L8,12.5 M3.5,8 L12.5,8", Ui.Accent, 13), Ui.Text("New", 12.5, Ui.Accent, FontWeight.SemiBold)), NewEntry, "New entry of this type", new(7, 2));
        ToolTip.SetTip(_newTap, Ui.Keys("New entry of this type (Ctrl+N)"));
        var picked = Ui.Across(4, _setTap, _clearTap);
        var bar = Ui.Cells("Auto,Auto,*,Auto", "Auto", _count.At(), picked.Margin(10).At(1), _more.At(2), Ui.Across(2, _newTap, _localeTap, _columnsTap, Ui.IconButton(Ui.Refresh, "Refresh", RefreshAll, "F5"), Ui.IconButton(Ui.Below, "Show or hide the entry", () => { if (DrawerOpen) { CloseDrawer(); } else { OpenDrawer(); } }, "Space")).At(3));
        AutomationProperties.SetLiveSetting(_more, AutomationLiveSetting.Polite);
        _summary = new Panel { Children = { Ui.Box(bar, Ui.Raised, new(16, 1, 8, 1), new(0, 0, 0, 1)), _progress } };
        _over.Background = Ui.Surface;
        var grid = new Panel { Children = { _view, _over } };
        _dock = new(_frame.Settings);
        _bulk.IsVisible = false;
        _work = new(_dock, grid, new Panel { Children = { _drawer, _bulk } }, _frame.Settings.Touch);
        _work.Laid += () => { if (_answer is not null) { Say(); } };
        _page.Background = Ui.Surface;
        Avalonia.Controls.Grid.SetRowSpan(_page, 3);
        View = Ui.Cells("*", "Auto,Auto,*", _line.At(), _summary.At(0, 1), _work.At(0, 2), _page.At());
        Avalonia.Interactivity.Interactive root = (Grid)View;
        root.AddHandler(InputElement.KeyDownEvent, OnEscape);

        bool Open() => _workspace is not null;
        bool HasTable() => Table is not null;
        bool HasEntry() => DrawerOpen && _drawer.Current is not null;
        _coveredCommands = [new("Review", "Agree to a review, on this machine only", "Enter", null), new("Review", "Back to what was written", "Escape", null)];
        _newCommands = [new("New", "Next field", "Enter, Tab", null), new("New", "Review", "Ctrl+Enter, Ctrl+S", null), new("New", "Back to the list, and keep what is written", "Escape", null)];
        _commands =
        [
            new("Query", "Go to the query line", "Ctrl+L, Ctrl+K", _line.Take, Open),
            new("Query", "Complete a suggestion", "Tab", null),
            new("Query", "Choose among the suggestions, or an earlier query", "Up, Down", null),
            new("Query", "Back to the grid", "Escape", null),
            new("Query", "Refresh", "F5, Ctrl+R", RefreshAll, Open),
            new("Query", "Clear the filters", null, () => { if (_type is not null) { Go(_type.Key); } }, HasTable),
            new("Query", "Choose the locale", null, ChooseLocale, () => HasTable() && _workspace!.Locales.Count > 1),
            new("Pages", "Go to the pages", "Ctrl+Shift+P", () => GoToSide(true), Open),
            new("Pages", "Go to the types", null, () => GoToSide(false), Open),
            new("Pages", "Open a branch, or go into it", "Right", null),
            new("Pages", "Close a branch, or go to the page above", "Left", null),
            new("Pages", "Open the page, and then go into it", "Enter, Space", null),
            new("Pages", "First or last row", "Home, End", null),
            new("Grid", "Move between cells", "Arrows, PageUp, PageDown", null),
            new("Grid", "First or last column", "Home, End", null),
            new("Grid", "First or last row", "Ctrl+Home, Ctrl+End", null),
            new("Grid", "Select more rows", "Shift+Arrows", null),
            new("Grid", "Select all rows", "Ctrl+A", null),
            new("Grid", "Select one row more, or take it out", "Ctrl+Space, Ctrl+Click", null),
            new("Grid", "Set a field in the selected entries", "F2", SetField, () => HasTable() && Grid.Picks && !_drawer.IsKeyboardFocusWithin),
            new("Grid", "Clear the selection", "Escape", null),
            new("Grid", "Copy the cell, or the rows with tabs between", "Ctrl+C", null),
            new("Grid", "Sort by the column", "Ctrl+Shift+S", () => { if (Grid.SelectedColumn is { } c) { Sort(c); } }, HasTable),
            new("Grid", "Choose columns", "Ctrl+Shift+C", ChooseColumns, HasTable),
            new("Grid", "Hide the column", "Ctrl+Shift+H", () => { if (Grid.SelectedColumn is { } c) { Grid.SetHidden(c.Key, true); } }, HasTable),
            new("Grid", "Move the column left", "Ctrl+Shift+Left", () => { if (Grid.SelectedColumn is { } c) { Grid.MoveColumn(c.Key, -1); } }, HasTable),
            new("Grid", "Move the column right", "Ctrl+Shift+Right", () => { if (Grid.SelectedColumn is { } c) { Grid.MoveColumn(c.Key, 1); } }, HasTable),
            new("Grid", "Fit the column to its values", "Ctrl+Shift+F", () => { if (Grid.SelectedColumn is { } c) { Grid.Fit(c.Key); } }, HasTable),
            new("Grid", "Hide empty columns", null, () => ColumnsCard.HideEmpty(Grid), HasTable),
            new("Entry", "New entry of this type", "Ctrl+N", NewEntry, () => _type is not null && Open()),
            new("Entry", "Add a language", null, () => AddLanguage(_drawer.Pane!.Detail!, null), () => HasEntry() && _editing.Off is null && _drawer.Pane?.Detail is { } d && Lacks(d).Count > 0),
            new("Entry", "Open the entry", "Space, Enter", null),
            new("Entry", "Go into the open entry", "Enter", null),
            new("Entry", "Edit the field", "F2", EditField, () => _editing.Off is null && (HasEntry() && _drawer.IsKeyboardFocusWithin || HasTable() && Grid.IsFocused && Grid.SelectedEntry >= 0)),
            new("Entry", "Edit the field that has the focus", "Enter", null),
            new("Entry", "Save a field of one line", "Enter", null),
            new("Entry", "New line in a text", "Shift+Enter", null),
            new("Entry", "Save what is changed in the entry", "Ctrl+S", () => _drawer.Active?.SaveNow(), () => HasEntry() && _drawer.Active?.Edit is not null),
            new("Entry", "Close the editor and keep the text", "Escape", null),
            new("Entry", "Follow the selected reference", "Ctrl+Enter", () => { if (Grid.SelectedColumn is { } c && Grid.SelectedEntry >= 0) { FollowCell(c, Grid.SelectedEntry); } }, () => HasTable() && Grid.IsFocused),
            new("Entry", "Back along the trail", "Alt+Left", () => _drawer.Go(-1), () => HasEntry() && _drawer.CanGo(-1)),
            new("Entry", "Forward along the trail", "Alt+Right", () => _drawer.Go(1), () => HasEntry() && _drawer.CanGo(1)),
            new("Entry", "Fields", "Ctrl+1", () => _drawer.Choose(Tab.Fields), HasEntry),
            new("Entry", "JSON", "Ctrl+2", () => _drawer.Choose(Tab.Json), HasEntry),
            new("Entry", "References", "Ctrl+3", () => _drawer.Choose(Tab.References), HasEntry),
            new("Entry", "History", "Ctrl+4", () => _drawer.Choose(Tab.History), HasEntry),
            new("Entry", "Show in grid", "Ctrl+G", () => { if (_drawer.Current is { } s) { Go($"{s.Type} id:{s.Id}"); } }, HasEntry),
            new("Entry", "What can be done with it", "Ctrl+Shift+A", () => Actions.Show(_frame, _drawer, _drawer.Pane!.Detail!.Actions), () => HasEntry() && _drawer.Pane?.Detail?.Actions.Count > 0),
            new("Entry", "Copy id", null, () => { if (_drawer.Current is { } s) { Copy(s.Id.ToString(), "the id"); } }, HasEntry),
            new("Entry", "Copy ref", null, () => { if (_drawer.Current is { } s) { Copy(Reference(s, _drawer.Pane?.Detail), "the reference"); } }, HasEntry),
            new("Entry", "Entry below or beside the grid", "Ctrl+Shift+D", Turn, Open),
            new("Entry", "Close the entry", "Escape", null),
        ];
    }

    private readonly List<Command> _coveredCommands, _newCommands;
    public IEnumerable<Command> Commands => _cover is not null ? _coveredCommands : _new is not null ? _newCommands : _commands;

    /// <summary>A command for each type, which other places have too.</summary>
    public IEnumerable<Command> TypeCommands(IWorkspace workspace) => workspace.Types.Select(t => new Command("Types", $"Go to {t.Key}", null, () => { _frame.Go(this); Go(t.Key); Grid.Focus(); }));

    public bool CanGoBack => DrawerOpen && _drawer.CanGo(-1);

    // The environment.

    public void Enter(IWorkspace? workspace)
    {
        _call.Enter(workspace);
        _making.Enter(workspace);
        CloseNew(false);
        (_arriving, _again) = (null, false);
        LeaveTable();
        Leave();
        _known.Clear();
        _oldest.Clear();
        _read.Clear();
        _outdated.Clear();
        (_workspace, _type, _locale, _problem) = (workspace, null, null, null);
        _drawer.Clear();
        if (workspace is null) { _host = new(); _line.Set(""); _types.Show([]); _pages.Enter([], null); ShowPages(false, false); Say(); return; }
        _host = _frame.Settings.Host(workspace.Environment.Url);
        _line.SetRecent(_host.Recent);
        _types.Show(workspace.Types);
        _pages.Enter(workspace.Sites, workspace.PagesAsync, _through?.Id);
        ShowPages(_host.Pages, false);
        // Where the person was last time, or the first type that has something to show.
        var last = _host.Recent.FirstOrDefault(r => TypeOf(r) is not null);
        var first = workspace.Types.OrderBy(t => t.Kind switch { "page" => 0, "asset" => 2, _ => 1 }).ThenBy(t => t.Count == 0).FirstOrDefault();
        _line.Set(last is not null ? last + " " : first is null ? "" : first.Key + " ");
        Say();
    }

    public void Focus()
    {
        if (_cover is not null && Reviewing.Focus()) { return; }
        if (_new is { } form) { form.Enter(); return; }
        (Table is null && !_reading ? (Action)_line.Take : () => Grid.Focus())();
    }

    // The sidebar.

    private Tap TabOf(string name, bool pages)
    {
        var tab = new Tap(Ui.Text(name, 13, weight: FontWeight.Medium), () => ShowPages(pages), name, new(9, 3));
        AutomationProperties.SetControlTypeOverride(tab, Avalonia.Automation.Peers.AutomationControlType.TabItem);
        return tab;
    }

    /// <param name="keep">Whether the person chose it, for this host and the next time too.</param>
    private void ShowPages(bool pages, bool keep = true)
    {
        (_types.IsVisible, _pages.IsVisible, _typesTab.On, _pagesTab.On) = (!pages, pages, !pages, pages);
        _pages.Active = pages;
        if (keep && _host.Pages != pages) { _host.Pages = pages; _frame.Settings.Touch(); }
    }

    private void GoToSide(bool pages)
    {
        ShowPages(pages);
        if (!_frame.Settings.Sidebar) { _frame.Settings.Sidebar = true; _frame.Settings.Touch(); _frame.Update(); }
        _side.UpdateLayout();
        if (pages) { _pages.Surface.Focus(NavigationMethod.Directional); } else { (_type is { } t && _types.Row(t.Key) is { } row ? row : _typesTab).Focus(NavigationMethod.Directional); }
    }

    /// <summary>Shows a page in the drawer. The keyboard stays in the tree, and Enter once more goes into the page.</summary>
    private void OpenPage(PageNode page, bool key)
    {
        if (DrawerOpen && _new is null && _cover is null && _drawer is { Trail.Count: 1, Current: { } step } && step.Id == page.Id) { if (key) { _drawer.Pane?.Enter(); } return; }
        if (Reviewing.Stage == Stage.Sending) { _frame.Say("Something is still being sent. Wait for it, or stop it."); return; }
        CloseNew(false);
        _call.Leave();
        Visit(new(new(page.Id, page.Type, page.Title), page.Locale), "the pages", enter: false);
        _pages.Surface.Focus(key ? NavigationMethod.Directional : NavigationMethod.Pointer);
    }

    // The query line.

    private static string FirstWord(string text) => Query.Split(text) is [var first, ..] ? first : "";
    private TypeInfo? TypeOf(string text) { var word = FirstWord(text); return _workspace?.Types.FirstOrDefault(t => t.Key.Equals(word, StringComparison.OrdinalIgnoreCase)); }
    private string Rest => string.Join(' ', Query.Split(_line.Text).Skip(1));

    /// <summary>Replaces the type. The filters go with it, since they are on the old type's fields.</summary>
    private string Swap(string type) => type.Equals(_type?.Key, StringComparison.Ordinal) ? _line.Text : type + " ";

    /// <summary>Makes a text the query, and keeps it among the recent ones.</summary>
    public void Go(string text) { Remember(); _line.Set(text.TrimEnd() + " "); Remember(); }

    private void Edit(string field, string? term)
    {
        Remember();
        var text = _line.Text;
        // The same value again takes the filter away.
        var on = term is not null && Query.Split(text).Skip(1).Contains(term);
        _line.Set($"{FirstWord(text)} {Query.With(string.Join(' ', Query.Split(text).Skip(1)), field, on ? null : term)}".TrimEnd() + " ");
        Remember();
    }

    private void Sort(Column c) => Edit("sort", Grid.SortedBy.Column != c ? $"sort:-{c.Key}" : Grid.SortedBy.Descending ? $"sort:{c.Key}" : null);

    private void Remember()
    {
        var text = _line.Text.Trim();
        if (_workspace is null || text.Length == 0 || TypeOf(text) is null || _problem is not null || (_host.Recent.Count > 0 && _host.Recent[0] == text)) { return; }
        _host.Recent.Remove(text);
        _host.Recent.Insert(0, text);
        if (_host.Recent.Count > Settings.MostRecent) { _host.Recent.RemoveRange(Settings.MostRecent, _host.Recent.Count - Settings.MostRecent); }
        _line.SetRecent(_host.Recent);
        _frame.Settings.Touch();
    }

    private void OnLine()
    {
        if (_workspace is null) { return; }
        Leave();
        _left = null;
        var type = TypeOf(_line.Text);
        if (type is null)
        {
            var word = FirstWord(_line.Text);
            // Half a word is not a mistake while it is being typed.
            var typing = _line.HasFocus && (word.Length == 0 || _workspace.Types.Any(t => t.Key.StartsWith(word, StringComparison.OrdinalIgnoreCase)));
            _problem = typing ? null : word.Length == 0 ? "The line starts with a type" : $"There is no type '{word}'";
            Say();
            return;
        }
        _problem = null;
        if (type != _type || (Table is null && !_reading))
        {
            // While the word may still grow into another type's name, wait for the person before asking the host.
            var longer = _line.HasFocus && _line.Text.TrimStart().Length == type.Key.Length && _workspace.Types.Any(t => t != type && t.Key.StartsWith(type.Key, StringComparison.OrdinalIgnoreCase));
            _ = ReadAsync(type, longer ? TimeSpan.FromMilliseconds(250) : TimeSpan.Zero);
            return;
        }
        Ask(false);
    }

    // The table.

    /// <param name="again">The same list in another view: the drawer keeps its trail, and the person comes back to where they were.</param>
    private async Task ReadAsync(TypeInfo type, TimeSpan wait, bool again = false)
    {
        LeaveTable(again);
        if (_through is not null) { Reads?.Invoke(Changesets.Fresh); }
        var ct = _open.Token;
        (_type, _reading) = (type, true);
        _types.Mark(type.Key);
        _frame.Update();
        Say();
        try
        {
            if (wait > TimeSpan.Zero) { await Task.Delay(wait, ct); }
            var (workspace, locale, changeset) = (_workspace!, _locale, _through?.Id);
            var table = await Task.Run(() => workspace.OpenAsync(type.Key, locale, ct, changeset), ct);
            if (ct.IsCancellationRequested) { return; }
            _reading = false;
            Table = table;
            // The host side gives a table that was read before as it was then.
            var old = _outdated.Remove((type.Key, locale, changeset));
            _read.Add((type.Key, locale, changeset));
            _changed = () => { if (Interlocked.Exchange(ref _told, 1) == 0) { Dispatcher.UIThread.Post(() => OnTable(table), DispatcherPriority.Background); } };
            table.Changed += _changed;
            _line.Help();
            Ask(false);
            _frame.Update();
            if (_dock.Bulk) { _bulk.Use(table); }
            if (old || _again) { _again = false; Refresh(); }
        }
        catch (Exception e)
        {
            if (ct.IsCancellationRequested) { return; }
            _reading = false;
            Failed(e);
        }
    }

    // The tables that are read, and those that were before something was written.
    private readonly HashSet<(string Type, string? Locale, Guid? Changeset)> _read = [], _outdated = [];

    public void Renew()
    {
        _outdated.UnionWith(_read);
        _pages.Refresh();
        if (_type is null || Table is null) { return; }
        _outdated.Remove((_type.Key, _locale, _through?.Id));
        Refresh();
    }

    /// <summary>Shows content as a changeset has it, or as it is without one. The query, the entry in the drawer and the place in the list stay.</summary>
    /// <param name="ended">The changeset before it has ended, so what was read without one is old.</param>
    public void Through(ChangesetChoice? changeset, string? name, bool ended = false)
    {
        var (before, same) = (_through, changeset?.Id == _through?.Id);
        (_through, _as) = (changeset, name);
        Grid.Mark = changeset is null ? null : MarkOf;
        if (same)
        {
            if (!ReferenceEquals(before, changeset)) { Grid.Marked(); _drawer.Marked(); }
            Say();
            return;
        }
        // The host side keeps the tables of one changeset only.
        _read.RemoveWhere(t => t.Changeset is not null);
        _outdated.RemoveWhere(t => t.Changeset is not null);
        if (ended) { _outdated.UnionWith(_read); }
        _known.Clear();
        _oldest.Clear();
        if (_workspace is null) { return; }
        _pages.Through(changeset?.Id);
        if (_type is not { } type) { _drawer.Reread(_editing.Moving); return; }
        if (Table is { } table && Grid is { Table: not null, SelectedEntry: >= 0 and var row } && _left is null)
        {
            var (top, past) = Grid.TopRow;
            _left = new(table.Id(row), table.Id(top), past, Grid.ScrollX, Grid.SelectedLane, Grid.InSight);
            if (Grid.Picks) { (_pickAgain, _pickedAgain, _picksBack) = ([.. Grid.Picked().Select(table.Id)], [], new()); }
        }
        _ = ReadAsync(type, TimeSpan.Zero, again: true);
        _drawer.Reread(_editing.Moving);
    }

    private RowMark MarkOf(int row) => Table is { } table ? EntryPane.Words(Part(table.Id(row)), table.FromSharedDraft(row)) : default;
    public ChangesetPart? Part(Guid id) => ChangesetOf(id) == _through?.Id && _through?.Entries?.TryGetValue(id, out var part) == true ? part : null;

    /// <summary>What an entry is read through: the changeset whose list led to it, or the one that is chosen.</summary>
    private Guid? ChangesetOf(Guid id) => _visit is { Changeset: { } named } v && v.Entry.Id == id && Guid.TryParse(named, out var changeset) && CanReadThrough?.Invoke() == true ? changeset : _through?.Id;

    private void NoPicks() { _pickAgain = null; _picksBack.TrySetResult(); }

    private void Return(bool complete)
    {
        if (_left is not { } left || Table is not { } table) { return; }
        var found = Grid.Return(table.RowOf(left.Selected) ?? -1, table.RowOf(left.Top) ?? -1, left.Past, left.X, left.Lane, left.Seen, complete);
        if (!found && !complete) { return; }
        _left = null;
        // The entry isn't in this view, so the drawer follows the grid again.
        if (!found && DrawerOpen && _visit is null && !Stays()) { ShowSelected(); }
    }

    private void LeaveTable(bool again = false)
    {
        _open.Cancel();
        _open = new();
        if (Table is not null && _changed is not null) { Table.Changed -= _changed; }
        (Table, _changed, _answer, _reading, _refreshing, _told) = (null, null, null, false, false, 0);
        _runner.Drop();
        _rest.Stop();
        _second.Stop();
        _preferred = [];
        Grid.Clear();
        _over.IsVisible = false;
        if (_type is not null && !again) { (_left, _arriving, _again) = (null, null, false); NoPicks(); _call.Leave(); _making.Leave(); if (_making.Stage != Stage.Sending) { CloseNew(false); } Leave(); CloseBulk(false); _drawer.Clear(); }
    }

    private void OnTable(ITable table)
    {
        _told = 0;
        if (table != Table) { return; }
        Ask(true);
        _frame.Update();
    }

    private readonly DispatcherTimer _rest = new() { Interval = TimeSpan.FromMilliseconds(100) }, _second = new() { Interval = TimeSpan.FromSeconds(1) };
    private double _restedAt;
    private int[] _preferred = [];

    /// <summary>Asks for the fields of the entries on the screen before the others, when some aren't read.</summary>
    private void Prefer()
    {
        if (Table is not { Loading.Complete: false } table || Grid.Table != table) { return; }
        var rows = Grid.Unread();
        // The rest of an earlier wish is still at the front.
        if (rows.Length == 0 || rows.All(_preferred.Contains)) { return; }
        table.Prefer(_preferred = rows);
    }

    private IReadOnlySet<string> HiddenColumns => _type is not null && _host.Columns.TryGetValue(_type.Key, out var setup) ? setup.Where(s => s.Hidden).Select(s => s.Key).ToHashSet() : new HashSet<string>();
    private void Ask(bool keep) { if (Table is { } table) { _runner.Ask(new(table, Rest, HiddenColumns, keep)); } }

    private void OnAnswer(Question q, Answer answer)
    {
        if (q.Table != Table) { return; }
        _answer = answer;
        if (answer.Query.Error is not null && _line.HasFocus && !q.Keep && Grid.Table == q.Table)
        {
            // Half a field name gives no useful rows, so the last good ones stay while the line is being typed.
            Say();
            return;
        }
        var first = Grid.Table != q.Table;
        // With the drawer open, the entry in it is what the person is reading.
        if (_left is not null && !first && Grid.Touched) { _left = null; }
        if (DrawerOpen && q.Keep && _left is null) { Grid.Touched = true; }
        _showing = true;
        Grid.Show(q.Table, _type is not null ? _host.Columns.GetValueOrDefault(_type.Key) : null, answer, q.Keep);
        var whole = q.Table.Loading is { Complete: true } or { Error: not null };
        var coming = _left is not null;
        if (coming) { Return(whole); }
        if (_pickAgain is { } picked)
        {
            // Until the person picks others.
            if (coming || _pickedAgain.SetEquals(Grid.Picked())) { Grid.Pick(picked.Select(id => q.Table.RowOf(id) ?? -1)); _pickedAgain = [.. Grid.Picked()]; }
            else { (whole, picked) = (true, []); }
            if (whole && picked.Except(Grid.Picked().Select(q.Table.Id)).Count() is > 0 and var gone) { _frame.Say($"{gone:N0} of the {picked.Count:N0} picked entries {(gone == 1 ? "isn't" : "aren't")} in this list now, and {(gone == 1 ? "isn't" : "aren't")} picked any more"); }
            if (whole || Grid.PickedCount == picked.Count) { NoPicks(); }
        }
        if (_dock.Bulk && _left is null && _pickAgain is null) { _bulk.Picked(); }
        if (_arriving is { } made && _left is null) { Arrive(made, q.Table, whole && !_refreshing); }
        _showing = false;
        if (first) { Columns(); }
        var loading = q.Table.Loading;
        if (loading is { Complete: true, Truncated: false } || q.Table.Type.Count is null) { _types.Count(q.Table.Type.Key, q.Table.Count, !loading.Complete || loading.Truncated); }
        Empty();
        Say();
        if (_through is { } through && loading.Error is { ChangesetGone: true }) { ChangesetGone?.Invoke(through.Id); return; }
        if (DrawerOpen && Grid.SelectedEntry < 0 && _visit is null && _left is null && !Stays()) { _drawer.Clear(); }
    }

    private void Empty()
    {
        if (Table is not { } table || _answer is not { } a) { return; }
        var none = a.Query.Rows.Length == 0 && a.Query.Error is null;
        _over.IsVisible = none;
        if (!none) { return; }
        // The headers stay in sight, so the notice starts under them.
        _over.Margin = new(0, Grid.Head, 0, 0);
        var text = table.Loading.Complete ? null : "The entries are still being read.";
        if (a.Query.Pending > 0) { text = $"{a.Query.Pending:N0} {(a.Query.Pending == 1 ? "entry is" : "entries are")} undecided {(table.Loading.Complete ? "because their fields couldn't be read" : "until their fields are read")}."; }
        _over.Child = table.Count == 0
            ? new Notice(table.Loading.Complete ? $"There are no entries of type {table.Type.Key}" : "No entries yet", text)
            : new Notice(a.Query.Pending > 0 && !table.Loading.Complete ? "No match so far" : "No entry matches", text, Ui.Button("Clear the filters", () => Go(_type!.Key)));
    }

    private void Failed(Exception e)
    {
        NoPicks();
        var known = e as DevToolsException;
        if (known?.Failure == Failure.NotSignedIn) { _frame.SignedOut(known); return; }
        if (known is { ChangesetGone: true } && _through is { } through) { ChangesetGone?.Invoke(through.Id); return; }
        _over.Margin = default;
        var text = known?.Hint is { } hint ? $"{e.Message}\n{hint}" : e.Message;
        _over.Child = known is { NeedsAdmin: true }
            ? new Notice($"{_type?.Key} can't be read", text, Ui.Button("Sign in with admin rights", _frame.SignInWithAdmin, true), Ui.Button("Try again", Refresh))
            : new Notice($"{_type?.Key} can't be read", text, Ui.Button("Try again", Refresh, true));
        _over.IsVisible = true;
        Say();
    }

    /// <summary>Everything that is shown, as a person asks for it.</summary>
    private void RefreshAll() { _pages.Refresh(); Refresh(); }

    public async void Refresh()
    {
        if (_workspace is null || _type is null) { return; }
        if (_reading || _refreshing) { return; }
        if (Table is not { } table) { await ReadAsync(_type, TimeSpan.Zero); return; }
        var (ct, workspace) = (_open.Token, _workspace);
        _refreshing = true;
        Reads?.Invoke(TimeSpan.Zero);
        Say();
        try
        {
            await Task.Run(() => workspace.RefreshAsync(table, ct), ct);
            if (ct.IsCancellationRequested) { return; }
            _refreshing = false;
            if (_again) { _again = false; Refresh(); return; }
            if (_dock.Bulk) { _bulk.Tell(); }
            _known.Clear();
            _oldest.Clear();
            Ask(true);
            if (DrawerOpen) { _drawer.Refresh(); }
            _frame.Say("Refreshed");
            _frame.Update();
        }
        catch (Exception e)
        {
            if (ct.IsCancellationRequested) { return; }
            _refreshing = false;
            if (e is DevToolsException { Failure: Failure.NotSignedIn } known) { _frame.SignedOut(known); return; }
            if (e is DevToolsException { ChangesetGone: true } && _through is { } through) { ChangesetGone?.Invoke(through.Id); return; }
            // The rows that are read stay, with a word that they are the old ones.
            _frame.Say($"Not refreshed: {e.Message}");
            Say();
        }
    }

    // The line over the grid.

    private void Say()
    {
        var error = _problem ?? _answer?.Query.Error;
        (_count.Text, _more.Text) = Counting(error);
        (_more.Foreground, _count.Foreground) = (error is not null || Table?.Loading is { Error: not null } or { Failed: > 0 } ? Ui.Bad : Ui.Ink2, Ui.Ink);
        _more.Margin = new(0, 0, 12, 0);
        var loading = Table?.Loading;
        ToolTip.SetTip(_more, _more.Text + (loading?.WaitingUntil is null ? "" : "\nReading pauses so that it doesn't use up the requests this host allows you."));
        // The time that is left is the only thing here that changes by itself.
        _second.IsEnabled = loading is { WaitingUntil: not null, Complete: false };
        var part = _reading || _refreshing ? 0.02 : loading is { Complete: false, Error: null } l ? Math.Max(0.02, Share(l)) : 0;
        _progress.Width = part * Math.Max(0, _work?.Bounds.Width ?? 0);
        _progress.IsVisible = part > 0;
        // What can be done with the selected entries takes the room of what can wait.
        (_setTap.IsVisible, _clearTap.IsVisible) = (_picks, _picks);
        var room = !_picks || (_work?.Bounds.Width ?? 0) is 0 or >= 860;
        (_columnsTap.IsVisible, _localeTap.IsVisible) = (Table is not null && room, _workspace?.Locales.Count > 1 && _type is not null && room);
        if (_picks) { _setTap.Opacity = NoSet is null ? 1 : .5; }
        (_newTap.IsVisible, _newTap.Opacity) = (_type is not null && room, NoNew is null ? 1 : .5);
        _localeLabel.Text = $"Locale: {_locale ?? "each entry's default"}";
    }

    // Listing is quick beside reading the fields, so it counts as a tenth.
    private double Share(Loading l) => 0.1 * Math.Min(1, l.Listed / (double)Math.Max(1, Math.Max(l.Listed, _type?.Count ?? 0))) + 0.9 * (l.Detailed + l.Failed) / Math.Max(1, Math.Max(l.Listed, _type?.Count ?? 0));

    private (string, string) Counting(string? error)
    {
        var through = _through is null ? "" : $" as {_as} has them";
        if (_reading) { return ($"Reading {_type?.Key}", through); }
        if (error is not null) { return ("", error + (_answer?.Query.Error is not null && _line.HasFocus && _problem is null ? ". The rows are from before" : "")); }
        if (Table is not { } table || _answer is not { } a) { return ("", ""); }
        var loading = table.Loading;
        if (_picks) { return ($"{Grid.PickedCount:N0} of {a.Query.Rows.Length:N0} selected", NoSet is { } why ? " " + why : through); }
        return (Counted(a, table) + (!loading.ListingDone && loading.Error is null && _type?.Count is null ? " so far" : ""), through + (Unmarked?.Invoke() == true ? ", its own entries aren't marked" : "") + Remarks(a, loading, _type?.Count, _refreshing));
    }

    private bool _picks;
    /// <summary>Why no field can be set in what is selected, as a sentence, or null.</summary>
    private string? NoSet => _editing.Off ?? ManyEntries.WhyNot(Grid.PickedCount);

    private static string Counted(Answer a, ITable t) => a.Query.Rows.Length == t.Count ? $"{t.Count:N0} {(t.Count == 1 ? "entry" : "entries")}" : $"{a.Query.Rows.Length:N0} of {t.Count:N0}";

    /// <summary>What the count can't say alone: what isn't read, what isn't decided, and what is left out.</summary>
    public static string Remarks(Answer a, Loading l, int? expected, bool refreshing)
    {
        var parts = new List<string>();
        if (!l.Complete && l.Error is null)
        {
            if (l.Listed < (expected ?? 0)) { parts.Add($"still listing, {expected:N0} expected"); }
            if (l.WaitingUntil is { } until) { parts.Add($"{l.Detailed:N0} of {l.Listed:N0} read{Left(until - DateTimeOffset.UtcNow)}"); }
            else if (l.Detailed + l.Failed < l.Listed) { parts.Add($"still reading fields, {l.Detailed:N0} done"); }
            if (parts.Count == 0) { parts.Add("still reading"); }
        }
        if (l.Error is not null) { parts.Add($"stopped after {l.Detailed:N0} with their fields: {l.Error.Message}"); }
        if (l.Failed > 0) { parts.Add($"the fields of {l.Failed:N0} couldn't be read"); }
        if (a.Query.Pending > 0) { parts.Add($"{a.Query.Pending:N0} undecided"); }
        if (a.Query.Sort is { } s && a.Unread.Contains(true) && !l.Complete && a.Query.Rows.Any(r => s.State(r) == Cell.Pending)) { parts.Add($"the order by {s.Key} isn't final"); }
        if (l.Truncated) { parts.Add($"only the first {l.Listed:N0}{(expected > l.Listed ? $" of {expected:N0}" : "")} are read"); }
        if (refreshing) { parts.Add("refreshing"); }
        return parts.Count == 0 ? "" : ", " + string.Join(", ", parts);
        static string Left(TimeSpan t) => t <= TimeSpan.Zero ? ", goes on now" : t.TotalSeconds > 90 ? $", goes on in {Math.Ceiling(t.TotalMinutes):N0} min" : $", goes on in {Math.Ceiling(t.TotalSeconds):N0} s";
    }

    // Columns and locale.

    private void OnColumns()
    {
        if (_type is null) { return; }
        var before = HiddenColumns;
        if (Grid.Setup.All(s => s is { Hidden: false, Width: 0 }) && Table is { } t && Grid.Setup.Select(s => s.Key).SequenceEqual(t.Columns.Select(c => c.Key))) { _host.Columns.Remove(_type.Key); }
        else { _host.Columns[_type.Key] = [.. Grid.Setup]; }
        _frame.Settings.Touch();
        Columns();
        // A column that was hidden has no facet yet.
        if (!HiddenColumns.IsSupersetOf(before)) { Grid.Touched = true; Ask(true); }
    }

    private void Columns() => _columnsLabel.Text = Grid.Hidden == 0 ? "Columns" : $"Columns, {Grid.Hidden:N0} hidden";

    private void ChooseColumns()
    {
        if (Table is null) { return; }
        var card = new ColumnsCard(Grid);
        _frame.Overlays.Show(Overlays.Card(card, 460).Named("Columns"), card.First, _columnsTap);
    }

    private void HeaderMenu(Column c, Point at) => Menu.Show(_frame.Overlays, Grid, c.Key,
    [
        new("Sort, last first", () => Edit("sort", $"sort:-{c.Key}")), new("Sort, first first", () => Edit("sort", $"sort:{c.Key}")),
        new("Only entries with a value", () => Add($"has:{c.Key}")), new("Only entries without one", () => Add($"no:{c.Key}")),
        new("Fit to its values", () => Grid.Fit(c.Key)), new("Move left", () => Grid.MoveColumn(c.Key, -1)), new("Move right", () => Grid.MoveColumn(c.Key, 1)),
        new("Hide", () => Grid.SetHidden(c.Key, true)), new("Choose columns", ChooseColumns),
    ], at);

    private void Add(string term) { if (!Query.Split(_line.Text).Contains(term)) { Go($"{_line.Text.TrimEnd()} {term}"); } }

    private void ChooseLocale()
    {
        if (_workspace is null) { return; }
        void Use(string? locale) { if (locale != _locale && _type is { } type) { _locale = locale; _known.Clear(); _oldest.Clear(); _ = ReadAsync(type, TimeSpan.Zero); } }
        Menu.Show(_frame.Overlays, _localeTap, "Locale", [new("Each entry's default", () => Use(null), _locale is null), .. _workspace.Locales.Select(l => new Menu.Item(l, () => Use(l), _locale == l))]);
    }

    // The drawer.

    public bool DrawerOpen => _frame.Settings.Drawer && !_dock.Bulk;

    private void OpenDrawer() { SetDrawer(true); ShowSelected(); }
    private void CloseDrawer() { Leave(); SetDrawer(false); _drawer.Clear(); Grid.Focus(); }
    private void SetDrawer(bool open) { if (open) { CloseBulk(false); } _frame.Settings.Drawer = open; _frame.Settings.Touch(); _work.Lay(); }
    private void Turn() { _frame.Settings.DrawerRight = !_frame.Settings.DrawerRight; if (_dock.Bulk) { _frame.Settings.Touch(); _work.Lay(); return; } SetDrawer(true); if (_drawer.Current is null) { ShowSelected(); } }

    /// <summary>Shows an entry that another place refers to. The query and the grid stay as they are.</summary>
    /// <param name="enter">Whether the keyboard goes into it.</param>
    public void Visit(EntryTarget target, string from, bool enter = true)
    {
        Leave();
        _visit = target;
        // What is kept may be the entry in another locale.
        _known.Remove(target.Entry.Id);
        SetDrawer(true);
        _drawer.Clear();
        _drawer.Heading = target.Changeset is not null && ChangesetOf(target.Entry.Id) != _through?.Id ? $"Entry, opened from {from} as the changeset has it" : $"Entry, opened from {from}";
        _drawer.Show(new(target.Entry.Id, target.Entry.Type, target.Entry.Title), null, -1, now: true);
        if (enter) { Dispatcher.UIThread.Post(() => { if (_visit == target) { _drawer.Pane?.Enter(); } }, DispatcherPriority.Background); }
    }

    /// <summary>Ends a visit: the drawer follows the grid again.</summary>
    private void Leave()
    {
        if (_visit is not { } visit) { return; }
        _visit = null;
        _known.Remove(visit.Entry.Id);
        _drawer.Heading = "Entry";
    }

    /// <summary>
    /// Keeps an entry that the person edits, or just saved, in the drawer although it left the list: a query such as status:published no longer fits it after the save.
    /// </summary>
    private bool Stays()
    {
        if (!DrawerOpen || _drawer.Root is not { Step: { } step, Edit: not null }) { return false; }
        if (Table is { } table && Grid.SelectedEntry is >= 0 and var row && table.Id(row) == step.Id) { return false; }
        _visit = new(new(step.Id, step.Type, step.Title), _locale);
        _drawer.Heading = "Entry, no longer in the list";
        return true;
    }

    private string? LocaleOf(Guid id) => _visit is { Locale: { } locale } v && v.Entry.Id == id ? locale : _locale;

    private void ShowSelected()
    {
        Leave();
        if (Table is not { } table || Grid.SelectedEntry is not (>= 0 and var row)) { _drawer.Clear(); return; }
        _drawer.Show(new(table.Id(row), table.Type.Key, table.Title(row)), table, row);
    }

    private void FollowCell(Column c, int row)
    {
        if (c.Refs(row) is not { Count: > 0 } refs) { if (!DrawerOpen) { OpenDrawer(); } return; }
        if (!DrawerOpen) { OpenDrawer(); } else { ShowSelected(); }
        if (refs.Count == 1) { _drawer.Follow(refs[0]); return; }
        if (_drawer.Root is { } root) { _drawer.Reveal(root); }
    }

    private void OnEscape(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None) { return; }
        var call = Reviewing;
        if (_cover is not null) { e.Handled = true; if (call.Stage != Stage.Sending) { call.Back(); } }
        else if (call.Stage == Stage.Checking) { e.Handled = true; call.Stop(); }
        else if (_new is not null) { e.Handled = true; CloseNew(); }
        else if (Grid.IsFocused && _dock.Bulk) { CloseBulk(); e.Handled = true; }
        else if (Grid.IsFocused && Grid.Picks) { Grid.Unpick(); e.Handled = true; }
        else if (_drawer.IsKeyboardFocusWithin) { Grid.Focus(); e.Handled = true; }
        else if (Grid.IsFocused && DrawerOpen) { CloseDrawer(); e.Handled = true; }
        else if (!Grid.IsFocused) { Grid.Focus(); e.Handled = true; }
    }

    private static string Reference(Step s, EntryDetail? d) => d?.Locale is { } locale ? $"{s.Id}:{locale}" : s.Id.ToString();

    // One field in many entries.

    private void SetField()
    {
        if (Table is not { } table || Grid.Table != table) { return; }
        if (NoSet is { } why) { _frame.Say(why); return; }
        if (!_dock.Bulk)
        {
            (_dock.Bulk, _bulk.IsVisible, _drawer.IsVisible) = (true, true, false);
            Leave();
            _drawer.Clear();
            _work.Lay();
        }
        _bulk.Open(table, _workspace!.Locales.Count, Grid.SelectedColumn is { } c ? FieldOf(c) : null);
    }

    /// <param name="back">Whether the person goes back to the grid, and to the entry there.</param>
    private void CloseBulk(bool back = true)
    {
        if (!_dock.Bulk) { return; }
        (_dock.Bulk, _bulk.IsVisible, _drawer.IsVisible) = (false, false, true);
        _bulk.Halt();
        _call.Drop();
        _work.Lay();
        if (!back) { return; }
        if (DrawerOpen) { ShowSelected(); }
        Grid.Focus();
    }

    /// <summary>A reviewed call wrote drafts, so the list is read again: through the changeset they are in, or as it is.</summary>
    private void Written(ChangesetChoice? changeset)
    {
        if (_editing.Took(changeset)) { return; }
        _pages.Refresh();
        // What is being read now may have begun before it.
        if (_reading || _refreshing) { _again = true; } else { Refresh(); }
    }
    private bool _again;

    /// <summary>Puts a page over the place, or takes it away.</summary>
    private void Cover(Control? page, ReviewedCall? of = null)
    {
        (_cover, _covering) = (page, of);
        var top = page ?? _new;
        (_page.Child, _page.IsVisible) = (top, top is not null);
        foreach (var part in (Control[])[_line, _summary, _work]) { part.IsVisible = top is null; }
        _frame.Update();
        // The person may be somewhere else, or be asked something.
        if (!View.IsEffectivelyVisible || _frame.Overlays.Open) { return; }
        View.UpdateLayout();
        if (page is not null) { Reviewing.Focus(); } else if (_new is { } form) { form.Enter(); } else if (_dock.Bulk) { _bulk.Enter(); } else { Grid.Focus(); }
    }

    // Something new.

    private string? NoNew => _type is { } type ? WhyNoNew(type) : null;

    /// <summary>Why no entry of a type can be made here. Null when one can.</summary>
    public string? WhyNoNew(TypeInfo type) => _making.Stage == Stage.Sending ? "Another entry is being made. Wait for it, or stop it." : _editing.Off ?? type.New.WhyNot;

    private void NewEntry()
    {
        if (_workspace is not { } workspace || _type is not { } type) { return; }
        if (NoNew is { } why) { _frame.Say(why); return; }
        Open(type.Key, () => Form(workspace, type));
    }

    private NewPage Form(IWorkspace workspace, TypeInfo type)
    {
        // A file that its own button asked for takes the place of the one before it.
        var help = Help with { Replace = Help.Upload is not { } upload ? null : () => upload(new($"For a new entry of the type {type.Key}. The file goes into its form.", type.AssetKind, file => Took(type, file))) };
        return new(_frame, _editing, help, _making, type, workspace.Sites, workspace.Locales, _locale ?? workspace.Locales.FirstOrDefault(), null, null, () => CloseNew(), Made);
    }

    /// <summary>The host has the file that a form asked for, wherever the person has gone since.</summary>
    /// <returns>What came of it.</returns>
    private string Took(TypeInfo type, HostFile file)
    {
        if (_workspace is not { } workspace) { return ""; }
        if (_editing.New.GetValueOrDefault(type.Key) is not { } page) { _editing.New[type.Key] = page = Form(workspace, type); }
        else if (page == _new && _making.Stage == Stage.Sending) { return $"{file.Name} is uploaded, but the entry is being made without it. Replace the file there afterwards."; }
        page.Put(file);
        return page == _new ? $"{file.Name} is chosen. Fill in the rest." : $"{file.Name} is chosen. \"New\" in the list of {type.Key} opens its form.";
    }

    /// <summary>Opens the form of a new entry with a file that was uploaded by itself. One that the person has begun with another file isn't changed without a word.</summary>
    public void NewWith(TypeInfo type, HostFile file)
    {
        if (_workspace is not { } workspace) { return; }
        var begun = _editing.New.GetValueOrDefault(type.Key);
        Open(type.Key, () => Form(workspace, type));
        var page = _editing.New[type.Key];
        var offered = begun is not null && page.Offer(file);
        if (!offered) { page.Put(file); }
        // An earlier form may have to be answered for first.
        if (page != _new) { return; }
        if (!offered) { _frame.Say(begun is { Written: true } ? $"{file.Name} is in the form that you had begun" : $"{file.Name} is uploaded. Fill in the entry for it."); }
        page.Enter();
    }

    /// <summary>The languages of the host that an entry hasn't got.</summary>
    private IReadOnlyList<string> Lacks(EntryDetail entry) => _workspace is { } w && entry.Locales.Count > 0 && w.Types.FirstOrDefault(t => t.Key == entry.Type) is { } type && type.Fields.Any(f => f.Localized) ? [.. w.Locales.Except(entry.Locales)] : [];

    public void AddLanguage(EntryDetail entry, string? language)
    {
        if (_workspace is not { } workspace || Lacks(entry) is not { Count: > 0 } lacks) { return; }
        var (has, changeset) = (entry.Locale is { } shown && entry.Locales.Contains(shown), ChangesetOf(entry.Id));
        Open($"{entry.Id} {language}", () => new(_frame, _editing, Help, _making, workspace.Types.First(t => t.Key == entry.Type), workspace.Sites, lacks, language ?? lacks[0], entry,
            () => has ? Task.FromResult(entry) : Task.Run(() => workspace.GetAsync(entry.Id, entry.Locales[0], CancellationToken.None, changeset)), () => CloseNew(), Made));
    }

    /// <summary>Opens a form, with what was written in it before.</summary>
    private void Open(string key, Func<NewPage> make)
    {
        if (_making.Stage == Stage.Sending) { return; }
        _call.Drop();
        // What was asked about or reviewed was another form.
        if (_editing.New.GetValueOrDefault(key) is not { } page) { _editing.New[key] = page = make(); }
        if (_making.Unanswered is null) { _making.Leave(); }
        else if (_waiting is { } waiting && waiting != page) { _frame.Say($"\"{_making.Unanswered}\" has no answer yet. Ask for that first."); page = waiting; }
        if (_new != page) { _new?.Halt(); }
        _new = page;
        page.Tell();
        Cover(null);
    }

    /// <param name="back">Whether the person goes back to the grid.</param>
    private void CloseNew(bool back = true)
    {
        if (_new is not { } page) { return; }
        page.Halt();
        _making.Drop();
        _new = null;
        _waiting = _making.Unanswered is null ? null : page;
        // Nothing is kept of one that says nothing.
        if (!page.Written && _making.Unanswered is null) { foreach (var key in _editing.New.Where(p => p.Value == page).Select(p => p.Key).ToList()) { _editing.New.Remove(key); } }
        if (back) { Cover(null); return; }
        (_cover, _page.Child, _page.IsVisible) = (null, null, false);
        foreach (var part in (Control[])[_line, _summary, _work]) { part.IsVisible = true; }
        _frame.Update();
    }

    // The form whose call had no answer.
    private NewPage? _waiting;
    // What was made, which the list hasn't shown yet.
    private Made? _arriving;

    /// <summary>It is made. It shows in the drawer at once, and in the list as soon as that has it.</summary>
    private void Made(NewPage page, Made made)
    {
        // What was written after the call was sent, as when its answer was lost, is nowhere else.
        if (!made.Later) { foreach (var key in _editing.New.Where(p => p.Value == page).Select(p => p.Key).ToList()) { _editing.New.Remove(key); } }
        if (_new == page) { CloseNew(false); }
        _known.Remove(made.Entry.Id);
        Written(made.Changeset);
        Visit(new(made.Entry, made.Language), "");
        _drawer.Heading = made.Fresh ? "New entry" : $"Entry, in {made.Language}";
        _arriving = made;
        _frame.Say((made.Fresh ? $"Created in {_editing.Where}" : $"{made.Language} is added in {_editing.Where}") + (made.Later ? ", as it was sent. What you wrote after that is still in the form" : ""));
    }

    /// <summary>Goes to what was made once the list has it.</summary>
    /// <param name="last">Whether nothing more is on its way.</param>
    private void Arrive(Made made, ITable table, bool last)
    {
        // The person went on to something else.
        if (_visit?.Entry.Id != made.Entry.Id) { _arriving = null; return; }
        if (table.RowOf(made.Entry.Id) is { } row && Grid.Return(row, -1, 0, 0, Grid.SelectedLane, seen: true, partly: true))
        {
            _arriving = null;
            // The drawer follows the list again, when that shows the same language.
            // A new entry has no other language, which is known also when the drawer has yet to read it.
            if (made.Language is null || _locale == made.Language || (_locale is null && (made.Fresh || (_drawer.Pane?.Detail?.Locales is [var only] && only == made.Language))))
            {
                Leave();
                ShowSelected();
                if (!_line.IsKeyboardFocusWithin && !_frame.Overlays.Open) { Dispatcher.UIThread.Post(() => _drawer.Pane?.Enter(), DispatcherPriority.Background); }
            }
        }
        else if (last) { _arriving = null; if (made.Fresh) { _drawer.Heading = "New entry, which the query leaves out"; } }
    }

    // Editing.

    public Editing Editing => _editing;
    public EditorHelp Help { get; }
    string? IEntries.Asked(Guid id) => LocaleOf(id);
    void IEntries.Reread() { _known.Clear(); _oldest.Clear(); _drawer.Reread(); }

    /// <summary>The field that a column shows. A column has another key when the table's own has that name.</summary>
    private static string FieldOf(Column c) => c.Key.StartsWith("fields.", StringComparison.Ordinal) ? c.Key["fields.".Length..] : c.Key;

    private void EditField()
    {
        if (_drawer.IsKeyboardFocusWithin) { if (_drawer.Active is { FocusedField: { } key } pane) { pane.EnterField(key, edit: true); } return; }
        if (Grid.SelectedColumn is not { } column) { return; }
        if (!DrawerOpen) { OpenDrawer(); } else if (_visit is not null) { ShowSelected(); }
        var field = FieldOf(column);
        if (_type?.Fields.Any(f => f.Key == field) == true && column.Key != "status") { _drawer.Pane?.EnterField(field, edit: true); }
        else { _frame.Say($"{column.Key} isn't a field that can be edited"); }
    }

    /// <summary>An entry was read after a save, or because a save met another change.</summary>
    private void Learn(EntryEdit edit, EntryDetail now, bool saved)
    {
        if (LocaleOf(edit.Id) == edit.Asked) { if (!_known.ContainsKey(edit.Id)) { _oldest.Enqueue(edit.Id); } _known[edit.Id] = now; }
        if (saved && Table is { } table && table.Locale == edit.Asked) { table.Saved(now); }
        _drawer.Learn(now);
        _pages.Learn(now);
        _frame.Update();
    }

    /// <summary>Shows an entry with a text that isn't saved.</summary>
    public void Show(EntryEdit edit)
    {
        if (DrawerOpen && _drawer.Panes.FirstOrDefault(p => p.Edit == edit) is { } pane) { _drawer.Reveal(pane); return; }
        Visit(new(new(edit.Id, edit.Read.Type, edit.Title), edit.Read.Locale), "what isn't saved");
    }

    // What a pane in the drawer asks for.

    TypeInfo? IEntries.Type(string key) => _workspace?.Types.FirstOrDefault(t => t.Key == key);
    public EntryDetail? Known(Guid id) => _known.GetValueOrDefault(id);
    public void Copy(string text, string what) => _frame.Copy(text, what);

    private Task<T> Call<T>(Func<IWorkspace, Task<T>> ask, CancellationToken ct) => _workspace is { } w ? Task.Run(() => ask(w), ct) : Task.FromCanceled<T>(new(true));

    public async Task<EntryDetail> GetAsync(Guid id, CancellationToken ct)
    {
        var (workspace, locale, changeset) = (_workspace, LocaleOf(id), ChangesetOf(id));
        EntryDetail detail;
        try { detail = await Call(w => w.GetAsync(id, locale, ct, changeset), ct); }
        catch (DevToolsException e) when (e.ChangesetGone && !ct.IsCancellationRequested && changeset is { } gone && gone == _through?.Id) { ChangesetGone?.Invoke(gone); throw; }
        _frame.Update();
        if (workspace != _workspace || locale != LocaleOf(id) || changeset != ChangesetOf(id) || ct.IsCancellationRequested) { ct.ThrowIfCancellationRequested(); return detail; }
        // A few answers are kept, so that going back is instant.
        if (_known.TryAdd(id, detail)) { _oldest.Enqueue(id); if (_oldest.Count > 24) { _known.Remove(_oldest.Dequeue()); } }
        Dispatcher.UIThread.Post(_drawer.Update);
        return detail;
    }

    public async Task<IReadOnlyList<Incoming>> ReferencesAsync(Guid id, CancellationToken ct) { var found = await Call(w => w.ReferencesAsync(id, ct, ChangesetOf(id)), ct); _frame.Update(); return found; }
    public async Task<byte[]> PictureAsync(string sha256, CancellationToken ct) { var picture = await Call(w => w.PictureAsync(sha256, ct), ct); _frame.Update(); return picture; }
    public async Task<IReadOnlyList<HistoryItem>> HistoryAsync(Guid id, CancellationToken ct) { var found = await Call(w => w.HistoryAsync(id, ct), ct); _frame.Update(); return found; }

    public void List(Incoming from, Step to)
    {
        // The entries' own ids are exact and need no fields read, and are used while they still fit in a line. Beyond that
        // the field with this entry's id gives the same ones: a column has the references at any depth in its field.
        var field = from.Field.Split('.', '[')[0];
        // The table's own columns come first, and a field with the name of one has another key.
        if (field is "title" or "status" or "updatedAt" or "updatedBy" or "site" or "locales" or "url" or "id") { field = "fields." + field; }
        Go($"{from.Type} {(from.Entries.Count <= 3 ? $"id:{string.Join(',', from.Entries.Select(e => e.Id))}" : $"{field}:{to.Id}")}");
        Grid.Focus();
    }
}
