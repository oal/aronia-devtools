using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>Which lines of the log are shown.</summary>
public enum LogFilter { Everything, Problems, Dev, Host, Web }

/// <summary>
/// The project's log: the lines on the screen, what is shown of them, and finding in them. The text comes from programs that aren't trusted, so it is
/// only drawn, and nothing in it can be clicked.
/// </summary>
public sealed class LogView : UserPanel
{
    /// <summary>With less room than this, the filters are one button with a menu.</summary>
    private const double Wide = 800;
    /// <summary>How high the line about what was dropped is.</summary>
    private const double Strip = 25;
    private static readonly (LogFilter Filter, string Name)[] Filters =
        [(LogFilter.Everything, "Everything"), (LogFilter.Problems, "Warnings and errors"), (LogFilter.Dev, "aronia dev"), (LogFilter.Host, "Host"), (LogFilter.Web, "Front end")];

    private readonly Action<string> _say;
    private readonly LogPage _page = new();
    private readonly ScrollBar _down = new() { Orientation = Orientation.Vertical, AllowAutoHide = false }, _across = new() { Orientation = Orientation.Horizontal, AllowAutoHide = false };
    private readonly TextBlock _dropped = Ui.Text("", 12.5, Ui.Ink2), _none = Ui.Text("", 14, Ui.Ink3, wrap: true), _new = Ui.Text("", 13, Ui.OnAccent, FontWeight.Medium), _found = Ui.Text("", 12.5, Ui.Ink3), _one = Ui.Text("", 13, Ui.SoftInk, FontWeight.SemiBold);
    private readonly Border _top;
    private readonly Tap _latest, _folded;
    private readonly StackPanel _all = Ui.Across(2);
    private readonly TextBox _box;
    private CancellationTokenSource _finding = new();
    private ILog? _log;
    private bool _syncing;
    private int _told;

    /// <summary>The filters and the search, which the place puts above the log.</summary>
    public Control Tools { get; }
    public LogPage Page => _page;
    public TextBox Box => _box;
    public string Found => _found.Text ?? "";
    /// <summary>Whether a search is on its way.</summary>
    public bool Finding { get; private set; }
    public string? Dropped => _top.IsVisible ? _dropped.Text : null;
    public string? Empty => _none.IsVisible ? _none.Text : null;

    /// <param name="copy">Gets a text to copy, and what it is.</param>
    public LogView(Action<string, string> copy, Action<string> say, Action<Control, IEnumerable<Menu.Item>> menu)
    {
        _say = say;
        foreach (var (filter, name) in Filters)
        {
            var tap = new Tap(Ui.Text(name, 13), () => Filter(filter), $"Show: {name}", new(8, 3));
            AutomationProperties.SetControlTypeOverride(tap, AutomationControlType.RadioButton);
            _all.Children.Add(tap);
        }
        _folded = new(Ui.Across(5, _one, Ui.Icon("M4,6 L8,10.5 L12,6", Ui.SoftInk, 12)), () => menu(_folded!, Filters.Select(f => new Menu.Item(f.Name, () => Filter(f.Filter), f.Filter == _page.Filter))), "Show", new(8, 3)) { On = true, IsVisible = false };
        _box = Ui.Input("Find in the log", "Find in the log", mono: false);
        _box.MinWidth = 110;
        _box.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) { _page.Mark(_box.Text ?? ""); _ = FindAsync(up: false, typed: true); } };
        _box.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift) { e.Handled = true; Next(up: e.KeyModifiers == KeyModifiers.Shift); }
            else if (e.Key == Key.Escape) { e.Handled = true; _box.Text = ""; _page.Focus(NavigationMethod.Directional); }
            else if (e.Key == Key.Down && e.KeyModifiers == KeyModifiers.None) { e.Handled = true; _page.Focus(NavigationMethod.Directional); }
        }, RoutingStrategies.Tunnel);
        AutomationProperties.SetLiveSetting(_found, AutomationLiveSetting.Polite);
        var field = new Border { Child = Ui.Cells("Auto,*", "Auto", Ui.Icon(Ui.Search, Ui.Ink3, 14).At(), _box.Margin(6).At(1)), BorderBrush = Ui.LineStrong, BorderThickness = new(1), CornerRadius = new(4), Padding = new(7, 0) };
        _box.GotFocus += (_, _) => field.BorderBrush = Ui.Accent;
        _box.LostFocus += (_, _) => field.BorderBrush = Ui.LineStrong;
        var tools = Ui.Cells("Auto,*,2*,Auto,Auto", "Auto", new Panel { Children = { _all, _folded }, VerticalAlignment = VerticalAlignment.Center }.At(), field.Margin(12).At(2), _found.Margin(8).At(3),
            Ui.Across(0, Ui.IconButton("M4,10 L8,5.5 L12,10", "The match before", () => Next(up: true), "Shift+F3"), Ui.IconButton("M4,6 L8,10.5 L12,6", "The next match", () => Next(up: false), "F3")).Margin(6).At(4));
        tools.ColumnDefinitions[2].MaxWidth = 320;
        Tools = tools;
        Tools.SizeChanged += (_, e) => (_all.IsVisible, _folded.IsVisible) = (e.NewSize.Width >= Wide, e.NewSize.Width < Wide);

        _top = Ui.Box(_dropped, Ui.Raised, new(14, 3), new(0, 0, 0, 1));
        (_top.Height, _top.IsVisible) = (Strip, false);
        _latest = new(_new, () => { _page.Follow(); _page.Focus(); }, "New lines", new(12, 5), 14) { Rest = Ui.Accent, Over = Ui.SoftInk, IsVisible = false, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom };
        _latest.Margin = new(0, 0, 0, 20);
        (_none.HorizontalAlignment, _none.VerticalAlignment, _none.IsHitTestVisible) = (HorizontalAlignment.Center, VerticalAlignment.Center, false);
        Content = Ui.Cells("*,Auto", "Auto,*,Auto", _top.At(columnSpan: 2), _page.At(0, 1), _none.Margin(24).At(0, 1), _latest.At(0, 1), _down.At(1, 1), _across.At(0, 2));
        _down.ValueChanged += (_, e) => { if (!_syncing) { _page.ScrollTo(e.NewValue); } };
        _across.ValueChanged += (_, e) => { if (!_syncing) { _page.Aside(e.NewValue); } };
        _page.Laid += Sync;
        _page.Copied += (text, what) => { if (text.Length > 0) { copy(text, what); } else { _say(what); } };
        Filter(LogFilter.Everything);
    }

    /// <summary>Shows another log, from its end.</summary>
    public void Show(ILog log)
    {
        if (_log is { } old) { old.Changed -= OnChanged; }
        _finding.Cancel();
        (_log, _box.Text, _found.Text) = (log, "", "");
        log.Changed += OnChanged;
        _page.Show(log);
        Filter(LogFilter.Everything);
    }

    // On any thread, and often. One look at the log is enough for all that came before it.
    private void OnChanged() { if (Interlocked.Exchange(ref _told, 1) == 0) { Dispatcher.UIThread.Post(Refresh, DispatcherPriority.Input); } }

    /// <summary>Looks at the log again. While nobody sees it, that waits until the place is shown.</summary>
    public void Refresh()
    {
        Interlocked.Exchange(ref _told, 0);
        if (IsEffectivelyVisible) { _page.Refresh(); }
    }

    public void Filter(LogFilter filter)
    {
        for (var i = 0; i < Filters.Length; i++)
        {
            var (tap, on) = ((Tap)_all.Children[i], Filters[i].Filter == filter);
            tap.On = on;
            ((TextBlock)tap.Child!).Foreground = on ? Ui.SoftInk : Ui.Ink2;
            AutomationProperties.SetItemStatus(tap, on ? "selected" : "");
            if (on) { _one.Text = Filters[i].Name; AutomationProperties.SetName(_folded, $"Show: {Filters[i].Name}"); }
        }
        _page.Choose(filter);
    }

    /// <summary>Goes to a line, and shows every line when the filter hides it.</summary>
    public void GoTo(LogLine line)
    {
        if (!LogIndex.Fits(line, _page.Filter)) { Filter(LogFilter.Everything); }
        if (_log is { } log && line.Number < log.First) { _say("That line is no longer kept"); return; }
        _page.GoTo(line.Number);
    }

    private void Sync()
    {
        _syncing = true;
        (_down.ViewportSize, _down.LargeChange, _down.SmallChange, _down.Maximum, _down.Value, _down.IsVisible) = (_page.Bounds.Height, _page.Bounds.Height, LogPage.Line, _page.MostY, _page.Y, _page.MostY > 0);
        (_across.ViewportSize, _across.LargeChange, _across.SmallChange, _across.Maximum, _across.Value, _across.IsVisible) = (_page.Room, _page.Room, 40, _page.MostX, _page.X, _page.MostX > 0);
        _syncing = false;
        if (_top.IsVisible != _page.First > 0)
        {
            _top.IsVisible = _page.First > 0;
            // The page starts lower now, and what is read on it stays where it is.
            if (_top.IsVisible) { _page.Shift(Strip); }
        }
        if (_page.First > 0) { _dropped.Text = _page.First == 1 ? "The first line is no longer kept" : $"The first {_page.First:N0} lines are no longer kept"; }
        var fresh = _page.Fresh;
        _latest.IsVisible = fresh > 0;
        if (fresh > 0) { _new.Text = fresh == 1 ? "1 new line" : $"{fresh:N0} new lines"; AutomationProperties.SetName(_latest, _new.Text); }
        _none.IsVisible = _page.Count == 0;
        _none.Text = _page.End == 0 ? "The log is empty until the project starts from here." : !_page.Whole ? "Reading the log" : _page.Filter switch
        {
            LogFilter.Problems => "No line that is kept is a warning or an error.",
            LogFilter.Dev => "No line that is kept is from aronia dev itself.",
            LogFilter.Host => "No line that is kept is from the host.",
            _ => "No line that is kept is from the front end.",
        };
    }

    // Finding.

    public void FocusBox() { _box.Focus(NavigationMethod.Tab); _box.SelectAll(); }
    public void Next(bool up) { if (string.IsNullOrEmpty(_box.Text)) { FocusBox(); } else { _ = FindAsync(up, typed: false); } }

    private async Task FindAsync(bool up, bool typed)
    {
        _finding.Cancel();
        var mine = _finding = new();
        var (ct, text, filter) = (mine.Token, _box.Text ?? "", _page.Filter);
        if (_log is not { } log || text.Length == 0) { (_found.Text, Finding) = ("", false); return; }
        Finding = true;
        var from = _page.Current is { } at ? typed ? at : up ? at - 1 : at + 1 : up ? _page.LastShown : _page.FirstShown;
        try
        {
            var (hit, around) = await Task.Run(() =>
            {
                if (Search(log, text, filter, from, up, ct) is { } near) { return ((LogLine?)near, false); }
                return (Search(log, text, filter, up ? long.MaxValue : 0, up, ct), true);
            }, ct);
            if (mine != _finding) { return; }
            Finding = false;
            _found.Text = hit is null ? "Not found" : !around || typed ? "" : up ? "From the end" : "From the top";
            if (hit is { } line) { _page.GoTo(line.Number, text); } else { _page.Leave(); }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>The next line that has the text and that the filter shows. The log itself knows only the tone.</summary>
    private static LogLine? Search(ILog log, string text, LogFilter filter, long from, bool up, CancellationToken ct)
    {
        var line = new LogLine[1];
        while (log.Find(text, filter == LogFilter.Problems ? LogTone.Warning : LogTone.Plain, from, up, ct) is { } at)
        {
            if (log.Read(at, line) == 1 && line[0].Number == at && LogIndex.Fits(line[0], filter)) { return line[0]; }
            if (up && at == 0) { return null; }
            from = up ? at - 1 : at + 1;
        }
        return null;
    }
}

/// <summary>The numbers of the lines that a filter shows, and never their text. It is read off the UI thread, a part at a time.</summary>
internal sealed class LogIndex(ILog log, LogFilter filter, Action changed)
{
    private const int Part = 8192;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<long> _numbers = [];
    private int _skip;
    private long _next;
    private bool _busy, _again;

    public int Count => _numbers.Count - _skip;
    public long this[int row] => _numbers[_skip + row];
    /// <summary>Whether it has been through all of the log once.</summary>
    public bool Whole { get; private set; }

    public static bool Fits(LogLine line, LogFilter filter) => filter switch
    {
        LogFilter.Problems => line.Tone >= LogTone.Warning, LogFilter.Dev => line.Source is null, LogFilter.Host => line.Source == "host", LogFilter.Web => line.Source == "web", _ => true,
    };

    /// <summary>The first row whose line has at least this number.</summary>
    public int RowOf(long number)
    {
        var at = _numbers.BinarySearch(_skip, Count, number, null);
        return (at < 0 ? ~at : at) - _skip;
    }

    public void Stop() => _stop.Cancel();

    /// <summary>Forgets what was dropped, and reads what is new.</summary>
    public async void Refresh()
    {
        _skip += RowOf(log.First);
        if (_skip > 4096) { _numbers.RemoveRange(0, _skip); _skip = 0; }
        if (_busy) { _again = true; return; }
        _busy = true;
        try
        {
            do
            {
                _again = false;
                var from = _next;
                var (found, next, end) = await Task.Run(() => Read(from), _stop.Token);
                if (_stop.IsCancellationRequested) { return; }
                _numbers.AddRange(found);
                (_next, _again, Whole) = (next, _again || !end, Whole || end);
                changed();
            }
            while (_again);
        }
        catch (OperationCanceledException) { }
        finally { _busy = false; }
    }

    private (List<long> Found, long Next, bool End) Read(long from)
    {
        var (found, lines) = (new List<long>(), new LogLine[256]);
        for (var read = 0; read < Part; read += lines.Length)
        {
            _stop.Token.ThrowIfCancellationRequested();
            var end = log.End;
            var count = log.Read(from, lines);
            for (var i = 0; i < count; i++)
            {
                if (Fits(lines[i], filter)) { found.Add(lines[i].Number); }
                // The last line may not have ended yet, and what it is may still change.
                else if (lines[i].Number >= end - 1) { return (found, lines[i].Number, true); }
                from = lines[i].Number + 1;
            }
            if (count < lines.Length) { return (found, from, true); }
        }
        return (found, from, false);
    }
}

/// <summary>
/// The lines on the screen. All have one height and none wraps, so the place in the log is a number. It is kept as the line at the top, which then
/// stays where it is while lines come at the end and go at the start.
/// </summary>
public sealed class LogPage : Control
{
    public const double Line = 18;
    private const double Size = 12, Gutter = 58, Pad = 10;
    private static readonly Typeface Face = new(Ui.Mono);
    // Which of the letters that need no shaping the font has.
    private static readonly bool[] Plain = PlainLetters();

    /// <summary>A stretch of a line that is drawn in one go. Its letters are made when it comes on the screen.</summary>
    private sealed class Piece(int from, int to, double x) : IDisposable
    {
        public int From => from;
        public int To => to;
        public double X => x;
        public double Width { get; set; }
        /// <summary>Emoji and other scripts have widths of their own.</summary>
        public bool Shaped { get; init; }
        public CellText? Text { get; set; }
        public void Dispose() { Text?.Dispose(); Text = null; }
    }

    private sealed class Row(LogLine line, List<Piece> pieces, double width)
    {
        public LogLine Line => line;
        public List<Piece> Pieces => pieces;
        public double Width => width;
        /// <summary>It was the last line, which may still grow.</summary>
        public bool Open { get; set; }
    }

    private readonly record struct Spot(long Number, int At) : IComparable<Spot>
    {
        public int CompareTo(Spot other) => Number != other.Number ? Number.CompareTo(other.Number) : At.CompareTo(other.At);
    }

    private readonly Dictionary<long, Row> _rows = [];
    private readonly List<Row> _shown = [];
    private readonly Dictionary<string, CellText> _labels = [];
    private readonly LogLine[] _one = new LogLine[1];
    private ILog? _log;
    private LogIndex? _index;
    private double _letter, _wide, _into, _late;
    private long _top, _seen;
    private string _marked = "";
    private Spot? _from, _to;
    private bool _dragging;

    public LogFilter Filter { get; private set; }
    /// <summary>The log's limits when it was looked at last. The lines on the screen are of that moment.</summary>
    public long First { get; private set; }
    public long End { get; private set; }
    /// <summary>How many lines there are to scroll through, with the filter.</summary>
    public long Count => _index?.Count ?? End - First;
    public bool Whole => _index?.Whole ?? true;
    public double X { get; private set; }
    public double Y { get; private set; }
    public double MostY => Math.Max(0, Count * Line - Bounds.Height);
    public double MostX => Math.Max(0, _wide - Room);
    public double Room => Math.Max(0, Bounds.Width - Gutter);
    /// <summary>Whether it stays at the end while lines come.</summary>
    public bool Follows { get; private set; } = true;
    /// <summary>How many lines came since the person left the end.</summary>
    public long Fresh => Follows ? 0 : Math.Max(0, Count - RowOf(_seen));
    /// <summary>The line that was gone to last.</summary>
    public long? Current { get; private set; }
    public long FirstShown => _shown.Count > 0 ? _shown[0].Line.Number : First;
    public long LastShown => _shown.Count > 0 ? _shown[^1].Line.Number : Math.Max(0, End - 1);
    public IEnumerable<string> Shown => _shown.Select(r => r.Line.Text);
    /// <summary>How long it took to read the lines of the last picture and to draw it.</summary>
    public double LastFrameMs { get; private set; }
    public int Draws { get; private set; }
    /// <summary>Where a line is on the page, or null when it isn't on the screen.</summary>
    public double? PlaceOf(long number) => _shown.Any(r => r.Line.Number == number) ? RowOf(number) * Line - Y : null;

    /// <summary>What is on the screen, and how far it goes, is worked out again.</summary>
    public event Action? Laid;
    /// <summary>A text to copy and what it is. With no text, why there is none.</summary>
    public event Action<string, string>? Copied;

    public LogPage()
    {
        (Focusable, ClipToBounds, Cursor) = (true, true, new Cursor(StandardCursorType.Ibeam));
        AutomationProperties.SetName(this, "Log");
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); Ui.Changed += Again; Refresh(); }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); Ui.Changed -= Again; Forget(); }
    // Shaped text keeps its ink.
    private void Again() { Forget(); Lay(); }
    private void Forget()
    {
        foreach (var piece in _rows.Values.SelectMany(r => r.Pieces)) { piece.Dispose(); }
        foreach (var label in _labels.Values) { label.Dispose(); }
        _rows.Clear();
        _shown.Clear();
        _labels.Clear();
    }

    // What is shown.

    public void Show(ILog log)
    {
        Forget();
        (_log, _wide, X, _from, _to, Current, _top, _into, _seen, _marked) = (log, 0, 0, null, null, null, 0, 0, 0, "");
        Follows = true;
        Choose(LogFilter.Everything);
    }

    public void Choose(LogFilter filter)
    {
        _index?.Stop();
        Filter = filter;
        _index = _log is null || filter == LogFilter.Everything ? null : new(_log, filter, () => { if (_index is not null) { Lay(); } });
        Refresh();
    }

    public void Refresh()
    {
        if (_log is null) { return; }
        (First, End) = (_log.First, _log.End);
        _index?.Refresh();
        Lay();
    }

    private long NumberAt(long row) => _index is null ? First + row : _index[(int)row];
    private long RowOf(long number) => _index is null ? Math.Clamp(number - First, 0, End - First) : _index.RowOf(number);

    /// <summary>Works out which lines are on the screen, and reads those that weren't there before.</summary>
    private void Lay()
    {
        if (Bounds.Height <= 0 || _log is null) { return; }
        var watch = Stopwatch.StartNew();
        if (Follows || Count == 0) { Y = MostY; }
        else
        {
            var row = RowOf(_top);
            // The line at the top is itself gone.
            if (row < Count && NumberAt(row) != _top) { (_top, _into) = (NumberAt(row), 0); }
            Y = Math.Clamp(row * Line + _into, 0, MostY);
        }
        _shown.Clear();
        for (var row = (long)(Y / Line); row < Count && row * Line < Y + Bounds.Height; row++) { if (RowFor(NumberAt(row)) is { } shown) { _shown.Add(shown); } }
        if (_rows.Count > 600)
        {
            var keep = _shown.Select(r => r.Line.Number).ToHashSet();
            foreach (var (number, row) in _rows.Where(r => !keep.Contains(r.Key)).ToList()) { row.Pieces.ForEach(p => p.Dispose()); _rows.Remove(number); }
        }
        // It only grows, or the bar would jump while lines go by.
        foreach (var row in _shown) { _wide = Math.Max(_wide, row.Width + 2 * Pad); }
        X = Math.Clamp(X, 0, MostX);
        _late = watch.Elapsed.TotalMilliseconds;
        InvalidateVisual();
        Laid?.Invoke();
    }

    private Row? RowFor(long number)
    {
        if (_rows.TryGetValue(number, out var known) && !known.Open) { return known; }
        if (_log!.Read(number, _one) == 0 || _one[0].Number != number) { return known; }
        if (known is not null && known.Line == _one[0]) { known.Open = number >= End - 1; return known; }
        known?.Pieces.ForEach(p => p.Dispose());
        var (pieces, width) = Split(_one[0]);
        return _rows[number] = new(_one[0], pieces, width) { Open = number >= End - 1 };
    }

    protected override Size ArrangeOverride(Size size)
    {
        // The bars are laid out with this, so they are told after it.
        Dispatcher.UIThread.Post(Lay, DispatcherPriority.Loaded);
        return base.ArrangeOverride(size);
    }

    // Letters.

    private static bool[] PlainLetters()
    {
        var (map, plain) = (Face.GlyphTypeface.CharacterToGlyphMap, new bool[0x300]);
        for (var c = 0x20; c < plain.Length; c++) { plain[c] = c is < 0x7F or > 0x9F and not 0xAD && map.TryGetGlyph(c, out var glyph) && glyph != 0; }
        return plain;
    }

    private static bool Joins(char c) => c == '\u200D' || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.SpacingCombiningMark;
    private static IBrush InkOf(LogTone tone) => tone switch { LogTone.Error => Ui.Bad, LogTone.Warning => Ui.Warn, _ => Ui.Ink };

    /// <summary>Splits a line in stretches of even letters and what has to be shaped. What is shaped takes whole columns, as in a terminal.</summary>
    private (List<Piece>, double) Split(LogLine line)
    {
        if (_letter == 0) { using var m = new CellText("mmmmmmmmmm", Face, Size, 1000, Ui.Ink); _letter = m.Width / 10; }
        var (text, pieces, x) = (line.Text, new List<Piece>(), 0.0);
        bool Even(int i) => text[i] < Plain.Length && Plain[text[i]] && (i + 1 == text.Length || !Joins(text[i + 1]));
        for (var i = 0; i < text.Length;)
        {
            var from = i;
            Piece piece;
            if (text[i] == '\t')
            {
                // To the next stop of eight letters.
                i++;
                piece = new(from, i, x) { Width = (8 - (int)Math.Round(x / _letter) % 8) * _letter };
            }
            else if (Even(i))
            {
                while (i < text.Length && i - from < 200 && Even(i)) { i++; }
                piece = new(from, i, x) { Width = (i - from) * _letter };
            }
            else
            {
                for (i++; i < text.Length && text[i] != '\t' && (!Even(i) || text[i - 1] == '\u200D') && (i - from < 200 || Joins(text[i]) || char.IsLowSurrogate(text[i]) || text[i - 1] == '\u200D'); i++) { }
                var shaped = new CellText(text[from..i], Face, Size, 100_000, InkOf(line.Tone));
                piece = new(from, i, x) { Shaped = true, Text = shaped, Width = Math.Max(1, Math.Ceiling(shaped.Width / _letter - .2)) * _letter };
            }
            pieces.Add(piece);
            x += piece.Width;
        }
        return (pieces, x);
    }

    /// <summary>Where a letter of the line starts, from the start of its text.</summary>
    private double XOf(Row row, int at)
    {
        if (row.Pieces.Find(p => at < p.To) is not { } piece) { return row.Width; }
        var into = at - piece.From;
        return into <= 0 ? piece.X : !piece.Shaped ? piece.X + into * _letter : piece.X + (piece.Text?.Range(0, into)?.Width ?? 0);
    }

    private int AtX(Row row, double x)
    {
        if (row.Pieces.Find(p => x < p.X + p.Width) is not { } piece) { return row.Line.Text.Length; }
        if (!piece.Shaped) { return piece.To - piece.From == 1 && piece.Width > _letter ? x < piece.X + piece.Width / 2 ? piece.From : piece.To : Math.Clamp(piece.From + (int)Math.Round((x - piece.X) / _letter), piece.From, piece.To); }
        // Never into the middle of an emoji or an accented letter.
        var text = row.Line.Text.AsSpan(piece.From, piece.To - piece.From);
        for (var at = 0; at < text.Length;)
        {
            var next = at + StringInfo.GetNextTextElementLength(text[at..]);
            var (left, right) = (XOf(row, piece.From + at), next < text.Length ? XOf(row, piece.From + next) : piece.X + piece.Width);
            if (x < (left + right) / 2) { return piece.From + at; }
            at = next;
        }
        return piece.To;
    }

    // Drawing.

    public override void Render(DrawingContext c)
    {
        var watch = Stopwatch.StartNew();
        Draws++;
        c.FillRectangle(Ui.Surface, new Rect(Bounds.Size));
        var (low, high) = Chosen();
        var y = Math.Round(_shown.Count > 0 ? RowOf(_shown[0].Line.Number) * Line - Y : 0);
        c.FillRectangle(Ui.Raised, new Rect(0, 0, Gutter - 6, Bounds.Height));
        for (var i = 0; i < _shown.Count; i++, y += Line)
        {
            var (row, line) = (_shown[i], _shown[i].Line);
            if (line.Number == Current) { c.FillRectangle(Ui.Soft, new Rect(0, y, Bounds.Width, Line)); }
            Label(c, line.Source ?? "dev", line.Source is null ? Ui.Accent : Ui.Ink3, new(8, y + 1));
            // A sign beside the colour, for those who don't see it.
            if (line.Tone != LogTone.Plain) { Label(c, line.Tone == LogTone.Error ? "×" : "!", InkOf(line.Tone), new(42, y + 1)); }
            using var clip = c.PushClip(new Rect(Gutter - 4, y, Bounds.Width - Gutter + 4, Line));
            var left = Gutter - X;
            if (low is { } a && high is { } b && line.Number >= a.Number && line.Number <= b.Number)
            {
                var (from, to) = (line.Number == a.Number ? XOf(row, a.At) : 0, line.Number == b.Number ? XOf(row, b.At) : row.Width + _letter);
                if (to > from) { c.FillRectangle(Ui.Bar, new Rect(left + from, y, to - from, Line)); }
            }
            if (_marked.Length > 0)
            {
                for (int at = line.Text.IndexOf(_marked, StringComparison.OrdinalIgnoreCase), n = 0; at >= 0 && n < 50; at = line.Text.IndexOf(_marked, at + _marked.Length, StringComparison.OrdinalIgnoreCase), n++)
                {
                    c.FillRectangle(Ui.Match, new Rect(left + XOf(row, at), y + 1, Math.Max(2, XOf(row, at + _marked.Length) - XOf(row, at)), Line - 2));
                }
            }
            foreach (var piece in row.Pieces)
            {
                if (left + piece.X > Bounds.Width) { break; }
                if (left + piece.X + piece.Width < Gutter - 4 || line.Text[piece.From] == '\t') { continue; }
                piece.Text ??= new CellText(line.Text[piece.From..piece.To], Face, Size, 100_000, InkOf(line.Tone));
                piece.Text.Draw(c, InkOf(line.Tone), new(left + piece.X, piece.Shaped ? y + Math.Round((Line - piece.Text.Height) / 2) : y + 1));
            }
            if (line.Cut) { Label(c, "… the rest isn't kept", Ui.Ink3, new(left + row.Width + _letter, y + 1)); }
        }
        if (IsFocused) { c.DrawRectangle(null, new Pen(Ui.Accent, 2), new Rect(Bounds.Size).Deflate(1)); }
        LastFrameMs = _late + watch.Elapsed.TotalMilliseconds;
        _late = 0;
    }

    private void Label(DrawingContext c, string text, IBrush ink, Point at)
    {
        if (!_labels.TryGetValue(text, out var label)) { _labels[text] = label = new CellText(text, Face, Size, 1000, ink); }
        label.Draw(c, ink, at);
    }

    // Scrolling.

    /// <summary>As a person scrolls. At the end it follows the log again.</summary>
    public void ScrollTo(double y)
    {
        y = Math.Clamp(y, 0, MostY);
        Stand(y);
        Follows = y >= MostY - .5;
        Lay();
    }

    /// <summary>The page itself was moved down, so its lines go up as much.</summary>
    public void Shift(double by) { if (!Follows) { Stand(Math.Clamp(Y + by, 0, MostY)); Lay(); } }

    /// <summary>Remembers the line at the top.</summary>
    private void Stand(double y)
    {
        if (Count == 0) { return; }
        if (Follows) { _seen = End; }
        var row = Math.Clamp((long)(y / Line), 0, Count - 1);
        (Follows, _top, _into) = (false, NumberAt(row), y - row * Line);
    }

    public void Aside(double x) { X = Math.Clamp(x, 0, MostX); InvalidateVisual(); Laid?.Invoke(); }
    public void Follow() { Follows = true; Lay(); }

    /// <summary>Goes to a line and stays there, also when it is the last.</summary>
    /// <param name="text">What was found in it, to scroll sideways to.</param>
    public void GoTo(long number, string? text = null)
    {
        Current = number;
        if (_log is not null) { (First, End) = (_log.First, _log.End); }
        var y = RowOf(number) * Line;
        if (Follows || y < Y || y + Line > Y + Bounds.Height) { Stand(Math.Clamp(y - Math.Floor(Bounds.Height / 3 / Line) * Line, 0, MostY)); }
        Lay();
        if (_shown.Find(r => r.Line.Number == number) is { } row && !string.IsNullOrEmpty(text) && row.Line.Text.IndexOf(text, StringComparison.OrdinalIgnoreCase) is >= 0 and var at)
        {
            var (from, to) = (XOf(row, at), XOf(row, at + text.Length));
            if (from < X || to > X + Room - Pad) { Aside(to < Room - Pad ? 0 : from - Room / 3); }
        }
        else if (text is null) { Aside(0); }
    }

    /// <summary>No line is gone to any more.</summary>
    public void Leave() { Current = null; InvalidateVisual(); }
    /// <summary>Marks a text wherever it is on the screen.</summary>
    public void Mark(string text) { _marked = text; if (text.Length == 0) { Current = null; } InvalidateVisual(); }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var aside = e.Delta.X != 0 ? e.Delta.X : e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? e.Delta.Y : 0;
        if (aside != 0) { Aside(X - aside * 60); } else { ScrollTo(Y - e.Delta.Y * 3 * Line); }
        e.Handled = true;
    }

    // Selecting.

    private (Spot? Low, Spot? High) Chosen() => _from is { } a && _to is { } b && a != b ? a.CompareTo(b) < 0 ? (a, b) : (b, a) : (null, null);
    public bool HasSelection => Chosen().Low is not null;

    private Spot? SpotAt(Point p)
    {
        if (Count == 0) { return null; }
        var number = NumberAt(Math.Clamp((long)Math.Floor((p.Y + Y) / Line), 0, Count - 1));
        return RowFor(number) is { } row ? new(number, AtX(row, p.X - Gutter + X)) : null;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || SpotAt(e.GetPosition(this)) is not { } at) { return; }
        e.Handled = true;
        // A click means reading here, so the lines stop going by.
        if (Follows && MostY > 0) { Stand(Y); }
        var text = RowFor(at.Number)?.Line.Text ?? "";
        if (e.ClickCount >= 3) { (_from, _to) = (at with { At = 0 }, at with { At = text.Length }); }
        else if (e.ClickCount == 2)
        {
            var (from, to) = (at.At, at.At);
            while (from > 0 && !char.IsWhiteSpace(text[from - 1])) { from--; }
            while (to < text.Length && !char.IsWhiteSpace(text[to])) { to++; }
            (_from, _to) = (at with { At = from }, at with { At = to });
        }
        else
        {
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Shift) || _from is null) { _from = at; }
            (_to, _dragging) = (at, true);
            e.Pointer.Capture(this);
        }
        Lay();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragging) { return; }
        var p = e.GetPosition(this);
        if (p.Y < 0) { ScrollTo(Y - Line); } else if (p.Y > Bounds.Height) { ScrollTo(Y + Line); }
        if (p.X < Gutter && X > 0) { Aside(X - 20); } else if (p.X > Bounds.Width) { Aside(X + 20); }
        _to = SpotAt(new(p.X, Math.Clamp(p.Y, 0, Bounds.Height - 1))) ?? _to;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e) { base.OnPointerReleased(e); _dragging = false; }
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) { base.OnPointerCaptureLost(e); _dragging = false; }
    protected override void OnGotFocus(FocusChangedEventArgs e) { base.OnGotFocus(e); InvalidateVisual(); }
    protected override void OnLostFocus(FocusChangedEventArgs e) { base.OnLostFocus(e); InvalidateVisual(); }

    /// <summary>Whole lines, from the first one on the screen when nothing is selected yet.</summary>
    private void Extend(int by)
    {
        if (Count == 0) { return; }
        int Length(long number) => RowFor(number)?.Line.Text.Length ?? 0;
        if (_from is not { } start || _to is not { } to || RowOf(to.Number) >= Count)
        {
            (_from, _to) = (new(FirstShown, 0), new(FirstShown, Length(FirstShown)));
            if (Follows && MostY > 0) { Stand(Y); }
        }
        else
        {
            var number = NumberAt(Math.Clamp(RowOf(to.Number) + by, 0, Count - 1));
            var down = number >= start.Number;
            (_from, _to) = (start with { At = down ? 0 : Length(start.Number) }, new(number, down ? Length(number) : 0));
            var y = RowOf(number) * Line;
            if (y < Y) { ScrollTo(y); } else if (y + Line > Y + Bounds.Height) { ScrollTo(y + Line - Bounds.Height); }
        }
        InvalidateVisual();
    }

    private async void Copy()
    {
        if (_log is not { } log || Chosen() is not ({ } low, { } high)) { Copied?.Invoke("", "Select lines to copy first"); return; }
        var filter = Filter;
        try
        {
            // A selection may be the whole log.
            var (text, lines, gone) = await Task.Run(() =>
            {
                var (all, buffer, count) = (new StringBuilder(), new LogLine[256], 0);
                var first = log.First;
                for (var from = low.Number; from <= high.Number;)
                {
                    var read = log.Read(from, buffer);
                    if (read == 0) { break; }
                    foreach (var line in buffer.AsSpan(0, read))
                    {
                        from = line.Number + 1;
                        if (line.Number > high.Number) { break; }
                        if (!LogIndex.Fits(line, filter)) { continue; }
                        var end = line.Number == high.Number ? Math.Min(high.At, line.Text.Length) : line.Text.Length;
                        var start = line.Number == low.Number ? Math.Min(low.At, end) : 0;
                        if (count++ > 0) { all.Append('\n'); }
                        all.Append(line.Text, start, end - start);
                    }
                }
                return (all.ToString(), count, Math.Max(0, Math.Min(first, high.Number + 1) - low.Number));
            });
            var missing = gone == 0 ? "" : ". The oldest of the selected lines are no longer kept";
            Copied?.Invoke(text, text.Length == 0 ? "The selected lines are no longer kept" : (lines == 1 ? "1 line" : $"{lines:N0} lines") + missing);
        }
        catch (Exception e) { Copied?.Invoke("", $"The lines can't be copied: {e.Message}"); }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var (command, shift) = (e.KeyModifiers.HasFlag(Ui.Command), e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt)) { return; }
        e.Handled = true;
        switch (e.Key)
        {
            case Key.A when command: if (Count > 0) { (_from, _to) = (new(NumberAt(0), 0), new(NumberAt(Count - 1), int.MaxValue)); if (Follows && MostY > 0) { Stand(Y); } InvalidateVisual(); } break;
            case Key.C or Key.Insert when command: Copy(); break;
            case Key.Escape when HasSelection: (_from, _to) = (null, null); InvalidateVisual(); break;
            case Key.Down when shift: Extend(1); break;
            case Key.Up when shift: Extend(-1); break;
            case Key.Down: ScrollTo(Y + Line); break;
            case Key.Up: ScrollTo(Y - Line); break;
            case Key.Left: Aside(X - 60); break;
            case Key.Right: Aside(X + 60); break;
            case Key.PageDown or Key.Space: ScrollTo(Y + Bounds.Height - 2 * Line); break;
            case Key.PageUp: ScrollTo(Y - Bounds.Height + 2 * Line); break;
            case Key.Home: ScrollTo(0); break;
            case Key.End: Follow(); break;
            default: e.Handled = false; break;
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);
    private sealed class Peer(LogPage owner) : ControlAutomationPeer(owner), IValueProvider
    {
        public bool IsReadOnly => true;
        /// <summary>What is on the screen. The whole log would be megabytes.</summary>
        public string? Value => string.Join('\n', owner.Shown);
        public void SetValue(string? value) { }
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Document;
    }
}
