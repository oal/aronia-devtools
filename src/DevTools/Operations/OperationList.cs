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

/// <summary>
/// The operations under the names of their groups, drawn as one control. Each has its name, what it does to the host, and a line of what it is for or why it can't
/// be run. Only the rows on the screen are drawn.
/// </summary>
public sealed class OperationList : Panel
{
    private const double Tall = 44, HeadTall = 30, Side = 12;
    private readonly Page _page;
    private readonly ScrollBar _bar = new() { Orientation = Orientation.Vertical, AllowAutoHide = false };
    private bool _syncing;

    public OperationList()
    {
        _page = new(this);
        Children.AddRange([_page, _bar]);
        _bar.ValueChanged += (_, e) => { if (!_syncing) { _page.ScrollTo(e.NewValue); } };
    }

    /// <summary>A row was chosen, by an arrow key or a click.</summary>
    public event Action<Operation>? Chosen;
    /// <summary>Enter, Space or a click on a row. The second value tells whether it was a key.</summary>
    public event Action<Operation, bool>? Opened;

    public Control Surface => _page;
    public IReadOnlyList<Operation> Shown => _page.Operations;
    public Operation? Selected => _page.Selected;
    public double RowTop(string name) => _page.TopOf(name) - _page.Y;

    /// <param name="matches">Operations whose name has the words, in groups, and those that only mention them, under a heading of their own.</param>
    public void Show(IReadOnlyList<Operation> matches, IReadOnlyList<Operation> mentions) => _page.Set(matches, mentions);

    /// <summary>Marks an operation without telling of it.</summary>
    public void Mark(string? name) => _page.Mark(name);

    protected override Size ArrangeOverride(Size size)
    {
        _page.Arrange(new Rect(size));
        _bar.Arrange(new Rect(size.Width - 12, 0, 12, size.Height));
        return size;
    }

    private void Scrolled()
    {
        _syncing = true;
        (_bar.ViewportSize, _bar.LargeChange, _bar.SmallChange, _bar.Maximum, _bar.Value, _bar.IsVisible) = (_page.Bounds.Height, _page.Bounds.Height, Tall, _page.Most, _page.Y, _page.Most > 0);
        _syncing = false;
    }

    private readonly record struct Row(string? Head, Operation? Operation, double Top)
    {
        public double Height => Operation is null ? HeadTall : Tall;
    }

    private sealed class Page : Control
    {
        private static readonly Typeface Mono = new(Ui.Mono), Sans = new(Ui.Sans);
        private readonly OperationList _list;
        private readonly Dictionary<(int Row, int Part), CellText> _texts = [];
        private List<Row> _rows = [];
        private List<int> _stops = [];
        // Among the stops, or -1.
        private int _at = -1, _hover = -1;
        private double _wide;

        public double Y { get; private set; }
        public double Most => Math.Max(0, (_rows.Count == 0 ? 0 : _rows[^1].Top + _rows[^1].Height + 8) - Bounds.Height);
        public IReadOnlyList<Operation> Operations => [.. _stops.Select(s => _rows[s].Operation!)];
        public Operation? Selected => _at >= 0 ? _rows[_stops[_at]].Operation : null;
        public double TopOf(string name) => _rows.FirstOrDefault(r => r.Operation?.Name == name).Top;

        public Page(OperationList list) { _list = list; (Focusable, ClipToBounds, Cursor) = (true, true, Ui.Hand); Name_(); }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); Ui.Changed += Recolour; }
        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); Ui.Changed -= Recolour; Forget(); }
        // Shaped text keeps the ink it was made with.
        private void Recolour() { Forget(); InvalidateVisual(); }
        private void Forget() { foreach (var t in _texts.Values) { t.Dispose(); } _texts.Clear(); }

        public void Set(IReadOnlyList<Operation> matches, IReadOnlyList<Operation> mentions)
        {
            var before = Selected?.Name;
            List<Row> rows = [];
            var top = 4.0;
            void Add(string? head, Operation? o) { var row = new Row(head, o, top); rows.Add(row); top += row.Height; }
            foreach (var group in matches.GroupBy(Inputs.Group)) { Add(group.Key, null); foreach (var o in group) { Add(null, o); } }
            if (mentions.Count > 0) { Add(matches.Count > 0 ? "Others that mention it" : "Mentioned in what they do", null); foreach (var o in mentions) { Add(null, o); } }
            _rows = rows;
            _stops = [.. Enumerable.Range(0, rows.Count).Where(i => rows[i].Operation is not null)];
            _hover = -1;
            Forget();
            _at = before is null ? -1 : _stops.FindIndex(s => rows[s].Operation!.Name == before);
            Y = 0;
            if (_at >= 0) { Reveal(); } else { ScrollTo(0); }
            Name_();
        }

        public void Mark(string? name)
        {
            _at = name is null ? -1 : _stops.FindIndex(s => _rows[s].Operation!.Name == name);
            Name_();
            if (_at >= 0) { Reveal(); }
            InvalidateVisual();
        }

        private void Name_()
        {
            var name = _stops.Count == 0 ? "No operations" : Selected is not { } o ? $"Operations, {_stops.Count:N0}" : $"{o.Name}, {Inputs.Word(o)}{(o.Blocked is { } why ? $", can't be run: {why}" : "")}, {_at + 1} of {_stops.Count}. {o.Summary}";
            AutomationProperties.SetName(this, name);
        }

        public void ScrollTo(double y) { Y = Math.Clamp(y, 0, Most); InvalidateVisual(); _list.Scrolled(); }

        private bool _due;
        private void Reveal()
        {
            // Without a height yet it is done when the list gets one.
            _due = Bounds.Height <= 0;
            if (_due) { return; }
            var row = _rows[_stops[_at]];
            // The first one of a group shows with its heading.
            var top = _stops[_at] > 0 && _rows[_stops[_at] - 1].Operation is null ? row.Top - HeadTall : row.Top;
            if (top < Y) { ScrollTo(top - 4); } else if (row.Top + row.Height > Y + Bounds.Height) { ScrollTo(row.Top + row.Height + 4 - Bounds.Height); } else { ScrollTo(Y); }
        }

        private void Select(int at)
        {
            if (_stops.Count == 0) { return; }
            _at = Math.Clamp(at, 0, _stops.Count - 1);
            Name_();
            Reveal();
            _list.Chosen?.Invoke(Selected!);
        }

        protected override Size ArrangeOverride(Size size)
        {
            if (size.Width != _wide) { _wide = size.Width; Forget(); }
            Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (_due && _at >= 0) { Reveal(); } else { ScrollTo(Y); } });
            return size;
        }

        private CellText Text(int row, int part, string text, bool mono, double size, double max, IBrush ink) =>
            _texts.TryGetValue((row, part), out var known) ? known : _texts[(row, part)] = new CellText(text.ReplaceLineEndings(" "), mono ? Mono : Sans, size, Math.Max(20, max), ink, even: mono);

        public override void Render(DrawingContext c)
        {
            c.FillRectangle(Ui.Surface, new Rect(Bounds.Size));
            var right = _wide - Side - 6;
            for (var i = 0; i < _rows.Count; i++)
            {
                var row = _rows[i];
                var y = Math.Round(row.Top - Y);
                if (y + row.Height < 0) { continue; }
                if (y > Bounds.Height) { break; }
                if (row.Operation is not { } o) { Text(i, 0, row.Head!, false, 12, right - Side, Ui.Ink3).Draw(c, Ui.Ink3, new Point(Side, y + 11)); continue; }
                var on = _at >= 0 && _stops[_at] == i;
                var box = new Rect(5, y + 1, _wide - 16, Tall - 2);
                if (on || i == _hover) { c.DrawRectangle(on ? Ui.Soft : Ui.Hover, null, box, 4, 4); }
                if (on && IsFocused) { c.DrawRectangle(null, new Pen(Ui.Accent, 1.5), box.Deflate(.75), 4, 4); }
                var tone = o.Blocked is not null ? Ui.Ink3 : Ui.Of(Inputs.Tone(o));
                var word = Text(i, 1, o.Blocked is null ? Inputs.Word(o) : "can't be run", false, 12, 200, tone);
                word.Draw(c, tone, new Point(right - word.Width, y + 5));
                var name = o.Blocked is not null ? Ui.Ink3 : on ? Ui.SoftInk : Ui.Ink;
                Text(i, 0, o.Name, true, 13, right - word.Width - 10 - Side, name).Draw(c, name, new Point(Side, y + 4));
                var line = o.Blocked is null ? Ui.Ink3 : Ui.Warn;
                Text(i, 2, o.Blocked ?? o.Summary, false, 12, right - Side, line).Draw(c, line, new Point(Side, y + 23));
            }
        }

        private int At(Point p) => _rows.FindIndex(r => r.Operation is not null && p.Y + Y >= r.Top && p.Y + Y < r.Top + r.Height);
        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            var at = At(e.GetPosition(this));
            if (at == _hover) { return; }
            _hover = at;
            Cursor = at < 0 ? Cursor.Default : Ui.Hand;
            // A line that is cut can be read whole here.
            ToolTip.SetTip(this, at < 0 ? null : _rows[at].Operation is { } o ? o.Blocked is { } why ? $"{o.Summary}\n{why}" : o.Summary : null);
            InvalidateVisual();
        }
        protected override void OnPointerExited(PointerEventArgs e) { base.OnPointerExited(e); _hover = -1; InvalidateVisual(); }
        protected override void OnPointerWheelChanged(PointerWheelEventArgs e) { base.OnPointerWheelChanged(e); ScrollTo(Y - e.Delta.Y * 60); e.Handled = true; }
        protected override void OnGotFocus(FocusChangedEventArgs e) { base.OnGotFocus(e); InvalidateVisual(); }
        protected override void OnLostFocus(FocusChangedEventArgs e) { base.OnLostFocus(e); InvalidateVisual(); }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) { return; }
            e.Handled = true;
            Focus(NavigationMethod.Pointer);
            if (_stops.IndexOf(At(e.GetPosition(this))) is not (>= 0 and var at)) { return; }
            _at = at;
            Name_();
            InvalidateVisual();
            _list.Opened?.Invoke(Selected!, false);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyModifiers != KeyModifiers.None) { return; }
            var page = Math.Max(1, (int)(Bounds.Height / Tall) - 1);
            switch (e.Key)
            {
                case Key.Down: Select(_at + 1); break;
                case Key.Up: Select(Math.Max(0, _at - 1)); break;
                case Key.PageDown: Select(_at + page); break;
                case Key.PageUp: Select(_at - page); break;
                case Key.Home: Select(0); break;
                case Key.End: Select(_stops.Count - 1); break;
                case Key.Enter or Key.Space when Selected is { } o: _list.Opened?.Invoke(o, true); break;
                default: return;
            }
            e.Handled = true;
        }

        protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);
        private sealed class Peer(Page owner) : ControlAutomationPeer(owner), IInvokeProvider
        {
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.List;
            public void Invoke() { if (owner.Selected is { } o) { owner._list.Opened?.Invoke(o, true); } }
        }
    }
}
