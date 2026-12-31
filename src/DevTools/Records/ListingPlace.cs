using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>Any list the host has besides content: a line to filter it, the records in the grid, and a drawer with the record that is chosen.</summary>
public sealed class ListingPlace : IPlace, IRecords
{
    /// <summary>Up to this many records, finding and sorting takes less time than going to another thread and back.</summary>
    private const int Small = 1000;
    private readonly IFrame _frame;
    private readonly GridView _view = new(records: true);
    private readonly TextBox _box;
    private readonly RecordDrawer _drawer;
    private readonly DrawerDock _work;
    private readonly TextBlock _count = Ui.Text("", 13, Ui.Ink, FontWeight.SemiBold), _more = Ui.Text("", 13, Ui.Ink2);
    private readonly Border _progress = new() { Height = 2, Width = 60, Background = Ui.Accent, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Border _over = new() { IsVisible = false, Background = Ui.Surface };
    private readonly Tap _next, _columnsTap;
    private readonly List<Command> _commands;
    // A few answers are kept, so that going back is instant.
    private readonly Dictionary<(string, string), RecordDetail> _known = [];
    private readonly Queue<(string, string)> _oldest = [];

    private IWorkspace? _workspace;
    private HostSettings _host = new();
    private CancellationTokenSource _open = new();
    private string? _after, _sort;
    private bool _descending, _reading, _refreshing, _paging, _stuck, _showing, _again;
    private Exception? _failure, _pageFailure;
    private int _round;

    public Listing Listing { get; }
    public string Title => Listing.Label;
    public string Icon => Ui.Columns;
    public bool NeedsEnvironment => true;
    public Control View { get; }
    public Control? Side => null;
    public string? Subject => Listing.Label;
    public GridSurface Grid => _view.Surface;
    public TextBox Box => _box;
    public RecordDrawer Drawer => _drawer;
    public RecordTable? Table { get; private set; }
    public bool Busy { get; private set; }
    public bool Reading => _reading || _refreshing || _paging;
    public string Summary => _count.Text + _more.Text;
    /// <summary>What covers the list: a failure, or that there is nothing.</summary>
    public Notice? Notice => _over.IsVisible ? _over.Child as Notice : null;
    private string Label => Listing.Label.Length > 1 && char.IsLower(Listing.Label[1]) ? char.ToLowerInvariant(Listing.Label[0]) + Listing.Label[1..] : Listing.Label;
    private IDrawerState State => _own ?? (IDrawerState)_frame.Settings.Records;
    // Sync's drawer tells of the database, so it is open whatever the other lists have.
    private readonly SyncWords.Drawer? _own;
    public IEnumerable<Command> Commands => _commands;
    public bool CanGoBack => State.Open && _drawer.CanGo(-1);

    public ListingPlace(IFrame frame, Listing listing)
    {
        (_frame, Listing) = (frame, listing);
        if (listing.Key == SyncWords.Key) { _own = new(frame.Settings.Records); }
        AutomationProperties.SetName(Grid, listing.Label);
        _box = Ui.Input($"Filter {Label}", $"Find in {Label}", mono: true, 17);
        var line = Ui.Box(Ui.Cells("Auto,*", "Auto", Ui.Icon(Ui.Search, Ui.Accent, 19).At(), _box.Margin(11).At(1)), Ui.Surface, new(16, 6, 12, 6), new(0, 0, 0, 1));
        _box.GotFocus += (_, _) => line.BorderBrush = Ui.Accent;
        _box.LostFocus += (_, _) => line.BorderBrush = Ui.Line;
        _box.TextChanged += (_, _) => Ask(false);
        _box.AddHandler(InputElement.KeyDownEvent, (_, e) => { if (e.Key is Key.Enter or Key.Escape or Key.Down && e.KeyModifiers == KeyModifiers.None) { e.Handled = true; Grid.Focus(); } }, RoutingStrategies.Tunnel);

        _drawer = new(this, listing, (target, title) => _frame.Follow(target, title), About, Turn, CloseDrawer, actions => Actions.Button(_frame, actions));
        Grid.SelectionChanged += () => { if (State.Open && Grid.SelectedEntry >= 0) { ShowSelected(); } };
        Grid.Opened += key => { if (!State.Open) { OpenDrawer(); } else if (key == Key.Space) { CloseDrawer(); } else { _drawer.Pane?.Enter(); } };
        Grid.Scrolled += Near;
        Grid.SortClicked += Sort;
        Grid.Followed += FollowCell;
        Grid.Copied += Copy;
        Grid.ColumnsChanged += KeepColumns;
        Grid.HeaderMenu += (c, at) => Menu.Show(_frame.Overlays, Grid, c.Key,
        [
            new("Sort, last first", () => Sort(c.Key, true)), new("Sort, first first", () => Sort(c.Key, false)), new("The host's order", () => Sort(null, false)),
            new("Fit to its values", () => Grid.Fit(c.Key)), new("Move left", () => Grid.MoveColumn(c.Key, -1)), new("Move right", () => Grid.MoveColumn(c.Key, 1)),
            new("Hide", () => Grid.SetHidden(c.Key, true)), new("Choose columns", ChooseColumns),
        ], at);

        _next = new(Ui.Text("Read more", 12.5, Ui.Accent), () => _ = MoreAsync(), "Read more", new(7, 2));
        ToolTip.SetTip(_next, Ui.Keys("Read the next page (Ctrl+M)"));
        _columnsTap = Ui.IconButton(Ui.Columns, "Choose columns", ChooseColumns, "Ctrl+Shift+C");
        AutomationProperties.SetLiveSetting(_more, AutomationLiveSetting.Polite);
        var bar = Ui.Cells("Auto,*,Auto", "Auto", _count.At(), _more.Margin(0, 0, 12).At(1),
            Ui.Across(2, _next, _columnsTap, Ui.IconButton(Ui.Refresh, "Refresh", Refresh, "F5"), Ui.IconButton(Ui.Beside, "Show or hide the record", () => { if (State.Open) { CloseDrawer(); } else { OpenDrawer(); } }, "Space")).At(2));
        var summary = new Panel { Children = { Ui.Box(bar, Ui.Raised, new(16, 1, 8, 1), new(0, 0, 0, 1)), _progress } };
        _work = new(State, new Panel { Children = { _view, _over } }, _drawer, _frame.Settings.Touch);
        View = Ui.Cells("*", "Auto,Auto,*", line.At(), summary.At(0, 1), _work.At(0, 2));
        View.AddHandler(InputElement.KeyDownEvent, OnEscape);

        bool Open() => _workspace is not null;
        bool HasTable() => Table is not null;
        bool HasRecord() => State.Open && _drawer.Pane is not null;
        void WithColumn(Action<Column> run) { if (Grid.SelectedColumn is { } c) { run(c); } }
        _commands =
        [
            new("List", "Go to the filter", "Ctrl+L, Ctrl+K", () => { _box.Focus(); _box.SelectAll(); }, Open),
            new("List", "Back to the list", "Escape", null),
            new("List", "Refresh", "F5, Ctrl+R", Refresh, Open),
            new("List", "Read the next page", "Ctrl+M", () => _ = MoreAsync(), () => _after is not null),
            new("List", "Clear the filter", null, () => _box.Text = "", () => HasTable() && Filter.Length > 0),
            new("List", "Move between cells", "Arrows, PageUp, PageDown", null),
            new("List", "First or last column", "Home, End", null),
            new("List", "First or last row", "Ctrl+Home, Ctrl+End", null),
            new("List", "Select more rows", "Shift+Arrows", null),
            new("List", "Copy the cell, or the rows with tabs between", "Ctrl+C", null),
            new("List", "Sort by the column", "Ctrl+Shift+S", () => WithColumn(Sort), HasTable),
            new("List", "Choose columns", "Ctrl+Shift+C", ChooseColumns, HasTable),
            new("List", "Hide the column", "Ctrl+Shift+H", () => WithColumn(c => Grid.SetHidden(c.Key, true)), HasTable),
            new("List", "Move the column left", "Ctrl+Shift+Left", () => WithColumn(c => Grid.MoveColumn(c.Key, -1)), HasTable),
            new("List", "Move the column right", "Ctrl+Shift+Right", () => WithColumn(c => Grid.MoveColumn(c.Key, 1)), HasTable),
            new("List", "Fit the column to its values", "Ctrl+Shift+F", () => WithColumn(c => Grid.Fit(c.Key)), HasTable),
            new("Record", "Open the record", "Space, Enter", null),
            new("Record", "Go into the open record", "Enter", null),
            new("Record", "Follow the selected cell's link", "Ctrl+Enter", () => WithColumn(c => { if (Grid.SelectedEntry >= 0) { FollowCell(c, Grid.SelectedEntry); } }), () => HasTable() && Grid.IsFocused),
            new("Record", "Next link or row, or scroll", "Up, Down", null),
            new("Record", "Next change that needs attention", "F8", () => { if (_drawer.Pane is { } pane) { _drawer.Choose(RecordTab.Details); if (pane.Sheet.NextMarked() is null) { _frame.Say("Nothing here needs attention"); } } }, HasRecord),
            new("Record", "Back along the trail", "Alt+Left", () => _drawer.Go(-1), () => CanGoBack),
            new("Record", "Forward along the trail", "Alt+Right", () => _drawer.Go(1), () => State.Open && _drawer.CanGo(1)),
            new("Record", "About the list", "Ctrl+0", About, Open),
            new("Record", "Details", "Ctrl+1", () => _drawer.Choose(RecordTab.Details), HasRecord),
            new("Record", "JSON", "Ctrl+2", () => _drawer.Choose(RecordTab.Json), HasRecord),
            new("Record", "What can be done with it", "Ctrl+Shift+A", () => Actions.Show(_frame, _drawer, _drawer.Pane!.Detail!.Actions), () => HasRecord() && _drawer.Pane?.Detail?.Actions.Count > 0),
            new("Record", "Copy id", null, () => { if (_drawer.Current?.Id is { } id) { Copy(id, "the id"); } }, () => HasRecord() && _drawer.Current?.Id is not null),
            new("Record", "Record below or beside the list", "Ctrl+Shift+D", Turn, Open),
            new("Record", "Close the record", "Escape", null),
        ];
    }

    // The environment.

    public void Enter(IWorkspace? workspace)
    {
        _open.Cancel();
        _open = new();
        (_workspace, _after, _sort, _failure, _pageFailure) = (workspace, null, null, null, null);
        (_reading, _refreshing, _paging, _stuck, _again) = (false, false, false, false, false);
        _round++;
        Forget();
        Table = null;
        Grid.Clear();
        _drawer.Clear();
        if (workspace is null) { return; }
        _host = _frame.Settings.Host(workspace.Environment.Url);
        _ = ReadAsync();
    }

    public void Focus() { _work.Lay(); Grid.Focus(); }
    /// <summary>An answer that is on its way may be older than what was written, so the list is read once more after it.</summary>
    public void Renew() { if (_reading || _refreshing) { _again = true; } else { Refresh(); } }
    private void Again() { if (_again && !_reading && !_refreshing) { _again = false; Refresh(); } }

    /// <summary>Tells of the whole list, in the drawer.</summary>
    public void ShowAbout() => About();

    /// <summary>Opens a record that another place refers to, whether the list has come to it or not.</summary>
    public void Open(string id, string? title)
    {
        State.Open = true;
        _frame.Settings.Touch();
        _work.Lay();
        if (Table?.RowOf(id) is { } row) { Reveal(row); }
        _drawer.Show(new(Listing.Key, id, title ?? id), null, now: true);
        Avalonia.Threading.Dispatcher.UIThread.Post(() => _drawer.Pane?.Enter(), Avalonia.Threading.DispatcherPriority.Background);
    }

    private void Reveal(int row) { for (var v = 0; v < Grid.Count; v++) { if (Grid.EntryAt(v) == row) { Grid.Select(v); return; } } }

    // Reading.

    private async Task ReadAsync()
    {
        var (ct, workspace) = (_open.Token, _workspace!);
        (_reading, _failure) = (true, null);
        _over.IsVisible = false;
        Say();
        try
        {
            var (page, table) = await Task.Run(async () => { var p = await workspace.ListAsync(Listing.Key, null, ct); return (p, new RecordTable(Listing, p.Columns, p.Records)); }, ct);
            if (ct.IsCancellationRequested) { return; }
            (_reading, _after, Table) = (false, page.Next, table);
            _drawer.About(page.About, table.Count > 0);
            Ask(false);
        }
        catch (Exception e)
        {
            if (ct.IsCancellationRequested || Lost(e)) { return; }
            (_reading, _failure) = (false, e);
            _over.Margin = default;
            var text = e is DevToolsException { Hint: { } hint } && hint != e.Message ? $"{e.Message}\n{hint}" : e.Message;
            _over.Child = _own is not null && e is DevToolsException { Failure: Failure.NotFound } ? SyncWords.Missing(_frame, _workspace?.Restored == true) : e is DevToolsException { NeedsAdmin: true }
                ? new Notice($"{Listing.Label} can't be read", text, Ui.Button("Sign in with admin rights", _frame.SignInWithAdmin, true), Ui.Button("Try again", Refresh))
                : new Notice($"{Listing.Label} can't be read", text, Ui.Button("Try again", Refresh, true));
            _over.IsVisible = true;
            Say();
        }
        _frame.Update();
        Again();
    }

    private async Task MoreAsync()
    {
        if (_after is not { } after || _paging || _refreshing || Table is not { } table) { return; }
        var (ct, workspace) = (_open.Token, _workspace!);
        (_paging, _pageFailure) = (true, null);
        Say();
        try
        {
            var (next, fresh) = await Task.Run(async () => { var p = await workspace.ListAsync(Listing.Key, after, ct); ct.ThrowIfCancellationRequested(); return (p.Next, table.Append(p.Records)); }, ct);
            if (ct.IsCancellationRequested) { return; }
            // A page with nothing new doesn't bring the end nearer, so the person decides whether to go on.
            (_paging, _after, _stuck) = (false, next, fresh == 0);
            Ask(true);
        }
        catch (Exception e)
        {
            if (ct.IsCancellationRequested || Lost(e)) { return; }
            (_paging, _pageFailure) = (false, e);
            Say();
        }
        _frame.Update();
    }

    /// <summary>Reads the next page when the end of the list is near. A filter shows few rows of many, so there the person asks for more.</summary>
    private void Near()
    {
        if (_after is null || _showing || _paging || _refreshing || _stuck || _pageFailure is not null || Filter.Length > 0 || Grid.Table is null || Busy) { return; }
        var page = Grid.Bounds.Height - Grid.Head;
        if (page > 0 && View.IsEffectivelyVisible && Grid.MaxY - Grid.ScrollY < page / 2) { _ = MoreAsync(); }
    }

    public async void Refresh()
    {
        if (_workspace is not { } workspace || _reading || _refreshing) { return; }
        if (Table is not { } table) { await ReadAsync(); return; }
        // A page that is on its way would be put after a list that has moved.
        _open.Cancel();
        _open = new();
        var ct = _open.Token;
        (_refreshing, _paging) = (true, false);
        Say();
        // As far as the person has come, and what is further down is read when they get there again.
        var top = (int)(Grid.ScrollY / Grid.RowHeight);
        List<int> seen = [.. Enumerable.Range(top, Math.Max(0, Math.Min(Grid.Count - top, (int)(Grid.Bounds.Height / Grid.RowHeight) + 1))).Select(Grid.EntryAt)];
        if (Grid.SelectedEntry >= 0) { seen.Add(Grid.SelectedEntry); }
        try
        {
            var (about, next, columns, records, wider) = await Task.Run(async () =>
            {
                var need = table.Reach(seen);
                var first = await workspace.ListAsync(Listing.Key, null, ct);
                var (all, after) = (first.Records.ToList(), first.Next);
                while (after is not null && all.Count < need)
                {
                    var page = await workspace.ListAsync(Listing.Key, after, ct);
                    if (page.Records.Count == 0) { break; }
                    all.AddRange(page.Records);
                    after = page.Next;
                }
                ct.ThrowIfCancellationRequested();
                return (first.About, after, first.Columns, all, table.Fits(first.Columns) && table.Replace(all));
            }, ct);
            if (ct.IsCancellationRequested) { return; }
            if (!table.Fits(columns)) { Table = new(Listing, columns, records); }
            else if (wider) { Grid.Arrange([.. Grid.Setup]); }
            (_refreshing, _after, _pageFailure, _stuck) = (false, next, null, false);
            Forget();
            _drawer.About(about, records.Count > 0);
            _drawer.Refresh();
            Ask(true);
            _frame.Say("Refreshed");
        }
        catch (Exception e)
        {
            if (ct.IsCancellationRequested || Lost(e)) { return; }
            _refreshing = false;
            // What is read stays, with a word that it is the old one.
            _frame.Say($"Not refreshed: {e.Message}");
            Say();
        }
        _frame.Update();
        Again();
    }

    // Finding and sorting.

    private string Filter => _box.Text?.Trim() ?? "";

    private void Sort(Column c) { if (_sort != c.Key) { Sort(c.Key, true); } else if (_descending) { Sort(c.Key, false); } else { Sort(null, false); } }
    private void Sort(string? key, bool descending) { (_sort, _descending) = (key, descending); Ask(false); }

    /// <param name="keep">Newer data for the same question, so the list stays where it is.</param>
    private async void Ask(bool keep)
    {
        if (Table is not { } table) { return; }
        var round = ++_round;
        var (text, sort, descending) = (Filter, _sort, _descending);
        Answer answer;
        if (table.Count <= Small) { answer = table.Find(text, sort, descending); }
        else
        {
            Busy = true;
            answer = await Task.Run(() => table.Find(text, sort, descending));
            // A newer question gives a newer answer. It takes over what this one was for.
            if (round != _round) { return; }
        }
        Busy = false;
        // A chosen record that still is in the list stays chosen, and in sight.
        var hold = keep || (Grid.SelectedEntry is >= 0 and var row && Array.IndexOf(answer.Query.Rows, row) >= 0);
        Grid.Touched = true;
        // While the rows are on their way in, the grid is empty and its end is always near.
        _showing = true;
        Grid.Show(table, _host.Columns.GetValueOrDefault(ColumnsKey), answer, hold);
        _showing = false;
        if (!keep && hold && Grid.Selected >= 0) { Grid.Select(Grid.Selected); }
        Empty(answer);
        Say();
        Near();
    }

    private void Empty(Answer answer)
    {
        _over.IsVisible = answer.Query.Rows.Length == 0;
        if (!_over.IsVisible) { return; }
        _over.Margin = new(0, Grid.Head, 0, 0);
        _over.Child = Filter.Length > 0 && Table!.Count > 0
            ? new Notice(_after is null ? "Nothing matches" : "Nothing matches so far", _after is null ? null : $"There are more {Label} on the host than the {Table.Count:N0} that are read.",
                _after is null ? [Ui.Button("Clear the filter", () => _box.Text = "")] : [Ui.Button("Read more", () => _ = MoreAsync(), true), Ui.Button("Clear the filter", () => _box.Text = "")])
            : _own is not null ? SyncWords.Empty()
            : new Notice(_after is null ? $"There are no {Label}" : $"No {Label} so far", Listing.Description);
    }

    private void Say()
    {
        var parts = new List<string>();
        _count.Text = "";
        if (_reading) { _count.Text = $"Reading {Label}"; }
        else if (Table is { } table)
        {
            var (shown, all) = (Grid.Count, table.Count);
            _count.Text = Filter.Length > 0 ? $"{shown:N0} of {all:N0}" : $"{all:N0}";
            if (_after is not null) { parts.Add(_pageFailure is null ? "read so far, there are more" : $"read so far, and the next ones can't be read: {_pageFailure.Message}"); }
            else { parts.Add("in all"); }
            if (_sort is not null && _after is not null) { parts.Add("sorted among those"); }
            if (_paging) { parts.Add("reading more"); }
            if (_refreshing) { parts.Add("refreshing"); }
        }
        _more.Text = parts.Count == 0 ? "" : " " + string.Join(", ", parts);
        _more.Foreground = _pageFailure is null ? Ui.Ink2 : Ui.Bad;
        ToolTip.SetTip(_more, _more.Text);
        _progress.IsVisible = Reading;
        _next.IsVisible = _after is not null && !_paging && !_reading;
        _columnsTap.IsVisible = Table is not null;
    }

    // Columns.

    private string ColumnsKey => "listing:" + Listing.Key;

    private void KeepColumns()
    {
        if (Table is not { } table) { return; }
        if (Grid.Setup.All(s => s is { Hidden: false, Width: 0 }) && Grid.Setup.Select(s => s.Key).SequenceEqual(table.Columns.Select(c => c.Key))) { _host.Columns.Remove(ColumnsKey); }
        else { _host.Columns[ColumnsKey] = [.. Grid.Setup]; }
        _frame.Settings.Touch();
    }

    private void ChooseColumns()
    {
        if (Table is null) { return; }
        var card = new ColumnsCard(Grid);
        _frame.Overlays.Show(Overlays.Card(card, 460).Named("Columns"), card.First, _columnsTap);
    }

    // The drawer.

    private void OpenDrawer() { SetDrawer(true); if (Grid.SelectedEntry >= 0) { ShowSelected(); } }
    private void CloseDrawer() { SetDrawer(false); Grid.Focus(); }
    private void SetDrawer(bool open) { State.Open = open; _frame.Settings.Touch(); _work.Lay(); }
    private void Turn() { State.Right = !State.Right; SetDrawer(true); }
    private void About() { var inside = _drawer.IsKeyboardFocusWithin; Grid.Unselect(); _drawer.ShowAbout(); SetDrawer(true); if (inside) { _drawer.Pane?.Enter(); } }

    private void ShowSelected()
    {
        if (Table is not { } table || Grid.SelectedEntry is not (>= 0 and var row)) { return; }
        var (record, title) = (table[row], table.Title(row));
        List<Fact> facts = [.. table.Columns.Take(record.Cells.Count).Select((c, i) => new Fact(c.Key, record.Cells[i]))];
        _drawer.Show(record.Id is { } id ? new(Listing.Key, id, title) : new(Listing.Key, null, title, new("", title, null, facts, [], "")), facts);
    }

    private void FollowCell(Column column, int row)
    {
        if (!State.Open) { OpenDrawer(); }
        if (Table?.TargetOf(column, row) is not { } target) { return; }
        ShowSelected();
        _drawer.Follow(target, column.Text(row));
    }

    private void OnEscape(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None) { return; }
        e.Handled = true;
        if (Grid.IsFocused) { if (State.Open) { CloseDrawer(); } } else { Grid.Focus(); }
    }

    // What a pane in the drawer asks for.

    private void Forget() { _known.Clear(); _oldest.Clear(); }
    public RecordDetail? Known(string listing, string id) => _known.GetValueOrDefault((listing, id));
    public void Copy(string text, string what) => _frame.Copy(text, what);
    public bool Lost(Exception e) { if (e is not DevToolsException { Failure: Failure.NotSignedIn } known) { return false; } _frame.SignedOut(known); return true; }
    private Task<T> Call<T>(Func<IWorkspace, Task<T>> ask, CancellationToken ct) => _workspace is { } w ? Task.Run(() => ask(w), ct) : Task.FromCanceled<T>(new(true));

    public async Task<RecordDetail> GetAsync(string listing, string id, CancellationToken ct)
    {
        var open = _open;
        var detail = await Call(w => w.RecordAsync(listing, id, ct), ct);
        ct.ThrowIfCancellationRequested();
        if (open == _open && _known.TryAdd((listing, id), detail)) { _oldest.Enqueue((listing, id)); if (_oldest.Count > 24) { _known.Remove(_oldest.Dequeue()); } }
        _frame.Update();
        Avalonia.Threading.Dispatcher.UIThread.Post(_drawer.Update);
        return detail;
    }

    public async Task<Section> MoreAsync(string listing, string id, string section, string after, CancellationToken ct)
    {
        var page = await Call(w => w.MoreAsync(listing, id, section, after, ct), ct);
        _frame.Update();
        return page;
    }
}
