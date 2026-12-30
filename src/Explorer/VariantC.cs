using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Aronia.Explorer;

/// <summary>PROTOTYPE C, "Trail": each thing you follow opens a pane to the right of the one you came from.</summary>
public sealed class VariantC : UserControl
{
    private sealed record Pane(string Name, Control View, ContentType Type, int Entry);
    private readonly Store _store;
    private readonly List<Pane> _panes = [];
    private readonly StackPanel _types = new() { Spacing = 2 }, _across = new() { Orientation = Orientation.Horizontal }, _crumbs = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private readonly ScrollViewer _scroll;
    public GridSurface Grid { get; private set; } = null!;

    public VariantC(Store store)
    {
        _store = store;
        _scroll = new() { Content = _across, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var side = Ui.Box(Ui.Cells("*", "Auto,*", Ui.Box(Ui.Across(8, Ui.Icon(Ui.Server), Ui.Text("local", 14, weight: FontWeight.SemiBold)), padding: new(16, 13)).At(), Panels.Scroll(_types, new(8, 4, 8, 60)).At(0, 1)), Ui.Raised, border: new(0, 0, 1, 0));
        var top = Ui.Box(new ScrollViewer { Content = _crumbs, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled }, Ui.Surface, new(10, 6), new(0, 0, 0, 1));
        Content = Ui.Cells("196,*", "Auto,*", side.At(), top.At(1), Ui.Box(_scroll, Ui.Ground).At(1, 1));
        Avalonia.Controls.Grid.SetRowSpan(side, 2);
        List(0, store["article"], null, "article");
        Entry(1, store["article"], 2);
    }

    private void Push(int at, Pane pane)
    {
        while (_panes.Count > at) { _panes.RemoveAt(at); _across.Children.RemoveAt(at); }
        _panes.Add(pane);
        _across.Children.Add(Ui.Box(pane.View, Ui.Surface, border: new(0, 0, 1, 0)));
        Fit();
        Trail();
        Dispatcher.UIThread.Post(() => _scroll.Offset = new(double.MaxValue, 0), DispatcherPriority.Background);
    }

    protected override Size ArrangeOverride(Size size) { Fit(size.Height - 40); return base.ArrangeOverride(size); }
    private void Fit(double height = 0) { foreach (var p in _across.Children) { p.Height = height > 0 ? height : Math.Max(100, Bounds.Height - 40); } }

    private void List(int at, ContentType type, Incoming? only, string name)
    {
        var grid = new GridView(new GridSurface { TwoLines = true, RowHeight = 48, HeaderHeight = 0 });
        var filter = Ui.Input("Filter", mono: true, 13);
        var count = Ui.Text("", 12, Ui.Ink3, mono: true);
        var mine = only?.Rows.ToHashSet();
        var ready = false;
        void Load()
        {
            var rows = Query.Run(type, filter.Text ?? "", out var q);
            if (mine is not null) { rows = [.. rows.Where(mine.Contains)]; }
            grid.Surface.Highlight = q.Words;
            grid.Surface.Show(type, rows);
            count.Text = rows.Length.ToString("N0");
        }
        filter.TextChanged += (_, _) => Load();
        Load();
        grid.Surface.SelectionChanged += () => { if (ready && grid.Surface.SelectedEntry is >= 0 and var row) { Entry(at + 1, type, row); } };
        ready = true;
        if (at == 0) { Grid = grid.Surface; Types(type); }
        var head = Ui.Box(Ui.Cells("Auto,*,Auto", "Auto", Ui.Icon(Ui.Search).At(), Side(filter).At(1), count.At(2)), padding: new(14, 5), border: new(0, 0, 0, 1));
        Push(at, new(name, With(Ui.Cells("*", "Auto,*", head.At(), grid.At(0, 1)), 340), type, -1));
    }

    private static Control With(Control c, double width) { c.Width = width; return c; }
    private static Control Side(Control c) { c.Margin = new(8, 0); return c; }

    private void Entry(int at, ContentType type, int row, (ContentType, int)? followed = null)
    {
        var body = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        void Fill((ContentType, int)? to)
        {
            var title = Ui.Text(type.Title(row), 20, weight: FontWeight.SemiBold, wrap: true);
            title.LineHeight = 26;
            var kind = Ui.Across(8, Ui.Icon(Ui.TypeIcon(type), size: 15), Ui.Text(type.Key, 12.5, Ui.Ink3, mono: true), Ui.StatusText(type.Status(row), 12.5));
            var by = Ui.Text("Referenced by", 14, weight: FontWeight.SemiBold);
            by.Margin = new(0, 18, 0, 0);
            var raw = new Expander { Header = Ui.Text("JSON", 13, Ui.Ink2), Margin = new(0, 14, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch };
            raw.Expanded += (_, _) => raw.Content ??= Panels.Scroll(Ui.Json(type, row, 11.5), default, true);
            body.Content = Ui.Down(8, kind, title,
                Panels.Fields(type, row, (t, id) => { Fill((t, id)); Entry(at + 1, t, id); }, 100, to),
                by, Panels.References(_store, type, row, i => { Fill(null); List(at + 1, i.From, i, $"{i.From.Key} by {i.Column.Key}"); }, null), raw);
        }
        Fill(followed);
        Push(at, new(type.Title(row), With(Panels.Scroll(body, new(20, 16, 20, 60)), 400), type, row));
    }

    private void Trail()
    {
        _crumbs.Children.Clear();
        for (var i = 0; i < _panes.Count; i++)
        {
            if (i > 0) { _crumbs.Children.Add(Ui.Icon(Ui.Right, size: 12)); }
            var (pane, at, last) = (_panes[i], i, i == _panes.Count - 1);
            var name = Ui.Text(pane.Name, 13, last ? Ui.Ink : Ui.Ink2, last ? FontWeight.SemiBold : FontWeight.Normal);
            name.MaxWidth = 220;
            _crumbs.Children.Add(new Tap(name, () => _scroll.Offset = new(_across.Children[at].Bounds.X, 0), pane.Name, new(6, 3)));
        }
    }

    private void Types(ContentType on)
    {
        _types.Children.Clear();
        foreach (var t in _store.Types)
        {
            _types.Children.Add(new Tap(Ui.Cells("Auto,*,Auto", "Auto", Ui.Icon(Ui.TypeIcon(t), t == on ? Ui.Accent : null).At(), Side(Ui.Text(t.Key, 14, t == on ? Ui.SoftInk : Ui.Ink, t == on ? FontWeight.SemiBold : FontWeight.Normal)).At(1), Ui.Text(GridSurface.Short(t.Count), 11.5, Ui.Ink3, mono: true).At(2)),
                () => List(0, t, null, t.Key), t.Key, new(8, 6)) { On = t == on });
        }
    }

    /// <summary>For the screenshots: article, its author, everything by that author, one of those.</summary>
    public void Walk()
    {
        var article = _store["article"];
        var author = (RefColumn)article.Find("author")!;
        var row = Enumerable.Range(0, 200).First(i => author.Value(i) > 20 && article.Status(i) == "changed");
        Grid.Select(row);
        Entry(1, article, row, (author.Target, author.Value(row)));
        Entry(2, author.Target, author.Value(row));
        var by = _store.IncomingTo(author.Target, author.Value(row)).First(i => i.From == article);
        List(3, article, by, "article by author");
    }
}
