using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Aronia.Explorer;

/// <summary>PROTOTYPE A, "Workbench": a tree, tabs of types, a grid and an inspector.</summary>
public sealed class VariantA : UserControl
{
    private sealed class Tab(ContentType type) { public ContentType Type = type; public string Filter = ""; public int View; }
    private readonly Store _store;
    private readonly List<Tab> _tabs = [];
    private Tab _tab;
    private readonly GridView _grid = new();
    private readonly StackPanel _tree = new() { Spacing = 1 }, _strip = new() { Orientation = Orientation.Horizontal }, _pages = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private readonly ContentControl _inspector = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly TextBlock _title = Ui.Text("", 15, weight: FontWeight.SemiBold, wrap: true), _count = Ui.Text("", 12, Ui.Ink2), _error = Ui.Text("", 12, Ui.Bad), _place = Ui.Text("", 12, Ui.Ink2, mono: true);
    private readonly TextBox _filter = Ui.Input("Filter: status:changed words>1000 author:moe sort:-updatedAt", mono: true, 12.5);
    private string _page = "Fields";
    private bool _loading;

    public GridSurface Grid => _grid.Surface;

    public VariantA(Store store)
    {
        _store = store;
        _tabs.Add(_tab = new(store["article"]));
        _tabs.Add(new(store["author"]));
        _tabs.Add(new(store["redirect"]));
        _filter.TextChanged += (_, _) => { if (!_loading) { _tab.Filter = _filter.Text ?? ""; Load(); } };
        Grid.SelectionChanged += Inspect;
        Grid.SortClicked += c =>
        {
            var next = Grid.SortedBy.Column != c ? $"sort:{c.Key}" : Grid.SortedBy.Descending ? null : $"sort:-{c.Key}";
            _filter.Text = Query.With(_filter.Text ?? "", "sort", next);
        };
        Grid.Followed += (c, row) => { if (c is RefColumn one && one.Value(row) >= 0) { Open(one.Target, one.Value(row)); } else if (c is RefsColumn many && many.Value(row).Length > 0) { Open(many.Target, many.Value(row)[0]); } };

        var environment = new Tap(Ui.Cells("Auto,*,Auto", "Auto", Ui.Icon(Ui.Server).At(), Side(Ui.Down(0, Ui.Text("local", 13, weight: FontWeight.SemiBold), Ui.Text("localhost:5180", 11.5, Ui.Ink3, mono: true)), 8).At(1), Ui.Icon(Ui.Right, size: 13).At(2)), () => { }, "Environment: local", new(10, 7), 0);
        var side = Ui.Box(Ui.Cells("*", "Auto,*", Ui.Box(environment, border: new(0, 0, 0, 1)).At(), Panels.Scroll(_tree, new(6, 6, 6, 60)).At(0, 1)), Ui.Raised, border: new(0, 0, 1, 0));
        var bar = Ui.Box(Ui.Cells("Auto,*,Auto", "Auto", Ui.Icon(Ui.Search).At(), Side(_filter, 8).At(1), _error.At(2)), Ui.Surface, new(12, 3, 12, 3), new(0, 0, 0, 1));
        var status = Ui.Box(Ui.Cells("*,Auto", "Auto", _count.At(), _place.At(1)), Ui.Raised, new(12, 5), new(0, 1, 0, 0));
        var middle = Ui.Cells("*", "Auto,Auto,*,Auto", Ui.Box(_strip, Ui.Raised, border: new(0, 0, 0, 1)).At(), bar.At(0, 1), _grid.At(0, 2), status.At(0, 3));
        var head = Ui.Box(Ui.Down(8, _title, _pages), padding: new(14, 12, 14, 8), border: new(0, 0, 0, 1));
        var right = Ui.Box(Ui.Cells("*", "Auto,*", head.At(), _inspector.At(0, 1)), Ui.Surface, border: new(1, 0, 0, 0));
        var splitter = new GridSplitter { Width = 5, Background = Brushes.Transparent, HorizontalAlignment = HorizontalAlignment.Left };
        var left = new GridSplitter { Width = 5, Background = Brushes.Transparent, HorizontalAlignment = HorizontalAlignment.Right };
        Content = Ui.Cells("224,*,348", "*", side.At(), left.At(), middle.At(1), right.At(2), splitter.At(2));
        Show(_tab);
    }

    private static T Side<T>(T c, double x) where T : Control { c.Margin = new(x, 0); return c; }
    public void FocusQuery() => _filter.Focus();
    public void SetFilter(string text) => _filter.Text = text;

    private void Open(ContentType type, int? row = null)
    {
        var tab = _tabs.Find(t => t.Type == type);
        if (tab is null) { _tabs.Add(tab = new(type)); }
        if (row is { } r) { (tab.Filter, tab.View) = ("", r); }
        Show(tab);
    }

    private void Show(Tab tab)
    {
        _tab.View = Math.Max(0, Grid.Selected);
        if (tab != _tab || Grid.Type is null) { _tab = tab; }
        _loading = true;
        _filter.Text = tab.Filter;
        _loading = false;
        var view = tab.View;
        Load();
        Grid.Select(view);
        Tree();
        Strip();
    }

    private void Load()
    {
        var rows = Query.Run(_tab.Type, _tab.Filter, out var q);
        Grid.Highlight = q.Words;
        Grid.SortedBy = (q.Sort, q.Descending);
        Grid.Show(_tab.Type, rows);
        _count.Text = rows.Length == _tab.Type.Count ? $"{rows.Length:N0} entries" : $"{rows.Length:N0} of {_tab.Type.Count:N0} entries";
        _error.Text = q.Error;
    }

    private void Tree()
    {
        _tree.Children.Clear();
        string? group = null;
        foreach (var t in _store.Types)
        {
            if (t.Group != group) { Head((group = t.Group) switch { "page" => "Pages", "asset" => "Assets", _ => "Entries" }); }
            _tree.Children.Add(Item(Ui.TypeIcon(t), t.Key, t.Count.ToString("N0"), t == _tab.Type, () => Open(t), true));
        }
        Head("Changesets");
        _tree.Children.Add(Item(Ui.Branch, "Winter programme", "14", false, () => { }));
        _tree.Children.Add(Item(Ui.Branch, "Fix redirects", "212", false, () => { }));
        Head("Host");
        _tree.Children.Add(Item(Ui.Schema, "Schema", "in step", false, () => { }));
        _tree.Children.Add(Item(Ui.Bolt, "Jobs", "2 failed", false, () => { }));

        void Head(string text) { var t = Ui.Text(text, 12, Ui.Ink3, FontWeight.SemiBold); t.Margin = new(8, 12, 0, 3); _tree.Children.Add(t); }
        static Control Item(string icon, string name, string count, bool on, Action run, bool mono = false) =>
            new Tap(Ui.Cells("Auto,*,Auto", "Auto", Ui.Icon(icon, on ? Ui.Accent : null, 15).At(), Side(Ui.Text(name, 13, on ? Ui.SoftInk : Ui.Ink, on ? FontWeight.SemiBold : FontWeight.Normal), 8).At(1), Ui.Text(count, 11.5, Ui.Ink3, mono: true).At(2)), run, name, new(7, 3)) { On = on };
    }

    private void Strip()
    {
        _strip.Children.Clear();
        foreach (var tab in _tabs)
        {
            var on = tab == _tab;
            var close = new Tap(Ui.Icon(Ui.Cross, size: 11), () => { if (_tabs.Count > 1) { _tabs.Remove(tab); if (tab == _tab) { Show(_tabs[0]); } else { Strip(); } } }, $"Close {tab.Type.Key}", new(3));
            var name = Ui.Text(tab.Type.Key, 13, on ? Ui.Ink : Ui.Ink2, on ? FontWeight.SemiBold : FontWeight.Normal);
            _strip.Children.Add(Ui.Box(new Tap(Ui.Across(7, Ui.Icon(Ui.TypeIcon(tab.Type), on ? Ui.Accent : null, 14), name, close), () => Show(tab), tab.Type.Key, new(11, 5, 6, 5), 0) { On = on, OnBrush = Ui.Surface }, border: new(0, 0, 1, 0)));
        }
    }

    private void Inspect()
    {
        _pages.Children.Clear();
        foreach (var page in (string[])["Fields", "JSON", "References", "History"])
        {
            _pages.Children.Add(new Tap(Ui.Text(page, 12.5, page == _page ? Ui.SoftInk : Ui.Ink2, page == _page ? FontWeight.SemiBold : FontWeight.Normal), () => { _page = page; Inspect(); }, page, new(8, 3)) { On = page == _page });
        }
        var row = Grid.SelectedEntry;
        if (row < 0) { _title.Text = "No entry matches"; _inspector.Content = null; _place.Text = ""; return; }
        var t = _tab.Type;
        _title.Text = t.Title(row);
        _place.Text = $"row {Grid.Selected + 1:N0}, {t.Columns[Grid.SelectedLane].Key}";
        _inspector.Content = Panels.Scroll(_page switch
        {
            "JSON" => Ui.Json(t, row, 11.5),
            "References" => Panels.References(_store, t, row, i => { Open(i.From); _filter.Text = $"{i.Column.Key}:\"{t.Title(row)}\""; }, (type, id) => Open(type, id)),
            "History" => Panels.History(t, row),
            _ => Panels.Fields(t, row, (type, id) => Open(type, id)),
        }, new(14, 6, 14, 60), _page == "JSON");
    }

    public void Page(string page) { _page = page; Inspect(); }
}
