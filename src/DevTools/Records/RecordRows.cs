using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>The columns of a section, shared by the pieces it is drawn in, so that they line up.</summary>
public sealed class RowColumns
{
    private const double Letter = 7.2, Gap = 14, LeastText = 90;
    private readonly double[] _natural;
    private readonly bool[] _links, _empty;
    private (double Width, double[] Columns) _fitted;
    public IReadOnlyList<RecordColumn> Columns { get; }

    public RowColumns(IReadOnlyList<RecordColumn> columns, IReadOnlyList<Record> records)
    {
        Columns = columns;
        IEnumerable<Value> Values(int column) => records.Take(200).Where(r => column < r.Cells.Count).Select(r => r.Cells[column]);
        _natural = [.. columns.Select((c, i) => Math.Max(c.Key.Length, Values(i).Select(v => v.Text?.Length ?? 0).DefaultIfEmpty(0).Max()) * Letter + Gap)];
        _links = [.. columns.Select((_, i) => Values(i).Any(v => v.Target is not null))];
        _empty = [.. columns.Select((_, i) => Values(i).All(v => v.Text is null))];
    }

    private double Least(int column) => Columns[column].Kind is ColumnKind.Text or ColumnKind.Rich or ColumnKind.Json or ColumnKind.Id ? Math.Min(_natural[column], LeastText) : _natural[column];

    /// <summary>
    /// What each column gets of a width, and 0 for one that is left out. Half a date says nothing, so columns are left out when not all can be read: the ones
    /// without values first, and then from the end. The first one and links stay. After that the texts give way, the widest first.
    /// </summary>
    public double[] Fit(double width)
    {
        if (_fitted.Width == width && _fitted.Columns is not null) { return _fitted.Columns; }
        double[] fitted = [.. _natural];
        foreach (var column in Enumerable.Range(1, Math.Max(0, fitted.Length - 1)).Where(i => !_links[i]).OrderByDescending(i => _empty[i]).ThenByDescending(i => i))
        {
            if (Enumerable.Range(0, fitted.Length).Where(i => fitted[i] > 0).Sum(Least) <= width) { break; }
            fitted[column] = 0;
        }
        Shrink(i => Least(i) < _natural[i], LeastText);
        Shrink(_ => true, 52);
        _fitted = (width, fitted);
        return fitted;

        void Shrink(Func<int, bool> which, double least)
        {
            var some = Enumerable.Range(0, fitted.Length).Where(i => fitted[i] > 0 && which(i)).ToList();
            for (var over = fitted.Sum() - width; over > 0.5 && some.Count > 0; over = fitted.Sum() - width)
            {
                var most = some.Max(i => fitted[i]);
                var widest = some.Where(i => fitted[i] >= most - 0.01).ToList();
                var next = some.Where(i => fitted[i] < most - 0.01).Select(i => fitted[i]).DefaultIfEmpty(0).Max();
                var by = Math.Min(over / widest.Count, most - Math.Max(next, least));
                if (by <= 0) { return; }
                foreach (var i in widest) { fitted[i] -= by; }
            }
        }
    }

    /// <summary>How many columns a width leaves out. An opened row has them all.</summary>
    public int LeftOut(double width) => Fit(width).Count(w => w == 0);
}

/// <summary>
/// Some rows of a section's records, drawn in one go. A link leads on, and a row whose texts are cut opens under itself. A long section is many of these,
/// of which the sheet keeps the ones near the screen.
/// </summary>
public sealed class RecordRows : Control
{
    public const double RowSize = 22, Side = 16;
    /// <summary>More than this of a text is for copying.</summary>
    private const int LongText = 4000;
    private static readonly Typeface Mono = new(Ui.Mono), Sans = new(Ui.Sans);
    private static readonly Pen Line = new(Ui.Row), Focused = new(Ui.Accent, 1.5);
    private readonly RowColumns _columns;
    private readonly IReadOnlyList<Record> _records;
    private readonly Action<Target, string?> _follow;
    private readonly Action<string, string> _copy;
    private readonly Dictionary<(int Row, int Column), CellText> _texts = [];
    private readonly List<(TextLayout Name, TextLayout Text)> _opened = [];
    private double[] _widths = [];
    private double _wide, _tall;
    private int _hover = -1, _open = -1;

    public int Selected { get; private set; }
    /// <summary>The row that shows its texts whole.</summary>
    public int Opened => _open;
    public IReadOnlyList<Record> Records => _records;

    public RecordRows(RowColumns columns, IReadOnlyList<Record> records, Action<Target, string?> follow, Action<string, string> copy)
    {
        (_columns, _records, _follow, _copy) = (columns, records, follow, copy);
        (Focusable, ClipToBounds) = (true, true);
        Name_();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); Ui.Changed += InvalidateVisual; }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); Ui.Changed -= InvalidateVisual; Forget(); Close(); }
    private void Forget() { foreach (var t in _texts.Values) { t.Dispose(); } _texts.Clear(); }
    private void Close() { foreach (var (name, text) in _opened) { name.Dispose(); text.Dispose(); } _opened.Clear(); _tall = 0; }

    private Value? Cell(int row, int column) => column < _records[row].Cells.Count ? _records[row].Cells[column] : null;
    private bool Cut(int row) => Enumerable.Range(0, _widths.Length).Any(i => Cell(row, i)?.Text is { } t && (t.Contains('\n') || t.Length * 7.2 + 14 > _widths[i] + 0.5));

    protected override Size MeasureOverride(Size size)
    {
        var width = double.IsFinite(size.Width) ? size.Width : 600;
        if (width != _wide)
        {
            (_wide, _widths) = (width, _columns.Fit(width - 2 * Side));
            Forget();
            Close();
        }
        if (_open >= 0 && _opened.Count == 0) { Open(); }
        return new(width, _records.Count * RowSize + _tall);
    }

    private void Open()
    {
        for (var i = 0; i < _columns.Columns.Count; i++)
        {
            if (Cell(_open, i)?.Text is not { } text) { continue; }
            var whole = text.Length;
            if (whole > LongText) { text = string.Concat(text.AsSpan(0, char.IsHighSurrogate(text[LongText - 1]) ? LongText - 1 : LongText), $"…\n{whole:N0} characters in all. Copy the row to get them."); }
            var name = new TextLayout(_columns.Columns[i].Key, Mono, 12, Ui.Ink3, textTrimming: TextTrimming.CharacterEllipsis, maxWidth: 120, maxLines: 1);
            var value = new TextLayout(text, Mono, 12, Ui.Ink, textWrapping: TextWrapping.Wrap, maxWidth: Math.Max(80, _wide - 2 * Side - 144));
            _opened.Add((name, value));
            _tall += Math.Max(18, value.Height + 3);
        }
        _tall += 12;
    }

    public void Enter(bool last) => Select(last ? _records.Count - 1 : 0);

    private void Select(int row)
    {
        Selected = Math.Clamp(row, 0, _records.Count - 1);
        Name_();
        InvalidateVisual();
        Reveal();
    }

    /// <summary>Scrolls so that the selected row shows.</summary>
    public void Reveal() { if (_wide > 0) { this.BringIntoView(new Rect(0, Top(Selected), _wide, RowSize)); } }

    private void Toggle(int row)
    {
        var open = _open == row ? -1 : row;
        Close();
        _open = open;
        InvalidateMeasure();
        InvalidateVisual();
    }

    private void Name_() => AutomationProperties.SetName(this, _records.Count == 0 ? "No rows" : $"Row {Selected + 1} of {_records.Count}: {string.Join(", ", _columns.Columns.Select((c, i) => $"{c.Key} {Cell(Selected, i)?.Text ?? "null"}"))}");

    private double Top(int row) => row * RowSize + (_open >= 0 && row > _open ? _tall : 0);

    private (int Row, int Column) At(Point p)
    {
        var row = (int)(p.Y / RowSize);
        if (_open >= 0 && row > _open) { row = p.Y < (_open + 1) * RowSize + _tall ? _open : (int)((p.Y - _tall) / RowSize); }
        if (row < 0 || row >= _records.Count) { return (-1, -1); }
        var x = p.X - Side;
        for (var i = 0; i < _widths.Length; i++) { if (x >= 0 && x < _widths[i]) { return (row, p.Y < Top(row) + RowSize ? i : -1); } x -= _widths[i]; }
        return (row, -1);
    }

    public override void Render(DrawingContext c)
    {
        c.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        for (var row = 0; row < _records.Count; row++)
        {
            var y = Top(row);
            var tall = RowSize + (row == _open ? _tall : 0);
            if (row == Selected && IsFocused) { c.FillRectangle(Ui.Soft, new Rect(0, y, _wide, tall)); }
            else if (row == _hover) { c.FillRectangle(Ui.Hover, new Rect(0, y, _wide, tall)); }
            c.DrawLine(Line, new Point(Side, y + tall - .5), new Point(_wide - Side, y + tall - .5));
            var x = Side;
            for (var i = 0; i < _widths.Length; i++)
            {
                if (_widths[i] == 0) { continue; }
                var value = Cell(row, i);
                if (!_texts.TryGetValue((row, i), out var text))
                {
                    var line = value?.Text is { } t ? t.Length > 1000 ? t[..1000] : t : "null";
                    _texts[(row, i)] = text = new CellText(line.ReplaceLineEndings(" "), Mono, 12, Math.Max(8, _widths[i] - 12), value is null ? Ui.Ink3 : Ui.Of(value.Tone, value.Target is not null));
                }
                var ink = value?.Text is null ? Ui.Ink3 : Ui.Of(value.Tone, value.Target is not null, i == 0);
                text.Draw(c, ink, new Point(_columns.Columns[i].Kind == ColumnKind.Number ? x + _widths[i] - 14 - text.Width : x, y + 3));
                x += _widths[i];
            }
            if (row == _open)
            {
                var top = y + RowSize + 4;
                foreach (var (name, value) in _opened)
                {
                    name.Draw(c, new Point(Side + 12, top));
                    value.Draw(c, new Point(Side + 144, top));
                    top += Math.Max(18, value.Height + 3);
                }
            }
            if (row == Selected && IsFocused) { c.DrawRectangle(null, Focused, new Rect(4, y + .5, _wide - 20, tall - 1.5), 3, 3); }
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var (row, column) = At(e.GetPosition(this));
        var leads = row >= 0 && column >= 0 && Cell(row, column)?.Target is not null;
        Cursor = leads || (row >= 0 && (row == _open || Cut(row))) ? Ui.Hand : Cursor.Default;
        if (row != _hover) { _hover = row; InvalidateVisual(); }
    }

    protected override void OnPointerExited(PointerEventArgs e) { base.OnPointerExited(e); _hover = -1; InvalidateVisual(); }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) { return; }
        e.Handled = true;
        Focus(NavigationMethod.Pointer);
        var (row, column) = At(e.GetPosition(this));
        if (row < 0) { return; }
        Selected = row;
        Name_();
        InvalidateVisual();
        if (column >= 0 && Cell(row, column) is { Target: { } target } cell) { _follow(target, cell.Text); }
        else if (row == _open || Cut(row)) { Toggle(row); }
    }

    protected override void OnGotFocus(FocusChangedEventArgs e) { base.OnGotFocus(e); InvalidateVisual(); }
    protected override void OnLostFocus(FocusChangedEventArgs e) { base.OnLostFocus(e); InvalidateVisual(); }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.C && e.KeyModifiers == Ui.Command)
        {
            e.Handled = true;
            _copy(string.Join('\t', _records[Selected].Cells.Select(v => v.Text?.ReplaceLineEndings(" ").Replace('\t', ' '))), "the row");
            return;
        }
        if (e.KeyModifiers != KeyModifiers.None) { return; }
        switch (e.Key)
        {
            // At its edge the sheet goes on to what is above or below.
            case Key.Down when Selected < _records.Count - 1: Select(Selected + 1); break;
            case Key.Up when Selected > 0: Select(Selected - 1); break;
            case Key.Enter when _records[Selected].Cells.FirstOrDefault(v => v.Target is not null) is { } link: _follow(link.Target!, link.Text); break;
            case Key.Enter or Key.Space when Selected == _open || Cut(Selected): Toggle(Selected); break;
            default: return;
        }
        e.Handled = true;
    }
}
