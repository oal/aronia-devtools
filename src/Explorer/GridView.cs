using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace Aronia.Explorer;

public sealed record Bucket(string Label, int Count, string? Term);
public sealed record Facet(Bucket[] Buckets, bool Histogram);

/// <summary>The grid with its scroll bars.</summary>
public sealed class GridView : Panel
{
    private readonly ScrollBar _v = new() { Orientation = Orientation.Vertical, AllowAutoHide = false }, _h = new() { Orientation = Orientation.Horizontal, AllowAutoHide = false };
    private bool _syncing;
    public GridSurface Surface { get; }

    public GridView(GridSurface? surface = null)
    {
        Surface = surface ?? new();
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
        _v.ViewportSize = h; _v.Maximum = Surface.MaxY; _v.Value = Surface.ScrollY; _v.LargeChange = h; _v.SmallChange = Surface.RowHeight;
        _h.ViewportSize = w; _h.Maximum = Surface.MaxX; _h.Value = Surface.ScrollX; _h.LargeChange = w; _h.SmallChange = 40;
        _v.IsVisible = Surface.MaxY > 0;
        _h.IsVisible = Surface.MaxX > 0;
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

/// <summary>Draws only the visible cells, in both directions, in one Render call. No control per row or cell.</summary>
public sealed class GridSurface : Control
{
    private sealed class Lane(Column column) { public Column Column = column; public double Width = column.Width; public double X; public Facet? Facet; }
    private readonly record struct CellKey(string Text, FontFamily Font, FontWeight Weight, double Size, int Width);
    private readonly record struct Line(CellText Text, IBrush Ink)
    {
        public double Width => Text.Width;
        public double Height => Text.Height;
        public void Draw(DrawingContext c, Point at) => Text.Draw(c, Ink, at);
    }

    private readonly Dictionary<CellKey, CellText> _texts = [];
    private readonly Stopwatch _watch = new();
    private List<Lane> _lanes = [];
    private int[] _rows = [];
    private double _x, _y, _dragFrom, _dragWidth;
    private int _hoverRow = -1, _drag = -1, _anchor;
    private (int Lane, int Bucket) _hoverFacet = (-1, -1);

    public ContentType? Type { get; private set; }
    public int Selected { get; private set; } = -1;
    public int SelectedLane { get; private set; }
    public double RowHeight { get; init; } = 25;
    public double HeaderHeight { get; init; } = 30;
    public double FacetHeight { get; init; }
    public bool TwoLines { get; init; }
    public bool Monospace { get; init; }
    public double FontSize { get; init; } = 13;
    public IReadOnlyList<string> Highlight { get; set; } = [];
    public (Column? Column, bool Descending) SortedBy { get; set; }
    public double LastRenderMs { get; private set; }
    public double ScrollX => _x;
    public double ScrollY => _y;
    public double Head => HeaderHeight + FacetHeight;
    public double MaxY => Math.Max(0, _rows.Length * RowHeight - (Bounds.Height - Head) + 12);
    public double MaxX => TwoLines || _lanes.Count == 0 ? 0 : Math.Max(0, _lanes[^1].X + _lanes[^1].Width + 14 - Bounds.Width);
    public int Count => _rows.Length;
    public int EntryAt(int view) => _rows[view];
    public int SelectedEntry => Selected >= 0 && Selected < _rows.Length ? _rows[Selected] : -1;

    public event Action? Scrolled;
    public event Action? SelectionChanged;
    public event Action<Column, int>? Followed;
    public event Action<Column>? SortClicked;
    public event Action<Column, string>? FacetClicked;
    public event Action? Peek;

    public GridSurface()
    {
        Focusable = true;
        ClipToBounds = true;
        FocusAdorner = null;
        AutomationProperties.SetName(this, "Entries");
    }

    private Action? _repaint;
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); Ui.Changed += _repaint ??= InvalidateVisual; }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); Ui.Changed -= _repaint; }

    public void Show(ContentType type, int[] rows, int select = 0)
    {
        if (type != Type)
        {
            Type = type;
            _lanes = [.. type.Columns.Select(c => new Lane(c))];
            _x = 0;
            SelectedLane = 0;
            Place();
        }
        _rows = rows;
        if (FacetHeight > 0) { foreach (var lane in _lanes) { lane.Facet = Facets.Of(lane.Column, rows); } }
        _y = 0;
        Select(rows.Length == 0 ? -1 : Math.Clamp(select, 0, rows.Length - 1));
        ScrollTo(_x, _y);
    }

    private void Place() { double x = 0; foreach (var l in _lanes) { l.X = x; x += l.Width; } }

    public void ScrollTo(double x, double y)
    {
        _x = Math.Clamp(x, 0, MaxX);
        _y = Math.Clamp(y, 0, MaxY);
        InvalidateVisual();
        Scrolled?.Invoke();
    }

    public void Select(int view, int? lane = null, bool extend = false)
    {
        Selected = _rows.Length == 0 ? -1 : Math.Clamp(view, 0, _rows.Length - 1);
        if (!extend) { _anchor = Selected; }
        if (lane is { } l) { SelectedLane = Math.Clamp(l, 0, Math.Max(0, _lanes.Count - 1)); }
        var page = Bounds.Height - Head - 12;
        if (page > 0 && Selected >= 0)
        {
            var top = Selected * RowHeight;
            var y = top < _y ? top : top + RowHeight > _y + page ? top + RowHeight - page : _y;
            var x = _x;
            if (lane is not null && SelectedLane > 0 && !TwoLines)
            {
                var (from, width, pin) = (_lanes[SelectedLane].X, _lanes[SelectedLane].Width, _lanes[0].Width);
                x = from - pin < _x ? from - pin : from + width > _x + Bounds.Width - 14 ? from + width - Bounds.Width + 14 : _x;
            }
            ScrollTo(x, y);
        }
        SelectionChanged?.Invoke();
        InvalidateVisual();
    }

    protected override Size ArrangeOverride(Size size)
    {
        var result = base.ArrangeOverride(size);
        Avalonia.Threading.Dispatcher.UIThread.Post(() => ScrollTo(_x, _y));
        return result;
    }

    // Drawing.

    private Line Layout(string text, double width, double size, IBrush ink, FontFamily font, FontWeight weight = FontWeight.Normal)
    {
        var key = new CellKey(text, font, weight, size, (int)width);
        if (_texts.TryGetValue(key, out var cell)) { return new(cell, ink); }
        if (_texts.Count > 4000)
        {
            foreach (var old in _texts.Values) { old.Dispose(); }
            _texts.Clear();
        }
        return new(_texts[key] = new CellText(text, new Typeface(font, FontStyle.Normal, weight), size, width), ink);
    }

    public override void Render(DrawingContext c)
    {
        _watch.Restart();
        var (w, h) = (Bounds.Width, Bounds.Height);
        c.FillRectangle(Ui.Surface, new Rect(0, 0, w, h));
        if (Type is null || _lanes.Count == 0) { return; }
        var first = (int)(_y / RowHeight);
        var last = Math.Min(_rows.Length - 1, (int)((_y + h - Head) / RowHeight));
        var line = new Pen(Ui.Row);
        var (low, high) = (Math.Min(_anchor, Selected), Math.Max(_anchor, Selected));

        using (c.PushClip(new Rect(0, Head, w, Math.Max(0, h - Head))))
        {
            for (var v = first; v <= last; v++)
            {
                var y = Top(v);
                if (v >= low && v <= high && Selected >= 0) { c.FillRectangle(Ui.Soft, new Rect(0, y, w, RowHeight)); }
                else if (v == _hoverRow) { c.FillRectangle(Ui.Hover, new Rect(0, y, w, RowHeight)); }
                c.DrawLine(line, new Point(0, y + RowHeight - .5), new Point(w, y + RowHeight - .5));
            }
            if (TwoLines) { for (var v = first; v <= last; v++) { DrawTwoLines(c, _rows[v], Top(v), w, v == Selected); } }
        }
        if (!TwoLines)
        {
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
            c.DrawLine(new Pen(Ui.LineStrong), new Point(pin - .5, 0), new Point(pin - .5, h));
            c.DrawLine(new Pen(Ui.LineStrong), new Point(0, Head - .5), new Point(w, Head - .5));
        }
        LastRenderMs = _watch.Elapsed.TotalMilliseconds;
    }

    private double Top(int view) => Math.Round(Head + view * RowHeight - _y);

    private void DrawTwoLines(DrawingContext c, int row, double y, double w, bool selected)
    {
        var t = Type!;
        var status = t.Status(row);
        Dot(c, status, new Point(16, y + 16));
        var title = Layout(t.Title(row), w - 44, 14, Ui.Ink, Ui.Sans, selected ? FontWeight.SemiBold : FontWeight.Normal);
        Marks(c, title, t.Title(row), 28, y + 7);
        title.Draw(c, new Point(28, y + 7));
        var meta = status + ", " + t.Find("updatedAt")!.Text(row)![..10] + ", " + t.Find("updatedBy")!.Text(row);
        Layout(meta, w - 44, 12, Ui.Ink3, Ui.Sans).Draw(c, new Point(28, y + 26));
    }

    private static void Dot(DrawingContext c, string status, Point at) =>
        c.DrawEllipse(status == "draft" ? null : Ui.Status(status), new Pen(Ui.Status(status), 1.4), at, 3, 3);

    private void Marks(DrawingContext c, Line layout, string text, double x, double y)
    {
        foreach (var word in Highlight)
        {
            var at = text.IndexOf(word, StringComparison.OrdinalIgnoreCase);
            if (at < 0) { continue; }
            if (layout.Text.Range(at, word.Length) is { } r) { c.FillRectangle(Ui.Match, new Rect(x + r.X - 1, y, r.Width + 2, layout.Height), 2); }
        }
    }

    private void DrawLane(DrawingContext c, int index, double x, int first, int last, double h)
    {
        var lane = _lanes[index];
        var column = lane.Column;
        var (inner, right) = (lane.Width - 18, column.Kind == Kind.Number);
        var values = Monospace || column.Kind is Kind.Number or Kind.Date or Kind.Id;
        var font = values ? Ui.Mono : Ui.Sans;
        var size = values ? FontSize - 1 : FontSize;

        using (c.PushClip(new Rect(x, Head, lane.Width, Math.Max(0, h - Head))))
        {
            for (var v = first; v <= last; v++)
            {
                var y = Top(v);
                var text = column.Text(_rows[v]);
                var left = x + 9;
                if (column.Kind == Kind.Status) { Dot(c, text!, new Point(left + 4, y + RowHeight / 2)); left += 15; }
                var ink = text is null ? Ui.Ink3 : column.Kind switch
                {
                    Kind.Status => Ui.Status(text),
                    Kind.Ref or Kind.Refs => Ui.Accent,
                    Kind.Number => Ui.Ink,
                    Kind.Date => Ui.Ink2,
                    Kind.Id => Ui.Ink3,
                    _ => index == 0 ? Ui.Ink : Ui.Ink2,
                };
                var layout = Layout(text ?? "null", inner - (left - x - 9), size, ink, font);
                if (right) { left = x + lane.Width - 9 - layout.Width; }
                var top = y + Math.Round((RowHeight - layout.Height) / 2);
                if (index == 0 && Highlight.Count > 0 && text is not null) { Marks(c, layout, text, left, top); }
                layout.Draw(c, new Point(left, top));
            }
            if (SelectedLane == index && Selected >= first && Selected <= last)
            {
                c.DrawRectangle(null, new Pen(IsFocused ? Ui.Accent : Ui.LineStrong, 1.5), new Rect(x + 1, Top(Selected) + .5, lane.Width - 2.5, RowHeight - 2), 2, 2);
            }
        }

        // The header, and the values' distribution under it.
        c.FillRectangle(Ui.Raised, new Rect(x, 0, lane.Width, Head));
        var sorted = SortedBy.Column == column;
        var name = Layout(column.Key, inner - (sorted ? 14 : 0), 12, sorted ? Ui.Accent : Ui.Ink2, Monospace ? Ui.Mono : Ui.Sans, Monospace ? FontWeight.Medium : FontWeight.SemiBold);
        var nameX = right ? x + lane.Width - 9 - name.Width : x + 9;
        name.Draw(c, new Point(nameX, (HeaderHeight - name.Height) / 2));
        if (sorted)
        {
            var (ax, ay, d) = (right ? nameX - 10 : nameX + name.Width + 9, HeaderHeight / 2, SortedBy.Descending ? 1.8 : -1.8);
            var pen = new Pen(Ui.Accent, 1.4);
            c.DrawLine(pen, new Point(ax - 3.5, ay - d), new Point(ax, ay + d));
            c.DrawLine(pen, new Point(ax, ay + d), new Point(ax + 3.5, ay - d));
        }
        if (lane.Facet is { } facet) { DrawFacet(c, index, facet, x + 9, inner); }
        c.DrawLine(new Pen(Ui.Line), new Point(x + lane.Width - .5, 0), new Point(x + lane.Width - .5, Head));
    }

    private void DrawFacet(DrawingContext c, int index, Facet facet, double x, double w)
    {
        if (facet.Buckets.Length == 0) { return; }
        var most = Math.Max(1, facet.Buckets.Max(b => b.Count));
        for (var i = 0; i < facet.Buckets.Length; i++)
        {
            var b = facet.Buckets[i];
            var brush = _hoverFacet == (index, i) ? Ui.Accent : Ui.Bar;
            if (facet.Histogram)
            {
                var step = w / facet.Buckets.Length;
                var tall = b.Count == 0 ? 0 : Math.Max(1.5, (FacetHeight - 12) * b.Count / most);
                c.FillRectangle(brush, new Rect(x + i * step, Head - 7 - tall, Math.Max(1, step - 1), tall));
            }
            else
            {
                var y = HeaderHeight + i * 17;
                var hover = _hoverFacet == (index, i);
                c.FillRectangle(Ui.Bar, new Rect(x, y + 14, w * b.Count / most, 1.5));
                var count = Layout(Short(b.Count), 44, 10.5, Ui.Ink3, Ui.Mono);
                count.Draw(c, new Point(x + w - count.Width, y));
                Layout(b.Label, w - count.Width - 5, 11, hover ? Ui.Accent : Ui.Ink2, Ui.Mono).Draw(c, new Point(x, y - .5));
            }
        }
    }

    public static string Short(int n) => n < 1000 ? n.ToString() : n < 10_000 ? $"{n / 1000.0:0.0}k" : $"{n / 1000}k";

    // Input.

    private int LaneAt(double x)
    {
        if (_lanes.Count == 0 || TwoLines) { return 0; }
        if (x < _lanes[0].Width) { return 0; }
        return _lanes.FindIndex(1, l => x + _x >= l.X && x + _x < l.X + l.Width);
    }

    private int EdgeAt(Point p)
    {
        if (p.Y > HeaderHeight || TwoLines) { return -1; }
        for (var i = 0; i < _lanes.Count; i++)
        {
            var edge = _lanes[i].X + _lanes[i].Width - (i == 0 ? 0 : _x);
            if (Math.Abs(edge - p.X) < 4 && (i == 0 || edge > _lanes[0].Width)) { return i; }
        }
        return -1;
    }

    private (int, int) FacetAt(Point p)
    {
        if (p.Y < HeaderHeight || p.Y > Head || LaneAt(p.X) is not (>= 0 and var i) || _lanes[i].Facet is not { Buckets.Length: > 0 } f) { return (-1, -1); }
        var x = p.X + (i == 0 ? 0 : _x) - _lanes[i].X - 9;
        var b = f.Histogram ? (int)(x / (_lanes[i].Width - 18) * f.Buckets.Length) : (int)((p.Y - HeaderHeight) / 17);
        return b >= 0 && b < f.Buckets.Length && x >= 0 ? (i, b) : (-1, -1);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var p = e.GetPosition(this);
        if (_drag >= 0)
        {
            _lanes[_drag].Width = Math.Max(48, _dragWidth + p.X - _dragFrom);
            Place();
            ScrollTo(_x, _y);
            return;
        }
        var row = p.Y < Head ? -1 : (int)((p.Y - Head + _y) / RowHeight);
        var facet = FacetAt(p);
        Cursor = EdgeAt(p) >= 0 ? new Cursor(StandardCursorType.SizeWestEast) : facet.Item1 >= 0 ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
        if (row != _hoverRow || facet != _hoverFacet)
        {
            (_hoverRow, _hoverFacet) = (row, facet);
            if (facet.Item1 >= 0) { var b = _lanes[facet.Item1].Facet!.Buckets[facet.Item2]; ToolTip.SetTip(this, $"{b.Label}: {b.Count:N0}"); } else { ToolTip.SetTip(this, null); }
            InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e) { base.OnPointerExited(e); (_hoverRow, _hoverFacet) = (-1, (-1, -1)); InvalidateVisual(); }
    protected override void OnPointerReleased(PointerReleasedEventArgs e) { base.OnPointerReleased(e); _drag = -1; }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var p = e.GetPosition(this);
        if (EdgeAt(p) is >= 0 and var edge)
        {
            if (e.ClickCount == 2) { Fit(edge); return; }
            (_drag, _dragFrom, _dragWidth) = (edge, p.X, _lanes[edge].Width);
            e.Pointer.Capture(this);
            return;
        }
        var lane = LaneAt(p.X);
        if (lane < 0) { return; }
        if (p.Y < HeaderHeight) { SortClicked?.Invoke(_lanes[lane].Column); return; }
        if (FacetAt(p) is { Item1: >= 0 } f) { if (_lanes[f.Item1].Facet!.Buckets[f.Item2].Term is { } term) { FacetClicked?.Invoke(_lanes[f.Item1].Column, term); } return; }
        var row = (int)((p.Y - Head + _y) / RowHeight);
        if (p.Y < Head || row >= _rows.Length) { return; }
        Select(row, lane, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        if (e.ClickCount == 2 || e.KeyModifiers.HasFlag(KeyModifiers.Control)) { Follow(); }
    }

    private void Fit(int i)
    {
        var from = (int)(_y / RowHeight);
        var most = _rows.Skip(from).Take(200).Select(r => _lanes[i].Column.Text(r) ?? "").DefaultIfEmpty("").MaxBy(t => t.Length)!;
        using var layout = new TextLayout(most, new Typeface(Ui.Mono), FontSize, Ui.Ink);
        _lanes[i].Width = Math.Clamp(layout.Width + 24, 60, 700);
        Place();
        ScrollTo(_x, _y);
    }

    private void Follow() { if (SelectedEntry >= 0) { Followed?.Invoke(_lanes[SelectedLane].Column, SelectedEntry); } }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var sideways = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        ScrollTo(_x - (sideways ? e.Delta.Y : e.Delta.X) * 60, sideways ? _y : _y - e.Delta.Y * RowHeight * 3);
        e.Handled = !TwoLines || e.Delta.Y != 0;
    }

    protected override void OnGotFocus(FocusChangedEventArgs e) { base.OnGotFocus(e); InvalidateVisual(); }
    protected override void OnLostFocus(FocusChangedEventArgs e) { base.OnLostFocus(e); InvalidateVisual(); }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var page = Math.Max(1, (int)((Bounds.Height - Head) / RowHeight) - 1);
        var (ctrl, shift) = (e.KeyModifiers.HasFlag(KeyModifiers.Control), e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        e.Handled = true;
        switch (e.Key)
        {
            case Key.Down: Select(Selected + 1, null, shift); break;
            case Key.Up: Select(Selected - 1, null, shift); break;
            case Key.PageDown: Select(Selected + page, null, shift); break;
            case Key.PageUp: Select(Selected - page, null, shift); break;
            case Key.Home: if (ctrl) { Select(0, null, shift); } else { Select(Selected, 0); } break;
            case Key.End: if (ctrl) { Select(_rows.Length - 1, null, shift); } else { Select(Selected, _lanes.Count - 1); } break;
            case Key.Left when !TwoLines: Select(Selected, SelectedLane - 1); break;
            case Key.Right when !TwoLines: Select(Selected, SelectedLane + 1); break;
            case Key.Enter: Follow(); break;
            case Key.Space: Peek?.Invoke(); break;
            case Key.C when ctrl: Copy(); break;
            default: e.Handled = false; break;
        }
    }

    private void Copy()
    {
        if (Selected < 0) { return; }
        var (low, high) = (Math.Min(_anchor, Selected), Math.Max(_anchor, Selected));
        var text = low == high ? _lanes[SelectedLane].Column.Text(_rows[low]) ?? ""
            : string.Join('\n', Enumerable.Range(low, high - low + 1).Select(v => string.Join('\t', _lanes.Select(l => l.Column.Text(_rows[v])))));
        _ = TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(text);
    }
}

public static class Facets
{
    public static Facet? Of(Column column, int[] rows)
    {
        if (column is NumberColumn or DateColumn)
        {
            double low = double.MaxValue, high = double.MinValue;
            foreach (var r in rows) { var v = column.Number(r); if (!double.IsNaN(v)) { low = Math.Min(low, v); high = Math.Max(high, v); } }
            if (low > high) { return new([], true); }
            const int bins = 24;
            var counts = new int[bins];
            var step = Math.Max(1e-9, (high - low) / bins);
            foreach (var r in rows) { var v = column.Number(r); if (!double.IsNaN(v)) { counts[Math.Min(bins - 1, (int)((v - low) / step))]++; } }
            return new([.. counts.Select((n, i) =>
            {
                var from = low + i * step;
                var text = column is DateColumn ? DateColumn.Epoch.AddMinutes(from).ToString("yyyy-MM-dd") : ((int)from).ToString();
                return new Bucket((column is DateColumn ? "from " : "from ") + text, n, $"{column.Key}>={text}");
            })], true);
        }
        var (names, values) = column switch
        {
            EnumColumn e => (e.Names, (Func<int, int>)e.Value),
            RefColumn { Target.Count: < 1000 } o => (null, o.Value),
            _ => (null, null),
        };
        if (values is null) { return null; }
        var target = (column as RefColumn)?.Target;
        var tally = new int[names?.Length ?? target!.Count];
        foreach (var r in rows) { if (values(r) is >= 0 and var v) { tally[v]++; } }
        string Name(int i) => names?[i] ?? target!.Title(i);
        return new([.. tally.Select((n, i) => (n, i)).Where(t => t.n > 0).OrderByDescending(t => t.n).Take(3)
            .Select(t => new Bucket(Name(t.i), t.n, $"{column.Key}:{(Name(t.i).Contains(' ') ? $"\"{Name(t.i)}\"" : Name(t.i))}"))], false);
    }
}
