using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Aronia.DevTools;

/// <summary>
/// JSON to read, select and copy. Long lines wrap. Only the lines on the screen are laid out, so an entry with a book
/// in it opens as fast as an empty one.
/// </summary>
public sealed class CodeView : Panel
{
    private readonly Page _page = new();
    private readonly ScrollBar _bar = new() { Orientation = Orientation.Vertical, AllowAutoHide = false };
    private bool _syncing;

    public CodeView()
    {
        Children.AddRange([_page, _bar]);
        _bar.ValueChanged += (_, e) => { if (!_syncing) { _page.ScrollTo(e.NewValue); } };
        _page.Scrolled += () =>
        {
            _syncing = true;
            (_bar.ViewportSize, _bar.LargeChange, _bar.SmallChange, _bar.Maximum, _bar.Value, _bar.IsVisible) = (_page.Bounds.Height, _page.Bounds.Height, Page.Line, _page.Most, _page.Y, _page.Most > 0);
            _syncing = false;
        };
    }

    public string Text { get => _page.Text; set => _page.Set(value); }
    public string Selected => _page.Selected;
    public Control Surface => _page;
    public event Action<string>? Copied { add => _page.Copied += value; remove => _page.Copied -= value; }

    protected override Size ArrangeOverride(Size size)
    {
        _page.Arrange(new Rect(size));
        _bar.Arrange(new Rect(size.Width - 12, 0, 12, size.Height));
        return size;
    }

    private enum Ink : byte { Quiet, Key, Text, Number, Word }
    private readonly record struct Token(int From, int To, Ink Ink);
    private readonly record struct Piece(int From, int To, int Indent);

    private sealed class Page : Control
    {
        public const double Line = 18, Size = 12, Left = 16, Top = 8;
        private static readonly Typeface Face = new(Ui.Mono);
        private readonly List<Token> _tokens = [];
        private readonly List<Piece> _lines = [];
        private readonly Dictionary<(int From, int To), CellText> _texts = [];
        private double _wide, _letter;
        private int _from, _to;
        private bool _dragging;
        public string Text { get; private set; } = "";
        public double Y { get; private set; }
        public double Most => Math.Max(0, _lines.Count * Line + 2 * Top - Bounds.Height);
        public string Selected => Text[Math.Min(_from, _to)..Math.Max(_from, _to)];
        public event Action? Scrolled;
        public event Action<string>? Copied;

        public Page()
        {
            (Focusable, ClipToBounds, Cursor) = (true, true, new Cursor(StandardCursorType.Ibeam));
            AutomationProperties.SetName(this, "JSON");
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); Ui.Changed += InvalidateVisual; }
        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); Ui.Changed -= InvalidateVisual; Forget(); }
        private void Forget() { foreach (var t in _texts.Values) { t.Dispose(); } _texts.Clear(); }

        public void Set(string text)
        {
            if (text == Text) { return; }
            (Text, Y, _from, _to, _wide) = (text, 0, 0, 0, 0);
            Forget();
            Read();
            Wrap(Bounds.Width);
            ScrollTo(0);
        }

        /// <summary>Splits the text in what has a colour of its own. Text that isn't JSON is only plain.</summary>
        private void Read()
        {
            _tokens.Clear();
            for (var i = 0; i < Text.Length;)
            {
                var from = i;
                if (Text[i] == '"')
                {
                    for (i++; i < Text.Length && Text[i] != '"'; i++) { if (Text[i] == '\\') { i++; } }
                    i = Math.Min(i + 1, Text.Length);
                    _tokens.Add(new(from, i, i < Text.Length && Text[i] == ':' ? Ink.Key : Ink.Text));
                }
                else if (char.IsAsciiLetterOrDigit(Text[i]) || Text[i] == '-')
                {
                    while (i < Text.Length && (char.IsAsciiLetterOrDigit(Text[i]) || Text[i] is '-' or '+' or '.')) { i++; }
                    _tokens.Add(new(from, i, char.IsAsciiLetter(Text[from]) ? Ink.Word : Ink.Number));
                }
                else
                {
                    while (i < Text.Length && Text[i] != '"' && !char.IsAsciiLetterOrDigit(Text[i]) && Text[i] != '-') { i++; }
                    _tokens.Add(new(from, i, Ink.Quiet));
                }
            }
        }

        private void Wrap(double width)
        {
            if (width == _wide || width <= 0) { return; }
            _wide = width;
            if (_letter == 0) { using var m = new CellText("m", Face, Size, 100, Ui.Ink); _letter = m.Width; }
            var room = Math.Max(20, (int)((width - 2 * Left - 6) / _letter));
            _lines.Clear();
            for (var from = 0; from <= Text.Length;)
            {
                var end = Text.IndexOf('\n', from);
                if (end < 0) { end = Text.Length; }
                var stop = end > from && Text[end - 1] == '\r' ? end - 1 : end;
                var indent = 0;
                while (from + indent < stop && Text[from + indent] == ' ') { indent++; }
                // What goes on in the next line starts a little further in than its first line.
                indent = Math.Min(indent + 2, room / 2);
                var (at, columns) = (from, 0);
                var limit = room;
                var start = from;
                for (; at < stop; at++)
                {
                    var wide = Columns(Text[at]);
                    if (columns + wide > limit)
                    {
                        var cut = at;
                        var space = Text.LastIndexOf(' ', at - 1, Math.Min(24, at - start - 1));
                        if (space > start) { cut = space + 1; } else if (char.IsLowSurrogate(Text[at])) { cut--; }
                        _lines.Add(new(start, cut, start == from ? 0 : indent));
                        (start, at, columns, limit) = (cut, cut, 0, room - indent);
                        wide = at < stop ? Columns(Text[at]) : 0;
                    }
                    columns += wide;
                }
                _lines.Add(new(start, stop, start == from ? 0 : indent));
                from = end + 1;
            }
        }

        /// <summary>East Asian letters are two columns wide, and so is a pair of surrogates together.</summary>
        private static int Columns(char c) => c >= 0x1100 && !char.IsSurrogate(c) && c is <= '\u115F' or (>= '\u2E80' and <= '\uD7A3') or (>= '\uF900' and <= '\uFAFF') or (>= '\uFF00' and <= '\uFF60') ? 2 : 1;
        private int Span(int from, int to) { var n = 0; for (var i = from; i < to; i++) { n += Columns(Text[i]); } return n; }

        public void ScrollTo(double y) { Y = Math.Clamp(y, 0, Most); InvalidateVisual(); Scrolled?.Invoke(); }

        protected override Size ArrangeOverride(Size size)
        {
            var width = _wide;
            Wrap(size.Width);
            if (width != _wide) { Forget(); }
            Avalonia.Threading.Dispatcher.UIThread.Post(() => ScrollTo(Y));
            return size;
        }

        public override void Render(DrawingContext c)
        {
            c.FillRectangle(Ui.Raised, new Rect(Bounds.Size));
            if (_texts.Count > 1500) { Forget(); }
            var (low, high) = (Math.Min(_from, _to), Math.Max(_from, _to));
            var first = Math.Max(0, (int)((Y - Top) / Line));
            var token = 0;
            for (var i = first; i < _lines.Count; i++)
            {
                var y = Math.Round(Top + i * Line - Y);
                if (y > Bounds.Height) { break; }
                var line = _lines[i];
                if (low < high && low <= line.To && high > line.From)
                {
                    var a = Span(line.From, Math.Max(low, line.From));
                    var b = Span(line.From, Math.Min(high, line.To)) + (high > line.To ? 1 : 0);
                    if (b > a) { c.FillRectangle(Ui.Bar, new Rect(Left + (line.Indent + a) * _letter, y, (b - a) * _letter, Line)); }
                }
                if (i == first) { token = Find(line.From); }
                for (; token < _tokens.Count && _tokens[token].From < line.To; token++)
                {
                    var t = _tokens[token];
                    var (from, to) = (Math.Max(t.From, line.From), Math.Min(t.To, line.To));
                    while (from < to && Text[from] == ' ') { from++; }
                    if (from < to)
                    {
                        var ink = t.Ink switch { Ink.Text => Ui.Good, Ink.Number => Ui.Warn, Ink.Word => Ui.Accent, Ink.Key => Ui.Ink, _ => Ui.Ink3 };
                        if (!_texts.TryGetValue((from, to), out var text)) { _texts[(from, to)] = text = new CellText(Text[from..to].TrimEnd('\n', '\r'), Face, Size, 100_000, ink); }
                        text.Draw(c, ink, new Point(Left + (line.Indent + Span(line.From, from)) * _letter, y + 1));
                    }
                    if (t.To > line.To) { break; }
                }
            }
            if (IsFocused) { c.DrawRectangle(null, new Pen(Ui.Accent, 2), new Rect(Bounds.Size).Deflate(1)); }
        }

        private int Find(int offset)
        {
            var (low, high) = (0, _tokens.Count);
            while (low < high) { var mid = (low + high) / 2; if (_tokens[mid].To <= offset) { low = mid + 1; } else { high = mid; } }
            return low;
        }

        private int OffsetAt(Point p)
        {
            if (_lines.Count == 0) { return 0; }
            var line = _lines[Math.Clamp((int)((p.Y + Y - Top) / Line), 0, _lines.Count - 1)];
            var column = (p.X - Left) / _letter - line.Indent;
            var at = line.From;
            for (var x = 0.0; at < line.To && x + Columns(Text[at]) / 2.0 <= column; at++) { x += Columns(Text[at]); }
            return at;
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            Focus();
            var at = OffsetAt(e.GetPosition(this));
            if (e.ClickCount == 2 && Find(at) is var t && t < _tokens.Count)
            {
                // The text of a value, without its quotes.
                var quotes = _tokens[t].Ink is Ink.Text or Ink.Key ? 1 : 0;
                (_from, _to) = (_tokens[t].From + quotes, Math.Max(_tokens[t].From + quotes, _tokens[t].To - quotes));
            }
            else
            {
                if (!e.KeyModifiers.HasFlag(KeyModifiers.Shift)) { _from = at; }
                (_to, _dragging) = (at, true);
                e.Pointer.Capture(this);
            }
            e.Handled = true;
            InvalidateVisual();
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (!_dragging) { return; }
            var p = e.GetPosition(this);
            _to = OffsetAt(p);
            if (p.Y < 0) { ScrollTo(Y - Line); } else if (p.Y > Bounds.Height) { ScrollTo(Y + Line); }
            InvalidateVisual();
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e) { base.OnPointerReleased(e); _dragging = false; }
        protected override void OnPointerWheelChanged(PointerWheelEventArgs e) { base.OnPointerWheelChanged(e); ScrollTo(Y - e.Delta.Y * 3 * Line); e.Handled = true; }
        protected override void OnGotFocus(FocusChangedEventArgs e) { base.OnGotFocus(e); InvalidateVisual(); }
        protected override void OnLostFocus(FocusChangedEventArgs e) { base.OnLostFocus(e); InvalidateVisual(); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            var command = e.KeyModifiers.HasFlag(Ui.Command);
            if (e.KeyModifiers.HasFlag(KeyModifiers.Alt)) { return; }
            e.Handled = true;
            switch (e.Key)
            {
                case Key.A when command: (_from, _to) = (0, Text.Length); InvalidateVisual(); break;
                case Key.C when command: Copied?.Invoke(_from == _to ? Text : Selected); break;
                case Key.Down: ScrollTo(Y + Line); break;
                case Key.Up: ScrollTo(Y - Line); break;
                case Key.PageDown or Key.Space: ScrollTo(Y + Bounds.Height - 2 * Line); break;
                case Key.PageUp: ScrollTo(Y - Bounds.Height + 2 * Line); break;
                case Key.Home: ScrollTo(0); break;
                case Key.End: ScrollTo(Most); break;
                default: e.Handled = false; break;
            }
        }

        protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);
        private sealed class Peer(Page owner) : ControlAutomationPeer(owner), IValueProvider
        {
            public bool IsReadOnly => true;
            public string? Value => owner.Text;
            public void SetValue(string? value) { }
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Document;
        }
    }
}
