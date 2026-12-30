using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace Aronia.Explorer;

/// <summary>PROTOTYPE B, "Query line": one line drives everything, each column shows its values' distribution, Space peeks.</summary>
public sealed class VariantB : UserControl
{
    private readonly Store _store;
    private readonly GridView _grid;
    private readonly TextBox _line = Ui.Input("article status:changed words>1000 sort:-updatedAt", mono: true, 17);
    private readonly WrapPanel _help = new();
    private readonly TextBlock _count = Ui.Text("", 13, Ui.Ink, FontWeight.SemiBold), _time = Ui.Text("", 12, Ui.Ink3, mono: true), _command = Ui.Text("", 12, Ui.Ink2, mono: true);
    private readonly Border _peek = Ui.Box(null, Ui.Surface, border: new(0, 1, 0, 0));
    private readonly RowDefinition _drawer = new(new GridLength(0));
    private ContentType _type;
    private string _first = "";
    public GridSurface Grid => _grid.Surface;

    public VariantB(Store store)
    {
        _store = store;
        _type = store["article"];
        _grid = new GridView(new GridSurface { Monospace = true, RowHeight = 22, FacetHeight = 56, HeaderHeight = 26, FontSize = 13 });
        Grid.SelectionChanged += Peek;
        Grid.Peek += () => { Drawer = !Drawer; };
        Grid.SortClicked += c => Edit("sort", Grid.SortedBy.Column != c ? $"sort:-{c.Key}" : Grid.SortedBy.Descending ? $"sort:{c.Key}" : null);
        Grid.FacetClicked += (c, term) => Edit(c.Key, term);
        Grid.Followed += (c, row) => { if (c is RefColumn one && one.Value(row) >= 0) { Go($"{one.Target.Key} \"{one.Target.Title(one.Value(row))}\""); } };
        _line.TextChanged += (_, _) => Load();
        _line.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Tab && _first.Length > 0) { e.Handled = true; Complete(_first); }
            else if (e.Key is Key.Down or Key.Enter) { e.Handled = true; Grid.Focus(); }
        }, RoutingStrategies.Tunnel);

        var environment = Ui.Across(6, Ui.Icon(Ui.Server, size: 14), Ui.Text("local", 13, Ui.Ink2, FontWeight.Medium));
        var top = Ui.Box(Ui.Down(5, Ui.Cells("Auto,*,Auto", "Auto", Ui.Icon(Ui.Search, Ui.Accent, 20).At(), Side(_line, 12).At(1), environment.At(2)), Side(_help, 32)), Ui.Surface, new(16, 10, 16, 8), new(0, 0, 0, 1));
        var summary = Ui.Box(Ui.Cells("Auto,Auto,*", "Auto", _count.At(), Side(_time, 12).At(1), _command.At(2)), Ui.Raised, new(16, 6), new(0, 0, 0, 1));
        _command.HorizontalAlignment = HorizontalAlignment.Right;
        var root = Ui.Cells("*", "Auto,Auto,*", top.At(), summary.At(0, 1), _grid.At(0, 2), _peek.At(0, 3));
        root.RowDefinitions.Add(_drawer);
        root.Children.Add(new GridSplitter { Height = 5, Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Top, ResizeDirection = GridResizeDirection.Rows }.At(0, 3));
        Content = root;
        _line.Text = "article ";
        AttachedToVisualTree += (_, _) => FocusQuery();
    }

    private static T Side<T>(T c, double x) where T : Control { c.Margin = new(x, 0); return c; }
    public void FocusQuery() { _line.Focus(); _line.CaretIndex = _line.Text?.Length ?? 0; }
    public void Go(string text) { _line.Text = text; _line.CaretIndex = text.Length; }
    public bool Drawer { get => _drawer.Height.Value > 0; set { _drawer.Height = new(value ? 300 : 0); Peek(); } }
    private void Edit(string field, string? term) => Go(Query.With(_line.Text ?? "", field, term) + " ");

    private void Load()
    {
        var parts = Query.Split(_line.Text ?? "");
        var type = parts.Count > 0 ? _store.Types.Find(t => t.Key.Equals(parts[0], StringComparison.OrdinalIgnoreCase)) : null;
        if (type is not null) { _type = type; parts.RemoveAt(0); }
        var rest = string.Join(' ', type is null && parts.Count == 1 ? [] : parts);
        var rows = Query.Run(_type, rest, out var q);
        Grid.Highlight = q.Words;
        Grid.SortedBy = (q.Sort, q.Descending);
        Grid.Show(_type, rows);
        _count.Text = $"{rows.Length:N0} of {_type.Count:N0}";
        _count.Foreground = q.Error is null ? Ui.Ink : Ui.Bad;
        _time.Text = q.Error ?? $"{q.Milliseconds:0.0} ms";
        _command.Text = $"aronia op entries.query type={_type.Key}" + (rest.Trim().Length > 0 ? $" where='{rest.Trim()}'" : "");
        Help();
    }

    /// <summary>What can come next: types, then fields, then the values of the field being typed with their counts.</summary>
    private void Help()
    {
        var text = _line.Text ?? "";
        var word = text.EndsWith(' ') ? "" : Query.Split(text).LastOrDefault() ?? "";
        var typing = Query.Split(text).Count == (word.Length > 0 ? 1 : 0);
        IEnumerable<(string Term, string? Note)> next;
        var colon = word.IndexOf(':');
        if (typing) { next = _store.Types.Where(t => t.Key.StartsWith(word, StringComparison.OrdinalIgnoreCase)).Select(t => (t.Key, (string?)GridSurface.Short(t.Count))); }
        else if (colon > 0 && word[..colon] == "sort") { next = _type.Columns.Select(c => ("sort:-" + c.Key, (string?)null)); }
        else if (colon > 0 && _type.Find(word[..colon]) is { } c && Facets.Of(c, [.. Enumerable.Range(0, _type.Count)]) is { Histogram: false } f)
        {
            next = f.Buckets.Where(b => b.Label.Contains(word[(colon + 1)..].Trim('"'), StringComparison.OrdinalIgnoreCase)).Select(b => (b.Term!, (string?)GridSurface.Short(b.Count)));
        }
        else { next = _type.Columns.Where(x => x.Key.StartsWith(word, StringComparison.OrdinalIgnoreCase)).Select(x => (x.Key + (x.Kind is Kind.Number or Kind.Date ? ">" : ":"), (string?)null)).Concat(word.Length == 0 || "sort".StartsWith(word) ? [("sort:", null)] : []); }
        var list = next.ToList();
        _first = word.Length > 0 && list.Count > 0 && list[0].Term != word ? list[0].Term : "";
        _help.Children.Clear();
        foreach (var (term, note) in list)
        {
            var label = Ui.Text(term, 12, term == _first ? Ui.SoftInk : Ui.Ink2, mono: true);
            _help.Children.Add(new Tap(note is null ? label : Ui.Across(6, label, Ui.Text(note, 11, Ui.Ink3, mono: true)), () => Complete(term), term, new(6, 2)) { On = term == _first, Margin = new(0, 0, 4, 0) });
        }
        if (_first.Length > 0) { _help.Children.Add(Ui.Text("Tab completes", 12, Ui.Ink3)); }
    }

    private void Complete(string term)
    {
        var text = _line.Text ?? "";
        var at = text.EndsWith(' ') || text.Length == 0 ? text.Length : text.Length - Query.Split(text)[^1].Length;
        Go(text[..at] + term + (term.EndsWith(':') || term.EndsWith('>') ? "" : " "));
        _line.Focus();
    }

    private void Peek()
    {
        if (!Drawer) { return; }
        var row = Grid.SelectedEntry;
        if (row < 0) { _peek.Child = null; return; }
        var refs = Panels.References(_store, _type, row, i => Go($"{i.From.Key} {i.Column.Key}:\"{_type.Title(row)}\" "), null);
        _peek.Child = Ui.Cells("5*,5*,3*", "*",
            Panels.Scroll(Panels.Fields(_type, row, (t, id) => Go($"{t.Key} \"{t.Title(id)}\"")), new(16, 8)).At(),
            Ui.Box(Panels.Scroll(Ui.Json(_type, row), new(16, 10), true), Ui.Raised, border: new(1, 0, 1, 0)).At(1),
            Panels.Scroll(Ui.Down(6, Ui.Text("Referenced by", 13, weight: FontWeight.SemiBold), refs), new(16, 10)).At(2));
    }
}
