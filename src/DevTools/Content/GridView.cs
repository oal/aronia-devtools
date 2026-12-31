using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>What a list of records knows of its cells that a type's column doesn't: each one's tone, and whether it leads somewhere.</summary>
public interface IRecordCells
{
    Tone Tone(int row);
    bool Leads(int row);
    /// <summary>A width that fits the values of the first page.</summary>
    double Usual { get; }
}

/// <summary>The grid with its scroll bars.</summary>
public sealed class GridView : Panel
{
    private readonly ScrollBar _v = new() { Orientation = Orientation.Vertical, AllowAutoHide = false }, _h = new() { Orientation = Orientation.Horizontal, AllowAutoHide = false };
    private bool _syncing;
    public GridSurface Surface { get; }

    /// <param name="records">A list of records: no facets, no row selected until a person chooses one, and every cell marks what matches.</param>
    public GridView(bool records = false)
    {
        Surface = new(records);
        ClipToBounds = true;
        Children.AddRange([Surface, _v, _h]);
        _v.ValueChanged += (_, e) => { if (!_syncing) { Surface.ScrollTo(Surface.ScrollX, e.NewValue); } };
        _h.ValueChanged += (_, e) => { if (!_syncing) { Surface.ScrollTo(e.NewValue, Surface.ScrollY); } };
        Surface.Scrolled += Sync;
    }

    private void Sync()
    {
        _syncing = true;
        var (w, h) = (Surface.Bounds.Width, Math.Max(0, Surface.Bounds.Height - Surface.Head));
        (_v.ViewportSize, _v.Maximum, _v.Value, _v.LargeChange, _v.SmallChange) = (h, Surface.MaxY, Surface.ScrollY, h, Surface.RowHeight);
        (_h.ViewportSize, _h.Maximum, _h.Value, _h.LargeChange, _h.SmallChange) = (w, Surface.MaxX, Surface.ScrollX, w, 40);
        (_v.IsVisible, _h.IsVisible) = (Surface.MaxY > 0, Surface.MaxX > 0);
        _syncing = false;
    }

    protected override Size ArrangeOverride(Size size)
    {
        Surface.Arrange(new Rect(size));
        const double bar = 12;
        _v.Arrange(new Rect(size.Width - bar, Surface.Head, bar, Math.Max(0, size.Height - Surface.Head)));
        _h.Arrange(new Rect(0, size.Height - bar, Math.Max(0, size.Width - bar), bar));
        return size;
    }
}

/// <summary>What a changeset has to do with a row. Without a text there is nothing to say. <paramref name="Own"/> is whether it has something of the entry itself.</summary>
public readonly record struct RowMark(string? Text, bool Own);

/// <summary>Draws only the visible cells, in both directions, in one Render call. No control per row or cell.</summary>
public sealed class GridSurface : Control
{
    private sealed class Lane(Column column, int index, double width)
    {
        public readonly Column Column = column;
        /// <summary>The column's place in the table, which its facet has too.</summary>
        public readonly int Index = index;
        public double Width = width;
        /// <summary>The width it was given, which a narrow grid may not have room for.</summary>
        public double Wished = width;
        public double X;
        public Facet? Facet;
        public bool Unread;
        public CellText? Name;
        public (double Width, bool Sorted) NameFor;
    }

    private const double Gap = 9, FacetRow = 17, End = 14;
    public const double RowSize = 22, HeaderSize = 26, FacetSize = 56;
    private static readonly Typeface Mono = new(Ui.Mono), MonoMedium = new(Ui.Mono, FontStyle.Normal, FontWeight.Medium);
    private static readonly Pen RowPen = new(Ui.Row), LinePen = new(Ui.Line), StrongPen = new(Ui.LineStrong), FocusPen = new(Ui.Accent, 2), RestPen = new(Ui.Ink3, 1), MarkPen = new(Ui.Accent, 1), ArrowPen = new(Ui.Accent, 1.4), DropPen = new(Ui.Accent, 2);
    private static readonly Dictionary<string, Pen> DotPens = new[] { "published", "changed", "draft", "scheduled" }.ToDictionary(s => s, s => new Pen(Ui.Status(s), 1.4));
    private static readonly Pen[] TonePens = [.. Enum.GetValues<Tone>().Select(t => new Pen(Ui.Of(t), 1.4))];

    private readonly CellCache _cells = new();
    private readonly Stopwatch _watch = new();
    private List<Lane> _lanes = [];
    private List<ColumnSetup> _hidden = [];
    private int[] _rows = [];
    // The rows that are picked, when they aren't just the range from _anchor to Selected: newer data came between them, or the person picks one by one. Then that
    // range counts too while it is extended.
    private HashSet<int>? _picked;
    private bool _gathering, _extending;
    private double _x, _y, _dragFrom, _dragWidth, _dropX;
    private int _hoverRow = -1, _resizing = -1, _moving = -1, _anchor;
    private bool _dragged, _selecting;
    private Point _pressed;
    private (int Lane, int Bucket) _hoverFacet = (-1, -1);

    public ITable? Table { get; private set; }
    public int Selected { get; private set; } = -1;
    public int SelectedLane { get; private set; }

    /// <summary>Whether a person has moved the selection or scrolled since the query changed. Until then newer rows may come in at the top.</summary>
    public bool Touched { get; set; }
    public IReadOnlyList<string> Highlight { get; private set; } = [];
    public (Column? Column, bool Descending) SortedBy { get; private set; }
    public double LastRenderMs { get; private set; }
    public double ScrollX => _x;
    public double ScrollY => _y;
    public double RowHeight => RowSize;
    public double Head { get; }
    public double MaxY => Math.Max(0, _rows.Length * RowSize - (Bounds.Height - Head) + End);
    public double MaxX => _lanes.Count == 0 ? 0 : Math.Max(0, _lanes[^1].X + _lanes[^1].Width + End - Bounds.Width);
    public int Count => _rows.Length;
    public int EntryAt(int view) => _rows[view];
    public int SelectedEntry => Selected >= 0 && Selected < _rows.Length ? _rows[Selected] : -1;
    public Column? SelectedColumn => _lanes.Count > 0 ? _lanes[SelectedLane].Column : null;
    public IEnumerable<string> Shown => _lanes.Select(l => l.Column.Key);
    public double WidthOf(string key) => _lanes.Find(l => l.Column.Key == key)?.Width ?? 0;
    public double LeftOf(string key) => _lanes.Find(l => l.Column.Key == key) is { } l ? l == _lanes[0] ? 0 : l.X - _x : -1;
    public int CachedCells => _cells.Count;

    /// <summary>What to say of a row beside its title, for a table that is read through a changeset. It must be quick: it is asked for each row that is drawn.</summary>
    public Func<int, RowMark>? Mark { get; set; }

    /// <summary>The marks changed, and with them the room that the titles have.</summary>
    public void Marked() { _cells.Clear(); InvalidateVisual(); Announce(); }

    public event Action? Scrolled;
    public event Action? SelectionChanged;
    /// <summary>Other rows may be picked. The rows that are read since may have changed it too.</summary>
    public event Action? PickedChanged;
    /// <summary>A double click, or Ctrl and a click, on a reference.</summary>
    public event Action<Column, int>? Followed;
    public event Action<Column>? SortClicked;
    public event Action<Column, string>? FacetClicked;
    /// <summary>Space or Enter.</summary>
    public event Action<Key>? Opened;
    public event Action<Column, Point>? HeaderMenu;
    public event Action? ColumnsChanged;
    public event Action<string, string>? Copied;

    private readonly bool _records;

    public GridSurface(bool records = false)
    {
        (_records, Head) = (records, HeaderSize + (records ? 0 : FacetSize));
        Focusable = true;
        ClipToBounds = true;
        AutomationProperties.SetName(this, "Entries");
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); Ui.Changed += InvalidateVisual; }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); Ui.Changed -= InvalidateVisual; _cells.Clear(); }

    // What is shown.

    public void Clear()
    {
        (Table, _lanes, _hidden, _rows, _picked, Selected, _x, _y, Touched) = (null, [], [], [], null, -1, 0, 0, false);
        (_moving, _resizing, _selecting, _hoverRow, _hoverFacet) = (-1, -1, false, -1, (-1, -1));
        (_gathering, _extending) = (false, false);
        _cells.Clear();
        InvalidateVisual();
        Scrolled?.Invoke();
        PickedChanged?.Invoke();
    }

    /// <param name="keep">Newer data for the same query: the selected entry stays selected, and stays where it is on the screen.</param>
    public void Show(ITable table, IReadOnlyList<ColumnSetup>? setup, Answer answer, bool keep)
    {
        if (table != Table)
        {
            Clear();
            Table = table;
            SelectedLane = 0;
            Arrange(setup ?? []);
        }
        foreach (var lane in _lanes) { (lane.Facet, lane.Unread) = (answer.Facets[lane.Index], answer.Unread[lane.Index]); }
        _hoverFacet = (-1, -1);
        _cells.NewData();
        Highlight = answer.Query.Words;
        SortedBy = (answer.Query.Sort, answer.Query.Descending);
        var before = SelectedEntry;
        if (keep && Touched) { Hold(answer.Query.Rows); }
        else
        {
            (_rows, _picked, _y, Touched, _gathering, _extending) = (answer.Query.Rows, null, 0, false, false, false);
            Selected = _anchor = _rows.Length == 0 || _records ? -1 : 0;
        }
        ScrollTo(_x, _y);
        if (before != SelectedEntry || !keep) { SelectionChanged?.Invoke(); }
        PickedChanged?.Invoke();
        Announce();
    }

    /// <summary>Takes new rows without moving what the person looks at: the selected entry if it is on the screen, else the top one.</summary>
    private void Hold(int[] rows)
    {
        var selected = SelectedEntry;
        var page = Bounds.Height - Head;
        var seen = Selected >= 0 && Selected * RowSize + RowSize > _y && Selected * RowSize < _y + page;
        var hold = seen ? Selected : Math.Clamp((int)(_y / RowSize), 0, Math.Max(0, _rows.Length - 1));
        var (held, offset) = (hold < _rows.Length ? _rows[hold] : -1, hold * RowSize - _y);
        if (_gathering) { Fold(); }
        else if (_picked is null && _anchor != Selected && selected >= 0)
        {
            var (low, high) = (Math.Min(_anchor, Selected), Math.Max(_anchor, Selected));
            _picked = [.. _rows.AsSpan(low, high - low + 1)];
        }
        var anchor = _anchor >= 0 && _anchor < _rows.Length ? _rows[_anchor] : -1;
        _rows = rows;
        int Find(int entry, int near) => entry < 0 ? -1 : Array.IndexOf(rows, entry) is >= 0 and var at ? at : Math.Min(near, rows.Length - 1);
        int Chosen() => _records && Array.IndexOf(rows, selected) < 0 ? -1 : Find(selected, Selected);
        Selected = selected < 0 ? rows.Length > 0 && !_records ? 0 : -1 : Chosen();
        _anchor = anchor < 0 ? Selected : Find(anchor, Selected);
        // A row that left the list isn't seen any more, so nothing may be done with it either.
        _picked?.IntersectWith(rows);
        if (_gathering) { if (_picked!.Count == 0) { Drop(); } }
        else if (_picked is { Count: < 2 }) { (_picked, _anchor) = (null, Selected); }
        // A range again, when it is of just these rows and no newer one stands among them.
        else if (_picked is not null && High - Low + 1 == _picked.Count && _picked.IsSupersetOf(rows[Low..(High + 1)])) { _picked = null; }
        if (held >= 0 && _y > 0 | seen) { _y = Math.Max(0, Find(held, hold) * RowSize - offset); }
    }

    /// <summary>The row at the top of the page, and how far it is scrolled past it.</summary>
    public (int Row, double Past) TopRow
    {
        get { var at = Math.Clamp((int)(_y / RowSize), 0, Math.Max(0, _rows.Length - 1)); return at < _rows.Length ? (_rows[at], _y - at * RowSize) : (-1, 0); }
    }

    /// <summary>Goes back to where another table was left. Gives whether the row that was selected is there.</summary>
    /// <param name="seen">Whether the selected row was on the screen, and so stays there when the page is shorter now.</param>
    /// <param name="partly">Whether to go with what is found. Otherwise nothing happens until both rows are there.</param>
    public bool Return(int selected, int top, double past, double x, int lane, bool seen, bool partly)
    {
        var (at, first) = (selected < 0 ? -1 : Array.IndexOf(_rows, selected), top < 0 ? -1 : Array.IndexOf(_rows, top));
        if (!partly && (at < 0 || first < 0)) { return false; }
        if (at >= 0) { Select(at, lane); }
        if (first >= 0) { ScrollTo(x, first * RowSize + past); }
        if (at >= 0 && seen) { KeepInSight(); }
        return at >= 0;
    }

    // Columns.

    public static double UsualWidth(Column c, bool first) => Math.Max(first ? 380 : c.Kind switch
    {
        ColumnKind.Status => 116, ColumnKind.Enum => 104, ColumnKind.Boolean => 72, ColumnKind.Number => 84, ColumnKind.Date => c.Key.EndsWith("At", StringComparison.Ordinal) ? 138 : 112,
        ColumnKind.Ref => 150, ColumnKind.Refs => 220, ColumnKind.Rich => 300, ColumnKind.Json => 220, ColumnKind.Id => 286, _ => 220,
    }, Math.Min(260, c.Key.Length * 7.3 + 34));

    /// <summary>Puts the table's columns in the order a person chose. A column the setup doesn't know follows the one it follows in the table.</summary>
    public void Arrange(IReadOnlyList<ColumnSetup> setup)
    {
        if (Table is not { } table) { return; }
        var order = new List<(int Index, ColumnSetup? Setup)>();
        foreach (var s in setup) { var at = IndexOf(table, s.Key); if (at >= 0) { order.Add((at, s)); } }
        for (var i = 0; i < table.Columns.Count; i++)
        {
            if (order.Exists(o => o.Index == i)) { continue; }
            order.Insert(i == 0 ? 0 : order.FindIndex(o => o.Index == i - 1) + 1, (i, null));
        }
        if (order.TrueForAll(o => o.Setup is { Hidden: true })) { order[0].Setup!.Hidden = false; }
        var selected = SelectedColumn?.Key;
        var facets = _lanes.ToDictionary(l => l.Index, l => (l.Facet, l.Unread));
        _lanes = []; _hidden = [];
        foreach (var (index, s) in order)
        {
            var column = table.Columns[index];
            var width = s is { Width: > 0 } ? Math.Max(48, s.Width) : (column as IRecordCells)?.Usual ?? UsualWidth(column, index == 0);
            if (s is { Hidden: true }) { _hidden.Add(s); continue; }
            var lane = new Lane(column, index, width);
            if (facets.TryGetValue(index, out var f)) { (lane.Facet, lane.Unread) = f; }
            _lanes.Add(lane);
        }
        _setup = [.. order.Select(o => new ColumnSetup { Key = table.Columns[o.Index].Key, Hidden = o.Setup is { Hidden: true }, Width = o.Setup?.Width ?? 0 })];
        SelectedLane = Math.Max(0, _lanes.FindIndex(l => l.Column.Key == selected));
        Place();
        _cells.Clear();
        ScrollTo(_x, _y);

        static int IndexOf(ITable t, string key) { for (var i = 0; i < t.Columns.Count; i++) { if (t.Columns[i].Key == key) { return i; } } return -1; }
    }

    private List<ColumnSetup> _setup = [];

    /// <summary>Every column in its place, hidden ones too. A width of 0 is the usual one.</summary>
    public IReadOnlyList<ColumnSetup> Setup => _setup;
    public int Hidden => _hidden.Count;

    private void Change(Action<List<ColumnSetup>> change)
    {
        change(_setup);
        Arrange([.. _setup]);
        ColumnsChanged?.Invoke();
    }

    public void SetHidden(string key, bool hidden)
    {
        if (hidden && _lanes.Count == 1) { return; }
        Change(all => { foreach (var c in all) { if (c.Key == key) { c.Hidden = hidden; } } });
    }

    public void ShowOnly(Func<string, bool> visible) => Change(all => { foreach (var c in all) { c.Hidden = !visible(c.Key); } });
    public void ResetColumns() => Change(all => all.Clear());

    /// <summary>Moves a column past its neighbour that is shown.</summary>
    public void MoveColumn(string key, int by)
    {
        var lane = _lanes.FindIndex(l => l.Column.Key == key);
        if (lane < 0 || lane + by < 0 || lane + by >= _lanes.Count) { return; }
        MoveTo(key, by > 0 ? lane + by + 1 : lane + by);
    }

    /// <param name="before">The lane it goes in front of. The number of lanes puts it last.</param>
    private void MoveTo(string key, int before)
    {
        var next = before < _lanes.Count ? _lanes[before].Column.Key : null;
        if (next == key) { return; }
        Change(all =>
        {
            var moved = all.Find(c => c.Key == key)!;
            all.Remove(moved);
            all.Insert(next is null ? all.Count : all.FindIndex(c => c.Key == next), moved);
        });
    }

    private void Resize(int lane, double width)
    {
        _lanes[lane].Width = _lanes[lane].Wished = Math.Round(Math.Max(48, width));
        _setup.Find(c => c.Key == _lanes[lane].Column.Key)!.Width = _lanes[lane].Wished;
        _cells.Clear();
        Place();
        ScrollTo(_x, _y);
    }

    /// <summary>Makes a column as wide as the longest of the values around here.</summary>
    public void Fit(string key)
    {
        var lane = _lanes.FindIndex(l => l.Column.Key == key);
        if (lane < 0) { return; }
        var column = _lanes[lane].Column;
        var from = Math.Max(0, (int)(_y / RowSize));
        var most = column.Key;
        for (var v = from; v < Math.Min(_rows.Length, from + 200); v++) { if (column.State(_rows[v]) == Cell.Value && column.Text(_rows[v]) is { } t && t.Length > most.Length) { most = t; } }
        using var text = new CellText(most, Mono, 12, 720, Ui.Ink);
        Resize(lane, Math.Clamp(text.Width + 2 * Gap + (column.Kind == ColumnKind.Status ? 15 : 0) + 2, 60, 740));
        ColumnsChanged?.Invoke();
    }

    private void Place()
    {
        if (_lanes.Count == 0) { return; }
        // The pinned column leaves room for the others, or a narrow window could never show them.
        var most = _lanes.Count == 1 || Bounds.Width <= 0 ? double.MaxValue : Math.Max(120, Math.Round(Bounds.Width * .55));
        var pin = Math.Min(_lanes[0].Wished, most);
        if (pin != _lanes[0].Width) { _lanes[0].Width = pin; _cells.Clear(); }
        double x = 0; 
        foreach (var l in _lanes) { l.X = x; x += l.Width; }
    }

    // The selection and the scroll position.

    public void ScrollTo(double x, double y)
    {
        _x = Math.Clamp(x, 0, MaxX);
        _y = Math.Clamp(y, 0, MaxY);
        InvalidateVisual();
        Scrolled?.Invoke();
    }

    /// <param name="keep">Goes there and leaves the rows picked that were picked one by one.</param>
    public void Select(int view, int? lane = null, bool extend = false, bool keep = false)
    {
        var before = Selected;
        Touched = true;
        if (_gathering && (extend || keep))
        {
            if (!extend) { Fold(); } else if (!_extending) { (_anchor, _extending) = (Selected, true); }
        }
        else { (_picked, _gathering, _extending) = (null, false, false); }
        Selected = _rows.Length == 0 ? -1 : Math.Clamp(view, 0, _rows.Length - 1);
        if (!extend || _anchor < 0) { _anchor = Selected; }
        if (lane is { } l) { SelectedLane = Math.Clamp(l, 0, Math.Max(0, _lanes.Count - 1)); }
        var page = Bounds.Height - Head - End;
        if (page > 0 && Selected >= 0)
        {
            var top = Selected * RowSize;
            var y = top < _y ? top : top + RowSize > _y + page ? top + RowSize - page : _y;
            var x = _x;
            if (lane is not null && SelectedLane > 0)
            {
                var (from, width, pin) = (_lanes[SelectedLane].X, _lanes[SelectedLane].Width, _lanes[0].Width);
                x = from - pin < _x ? from - pin : from + width > _x + Bounds.Width - End ? Math.Min(from - pin, from + width - Bounds.Width + End) : _x;
            }
            ScrollTo(x, y);
        }
        if (before != Selected) { SelectionChanged?.Invoke(); }
        PickedChanged?.Invoke();
        Announce();
        InvalidateVisual();
    }

    // Rows picked one by one.

    /// <summary>What was extended becomes part of what is picked.</summary>
    private void Fold()
    {
        if (_extending) { for (var v = Low; v <= High; v++) { _picked!.Add(_rows[v]); } }
        _extending = false;
    }

    private void Drop() => (_picked, _gathering, _extending, _anchor) = (null, false, false, Selected);

    /// <summary>Picks a row beside the others, or takes it out. The others stay picked while the arrow keys move on.</summary>
    /// <param name="begins">Whether the row that is alone selected counts as picked, as for a click on another one.</param>
    public void Toggle(int view, bool begins = false)
    {
        if (_records || view < 0 || view >= _rows.Length) { return; }
        var row = _rows[view];
        if (_gathering) { Fold(); if (!_picked!.Remove(row)) { _picked.Add(row); } }
        else
        {
            var before = PickedCount > 1 || (begins && view != Selected) ? Picked() : [];
            _picked = [.. before];
            _gathering = true;
            if (!_picked.Remove(row)) { _picked.Add(row); }
        }
        var none = _picked.Count == 0;
        Select(view, null, keep: true);
        if (none) { Unpick(); }
    }

    /// <summary>Leaves only the row that is selected.</summary>
    public void Unpick() { Drop(); PickedChanged?.Invoke(); Announce(); InvalidateVisual(); }

    /// <summary>Picks these rows of the table, those of them that are in the list. Nothing changes when none is.</summary>
    public void Pick(IEnumerable<int> rows)
    {
        HashSet<int> wanted = [.. rows];
        wanted.IntersectWith(_rows);
        if (wanted.Count == 0) { return; }
        (_picked, _gathering, _extending, Touched) = (wanted, true, false, true);
        PickedChanged?.Invoke();
        Announce();
        InvalidateVisual();
    }

    /// <summary>The picked rows of the table, in the order of the list.</summary>
    public int[] Picked() => Selected < 0 && _picked is null ? [] : [.. Enumerable.Range(0, _rows.Length).Where(IsPicked).Select(v => _rows[v])];

    /// <summary>The entries on the screen that have cells which aren't read yet.</summary>
    public int[] Unread()
    {
        var first = Math.Max(0, (int)(_y / RowSize));
        var last = Math.Min(_rows.Length - 1, (int)((_y + Bounds.Height - Head) / RowSize));
        var rows = new List<int>();
        for (var v = first; v <= last; v++) { var row = _rows[v]; if (_lanes.Exists(l => l.Column.State(row) == Cell.Pending)) { rows.Add(row); } }
        return [.. rows];
    }

    /// <summary>Leaves every row unselected, as a list of records starts.</summary>
    public void Unselect() { (Selected, _anchor, _picked) = (-1, -1, null); Announce(); InvalidateVisual(); }

    private int Low => Math.Min(_anchor, Selected);
    private int High => Math.Max(_anchor, Selected);
    private bool IsPicked(int view) => _picked?.Contains(_rows[view]) == true || ((_picked is null || _extending) && Selected >= 0 && view >= Low && view <= High);

    public int PickedCount
    {
        get
        {
            if (Selected < 0) { return 0; }
            if (_picked is null) { return High - Low + 1; }
            var count = _picked.Count;
            if (_extending) { for (var v = Low; v <= High; v++) { if (!_picked.Contains(_rows[v])) { count++; } } }
            return count;
        }
    }

    /// <summary>Whether the person has chosen rows, and isn't just on one.</summary>
    public bool Picks => _gathering || PickedCount > 1;

    protected override Size ArrangeOverride(Size size)
    {
        var result = base.ArrangeOverride(size);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            Place();
            ScrollTo(_x, _y);
            // A drawer that opens below must not cover the entry it shows.
            if (_seen) { KeepInSight(); }
        });
        // Before the size changed.
        _seen = InSight;
        return result;
    }
    private bool _seen;

    /// <summary>Whether all of the selected row is on the screen.</summary>
    public bool InSight => Selected >= 0 && Bounds.Height > 0 && Selected * RowSize >= _y && (Selected + 1) * RowSize <= _y + Bounds.Height - Head;

    /// <summary>Scrolls down no further than it takes to show the selected row, after the page became shorter.</summary>
    private void KeepInSight()
    {
        var page = Bounds.Height - Head - End;
        if (Selected >= 0 && page > RowSize && (Selected + 1) * RowSize > _y + page) { ScrollTo(_x, (Selected + 1) * RowSize - page); }
    }

    // Drawing.

    public override void Render(DrawingContext c)
    {
        _watch.Restart();
        var (w, h) = (Bounds.Width, Bounds.Height);
        c.FillRectangle(Ui.Surface, new Rect(0, 0, w, h));
        if (Table is null || _lanes.Count == 0) { return; }
        var first = (int)(_y / RowSize);
        var last = Math.Min(_rows.Length - 1, (int)((_y + h - Head) / RowSize));
        _cells.NewFrame();

        using (c.PushClip(new Rect(0, Head, w, Math.Max(0, h - Head))))
        {
            for (var v = first; v <= last; v++)
            {
                var y = Top(v);
                if (IsPicked(v)) { c.FillRectangle(Ui.Soft, new Rect(0, y, w, RowSize)); }
                else if (v == _hoverRow) { c.FillRectangle(Ui.Hover, new Rect(0, y, w, RowSize)); }
                c.DrawLine(RowPen, new Point(0, y + RowSize - .5), new Point(w, y + RowSize - .5));
            }
        }
        c.FillRectangle(Ui.Raised, new Rect(0, 0, w, Head));
        var pin = _lanes[0].Width;
        using (c.PushClip(new Rect(pin, 0, Math.Max(0, w - pin), h)))
        {
            for (var i = 1; i < _lanes.Count; i++)
            {
                var x = _lanes[i].X - _x;
                if (x + _lanes[i].Width > pin && x < w) { DrawLane(c, i, x, first, last, h); }
            }
        }
        DrawLane(c, 0, 0, first, last, h);
        c.DrawLine(StrongPen, new Point(pin - .5, 0), new Point(pin - .5, h));
        c.DrawLine(StrongPen, new Point(0, Head - .5), new Point(w, Head - .5));
        if (_moving >= 0 && _dragged) { c.DrawLine(DropPen, new Point(_dropX, 0), new Point(_dropX, h)); }
        LastRenderMs = _watch.Elapsed.TotalMilliseconds;
    }

    private double Top(int view) => Math.Round(Head + view * RowSize - _y);

    private void DrawLane(DrawingContext c, int index, double x, int first, int last, double h)
    {
        var lane = _lanes[index];
        var column = lane.Column;
        var cells = column as IRecordCells;
        var gone = Table!.Loading is { Complete: true } or { Error: not null };
        var (inner, right, status) = (lane.Width - 2 * Gap, column.Kind == ColumnKind.Number, column.Kind == ColumnKind.Status);
        using (c.PushClip(new Rect(x, Head, lane.Width, Math.Max(0, h - Head))))
        {
            for (var v = first; v <= last; v++)
            {
                var (y, row, left) = (Top(v), _rows[v], x + Gap);
                var state = column.State(row);
                if (state == Cell.Pending)
                {
                    // Nothing more comes: the bar would promise a value.
                    if (gone) { var none = _cells.Label("not read", inner, 11, Mono); none.Draw(c, Ui.Ink3, new Point(right ? x + lane.Width - Gap - none.Width : left, y + 4)); continue; }
                    // Not read yet: a bar where the text will be. Its length varies a little, so that it doesn't look like a value.
                    var width = Math.Min(inner, 28 + row * 7 % 5 * 9);
                    c.FillRectangle(Ui.Sunken, new Rect(right ? x + lane.Width - Gap - width : left, y + 8, width, 6), 3);
                    continue;
                }
                if (status) { left += 15; }
                var mark = index == 0 && Mark is not null ? DrawMark(c, Mark(row), x + lane.Width - Gap, y, inner) : 0;
                var text = _cells.Get(column, row, lane.Index, state, inner - (left - x - Gap) - mark, Mono);
                if (state == Cell.Value && status && (cells is not null ? TonePens[(int)cells.Tone(row)] : DotPens.GetValueOrDefault(text.Source ?? "")) is { } pen) { c.DrawEllipse(text.Source == "draft" || cells?.Tone(row) == Tone.Quiet ? null : pen.Brush, pen, new Point(x + Gap + 4, y + RowSize / 2), 3, 3); }
                IBrush ink = state == Cell.Null ? Ui.Ink3 : cells is not null ? Ui.Of(cells.Tone(row), cells.Leads(row), index == 0) : column.Kind switch
                {
                    ColumnKind.Status => DotPens.TryGetValue(text.Source ?? "", out var p) ? p.Brush! : Ui.Ink2,
                    ColumnKind.Ref or ColumnKind.Refs => Ui.Accent,
                    ColumnKind.Number => Ui.Ink,
                    ColumnKind.Id => Ui.Ink3,
                    _ => index == 0 ? Ui.Ink : Ui.Ink2,
                };
                if (right) { left = x + lane.Width - Gap - mark - text.Text.Width; }
                var top = y + Math.Round((RowSize - text.Text.Height) / 2);
                if ((lane.Index == 0 || _records) && Highlight.Count > 0 && text.Source is not null) { Marks(c, text, left, top); }
                text.Text.Draw(c, ink, new Point(left, top));
            }
            if (SelectedLane == index && Selected >= first && Selected <= last)
            {
                c.DrawRectangle(null, IsFocused ? FocusPen : RestPen, new Rect(x + 1, Top(Selected), lane.Width - 2.5, RowSize - 1.5), 2, 2);
            }
        }
        DrawHeader(c, index, lane, x, inner, right);
    }

    /// <summary>Draws what a row's mark says at the right of the pinned column, or only its shape where that has no room. Gives the width it took.</summary>
    private double DrawMark(DrawingContext c, RowMark mark, double right, double y, double inner)
    {
        if (mark.Text is not { } text) { return 0; }
        if (inner < 230)
        {
            var sign = new Rect(right - 7.5, y + 7.5, 7, 7);
            c.DrawRectangle(mark.Own ? Ui.Accent : null, mark.Own ? MarkPen : RestPen, sign);
            return 14;
        }
        var label = _cells.Label(text, 150, 10.5, Mono);
        var box = new Rect(right - label.Width - 8, y + 3, label.Width + 10, RowSize - 7);
        c.DrawRectangle(mark.Own ? Ui.Soft : null, mark.Own ? MarkPen : LinePen, box.Deflate(.5), 3, 3);
        label.Draw(c, mark.Own ? Ui.SoftInk : Ui.Ink3, new Point(right - label.Width - 3, y + Math.Round((RowSize - label.Height) / 2)));
        return label.Width + 16;
    }

    private void Marks(DrawingContext c, CellCache.Entry cell, double x, double y)
    {
        foreach (var word in Highlight)
        {
            var at = cell.Source!.IndexOf(word, StringComparison.OrdinalIgnoreCase);
            if (at >= 0 && cell.Text.Range(at, word.Length) is { } r) { c.FillRectangle(Ui.Match, new Rect(x + r.X - 1, y, r.Width + 2, cell.Text.Height), 2); }
        }
    }

    private void DrawHeader(DrawingContext c, int index, Lane lane, double x, double inner, bool right)
    {
        using var clip = c.PushClip(new Rect(x, 0, lane.Width, Head));
        c.FillRectangle(_moving == index && _dragged ? Ui.Soft : Ui.Raised, new Rect(x, 0, lane.Width, Head));
        var sorted = SortedBy.Column == lane.Column;
        if (lane.Name is null || lane.NameFor != (inner, sorted))
        {
            lane.Name?.Dispose();
            (lane.Name, lane.NameFor) = (new CellText(lane.Column.Key, MonoMedium, 12, inner - (sorted ? 14 : 0), Ui.Ink2), (inner, sorted));
        }
        var name = lane.Name;
        var nameX = right ? x + lane.Width - Gap - name.Width : x + Gap;
        name.Draw(c, sorted ? Ui.Accent : Ui.Ink2, new Point(nameX, (HeaderSize - name.Height) / 2));
        if (sorted)
        {
            var (ax, ay, d) = (right ? nameX - 10 : nameX + name.Width + 9, HeaderSize / 2, SortedBy.Descending ? 1.8 : -1.8);
            c.DrawLine(ArrowPen, new Point(ax - 3.5, ay - d), new Point(ax, ay + d));
            c.DrawLine(ArrowPen, new Point(ax, ay + d), new Point(ax + 3.5, ay - d));
        }
        DrawFacet(c, index, lane, x + Gap, inner);
        c.DrawLine(LinePen, new Point(x + lane.Width - .5, 0), new Point(x + lane.Width - .5, Head));
    }

    /// <summary>How many of a facet's lines fit. The last one says so when the column isn't read to the end.</summary>
    private static int Lines(Lane lane) => Math.Min(lane.Facet!.Buckets.Count, lane.Unread ? 2 : 3);

    private void DrawFacet(DrawingContext c, int index, Lane lane, double x, double w)
    {
        var facet = lane.Facet;
        if (lane.Unread && facet is not null) { _cells.Label(w < 90 ? "reading" : "still reading", w, 11, Mono).Draw(c, Ui.Ink3, new Point(x, HeaderSize + (facet.Histogram ? 0 : 2 * FacetRow) - .5)); }
        if (facet is null || facet.Buckets.Count == 0) { return; }
        var most = 1;
        foreach (var b in facet.Buckets) { most = Math.Max(most, b.Count); }
        if (facet.Histogram)
        {
            var (step, room) = (w / facet.Buckets.Count, FacetSize - 12 - (lane.Unread ? 14 : 0));
            for (var i = 0; i < facet.Buckets.Count; i++)
            {
                var n = facet.Buckets[i].Count;
                var tall = n == 0 ? 0 : Math.Max(1.5, room * n / most);
                c.FillRectangle(_hoverFacet == (index, i) ? Ui.Accent : Ui.Bar, new Rect(x + i * step, Head - 7 - tall, Math.Max(1, step - 1), tall));
            }
            return;
        }
        for (var i = 0; i < Lines(lane); i++)
        {
            var b = facet.Buckets[i];
            var y = HeaderSize + i * FacetRow;
            var ink = _hoverFacet == (index, i) ? Ui.Accent : Ui.Ink2;
            c.FillRectangle(Ui.Bar, new Rect(x, y + 14, w * b.Count / most, 1.5));
            var count = _cells.Label(Ui.Short(b.Count), 44, 10.5, Mono);
            count.Draw(c, Ui.Ink3, new Point(x + w - count.Width, y));
            _cells.Label(b.Label, w - count.Width - 5, 11, Mono).Draw(c, ink, new Point(x, y - .5));
        }
    }

    // Input.

    private int LaneAt(double x)
    {
        if (_lanes.Count == 0) { return -1; }
        if (x < _lanes[0].Width) { return 0; }
        return _lanes.FindIndex(1, l => x + _x >= l.X && x + _x < l.X + l.Width);
    }

    private int EdgeAt(Point p)
    {
        if (p.Y > HeaderSize) { return -1; }
        for (var i = 0; i < _lanes.Count; i++)
        {
            var edge = _lanes[i].X + _lanes[i].Width - (i == 0 ? 0 : _x);
            if (Math.Abs(edge - p.X) < 4 && (i == 0 || edge > _lanes[0].Width)) { return i; }
        }
        return -1;
    }

    private (int Lane, int Bucket) FacetAt(Point p)
    {
        if (p.Y < HeaderSize || p.Y > Head || LaneAt(p.X) is not (>= 0 and var i) || _lanes[i].Facet is not { Buckets.Count: > 0 } f) { return (-1, -1); }
        var x = p.X + (i == 0 ? 0 : _x) - _lanes[i].X - Gap;
        var b = f.Histogram ? (int)(x / (_lanes[i].Width - 2 * Gap) * f.Buckets.Count) : (int)((p.Y - HeaderSize) / FacetRow);
        return b >= 0 && b < (f.Histogram ? f.Buckets.Count : Lines(_lanes[i])) && x >= 0 ? (i, b) : (-1, -1);
    }

    private static readonly Cursor Wide = new(StandardCursorType.SizeWestEast);

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var p = e.GetPosition(this);
        if (_resizing >= 0) { Resize(_resizing, _dragWidth + p.X - _dragFrom); return; }
        if (_moving >= 0)
        {
            if (Math.Abs(p.X - _pressed.X) > 6) { _dragged = true; }
            if (!_dragged) { return; }
            var to = Drop(p.X);
            _dropX = to == 0 ? 1 : to >= _lanes.Count ? _lanes[^1].X + _lanes[^1].Width - _x : _lanes[to].X - (to == 1 ? 0 : _x);
            InvalidateVisual();
            return;
        }
        var row = p.Y < Head ? -1 : (int)((p.Y - Head + _y) / RowSize);
        if (_selecting) { if (Math.Abs(p.Y - _pressed.Y) > 4) { Select(p.Y < Head ? (int)(_y / RowSize) - 1 : row, null, true); } return; }
        var facet = FacetAt(p);
        Cursor = EdgeAt(p) >= 0 ? Wide : facet.Lane >= 0 ? Ui.Hand : Cursor.Default;
        if (row == _hoverRow && facet == _hoverFacet) { return; }
        if (facet != _hoverFacet)
        {
            var b = facet.Lane >= 0 ? _lanes[facet.Lane].Facet!.Buckets[facet.Bucket] : null;
            ToolTip.SetTip(this, b is null ? null : $"{b.Label}: {b.Count:N0}{(_lanes[facet.Lane].Unread ? " so far" : "")}");
        }
        (_hoverRow, _hoverFacet) = (row, facet);
        InvalidateVisual();
    }

    /// <summary>The lane a dragged column would go in front of.</summary>
    private int Drop(double x)
    {
        if (x < _lanes[0].Width / 2) { return 0; }
        for (var i = 1; i < _lanes.Count; i++) { if (x + _x < _lanes[i].X + _lanes[i].Width / 2) { return i; } }
        return _lanes.Count;
    }

    protected override void OnPointerExited(PointerEventArgs e) { base.OnPointerExited(e); (_hoverRow, _hoverFacet) = (-1, (-1, -1)); InvalidateVisual(); }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        var (moving, dragged, x) = (_moving, _dragged, e.GetPosition(this).X);
        if (_resizing >= 0) { ColumnsChanged?.Invoke(); }
        (_resizing, _moving, _dragged, _selecting) = (-1, -1, false, false);
        if (moving < 0 || moving >= _lanes.Count) { return; }
        if (!dragged) { SortClicked?.Invoke(_lanes[moving].Column); return; }
        var to = Drop(x);
        if (to != moving && to != moving + 1) { MoveTo(_lanes[moving].Column.Key, to); }
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var p = _pressed = e.GetPosition(this);
        var button = e.GetCurrentPoint(this).Properties;
        if (LaneAt(p.X) is >= 0 and var over && p.Y < Head && button.IsRightButtonPressed) { e.Handled = true; HeaderMenu?.Invoke(_lanes[over].Column, p); return; }
        if (!button.IsLeftButtonPressed) { return; }
        if (EdgeAt(p) is >= 0 and var edge)
        {
            if (e.ClickCount == 2) { Fit(_lanes[edge].Column.Key); return; }
            (_resizing, _dragFrom, _dragWidth) = (edge, p.X, _lanes[edge].Width);
            e.Pointer.Capture(this);
            return;
        }
        var lane = LaneAt(p.X);
        if (lane < 0) { return; }
        if (p.Y < HeaderSize) { (_moving, _dragged) = (lane, false); e.Pointer.Capture(this); return; }
        if (p.Y < Head)
        {
            var (at, bucket) = FacetAt(p);
            if (at >= 0 && _lanes[at].Facet!.Buckets[bucket].Term is { } term) { FacetClicked?.Invoke(_lanes[at].Column, term); }
            return;
        }
        var row = (int)((p.Y - Head + _y) / RowSize);
        if (row >= _rows.Length) { return; }
        // Ctrl and a click follow a reference. On any other value they pick the row beside the others.
        if (!_records && e.KeyModifiers.HasFlag(Ui.Command) && e.ClickCount == 1 && _lanes[lane].Column is { Kind: not (ColumnKind.Ref or ColumnKind.Refs) }) { SelectedLane = lane; Toggle(row, begins: true); return; }
        Select(row, lane, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        if (e.ClickCount == 2 || e.KeyModifiers.HasFlag(Ui.Command)) { Followed?.Invoke(_lanes[SelectedLane].Column, SelectedEntry); return; }
        _selecting = true;
        e.Pointer.Capture(this);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        Touched = true;
        var sideways = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        ScrollTo(_x - (sideways ? e.Delta.Y : e.Delta.X) * 60, sideways ? _y : _y - e.Delta.Y * RowSize * 3);
        e.Handled = true;
    }

    protected override void OnGotFocus(FocusChangedEventArgs e) { base.OnGotFocus(e); InvalidateVisual(); }
    protected override void OnLostFocus(FocusChangedEventArgs e) { base.OnLostFocus(e); InvalidateVisual(); }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var page = Math.Max(1, (int)((Bounds.Height - Head) / RowSize) - 1);
        var (command, shift, plain) = (e.KeyModifiers.HasFlag(Ui.Command), e.KeyModifiers.HasFlag(KeyModifiers.Shift), e.KeyModifiers == KeyModifiers.None);
        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt)) { return; }
        e.Handled = true;
        switch (e.Key)
        {
            case Key.Down: Select(Selected + 1, null, shift, true); break;
            case Key.Up: Select(Selected - 1, null, shift, true); break;
            case Key.PageDown: Select(Selected + page, null, shift, true); break;
            case Key.PageUp: Select(Selected - page, null, shift, true); break;
            case Key.Home: if (command) { Select(0, null, shift, true); } else { Select(Selected, 0, false, true); } break;
            case Key.End: if (command) { Select(_rows.Length - 1, null, shift, true); } else { Select(Selected, _lanes.Count - 1, false, true); } break;
            case Key.Left: Select(Selected, SelectedLane - 1, shift, true); break;
            case Key.Right: Select(Selected, SelectedLane + 1, shift, true); break;
            case Key.A when command: Select(0); Select(_rows.Length - 1, null, true); break;
            // Control on macOS too, where Cmd+Space belongs to the system.
            case Key.Space when command || e.KeyModifiers == KeyModifiers.Control: Toggle(Selected); break;
            case Key.Enter or Key.Space when plain: if (Selected >= 0 || _records) { Opened?.Invoke(e.Key); } break;
            case Key.C when command: Copy(); break;
            default: e.Handled = false; break;
        }
    }

    private static string? Read(Column column, int row) => column.State(row) == Cell.Value ? column.Text(row) : null;

    /// <summary>One row copies the selected cell. More rows copy as lines of the shown columns, with tabs between, for a spreadsheet.</summary>
    public void Copy()
    {
        if (Selected < 0) { return; }
        if (PickedCount == 1 && IsPicked(Selected))
        {
            var (column, row) = (_lanes[SelectedLane].Column, _rows[Selected]);
            if (column.State(row) == Cell.Pending) { return; }
            Copied?.Invoke(Read(column, row) ?? "", column.Key);
            return;
        }
        var lines = new System.Text.StringBuilder().AppendJoin('\t', _lanes.Select(l => l.Column.Key));
        var unread = 0;
        for (var v = 0; v < _rows.Length; v++)
        {
            if (!IsPicked(v)) { continue; }
            var row = _rows[v];
            lines.Append('\n').AppendJoin('\t', _lanes.Select(l => Read(l.Column, row)?.ReplaceLineEndings(" ").Replace('\t', ' ')));
            if (_lanes.Exists(l => l.Column.State(row) == Cell.Pending)) { unread++; }
        }
        Copied?.Invoke(lines.ToString(), $"{PickedCount:N0} {(PickedCount == 1 ? "row" : "rows")}{(unread > 0 ? $", {unread:N0} of them not read to the end" : "")}");
    }

    // For screen readers: the grid has one value, the selected cell.

    protected override AutomationPeer OnCreateAutomationPeer() => _peer = new Peer(this);
    private Peer? _peer;
    private void Announce() => _peer?.Changed();

    public string Describe()
    {
        if (SelectedEntry is not (>= 0 and var row) || SelectedColumn is not { } column) { return _records ? "Nothing selected" : "No entry selected"; }
        var value = column.State(row) switch { Cell.Pending => Table!.Loading.Complete ? "couldn't be read" : "not read yet", Cell.Null => "null", _ => column.Text(row) };
        return $"{Table!.Title(row)}{(Mark?.Invoke(row).Text is { } mark ? ", " + mark : "")}, row {Selected + 1} of {_rows.Length}, {column.Key}: {value}{(Picks ? $", {(IsPicked(Selected) ? "picked, " : "")}{PickedCount:N0} rows picked" : "")}";
    }

    private sealed class Peer(GridSurface owner) : ControlAutomationPeer(owner), IValueProvider
    {
        private string _last = "";
        public bool IsReadOnly => true;
        public string? Value => owner.Describe();
        public void SetValue(string? value) { }
        public void Changed() { var now = owner.Describe(); RaisePropertyChangedEvent(ValuePatternIdentifiers.ValueProperty, _last, now); _last = now; }
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.DataGrid;
        protected override bool IsContentElementCore() => true;
        protected override bool IsControlElementCore() => true;
    }
}

/// <summary>
/// The texts that are ready to draw, by row and column. Two generations: when the newer is full the older goes, a few
/// texts a frame, so that no frame pays for all of them.
/// </summary>
public sealed class CellCache
{
    public sealed class Entry(CellText text, string? source) { public readonly CellText Text = text; public readonly string? Source = source; public int Data; public double Width; }

    // A generation holds a page and a half, whatever the size of the window.
    private int _generation = 800, _made;
    private Dictionary<long, Entry> _new = [], _old = [];
    private readonly Dictionary<(string, double, int), CellText> _labels = [];
    private readonly Queue<CellText> _gone = [];
    private int _data;
    public int Count => _new.Count + _old.Count;

    /// <summary>The table may have changed: a text is compared with the table once more before it is used again.</summary>
    public void NewData() => _data++;

    public void NewFrame()
    {
        // At least as many as a jump to another page makes, or they would pile up.
        for (var n = Math.Max(100, _gone.Count / 3); n > 0 && _gone.TryDequeue(out var text); n--) { text.Dispose(); }
        _generation = Math.Max(800, _made * 3 / 2);
        _made = 0;
        if (_labels.Count > 400) { foreach (var l in _labels.Values) { _gone.Enqueue(l); } _labels.Clear(); }
    }

    public Entry Get(Column column, int row, int index, Cell state, double width, Typeface face)
    {
        _made++;
        // Null has one text for each column, and so has each value of a column with few of them.
        var category = state == Cell.Null ? int.MaxValue : column.Categories is null ? -1 : column.Category(row);
        var key = ((long)(category >= 0 ? category : row) << 13) | ((long)index << 1) | (category >= 0 ? 1L : 0);
        if (_new.TryGetValue(key, out var cell)) { if (cell.Data == _data) { return cell; } }
        else if (_old.Remove(key, out cell)) { Put(key, cell); if (cell.Data == _data) { return cell; } }
        var source = state == Cell.Null ? null : column.Text(row);
        if (cell is not null)
        {
            if (cell.Source == source && cell.Width == width) { cell.Data = _data; return cell; }
            _gone.Enqueue(cell.Text);
        }
        cell = new Entry(new CellText(source ?? "null", face, 12, width, column.Kind is ColumnKind.Ref or ColumnKind.Refs ? Ui.Accent : index == 0 ? Ui.Ink : Ui.Ink2), source) { Data = _data, Width = width };
        Put(key, cell);
        return cell;
    }

    private void Put(long key, Entry cell)
    {
        if (_new.Count >= _generation)
        {
            foreach (var old in _old.Values) { _gone.Enqueue(old.Text); }
            _old.Clear();
            (_new, _old) = (_old, _new);
            // The cell being replaced may just have moved to the older ones.
            if (_old.Remove(key, out var same) && same != cell) { _gone.Enqueue(same.Text); }
        }
        _new[key] = cell;
    }

    /// <summary>A text in the header, which is the same from frame to frame.</summary>
    public CellText Label(string text, double width, double size, Typeface face)
    {
        var key = (text, size, (int)width);
        return _labels.TryGetValue(key, out var label) ? label : _labels[key] = new CellText(text, face, size, width, Ui.Ink2);
    }

    public void Clear()
    {
        foreach (var c in _new.Values) { _gone.Enqueue(c.Text); }
        foreach (var c in _old.Values) { _gone.Enqueue(c.Text); }
        _new.Clear();
        _old.Clear();
    }
}
