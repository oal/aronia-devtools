using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>
/// The query line with its suggestions under it. The arrow keys choose among the suggestions once something is typed,
/// and recall earlier queries while the line is empty or as it was.
/// </summary>
public sealed class QueryLine : UserPanel
{
    private readonly TextBox _box = Ui.Input("Query", "Type a content type, then filters", mono: true, 17);
    private readonly SuggestionRow _row = new() { Height = 24 };
    private readonly Border _frame;
    private readonly Func<string, int, List<Suggestion>> _suggest;
    private List<Suggestion> _found = [];
    private List<string> _recent = [];
    // Where in the recent queries the line is, the chosen suggestion (-1: none), and the text nobody has edited since it was set.
    private int _recalled = -1, _chosen = -1;
    private string _unedited = "";
    private bool _setting;

    public string Text => _box.Text ?? "";
    public bool HasFocus => _box.IsKeyboardFocusWithin;
    public IReadOnlyList<Suggestion> Suggestions => _found;
    public int Chosen => _chosen;
    public event Action? Changed;

    /// <summary>The person is done with the line: Enter, Escape, or a press elsewhere.</summary>
    public event Action? Left;

    public QueryLine(Func<string, int, List<Suggestion>> suggest)
    {
        _suggest = suggest;
        var icon = Ui.Icon(Ui.Search, Ui.Accent, 19);
        _frame = Ui.Box(Ui.Cells("Auto,*", "Auto,Auto", icon.At(), _box.Margin(11).At(1), _row.Margin(25, 1, 0, 0).At(0, 1, 2)), Ui.Surface, new(16, 6, 12, 5), new(0, 0, 0, 1));
        Content = _frame;
        _box.TextChanged += (_, _) => OnText();
        _box.PropertyChanged += (_, e) => { if (e.Property == TextBox.CaretIndexProperty && !_setting) { Help(); } };
        _box.GotFocus += (_, _) => { _frame.BorderBrush = Ui.Accent; };
        _box.LostFocus += (_, _) => { _frame.BorderBrush = Ui.Line; };
        _box.AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
    }

    public void SetRecent(IEnumerable<string> recent) { _recent = [.. recent]; _recalled = -1; }

    public void Take() { _box.Focus(); _box.CaretIndex = Text.Length; }
    public void SelectAll() { _box.Focus(); _box.SelectAll(); }

    /// <summary>Sets the line as if it had always been so: the arrow keys recall earlier queries until it is edited.</summary>
    public void Set(string text)
    {
        (_unedited, _recalled) = (text, -1);
        Put(text);
    }

    private void Put(string text)
    {
        _setting = true;
        _box.Text = text;
        _box.CaretIndex = text.Length;
        _setting = false;
        _chosen = -1;
        if (_last != text) { OnText(); } else { Help(); }
    }

    // The box tells of a change later than it is made, so a text that was already handled is skipped.
    private string? _last;
    private void OnText()
    {
        if (_last == Text) { return; }
        _last = Text;
        _chosen = -1;
        Changed?.Invoke();
        Help();
    }

    /// <summary>Works out the suggestions again, for when the table has changed.</summary>
    public void Help()
    {
        _found = _suggest(Text, Math.Clamp(_box.CaretIndex, 0, Text.Length));
        if (_chosen >= _found.Count) { _chosen = -1; }
        var first = First;
        _row.Show(_found, _chosen >= 0 ? _chosen : first is null ? -1 : 0, first is not null || _chosen >= 0, Complete);
        AutomationProperties.SetHelpText(_box, _chosen >= 0 ? _found[_chosen].Term : first is null ? "" : $"Tab completes {first.Term}");
    }

    /// <summary>What Tab completes without a choice: the first suggestion, once some of it is typed.</summary>
    private Suggestion? First
    {
        get
        {
            var (from, to) = Suggest.Word(Text, _box.CaretIndex);
            return _found.Count > 0 && to > from && _found[0].Term != Text[from..to] ? _found[0] : null;
        }
    }

    private bool Unedited => Text.Length == 0 || Text == _unedited;

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None) { return; }
        switch (e.Key)
        {
            case Key.Tab when (_chosen >= 0 ? _found[_chosen] : First) is { } term: Complete(term); break;
            case Key.Enter when _chosen >= 0: Complete(_found[_chosen]); break;
            case Key.Enter or Key.Escape: Left?.Invoke(); break;
            case Key.Up when _chosen < 0 && Unedited: Recall(_recalled + 1); break;
            case Key.Down when _recalled >= 0 && _chosen < 0 && Unedited: Recall(_recalled - 1); break;
            case Key.Up: _chosen = Math.Max(-1, _chosen - 1); Help(); break;
            case Key.Down: if (_found.Count > 0) { _chosen = Math.Min(_found.Count - 1, _chosen + 1); Help(); } break;
            default: return;
        }
        e.Handled = true;
    }

    private void Recall(int at)
    {
        // The newest recent query is often the one in the line.
        if (_recalled < 0 && at == 0 && _recent.Count > 0 && _recent[0] == Text.Trim()) { at = 1; }
        if (at < 0 || at >= _recent.Count) { return; }
        _recalled = at;
        _unedited = _recent[at] + " ";
        Put(_unedited);
    }

    public void Complete(Suggestion s)
    {
        var (from, to) = Suggest.Word(Text, _box.CaretIndex);
        var rest = Text[to..];
        var text = Text[..from] + s.Term + (s.Open || rest.StartsWith(' ') ? "" : " ");
        _setting = true;
        _box.Text = text + rest;
        _box.CaretIndex = text.Length + (rest.StartsWith(' ') && !s.Open ? 1 : 0);
        _setting = false;
        _box.Focus();
        _recalled = -1;
        if (_last == Text) { Help(); } else { OnText(); }
    }
}

/// <summary>Suggestions on one line, moved along so that the chosen one shows, and a count of those that have no room.</summary>
public sealed class SuggestionRow : Panel
{
    private readonly List<Tap> _taps = [];
    private readonly TextBlock _more = Ui.Text("", 12, Ui.Ink3);
    private int _on;
    private bool _tab;

    public void Show(List<Suggestion> all, int on, bool tab, Action<Suggestion> choose)
    {
        Children.Clear();
        _taps.Clear();
        (_on, _tab) = (on, tab);
        for (var i = 0; i < all.Count; i++)
        {
            var s = all[i];
            var label = Ui.Text(s.Term, 12, i == on ? Ui.SoftInk : Ui.Ink2, mono: true);
            var tap = new Tap(s.Note is null ? label : Ui.Across(6, label, Ui.Text(s.Note, 11, Ui.Ink3, mono: true)), () => choose(s), s.Term, new(6, 2)) { On = i == on, Quiet = true };
            _taps.Add(tap);
            Children.Add(tap);
        }
        Children.Add(_more);
        InvalidateMeasure();
        InvalidateArrange();
    }

    protected override Size MeasureOverride(Size size)
    {
        foreach (var c in Children) { c.Measure(Size.Infinity); }
        return new(double.IsFinite(size.Width) ? size.Width : 0, 24);
    }

    protected override Size ArrangeOverride(Size size)
    {
        const double room = 170;
        double Wide(int i) => _taps[i].DesiredSize.Width + 4;
        var (from, used) = (0, 0.0);
        for (var i = 0; i <= _on && i < _taps.Count; i++) { used += Wide(i); while (used > size.Width - room && from < i) { used -= Wide(from++); } }
        var (x, shown) = (0.0, 0);
        for (var i = 0; i < _taps.Count; i++)
        {
            var fits = i >= from && (x + Wide(i) <= size.Width - room || (i == from && shown == 0));
            _taps[i].Arrange(fits ? new Rect(x, 0, Math.Min(Wide(i) - 4, size.Width), size.Height) : new Rect(-10_000, 0, 0, 0));
            if (fits) { x += Wide(i); shown++; } else if (i > from) { from = Math.Min(from, i); for (var j = i + 1; j < _taps.Count; j++) { _taps[j].Arrange(new Rect(-10_000, 0, 0, 0)); } break; }
        }
        var left = _taps.Count - shown;
        _more.Text = string.Join(", ", new[] { left > 0 ? $"{left} more" : null, _tab && _taps.Count > 0 ? "Tab completes" : null }.Where(t => t is not null));
        _more.Measure(new Size(room, size.Height));
        _more.Arrange(new Rect(x + 4, 0, room, size.Height));
        ClipToBounds = true;
        return size;
    }
}
